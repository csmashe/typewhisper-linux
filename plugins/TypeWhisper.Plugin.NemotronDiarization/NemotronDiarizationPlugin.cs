using System.Diagnostics;
using System.Globalization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.NemotronDiarization;

/// <summary>
///     Local speaker diarization with NVIDIA Nemotron 3 Diarization (Streaming Sortformer, up to
///     8 speakers) through ONNX Runtime on the CPU. Audio never leaves the device.
/// </summary>
public sealed class NemotronDiarizationPlugin
    : IAudioDiarizationProvider,
        IPluginSettingsProvider,
        IPluginSettingsActions,
        IPluginSettingsActivity,
        IPluginLocalizationAware
{
    private const string Id = "com.typewhisper.nemotron-diarization";
    internal const string Engine = "nemotron3-onnx";
    internal const string ProfileSetting = "profile";
    internal const string DownloadActionId = "download-model";
    internal const string RemoveActionId = "remove-model";
    private static readonly TimeSpan s_idleUnload = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http;
    private readonly NemotronModelAssets _assets;
    private readonly Func<string, INemotronStep> _openStep;
    private readonly Lock _activityLock = new();
    private IPluginHostServices? _host;
    private IPluginLocalization? _injectedLocalization;
    // Cancelled before deactivation waits for the gate, so a download in flight ends promptly.
    private CancellationTokenSource? _activation;
    private INemotronStep? _step;
    private Timer? _idle;
    private bool _activityDone;
    private bool _disposed;

    // ReSharper disable once UnusedMember.Global -- the plugin loader creates the plugin through this constructor by reflection.
    public NemotronDiarizationPlugin()
        : this(
            // A 2 h ceiling for the 398 MB weights; the downloader's idle watchdog catches a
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
    }

    public string PluginId => Id;
    public string PluginName => "NVIDIA Nemotron Diarization";
    public string PluginVersion => PluginBuildInfo.Version;

    public bool AreDiarizationModelsInstalled => _host is not null && _assets.IsReady(ModelDirectory);

    public double? SettingsProgress { get; private set; }

    public event Action<string?>? SettingsActivityChanged;

    /// <summary>The saved streaming profile; <c>fast32</c> until the user chooses another.</summary>
    private NemotronProfile SelectedProfile =>
        NemotronProfile.Find(_host?.GetSetting<string>(ProfileSetting)) ?? NemotronProfile.Fast32;

    internal string ModelDirectory =>
        Path.Join(_host!.PluginAssetDirectory, "Models", "nemotron-3-diarization-" + NemotronModelAssets.Revision[..12]);

    // The host's catalog once activated, else the one injected at load.
    private IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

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
        using var activation = Interlocked.Exchange(ref _activation, null);
        if (activation is not null)
            await activation.CancelAsync().ConfigureAwait(false);

        // ReSharper disable once MethodSupportsCancellation -- deactivation has no token and must wait for the cancelled work to leave.
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ReleaseStep();
        }
        finally
        {
            _host = null;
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
                    L("Diarization.ModelMissing"),
                    PluginDiarizationFailureKind.ModelsNotInstalled
                );
            }

            _idle?.Change(Timeout.Infinite, Timeout.Infinite);
            var started = Stopwatch.GetTimestamp();
            var profile = SelectedProfile;
            var model = Path.Join(ModelDirectory, NemotronModelAssets.ModelFileName);
            var token = run.Token;
            var step = _step ??= await Task.Run(() => _openStep(model), token).ConfigureAwait(false);
            float[] probabilities;
            try
            {
                probabilities = await Task.Run(
                        () => new NemotronStreamingDiarizer(step, profile).Run(request.Samples, progress, token),
                        token
                    )
                    .ConfigureAwait(false);
            }
            // A session that failed is not kept: the next call opens the model again.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ReleaseStep();
                throw new PluginDiarizationException(
                    L("Diarization.Failed", ex.Message),
                    PluginDiarizationFailureKind.ProcessingFailed,
                    ex
                );
            }

            var turns = SpeakerTurns.FromProbabilities(probabilities);
            _host?.Log(
                PluginLogLevel.Info,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Diarized {request.DurationSeconds:0.0} s into {turns.Select(turn => turn.SpeakerLabel).Distinct().Count()} speakers in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s ({profile.Id})."
                )
            );
            return new PluginDiarizationResult(turns, Engine)
            {
                ModelVersion = NemotronModelAssets.Revision[..12] + "/" + profile.Id,
            };
        }
        finally
        {
            // The loaded model keeps its 400 MB of weights in memory; free them once diarization goes quiet.
            _idle ??= new Timer(OnIdle, null, Timeout.Infinite, Timeout.Infinite);
            _idle.Change(s_idleUnload, Timeout.InfiniteTimeSpan);
            _gate.Release();
        }
    }

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
    [
        new(
            ProfileSetting,
            L("Settings.Context"),
            Description: L("Settings.ContextDescription"),
            Options:
            [
                new PluginSettingOption(NemotronProfile.Fast32.Id, L("Settings.ContextFast")),
                new PluginSettingOption(NemotronProfile.Offline.Id, L("Settings.ContextLong")),
            ],
            Kind: PluginSettingKind.Dropdown
        ),
    ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(key == ProfileSetting ? SelectedProfile.Id : null);

    public Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
    {
        if (key != ProfileSetting)
        {
            return Task.CompletedTask;
        }

        if (value is null)
        {
            _host?.SetSetting<string?>(ProfileSetting, null);
        }
        else if (NemotronProfile.Find(value) is { } profile)
        {
            _host?.SetSetting(ProfileSetting, profile.Id);
        }

        return Task.CompletedTask;
    }

    public Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default) =>
        Task.FromResult<PluginSettingsValidationResult?>(
            AreDiarizationModelsInstalled
                ? new PluginSettingsValidationResult(true, L("Settings.Ready"))
                : new PluginSettingsValidationResult(false, L("Diarization.ModelMissing"))
        );

    public IReadOnlyList<PluginSettingsAction> GetSettingsActions()
    {
        var active = _host is not null;
        return
        [
            new PluginSettingsAction(
                DownloadActionId,
                L("Settings.DownloadAction"),
                L(
                    "Settings.DownloadActionDescription",
                    (_assets.TotalBytes / (1024d * 1024)).ToString("0", CultureInfo.CurrentCulture)
                ),
                IsEnabled: active && !_assets.IsReady(ModelDirectory)
            ),
            new PluginSettingsAction(
                RemoveActionId,
                L("Settings.RemoveAction"),
                L("Settings.RemoveActionDescription"),
                IsEnabled: active && NemotronModelAssets.HasAny(ModelDirectory),
                ConfirmationMessage: L("Settings.RemoveConfirmation")
            ),
        ];
    }

    public Task<PluginSettingsValidationResult> ExecuteSettingsActionAsync(string actionId, CancellationToken ct) =>
        actionId switch
        {
            DownloadActionId => DownloadAsync(ct),
            RemoveActionId => RemoveAsync(ct),
            _ => throw new ArgumentException($"Unknown settings action '{actionId}'.", nameof(actionId)),
        };

    private async Task<PluginSettingsValidationResult> DownloadAsync(CancellationToken ct)
    {
        lock (_activityLock)
        {
            _activityDone = false;
        }

        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var download = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
                ReportActivity(L("Settings.Downloading"), 0);
                await _assets
                    .DownloadAsync(
                        ModelDirectory,
                        new Progress<double>(value =>
                            ReportActivity(L("Settings.Downloading"), Math.Clamp(value, 0, 1))
                        ),
                        download.Token
                    )
                    .ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }

            _host?.NotifyCapabilitiesChanged();
            return new PluginSettingsValidationResult(true, L("Settings.DownloadComplete"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new PluginSettingsValidationResult(false, L("Settings.DownloadCancelled"));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _host?.Log(PluginLogLevel.Warning, $"Nemotron model download failed: {ex.Message}");
            return new PluginSettingsValidationResult(false, L("Settings.Error", ex.Message));
        }
        finally
        {
            CompleteActivity();
        }
    }

    private async Task<PluginSettingsValidationResult> RemoveAsync(CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var removal = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
                ReleaseStep();
                await NemotronModelAssets.RemoveAsync(ModelDirectory, removal.Token).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }

            _host?.NotifyCapabilitiesChanged();
            return new PluginSettingsValidationResult(true, L("Settings.Removed"));
        }
        // Deactivation can cancel the wait for the lock before the host cancels its own token.
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || ex.CancellationToken.IsCancellationRequested)
        {
            return new PluginSettingsValidationResult(false, L("Settings.RemoveCancelled"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _host?.Log(PluginLogLevel.Warning, $"Nemotron model removal failed: {ex.Message}");
            return new PluginSettingsValidationResult(false, L("Settings.Error", ex.Message));
        }
    }

    private void OnIdle(object? state) => _ = UnloadAsync();

    private async Task UnloadAsync()
    {
        // ReSharper disable once MethodSupportsCancellation -- the idle timer has no token; a running diarization holds the gate and re-arms the timer.
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ReleaseStep();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <returns>The token that deactivation cancels.</returns>
    private CancellationToken EnsureActive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host is null || Volatile.Read(ref _activation) is not { } activation)
        {
            throw new PluginDiarizationException(L("Diarization.Inactive"), PluginDiarizationFailureKind.Configuration);
        }

        return activation.Token;
    }

    private void ReleaseStep()
    {
        // Detach before disposal so a failed close cannot be retried on the same session.
        var step = _step;
        _step = null;
        (step as IDisposable)?.Dispose();
    }

    private void ReportActivity(string message, double progress)
    {
        lock (_activityLock)
        {
            // A late Progress<T> callback must not bring back a finished activity.
            if (_activityDone)
            {
                return;
            }

            SettingsProgress = progress;
            // Under the lock, so completion's null comes last; subscribers must not take this lock.
            SettingsActivityChanged?.Invoke(message);
        }
    }

    private void CompleteActivity()
    {
        lock (_activityLock)
        {
            _activityDone = true;
            SettingsProgress = null;
            SettingsActivityChanged?.Invoke(null);
        }
    }

    private string L(string key) => Loc?.GetString(key) ?? key;

    private string L(string key, params object[] args) =>
        Loc is { } loc ? loc.GetString(key, args) : string.Format(CultureInfo.CurrentCulture, key, args);

    public void Dispose()
    {
        using var activation = Interlocked.Exchange(ref _activation, null);
        activation?.Cancel();
        // ReSharper disable once MethodSupportsCancellation -- Dispose has no token and must wait for the cancelled work to leave.
        _gate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _idle?.Dispose();
                _idle = null;
                ReleaseStep();
            }
            finally
            {
                _host = null;
                _http.Dispose();
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
