// ReSharper disable ArrangeObjectCreationWhenTypeNotEvident -- target-typed `new(...)` inside collection
// expressions and record construction is the prevailing style across this codebase.
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.Diagnostics;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.Telemetry;
using TypeWhisper.Linux.Views;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.ViewModels.Sections;

public partial class AdvancedSectionViewModel : ObservableObject
{
    private readonly LocalDiagnosticLogService? _diagnosticLog;
    private readonly IHistoryService _history;
    private readonly PluginManager _pluginManager;
    private readonly Action<Action> _post;
    private readonly ISettingsService _settings;
    private readonly SpeechFeedbackService _speechFeedback;
    private bool _configuredMemoryEnabled;
    private bool _configuredSpokenFeedbackEnabled;
    private string _configuredSpokenFeedbackProviderId =
        AppSettings.DefaultSpokenFeedbackProviderId;
    private string? _configuredSpokenFeedbackVoiceId =
        SpeechFeedbackService.DefaultVoiceOptionId;
    private bool _isProgrammaticRefresh;
    private int _historyRetentionChoices;
    private long _refreshGeneration;

    [ObservableProperty]
    private bool _captureLlmProvenance;

    [ObservableProperty]
    private bool _crashReportingEnabled;

    [ObservableProperty]
    private bool _diagnosticLogEnabled;

    [ObservableProperty]
    private string _diagnosticLogStatus = "";

    [ObservableProperty]
    private DiagnosticLogRetentionOption? _selectedDiagnosticLogRetention;

    [ObservableProperty]
    private bool _clipboardContextEnabled;

    [ObservableProperty]
    private bool _memoryEnabled;

    [ObservableProperty]
    private bool _saveToHistoryEnabled;

    [ObservableProperty]
    private bool _screenContextEnabled;

    [ObservableProperty]
    private AutoUnloadOption? _selectedAutoUnloadOption;

    [ObservableProperty]
    private HistoryRetentionOption? _selectedHistoryRetention;

    [ObservableProperty]
    private string _selectedSpokenFeedbackProviderId = AppSettings.DefaultSpokenFeedbackProviderId;

    [ObservableProperty]
    private string? _selectedSpokenFeedbackVoiceId;

    [ObservableProperty]
    private bool _spokenFeedbackEnabled;

    public AdvancedSectionViewModel(
        ISettingsService settings,
        SpeechFeedbackService speechFeedback,
        PluginManager pluginManager,
        IHistoryService history,
        LocalDiagnosticLogService diagnosticLog
    )
        : this(
            settings,
            speechFeedback,
            pluginManager,
            history,
            action => Dispatcher.UIThread.Post(action),
            diagnosticLog
        )
    {
    }

    internal AdvancedSectionViewModel(
        ISettingsService settings,
        SpeechFeedbackService speechFeedback,
        PluginManager pluginManager,
        IHistoryService history,
        Action<Action> post,
        LocalDiagnosticLogService? diagnosticLog = null
    )
    {
        _settings = settings;
        _diagnosticLog = diagnosticLog;
        _speechFeedback = speechFeedback;
        _pluginManager = pluginManager;
        _history = history;
        _post = post;
        RefreshSpokenFeedbackProviders();
        Refresh(settings.Current);

        // Subscribe only once hydration has run: RefreshSpokenFeedbackProviders falls back to the
        // default provider when the selected one is absent, and firing that against an un-hydrated
        // selection would persist the default over the user's saved provider.
        _speechFeedback.ProvidersChanged += (_, _) => PostPluginStateRefresh();

        // SettingsChanged can fire off the UI thread (HTTP API, model manager), and
        // Refresh mutates the provider/voice collections.
        _settings.SettingsChanged += changed => _post(() => Refresh(changed));
        _pluginManager.PluginStateChanged += (_, _) => PostPluginStateRefresh();
        Loc.Instance.LanguageChanged += OnInterfaceLanguageChanged;
    }

