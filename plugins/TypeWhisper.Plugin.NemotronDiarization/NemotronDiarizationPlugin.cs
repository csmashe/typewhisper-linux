using System.Diagnostics;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.NemotronDiarization;

/// <summary>
///     Local speaker diarization with NVIDIA Nemotron 3 Diarization (Streaming Sortformer, up to 8
///     speakers) through ONNX Runtime on the CPU. Audio never leaves the computer.
/// </summary>
public sealed class NemotronDiarizationPlugin
    : IAudioDiarizationProvider,
        IPluginSettingsProvider,
        IPluginSettingsActions,
        IPluginSettingsActivity,
        IPluginLocalizationAware
{
    private const string Id = "com.typewhisper.nemotron-diarization";
    internal const string ProfileSetting = "profile";
    internal const string DownloadActionId = "download-model";
    internal const string DeleteActionId = "delete-model";
    private const string Engine = "nemotron3-onnx";
    private static readonly TimeSpan s_idleUnload = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http;
    private readonly NemotronModelAssets _assets;
    private readonly Func<string, INemotronStep> _openStep;
    private readonly long _megabytes;
    private IPluginHostServices? _host;
    private IPluginLocalization? _injectedLocalization;
    private INemotronStep? _step;
    private Timer? _idle;
    // Cancelled before deactivation waits for the gate, so a download in flight ends promptly.
    private CancellationTokenSource? _activation;
    private bool _disposed;

    public NemotronDiarizationPlugin()
        : this(
            // A 2 h ceiling for the 380 MB weights; the downloader's idle watchdog catches a
            // half-open socket much sooner.
            new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
            {
                Timeout = TimeSpan.FromHours(2),
            },
            NemotronOnnxSession.Open
        ) { }

    // Test seam: the factory receives the path of model.onnx.
    internal NemotronDiarizationPlugin(
        HttpClient http,
        Func<string, INemotronStep> openStep,
        NemotronModelAssets? assets = null
    )
    {
        _http = http;
        _openStep = openStep;
        _assets =
            assets
            ?? new NemotronModelAssets(http, NemotronModelAssets.DefaultBaseUrl, NemotronModelAssets.DefaultFiles);
        _megabytes = (long)Math.Round(_assets.TotalBytes / (1024d * 1024));
    }

    public string PluginId => Id;
    public string PluginName => "NVIDIA Nemotron Diarization";
    public string PluginVersion => PluginBuildInfo.Version;
    public string DiarizationProviderId => Id;
    public string DiarizationProviderDisplayName => "NVIDIA Nemotron 3 Diarization";
    public bool AreDiarizationModelsInstalled => _host is not null && _assets.IsReady(ModelDirectory);

    /// <summary>The saved streaming profile; <c>fast32</c> until the user chooses another.</summary>
    private NemotronProfile SelectedProfile =>
        NemotronProfile.Find(_host?.GetSetting<string>(ProfileSetting)) ?? NemotronProfile.Fast32;

    /// <summary>Whether a model session is open, for tests.</summary>
    internal bool IsLoaded => _step is not null;

    public double? SettingsProgress { get; private set; }

    public event Action<string?>? SettingsActivityChanged;

    // The host's catalog once activated, else the one injected at load.
    private IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

    private string ModelDirectory =>
        Path.Join(_host!.PluginAssetDirectory, "Models", "nemotron-3-diarization-" + NemotronModelAssets.Revision[..12]);

    public void SetLocalization(IPluginLocalization localization) => _injectedLocalization = localization;

    public Task ActivateAsync(IPluginHostServices host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _activation ??= new CancellationTokenSource();
        _host = host;
        return Task.CompletedTask;
    }

    public async Task DeactivateAsync()
    {
        var activation = EndActivation();
        // ReSharper disable once MethodSupportsCancellation -- deactivation has no token and must wait for the cancelled work to leave.
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Release();
            _host = null;
            activation?.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PluginDiarizationResult> DiarizeAsync(
        PluginDiarizationRequest request,
        IProgress<double>? progress,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SampleRate != MelFrontend.SampleRate)
        {
            throw new PluginDiarizationException(
                "Nemotron diarization needs 16 kHz audio.",
                PluginDiarizationFailureKind.UnsupportedAudio
            );
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, EnsureActive());
            if (!_assets.IsReady(ModelDirectory))
            {
                throw new PluginDiarizationException(
                    "Download the Nemotron diarization model first.",
                    PluginDiarizationFailureKind.ModelsNotInstalled
                );
            }

            _idle?.Change(Timeout.Infinite, Timeout.Infinite);
            var started = Stopwatch.GetTimestamp();
            var profile = SelectedProfile;
            var step = await Task.Run(LoadStep, run.Token).ConfigureAwait(false);
            float[] probabilities;
            try
            {
                probabilities = await Task.Run(
                        // ReSharper disable once AccessToDisposedClosure -- awaited before run is disposed.
                        () => new NemotronStreamingDiarizer(step, profile).Run(request.Samples, progress, run.Token),
                        run.Token
                    )
                    .ConfigureAwait(false);
            }
            // A session that failed is not kept: the next call opens the model again.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Release();
                throw new PluginDiarizationException(
                    "Nemotron diarization failed: " + ex.Message,
                    PluginDiarizationFailureKind.ProcessingFailed,
                    ex
                );
            }

            var turns = SpeakerTurns.FromProbabilities(probabilities);
            _host?.Log(
                PluginLogLevel.Info,
                $"Diarized {request.DurationSeconds:0.0} s into {turns.Select(turn => turn.SpeakerLabel).Distinct().Count()} "
                    + $"speakers in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s ({profile.Id})."
            );
            return new PluginDiarizationResult(turns, Engine)
            {
                ModelVersion = NemotronModelAssets.Revision[..12] + "/" + profile.Id,
            };
        }
        finally
        {
            if (_step is not null)
            {
                _idle ??= new Timer(delegate { _ = UnloadIdleAsync(); }, null, Timeout.Infinite, Timeout.Infinite);
                _idle.Change(s_idleUnload, Timeout.InfiniteTimeSpan);
            }

            _gate.Release();
        }
    }

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                Key: ProfileSetting,
                Label: Loc.L("Settings.Context"),
                Description: Loc.L("Settings.ContextDescription"),
                Options:
                [
                    new PluginSettingOption(NemotronProfile.Fast32.Id, Loc.L("Settings.ContextFast")),
                    new PluginSettingOption(
                        NemotronProfile.Offline.Id,
                        Loc.L("Settings.ContextLong")
                    ),
                ],
                Kind: PluginSettingKind.Dropdown
            ),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(key == ProfileSetting ? SelectedProfile.Id : null);

    public Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (key != ProfileSetting)
        {
            return Task.CompletedTask;
        }

        var host = _host ?? throw new InvalidOperationException("The plugin is not active.");
        // Null clears the saved choice.
        if (value is not null && NemotronProfile.Find(value) is null)
        {
            throw new ArgumentException($"Unknown context: {value}", nameof(value));
        }

        host.SetSetting(ProfileSetting, value);
        return Task.CompletedTask;
    }

    public Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default) =>
        Task.FromResult<PluginSettingsValidationResult?>(
            AreDiarizationModelsInstalled
                ? new PluginSettingsValidationResult(true, Loc.L("Settings.ModelReady"))
                : new PluginSettingsValidationResult(
                    false,
                    Loc.L("Settings.ModelMissing")
                )
        );

    public IReadOnlyList<PluginSettingsAction> GetSettingsActions()
    {
        var installed = AreDiarizationModelsInstalled;
        return
        [
            new PluginSettingsAction(
                DownloadActionId,
                Loc.L("Settings.DownloadAction"),
                Loc.L("Settings.DownloadActionDescription", _megabytes),
                IsEnabled: !installed
            ),
            new PluginSettingsAction(
                DeleteActionId,
                Loc.L("Settings.DeleteAction"),
                Loc.L("Settings.DeleteActionDescription"),
                // A cancelled download leaves partial files that Delete also removes.
                IsEnabled: installed || (_host is not null && NemotronModelAssets.HasFiles(ModelDirectory)),
                ConfirmationMessage: Loc.L("Settings.DeleteConfirmation")
            ),
        ];
    }

    public Task<PluginSettingsValidationResult> ExecuteSettingsActionAsync(string actionId, CancellationToken ct) =>
        actionId switch
        {
            DownloadActionId => RunDownloadAsync(ct),
            DeleteActionId => RunDeleteAsync(ct),
            _ => throw new ArgumentException($"Unknown Nemotron settings action '{actionId}'.", nameof(actionId)),
        };

    public void Dispose()
    {
        var activation = EndActivation();
        // ReSharper disable once MethodSupportsCancellation -- Dispose has no token and must wait for the cancelled work to leave.
        _gate.Wait();
        try
        {
            activation?.Dispose();
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Release();
            _idle?.Dispose();
            _idle = null;
            _host = null;
            _http.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PluginSettingsValidationResult> RunDownloadAsync(CancellationToken ct)
    {
        var message = Loc.L("Settings.Downloading");
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var download = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
                ReportActivity(message, 0);
                await _assets
                    .DownloadAsync(ModelDirectory, new ActivityProgress(value => ReportActivity(message, value)), download.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }

            _host?.NotifyCapabilitiesChanged();
            return new PluginSettingsValidationResult(true, Loc.L("Settings.ModelReady"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.DownloadCancelled"));
        }
        catch (Exception ex)
        {
            _host?.Log(PluginLogLevel.Warning, "The diarization model could not be downloaded: " + ex.Message);
            return new PluginSettingsValidationResult(
                false,
                Loc.L("Settings.DownloadFailed", ex.Message)
            );
        }
        finally
        {
            ReportActivity(null, null);
        }
    }

    private async Task<PluginSettingsValidationResult> RunDeleteAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureActive();
            Release();
            if (Directory.Exists(ModelDirectory) && !NemotronModelAssets.TryDelete(ModelDirectory))
            {
                return new PluginSettingsValidationResult(false, Loc.L("Settings.DeleteBusy"));
            }
        }
        finally
        {
            _gate.Release();
        }

        _host?.NotifyCapabilitiesChanged();
        return new PluginSettingsValidationResult(true, Loc.L("Settings.ModelDeleted"));
    }

    // Callers hold _gate. The profile only changes the chunking, so one session serves both.
    private INemotronStep LoadStep() =>
        _step ??= _openStep(Path.Join(ModelDirectory, NemotronModelAssets.ModelFileName));

    private async Task UnloadIdleAsync()
    {
        // ReSharper disable once MethodSupportsCancellation -- the timer callback has no token; it waits its turn behind a run.
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Release();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Release()
    {
        (_step as IDisposable)?.Dispose();
        _step = null;
    }

    /// <returns>The token that deactivation cancels.</returns>
    private CancellationToken EnsureActive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host is null || Volatile.Read(ref _activation) is not { } activation)
        {
            throw new PluginDiarizationException(
                "The Nemotron diarization plugin is not active.",
                PluginDiarizationFailureKind.Configuration
            );
        }

        return activation.Token;
    }

    private CancellationTokenSource? EndActivation()
    {
        var activation = Interlocked.Exchange(ref _activation, null);
        activation?.Cancel();
        return activation;
    }

    private void ReportActivity(string? message, double? progress)
    {
        SettingsProgress = progress;
        SettingsActivityChanged?.Invoke(message);
    }

    private sealed class ActivityProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