    private void PostPluginStateRefresh()
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        _post(() =>
        {
            if (generation != Interlocked.Read(ref _refreshGeneration))
            {
                return;
            }

            RunProgrammaticRefresh(() =>
            {
                OnPropertyChanged(nameof(CanUseMemory));
                OnPropertyChanged(nameof(ShowMemoryUnavailableReason));
                OnPropertyChanged(nameof(MemoryHint));
                NotifySpokenFeedbackAvailabilityChanged();
                RefreshSpokenFeedbackProviders();
                MemoryEnabled = _configuredMemoryEnabled && CanUseMemory;
                SpokenFeedbackEnabled = _configuredSpokenFeedbackEnabled && CanUseSpokenFeedback;
            });
        });
    }

    public ObservableCollection<TtsProviderOption> SpokenFeedbackProviders { get; } = [];
    public ObservableCollection<TtsVoiceOption> SpokenFeedbackVoices { get; } = [];

    public TtsProviderOption? SelectedSpokenFeedbackProviderOption
    {
        get =>
            SpokenFeedbackProviders.FirstOrDefault(provider =>
                string.Equals(
                    provider.Id,
                    SelectedSpokenFeedbackProviderId,
                    StringComparison.Ordinal
                )
            );
        set
        {
            if (
                value is null
                || string.Equals(
                    value.Id,
                    SelectedSpokenFeedbackProviderId,
                    StringComparison.Ordinal
                )
            )
            {
                return;
            }

            SelectedSpokenFeedbackProviderId = value.Id;
            OnPropertyChanged();
        }
    }

    public TtsVoiceOption? SelectedSpokenFeedbackVoiceOption
    {
        get =>
            SpokenFeedbackVoices.FirstOrDefault(voice =>
                string.Equals(voice.Id, SelectedSpokenFeedbackVoiceId, StringComparison.Ordinal)
            );
        set
        {
            if (
                value is null
                || string.Equals(value.Id, SelectedSpokenFeedbackVoiceId, StringComparison.Ordinal)
            )
            {
                return;
            }

            SelectedSpokenFeedbackVoiceId = value.Id;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<AutoUnloadOption> AutoUnloadOptions { get; private set; } =
        CreateAutoUnloadOptions();

    public IReadOnlyList<HistoryRetentionOption> HistoryRetentionOptions { get; private set; } =
        CreateHistoryRetentionOptions();

    public IReadOnlyList<DiagnosticLogRetentionOption> DiagnosticLogRetentionOptions { get; private set; } =
        CreateDiagnosticLogRetentionOptions();

    public bool CanUseDiagnosticLog => _diagnosticLog is not null;

    public bool CanUseSpokenFeedback => _speechFeedback.IsAvailable;

    // Not gated on availability, so an unavailable provider can't block switching away from it.
    public bool CanChooseSpokenFeedbackProvider => SpokenFeedbackProviders.Count > 1;
    public bool ShowSpokenFeedbackUnavailableReason => !CanUseSpokenFeedback;

    private static string SpokenFeedbackUnavailableReason =>
        Loc.Instance["Advanced.SpokenFeedbackUnavailable"];

    public string SpokenFeedbackHint =>
        CanUseSpokenFeedback
            ? Loc.Instance.GetString(
                "Advanced.SpokenFeedbackHint",
                _speechFeedback.BackendName
            )
            : SpokenFeedbackUnavailableReason;

    public bool CanUseMemory =>
        _pluginManager.GetPlugins<IMemoryStoragePlugin>().Any()
        && _pluginManager.LlmProviders.Any(provider => provider.IsAvailable);

    public bool ShowMemoryUnavailableReason => !CanUseMemory;

    private static string MemoryUnavailableReason =>
        Loc.Instance["Advanced.MemoryUnavailable"];

    public string MemoryHint =>
        CanUseMemory
            ? Loc.Instance["Advanced.MemoryHint"]
            : MemoryUnavailableReason;

    private void Refresh(AppSettings settings)
    {
        _configuredMemoryEnabled = settings.MemoryEnabled;
        _configuredSpokenFeedbackEnabled = settings.SpokenFeedbackEnabled;
        _configuredSpokenFeedbackProviderId = NormalizeProviderId(
            settings.SpokenFeedbackProviderId
        );
        _configuredSpokenFeedbackVoiceId =
            settings.SpokenFeedbackVoiceId ?? SpeechFeedbackService.DefaultVoiceOptionId;

        RunProgrammaticRefresh(() =>
        {
            // A provider change alters availability.
            NotifySpokenFeedbackAvailabilityChanged();
            MemoryEnabled = _configuredMemoryEnabled && CanUseMemory;
            ScreenContextEnabled = settings.ScreenContextEnabled;
            ClipboardContextEnabled = settings.ClipboardContextEnabled;
            SpokenFeedbackEnabled = _configuredSpokenFeedbackEnabled && CanUseSpokenFeedback;
            SaveToHistoryEnabled = settings.SaveToHistoryEnabled;
            CaptureLlmProvenance = settings.CaptureLlmProvenance;
            CrashReportingEnabled = settings.CrashReportingEnabled;
            DiagnosticLogEnabled = settings.DiagnosticLogEnabled;
            SelectedDiagnosticLogRetention = MatchDiagnosticLogRetention(settings.DiagnosticLogRetentionDays);
            ApplyEffectiveSpokenFeedbackPreference();
            SelectedAutoUnloadOption =
                AutoUnloadOptions.FirstOrDefault(option =>
                    option.Seconds == settings.ModelAutoUnloadSeconds
                ) ?? AutoUnloadOptions[0];
            SelectedHistoryRetention = MatchRetention(
                settings.HistoryRetentionMode,
                settings.HistoryRetentionMinutes
            );
        });
    }

    partial void OnMemoryEnabledChanged(bool value)
    {
        if (_isProgrammaticRefresh)
        {
            return;
        }

        if (_settings.Current.MemoryEnabled == value)
        {
            _configuredMemoryEnabled = value;
            return;
        }

        if (value && !CanUseMemory)
        {
            RunProgrammaticRefresh(() => MemoryEnabled = false);
            return;
        }

        _configuredMemoryEnabled = value;
        _settings.Update(current => current with { MemoryEnabled = value });
    }

    partial void OnScreenContextEnabledChanged(bool value)
    {
        if (_isProgrammaticRefresh || _settings.Current.ScreenContextEnabled == value)
        {
            return;
        }

        _settings.Update(current => current with { ScreenContextEnabled = value });
    }

    partial void OnClipboardContextEnabledChanged(bool value)
    {
        if (_isProgrammaticRefresh || _settings.Current.ClipboardContextEnabled == value)
        {
            return;
        }

        _settings.Update(current => current with { ClipboardContextEnabled = value });
    }

    partial void OnSelectedAutoUnloadOptionChanged(AutoUnloadOption? value)
    {
        if (
            _isProgrammaticRefresh
            || value is null
            || _settings.Current.ModelAutoUnloadSeconds == value.Seconds
        )
        {
            return;
        }

        _settings.Update(current => current with { ModelAutoUnloadSeconds = value.Seconds });
    }

    partial void OnSpokenFeedbackEnabledChanged(bool value)
    {
        if (_isProgrammaticRefresh)
        {
            return;
        }

        if (_settings.Current.SpokenFeedbackEnabled == value)
        {
            _configuredSpokenFeedbackEnabled = value;
            return;
        }

        if (value && !CanUseSpokenFeedback)
        {
            RunProgrammaticRefresh(() => SpokenFeedbackEnabled = false);
            return;
        }

        _configuredSpokenFeedbackEnabled = value;
        _settings.Update(current => current with { SpokenFeedbackEnabled = value });
    }

    partial void OnSelectedSpokenFeedbackProviderIdChanged(string value)
    {
        RefreshSpokenFeedbackVoices();
        OnPropertyChanged(nameof(SelectedSpokenFeedbackProviderOption));

        if (_isProgrammaticRefresh)
        {
            return;
        }

        value = NormalizeProviderId(value);
        _configuredSpokenFeedbackProviderId = value;
        _configuredSpokenFeedbackVoiceId =
            SelectedSpokenFeedbackVoiceId ?? SpeechFeedbackService.DefaultVoiceOptionId;
        _speechFeedback.SelectVoice(value, _configuredSpokenFeedbackVoiceId);

        var selectedVoiceId = NormalizeVoiceIdForSettings(
            _configuredSpokenFeedbackVoiceId
        );
        if (
            _settings.Current.SpokenFeedbackProviderId == value
            && _settings.Current.SpokenFeedbackVoiceId == selectedVoiceId
        )
        {
            return;
        }

        _settings.Update(current =>
            current with { SpokenFeedbackProviderId = value, SpokenFeedbackVoiceId = selectedVoiceId }
        );
    }

    partial void OnSelectedSpokenFeedbackVoiceIdChanged(string? value)
    {
        OnPropertyChanged(nameof(SelectedSpokenFeedbackVoiceOption));
        if (_isProgrammaticRefresh)
        {
            return;
        }

        _configuredSpokenFeedbackVoiceId =
            value ?? SpeechFeedbackService.DefaultVoiceOptionId;
        _speechFeedback.SelectVoice(SelectedSpokenFeedbackProviderId, value);
        var normalized = NormalizeVoiceIdForSettings(value);
        if (_settings.Current.SpokenFeedbackVoiceId == normalized)
        {
            return;
        }

        _settings.Update(current => current with { SpokenFeedbackVoiceId = normalized });
    }

    partial void OnSaveToHistoryEnabledChanged(bool value)
    {
        if (_settings.Current.SaveToHistoryEnabled == value)
        {
            return;
        }

        _settings.Update(current => current with { SaveToHistoryEnabled = value });
    }

    partial void OnCrashReportingEnabledChanged(bool value)
    {
        if (_isProgrammaticRefresh || _settings.Current.CrashReportingEnabled == value)
        {
            return;
        }
        _settings.Update(current => current with { CrashReportingEnabled = value });
    }

    partial void OnDiagnosticLogEnabledChanged(bool value)
    {
        if (_isProgrammaticRefresh || _settings.Current.DiagnosticLogEnabled == value)
        {
            return;
        }

        _settings.Update(current => current with { DiagnosticLogEnabled = value });
        ReportDiagnosticLogConfiguration();
    }

    partial void OnSelectedDiagnosticLogRetentionChanged(DiagnosticLogRetentionOption? value)
    {
        if (
            _isProgrammaticRefresh
            || value is null
            || _settings.Current.DiagnosticLogRetentionDays == value.Days
        )
        {
            return;
        }

        _settings.Update(current => current with { DiagnosticLogRetentionDays = value.Days });
        ReportDiagnosticLogConfiguration();
    }

    // The log service applies the change synchronously from SettingsChanged.
    private void ReportDiagnosticLogConfiguration()
    {
        DiagnosticLogStatus = _diagnosticLog is { LastConfigureSucceeded: false }
            ? Loc.Instance["Advanced.DiagnosticLogUpdateFailed"]
            : "";
    }

    public async Task ExportDiagnosticLogAsync(string destination)
    {
        if (_diagnosticLog is null)
        {
            return;
        }

        try
        {
            var count = await _diagnosticLog.ExportAsync(destination);
            DiagnosticLogStatus = count == 1
                ? Loc.Instance["Advanced.DiagnosticLogExportedOne"]
                : Loc.Instance.GetString("Advanced.DiagnosticLogExported", count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogStatus = Loc.Instance["Advanced.DiagnosticLogExportFailed"];
        }
    }

    public async Task DeleteDiagnosticLogAsync()
    {
        if (_diagnosticLog is null)
        {
            return;
        }

        DiagnosticLogStatus = await _diagnosticLog.ClearAsync()
            ? Loc.Instance["Advanced.DiagnosticLogDeleted"]
            : Loc.Instance["Advanced.DiagnosticLogDeleteFailed"];
    }

    partial void OnCaptureLlmProvenanceChanged(bool value)
    {
        if (_settings.Current.CaptureLlmProvenance == value)
        {
            return;
        }

        _settings.Update(current => current with { CaptureLlmProvenance = value });
    }

    partial void OnSelectedHistoryRetentionChanged(HistoryRetentionOption? value)
    {
        if (_isProgrammaticRefresh || value is null)
        {
            return;
        }

        _historyRetentionChoices++;
        if (
            _settings.Current.HistoryRetentionMode == value.Mode
            && (
                value.Mode != HistoryRetentionMode.Duration
                || _settings.Current.HistoryRetentionMinutes == value.Minutes
            )
        )
        {
            return;
        }

        var deleted = CountEntriesDeletedBy(value);
        if (deleted == 0)
        {
            SaveHistoryRetention(value);
            return;
        }

        _ = ConfirmHistoryRetentionAsync(value, deleted);
    }

    /// <summary>How many entries <see cref="HistoryRetentionCoordinator" /> would delete, now or when the app closes.</summary>
    private int CountEntriesDeletedBy(HistoryRetentionOption option)
    {
        if (option.Mode == HistoryRetentionMode.UntilAppCloses)
        {
            return _history.Records.Count;
        }

        if (option.Minutes is not { } minutes)
        {
            return 0;
        }

        var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(minutes);
        return _history.Records.Count(record => record.CreatedAt < cutoff);
    }

    private async Task ConfirmHistoryRetentionAsync(HistoryRetentionOption option, int deleted)
    {
        var asked = _settings.Current;
        var choice = _historyRetentionChoices;
        try
        {
            var dialog = new MessageDialogWindow();
            var confirmed = option.Mode == HistoryRetentionMode.UntilAppCloses
                ? await dialog.ShowConfirmationAsync(
                    Loc.Instance["Advanced.RetentionCloseTitle"],
                    Loc.Instance.GetString("Advanced.RetentionCloseMessage", deleted)
                )
                : await dialog.ShowConfirmationAsync(
                    Loc.Instance["Advanced.RetentionDeleteTitle"],
                    Loc.Instance.GetString("Advanced.RetentionDeleteMessage", option.DisplayName, deleted),
                    Loc.Instance["Common.Delete"]
                );
            // A choice made since the question replaces it.
            if (confirmed
                && choice == _historyRetentionChoices
                && _settings.Current.HistoryRetentionMode == asked.HistoryRetentionMode
                && _settings.Current.HistoryRetentionMinutes == asked.HistoryRetentionMinutes)
            {
                SaveHistoryRetention(option);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AdvancedSection] Changing history retention failed: {ex.Message}");
        }

        // After a cancel or a failure the drop-down still shows the rejected choice.
        RunProgrammaticRefresh(() =>
            SelectedHistoryRetention = MatchRetention(
                _settings.Current.HistoryRetentionMode,
                _settings.Current.HistoryRetentionMinutes
            )
        );
    }

    private void SaveHistoryRetention(HistoryRetentionOption option)
    {
        _settings.Update(current =>
            current with
            {
                HistoryRetentionMode = option.Mode,
                HistoryRetentionMinutes =
                option.Minutes ?? current.HistoryRetentionMinutes,
            }
        );
    }

    private void OnInterfaceLanguageChanged(object? sender, EventArgs e)
    {
        var autoUnloadSeconds =
            SelectedAutoUnloadOption?.Seconds ?? _settings.Current.ModelAutoUnloadSeconds;
        var retentionMode =
            SelectedHistoryRetention?.Mode ?? _settings.Current.HistoryRetentionMode;
        var retentionMinutes =
            SelectedHistoryRetention?.Minutes ?? _settings.Current.HistoryRetentionMinutes;
        var diagnosticLogDays =
            SelectedDiagnosticLogRetention?.Days ?? _settings.Current.DiagnosticLogRetentionDays;

        RunProgrammaticRefresh(() =>
        {
            AutoUnloadOptions = CreateAutoUnloadOptions();
            HistoryRetentionOptions = CreateHistoryRetentionOptions();
            OnPropertyChanged(nameof(AutoUnloadOptions));
            OnPropertyChanged(nameof(HistoryRetentionOptions));
            DiagnosticLogRetentionOptions = CreateDiagnosticLogRetentionOptions();
            OnPropertyChanged(nameof(DiagnosticLogRetentionOptions));
            SelectedDiagnosticLogRetention = MatchDiagnosticLogRetention(diagnosticLogDays);

            SelectedAutoUnloadOption =
                AutoUnloadOptions.FirstOrDefault(option => option.Seconds == autoUnloadSeconds)
                ?? AutoUnloadOptions[0];
            SelectedHistoryRetention = MatchRetention(retentionMode, retentionMinutes);

            // The provider and voice lists carry localized names ("Linux system voice",
            // "System default voice"), so rebuild both or they stay in the previous language.
            RefreshSpokenFeedbackProviders();
            RefreshSpokenFeedbackVoices();

            OnPropertyChanged(nameof(SpokenFeedbackHint));
            OnPropertyChanged(nameof(MemoryHint));
        });
    }

    private static IReadOnlyList<AutoUnloadOption> CreateAutoUnloadOptions()
    {
        return
        [
            new(0, Loc.Instance["Advanced.AutoUnloadNever"]),
            new(30, Loc.Instance["Advanced.AutoUnload30Seconds"]),
            new(60, Loc.Instance["Advanced.AutoUnload1Minute"]),
            new(300, Loc.Instance["Advanced.AutoUnload5Minutes"]),
            new(900, Loc.Instance["Advanced.AutoUnload15Minutes"]),
        ];
    }

    private static IReadOnlyList<HistoryRetentionOption> CreateHistoryRetentionOptions()
    {
        return
        [
            new(HistoryRetentionMode.Duration, 24 * 60, Loc.Instance["Advanced.Retention1Day"]),
            new(HistoryRetentionMode.Duration, 7 * 24 * 60, Loc.Instance["Advanced.Retention7Days"]),
            new(HistoryRetentionMode.Duration, 30 * 24 * 60, Loc.Instance["Advanced.Retention30Days"]),
            new(HistoryRetentionMode.Duration, 90 * 24 * 60, Loc.Instance["Advanced.Retention90Days"]),
            new(HistoryRetentionMode.Forever, null, Loc.Instance["Advanced.RetentionForever"]),
            new(HistoryRetentionMode.UntilAppCloses, null, Loc.Instance["Advanced.RetentionUntilAppCloses"]),
        ];
    }

    private static IReadOnlyList<DiagnosticLogRetentionOption> CreateDiagnosticLogRetentionOptions()
    {
        return
        [
            new(1, Loc.Instance["Advanced.Retention1Day"]),
            new(3, Loc.Instance["Advanced.Retention3Days"]),
            new(7, Loc.Instance["Advanced.Retention7Days"]),
            new(14, Loc.Instance["Advanced.Retention14Days"]),
            new(30, Loc.Instance["Advanced.Retention30Days"]),
        ];
    }

    private DiagnosticLogRetentionOption MatchDiagnosticLogRetention(int days)
    {
        days = DiagnosticLogPreferences.NormalizeRetentionDays(days);
        return DiagnosticLogRetentionOptions.First(option => option.Days == days);
    }

    // First try exact match; if the stored minutes value no longer matches any
    // option (e.g. a custom value from a future version), fall back to the
    // app default, then to the first option as a last resort.
    private HistoryRetentionOption MatchRetention(HistoryRetentionMode mode, int minutes)
    {
        return HistoryRetentionOptions.FirstOrDefault(option =>
                   option.Mode == mode
                   && (mode != HistoryRetentionMode.Duration || option.Minutes == minutes)
               )
               ?? HistoryRetentionOptions.FirstOrDefault(option =>
                   option.Mode == AppSettings.Default.HistoryRetentionMode
                   && option.Minutes == AppSettings.Default.HistoryRetentionMinutes
               )
               ?? HistoryRetentionOptions[0];
    }

    private void RefreshSpokenFeedbackProviders()
    {
        RunProgrammaticRefresh(() =>
        {
            ReplaceCollection(SpokenFeedbackProviders, _speechFeedback.AvailableProviders);
            OnPropertyChanged(nameof(CanChooseSpokenFeedbackProvider));
            ApplyEffectiveSpokenFeedbackPreference();
        });
    }

    private void NotifySpokenFeedbackAvailabilityChanged()
    {
        OnPropertyChanged(nameof(CanUseSpokenFeedback));
        OnPropertyChanged(nameof(ShowSpokenFeedbackUnavailableReason));
        OnPropertyChanged(nameof(SpokenFeedbackHint));
    }

    private void RefreshSpokenFeedbackVoices()
    {
        RunProgrammaticRefresh(() =>
        {
            ReplaceCollection(
                SpokenFeedbackVoices,
                _speechFeedback.GetVoiceOptions(SelectedSpokenFeedbackProviderId)
            );
            var preferredVoiceId =
                string.Equals(
                    SelectedSpokenFeedbackProviderId,
                    _configuredSpokenFeedbackProviderId,
                    StringComparison.Ordinal
                )
                && !SpeechFeedbackService.IsDefaultVoiceOptionId(_configuredSpokenFeedbackVoiceId)
                    ? _configuredSpokenFeedbackVoiceId
                    : _speechFeedback.GetSelectedVoiceId(SelectedSpokenFeedbackProviderId);
            // A provider can replace a saved voice it no longer offers; show the one it will use.
            string?[] candidates =
            [
                preferredVoiceId,
                _speechFeedback.GetSelectedVoiceId(SelectedSpokenFeedbackProviderId),
            ];
            SelectedSpokenFeedbackVoiceId =
                candidates.FirstOrDefault(id => SpokenFeedbackVoices.Any(voice => voice.Id == id))
                ?? SpeechFeedbackService.DefaultVoiceOptionId;
            OnPropertyChanged(nameof(SelectedSpokenFeedbackVoiceOption));
        });
    }

    private void ApplyEffectiveSpokenFeedbackPreference()
    {
        SelectedSpokenFeedbackProviderId =
            SpokenFeedbackProviders.FirstOrDefault(provider =>
                string.Equals(
                    provider.Id,
                    _configuredSpokenFeedbackProviderId,
                    StringComparison.Ordinal
                )
            )?.Id
            ?? SpokenFeedbackProviders.FirstOrDefault(provider =>
                string.Equals(
                    provider.Id,
                    AppSettings.DefaultSpokenFeedbackProviderId,
                    StringComparison.Ordinal
                )
            )?.Id
            ?? SpokenFeedbackProviders.FirstOrDefault()?.Id
            ?? AppSettings.DefaultSpokenFeedbackProviderId;
        RefreshSpokenFeedbackVoices();
        OnPropertyChanged(nameof(SelectedSpokenFeedbackProviderOption));
    }

    private static string NormalizeProviderId(string? providerId)
    {
        return string.IsNullOrWhiteSpace(providerId)
            ? AppSettings.DefaultSpokenFeedbackProviderId
            : providerId;
    }

    private static string? NormalizeVoiceIdForSettings(string? voiceId)
    {
        return SpeechFeedbackService.IsDefaultVoiceOptionId(voiceId) ? null : voiceId;
    }

    private void RunProgrammaticRefresh(Action refresh)
    {
        var wasProgrammaticRefresh = _isProgrammaticRefresh;
        _isProgrammaticRefresh = true;
        try
        {
            refresh();
        }
        finally
        {
            _isProgrammaticRefresh = wasProgrammaticRefresh;
        }
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        var snapshot = items.ToList();
        if (target.SequenceEqual(snapshot))
        {
            return;
        }

        target.Clear();
        foreach (var item in snapshot)
        {
            target.Add(item);
        }
    }
}

public sealed record AutoUnloadOption(int Seconds, string DisplayName)
{
    // A collapsed ComboBox announces its selected item through ToString().
    public override string ToString() => DisplayName;
}

public sealed record DiagnosticLogRetentionOption(int Days, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record HistoryRetentionOption(
    HistoryRetentionMode Mode,
    int? Minutes,
    string DisplayName
)
{
    public override string ToString() => DisplayName;
}
