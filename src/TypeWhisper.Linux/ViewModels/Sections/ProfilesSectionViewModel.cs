// ReSharper disable ArrangeObjectCreationWhenTypeNotEvident -- target-typed `new(...)` inside collection
// expressions and record construction is the prevailing style across this codebase.
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Controls;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Views;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.ViewModels.Sections;

// MVVM Toolkit [ObservableProperty] generates the On<Property>Changed(value) partial hooks; the
// value parameter is part of the generated signature and cannot be dropped even when ignored here.
// ReSharper disable UnusedParameterInPartialMethod
public partial class ProfilesSectionViewModel : ObservableObject
{
    private readonly IActiveWindowService _activeWindow;
    private readonly BrowserAccessibilitySetupHelper _browserSetup;
    private readonly IDetectionFailureTracker _failureTracker;
    private readonly GnomeWindowCallsSetupHelper _gnomeSetup;
    private readonly string _hostProcessName = Process.GetCurrentProcess().ProcessName;
    private readonly PluginManager _pluginManager;
    private readonly IProfileService _profiles;
    private readonly IPromptActionService _promptActions;
    private readonly HotkeyService _hotkeys;
    private readonly UiOperationGuard _uiOperations;
    private readonly DispatcherTimer _windowTimer;
    private bool _isWindowUpdateInProgress;
    private bool _isKeepingDraft;
    private bool _isRebuildingList;
    private bool _isAskingToDiscard;
    // The selected profile as the editor first showed it, which can differ from the stored one.
    private Profile? _loadedProfile;
    private int _liveContextActivationCount;
    private CancellationTokenSource? _liveContextCts;
    private int _liveContextGeneration;

    [ObservableProperty]
    private string? _browserAccessibilityStatusMessage;

    [ObservableProperty]
    private bool _canEnableBrowserAccessibility;

    [ObservableProperty]
    private bool _canInstallWindowCallsExtension;

    [ObservableProperty]
    private bool _canRevertBrowserAccessibility;

    private ProfilesContextWindow? _contextWindow;

    [ObservableProperty]
    private string _currentProcessName = "-";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentUrl), nameof(ShowNoBrowserUrlHint), nameof(CurrentUrlPattern))]
    [NotifyPropertyChangedFor(nameof(CanAddCurrentUrlRule), nameof(CurrentUrlText))]
    [NotifyCanExecuteChangedFor(nameof(AddCurrentUrlRuleCommand))]
    private string _currentUrl = "-";

    [ObservableProperty]
    private string _currentWindowTitle = "-";

    [ObservableProperty]
    private ProfileAutoEnterMode _editAutoEnterMode = ProfileAutoEnterMode.SpokenCommand;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTargetApp), nameof(IsTargetAppInvalid))]
    private string _editTargetApp = "";

    [ObservableProperty]
    private bool _editTargetAppSubmitWithoutFieldCheck;

    [ObservableProperty]
    private CleanupLevel? _editCleanupLevelOverride;

    [ObservableProperty]
    private bool? _editClipboardContextOverride;

    [ObservableProperty]
    private bool? _editDeveloperFormattingOverride;

    [ObservableProperty]
    private ProfileContextMatchMode _editContextMatchMode = ProfileContextMatchMode.All;

    [ObservableProperty]
    private bool? _editScreenContextOverride;

    [ObservableProperty]
    private ProfileHotkeyBehavior _editHotkeyBehavior = ProfileHotkeyBehavior.StartDictation;

    [ObservableProperty]
    private string? _editHotkeyData;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotkeyValidationMessage), nameof(SaveValidationMessage))]
    private HotkeyCandidateValidationStatus? _hotkeyValidationError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveValidationMessage))]
    private bool _nameRequired;

    public string? HotkeyValidationMessage =>
        HotkeyValidationError is { } status ? GetHotkeyValidationMessage(status) : null;

    public string? SaveValidationMessage =>
        NameRequired ? Loc.Instance["Profiles.NameRequired"]
        : HotkeyValidationMessage ?? (HasInvalidUrlPattern ? Loc.Instance["Profiles.InvalidUrlPattern"] : null);

    [ObservableProperty]
    private bool _editIsEnabled = true;

    [ObservableProperty]
    private string? _editLanguage;

    [ObservableProperty]
    private string? _editModelId;

    [ObservableProperty]
    private string _editName = "";

    [ObservableProperty]
    private int _editPriority;

    [ObservableProperty]
    private string? _editPromptActionId;

    [ObservableProperty]
    private string? _editMemorySourceId;

    [ObservableProperty]
    private ProfileStylePreset _editStylePreset = ProfileStylePreset.Raw;

    [ObservableProperty]
    private string? _editTask;

    [ObservableProperty]
    private string? _editTranslationTarget;

    [ObservableProperty]
    private bool? _editWhisperModeOverride;

    [ObservableProperty]
    private bool _hasMatchedProfile;

    // Cache the last non-host window so the live-context display stays stable
    // when TypeWhisper itself is focused (querying the service then returns our own process).
    private string _lastExternalProcessName = "-";
    private string _lastExternalUrl = "-";
    private string _lastExternalWindowTitle = "-";
    private MatchResult _lastMatchResult = MatchResult.NoMatch;

    [ObservableProperty]
    private string _matchedProfileName = Loc.Instance["Profiles.NoProfile"];

    [ObservableProperty]
    private string _processNameInput = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListSelection))]
    private Profile? _selectedProfile;

    [ObservableProperty]
    private string _urlPatternInput = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInvalidUrlPattern), nameof(SaveValidationMessage))]
    private bool _invalidUrlPatternInput;

    public bool HasInvalidUrlPattern =>
        InvalidUrlPatternInput || UrlPatternChips.Any(pattern => ProfileService.NormalizeUrlPattern(pattern) is null);

    partial void OnUrlPatternInputChanged(string value) => InvalidUrlPatternInput = false;

    [ObservableProperty]
    private string? _waylandDetectionWarning;

    public ProfilesSectionViewModel(
        IProfileService profiles,
        IActiveWindowService activeWindow,
        PluginManager pluginManager,
        IPromptActionService promptActions,
        HotkeyService hotkeys,
        IDetectionFailureTracker failureTracker,
        GnomeWindowCallsSetupHelper gnomeSetup,
        BrowserAccessibilitySetupHelper browserSetup,
        UiOperationGuard uiOperations
    )
    {
        _profiles = profiles;
        _activeWindow = activeWindow;
        _pluginManager = pluginManager;
        _promptActions = promptActions;
        _hotkeys = hotkeys;
        _failureTracker = failureTracker;
        _gnomeSetup = gnomeSetup;
        _browserSetup = browserSetup;
        _uiOperations = uiOperations;
        RefreshBrowserAccessibilityStatus();

        _profiles.ProfilesChanged += () => Dispatcher.UIThread.Post(RefreshProfiles);
        _pluginManager.PluginStateChanged += (_, _) =>
            Dispatcher.UIThread.Post(() =>
            {
                RefreshModelOptions();
                RefreshMemorySourceOptions();
            });
        _promptActions.ActionsChanged += () => Dispatcher.UIThread.Post(RefreshPromptActionOptions);
        UrlPatternChips.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(WebsiteRules));
            OnPropertyChanged(nameof(HasInvalidUrlPattern));
            OnPropertyChanged(nameof(SaveValidationMessage));
            OnPropertyChanged(nameof(IsContextMatchModeVisible));
            OnPropertyChanged(nameof(IsGlobalFallbackProfile));
        };
        ProcessNameChips.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsGlobalFallbackProfile));
            OnPropertyChanged(nameof(IsContextMatchModeVisible));
        };
        _failureTracker.OnFailure += (_, e) =>
        {
            if (!e.ShouldShowPersistentBanner)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                WaylandDetectionWarning = e.Reason;
                CanInstallWindowCallsExtension =
                    _gnomeSetup.IsApplicable() && !_gnomeSetup.IsCurrentlyInstalled();
            });
        };

        RefreshModelOptions();
        RefreshPromptActionOptions();
        RefreshMemorySourceOptions();
        RefreshLanguageOptions();
        foreach (var option in TranslationTargetLabels.ProfileOptions())
        {
            TranslationTargetOptions.Add(option);
        }

        RefreshProfiles();

        _windowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _windowTimer.Tick += (_, _) => StartCurrentWindowUpdate();
        Loc.Instance.LanguageChanged += OnInterfaceLanguageChanged;
    }

    public ObservableCollection<Profile> Profiles { get; } = [];
    public ObservableCollection<ProfileModelOption> ModelOptions { get; } = [];
    public ObservableCollection<PromptActionOption> PromptActionOptions { get; } = [];
    public ObservableCollection<MemorySourceOption> MemorySourceOptions { get; } = [];
    public ObservableCollection<TranslationTargetOption> TranslationTargetOptions { get; } = [];
    public ObservableCollection<ProfileLanguageOption> LanguageOptions { get; } = [];

    internal Task CurrentWindowUpdateTask { get; private set; } = Task.CompletedTask;
    internal bool IsLiveContextActive => _liveContextActivationCount > 0;

    public ObservableCollection<ProfileStylePresetOption> StylePresetOptions { get; } =
        new(CreateStylePresetOptions());

    public ObservableCollection<ProfileContextMatchModeOption> ContextMatchModeOptions { get; } =
        new(CreateContextMatchModeOptions());

    public ObservableCollection<ProfileHotkeyBehaviorOption> HotkeyBehaviorOptions { get; } =
        new(CreateHotkeyBehaviorOptions());

    public ObservableCollection<NullableCleanupLevelOption> CleanupOverrideOptions { get; } =
        new(CreateCleanupOverrideOptions());

    public ObservableCollection<ProfileAutoEnterModeOption> AutoEnterModeOptions { get; } =
        new(CreateAutoEnterModeOptions());

    public ObservableCollection<string> ProcessNameChips { get; } = [];
    public ObservableCollection<string> UrlPatternChips { get; } = [];
    public IEnumerable<WebsiteRuleChip> WebsiteRules => UrlPatternChips.Select(pattern =>
        new WebsiteRuleChip(pattern, ProfileService.NormalizeUrlPattern(pattern) ?? Loc.Instance["Profiles.InvalidUrlChip"]));

    /// <summary>
    ///     True when the edited profile has no app matchers and no URL patterns.
    ///     <see cref="IProfileService.MatchProfile" />'s Global tier then picks it up for any window
    ///     no other profile matches, making it the de-facto fallback. A profile with a hotkey is
    ///     hotkey-only (excluded from the Global tier) and is NOT a fallback.
    /// </summary>
    public bool IsGlobalFallbackProfile =>
        ProcessNameChips.Count == 0
        && UrlPatternChips.Count == 0
        && string.IsNullOrWhiteSpace(EditHotkeyData);

    private static readonly string[] s_languageCodes =
        ["en", "de", "fr", "es", "pt", "ja", "zh", "ko", "it", "nl", "pl", "ru"];

    public ObservableCollection<ProfileTaskOption> TaskOptions { get; } =
        new(CreateTaskOptions());

    public void ActivateLiveContext()
    {
        _liveContextActivationCount++;
        if (_liveContextActivationCount != 1)
        {
            return;
        }

        _liveContextGeneration++;
        _liveContextCts = new CancellationTokenSource();
        _windowTimer.Start();
        StartCurrentWindowUpdate();
    }

    public void DeactivateLiveContext()
    {
        if (_liveContextActivationCount == 0)
        {
            return;
        }

        _liveContextActivationCount--;
        if (_liveContextActivationCount != 0)
        {
            return;
        }

        _windowTimer.Stop();
        _liveContextGeneration++;
        var cts = _liveContextCts;
        _liveContextCts = null;
        cts?.Cancel();
        cts?.Dispose();
    }

    public bool HasSelectedProfile => SelectedProfile is not null;

    /// <summary>The list's selection. A choice made there asks before it discards unsaved edits.</summary>
    public Profile? ListSelection
    {
        get => SelectedProfile;
        set
        {
            // Rebuilding the list clears its selection; that is not a user choice.
            if (_isRebuildingList || value == SelectedProfile)
                return;

            AskBeforeDiscardingEdits(() =>
            {
                if (value is null)
                    SelectedProfile = null;
                else
                    SelectById(value.Id);
            });
        }
    }

    internal bool HasUnsavedEdits =>
        _loadedProfile is { } loaded
        && (
            !string.IsNullOrWhiteSpace(ProcessNameInput)
            || !string.IsNullOrWhiteSpace(UrlPatternInput)
            || !HasSameSettings(ApplyEdits(loaded), loaded)
        );

    public int ProfileCount => Profiles.Count;
    public int EnabledProfileCount => Profiles.Count(static profile => profile.IsEnabled);
    public string Summary =>
        Loc.Instance.GetString("Profiles.Summary", ProfileCount, EnabledProfileCount);

    public string SelectedProfileSummary =>
        SelectedProfile is null
            ? Loc.Instance["Profiles.SelectProfileHint"]
            : Loc.Instance.GetString(
                "Profiles.RulesSummary",
                ProcessNameChips.Count,
                UrlPatternChips.Count
            );

    public string SelectedProfileDisplayName =>
        SelectedProfile?.Name ?? Loc.Instance["Profiles.NoProfile"];

    public string MatchStatusText =>
        HasMatchedProfile
            ? Loc.Instance.GetString("Profiles.Matches", MatchedProfileName)
            : Loc.Instance["Profiles.NoActiveMatch"];

    public bool ShowLiveContextProfileHint => !HasSelectedProfile;

    public bool HasCurrentProcess =>
        !string.IsNullOrWhiteSpace(CurrentProcessName) && CurrentProcessName != "-";

    public bool HasCurrentUrl => !string.IsNullOrWhiteSpace(CurrentUrl) && CurrentUrl != "-";
    public bool ShowNoBrowserUrlHint => !HasCurrentUrl;

    public bool HasCurrentWindowTitle =>
        !string.IsNullOrWhiteSpace(CurrentWindowTitle) && CurrentWindowTitle != "-";

    public string CurrentUrlPattern => TryExtractUrlPattern(CurrentUrl);

    /// <summary>False for a detected page that has no domain, such as chrome://newtab.</summary>
    public bool CanAddCurrentUrlRule => CurrentUrlPattern.Length > 0;

    public string CurrentUrlText =>
        CanAddCurrentUrlRule ? CurrentUrlPattern
        : Uri.TryCreate(CurrentUrl, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host
        : CurrentUrl;

    public IReadOnlyList<NullableBooleanOption> WhisperModeOptions { get; private set; } =
        CreateNullableBooleanOptions();

    public ProfileLanguageOption? SelectedLanguageOption
    {
        get
        {
            var code = string.IsNullOrWhiteSpace(EditLanguage) ? null : EditLanguage;
            return LanguageOptions.FirstOrDefault(option =>
                string.Equals(option.Code, code, StringComparison.OrdinalIgnoreCase)
            );
        }
        set
        {
            // A rebuilt list briefly clears the ComboBox; that null is not a user choice.
            if (value is null || ReferenceEquals(value, SelectedLanguageOption))
            {
                return;
            }

            EditLanguage = value.Code;
            OnPropertyChanged();
        }
    }

    public ProfileTaskOption? SelectedTaskOption
    {
        get
        {
            var task = string.IsNullOrWhiteSpace(EditTask) ? null : EditTask;
            return TaskOptions.FirstOrDefault(option =>
                string.Equals(option.Value, task, StringComparison.OrdinalIgnoreCase)
            );
        }
        set
        {
            if (value is null || ReferenceEquals(value, SelectedTaskOption))
            {
                return;
            }

            EditTask = value.Value;
            OnPropertyChanged();
        }
    }

    public TranslationTargetOption? SelectedTranslationTargetOption
    {
        get =>
            TranslationTargetOptions.FirstOrDefault(option =>
                string.Equals(option.Code, EditTranslationTarget, StringComparison.Ordinal)
            );
        set
        {
            // A null item is the ComboBox clearing while its options are replaced, not a choice.
            if (value is null)
            {
                return;
            }

            var code = value.Code;
            if (string.Equals(code, EditTranslationTarget, StringComparison.Ordinal))
            {
                return;
            }

            EditTranslationTarget = code;
            OnPropertyChanged();
        }
    }

    public ProfileModelOption? SelectedModelOption
    {
        get =>
            ModelOptions.FirstOrDefault(option =>
                string.Equals(option.Value, EditModelId, StringComparison.Ordinal)
            );
        set
        {
            // A rebuilt list briefly clears the ComboBox; that null is not a user choice.
            if (value is null)
            {
                return;
            }

            if (string.Equals(value.Value, EditModelId, StringComparison.Ordinal))
            {
                return;
            }

            EditModelId = value.Value;
            OnPropertyChanged();
        }
    }

    public PromptActionOption? SelectedPromptActionOption
    {
        get =>
            PromptActionOptions.FirstOrDefault(option =>
                string.Equals(option.Value, EditPromptActionId, StringComparison.Ordinal)
            );
        set
        {
            // A rebuilt list briefly clears the ComboBox; that null is not a user choice.
            if (value is null)
            {
                return;
            }

            if (string.Equals(value.Value, EditPromptActionId, StringComparison.Ordinal))
            {
                return;
            }

            EditPromptActionId = value.Value;
            OnPropertyChanged();
        }
    }

    public MemorySourceOption? SelectedMemorySourceOption
    {
        get =>
            MemorySourceOptions.FirstOrDefault(option =>
                string.Equals(option.Value, EditMemorySourceId, StringComparison.Ordinal)
            );
        set
        {
            // A rebuilt list briefly clears the ComboBox; that null is not a user choice.
            if (value is null)
            {
                return;
            }

            if (string.Equals(value.Value, EditMemorySourceId, StringComparison.Ordinal))
            {
                return;
            }

            EditMemorySourceId = value.Value;
            OnPropertyChanged();
        }
    }

    public ProfileStylePresetOption? SelectedStylePresetOption
    {
        get => StylePresetOptions.FirstOrDefault(option => option.Value == EditStylePreset);
        set
        {
            var selected = value?.Value ?? ProfileStylePreset.Raw;
            if (selected == EditStylePreset)
            {
                return;
            }

            EditStylePreset = selected;
            OnPropertyChanged();
        }
    }

    public ProfileContextMatchModeOption? SelectedContextMatchModeOption
    {
        get => ContextMatchModeOptions.FirstOrDefault(o => o.Value == EditContextMatchMode);
        set
        {
            var selected = value?.Value ?? ProfileContextMatchMode.All;
            if (selected == EditContextMatchMode)
            {
                return;
            }

            EditContextMatchMode = selected;
        }
    }

    public string SelectedContextMatchModeHint =>
        EditContextMatchMode == ProfileContextMatchMode.Any
            ? Loc.Instance["Profiles.ContextMatchAnyHint"]
            : Loc.Instance["Profiles.ContextMatchAllHint"];

    public bool IsContextMatchModeVisible => ProcessNameChips.Count > 0 && UrlPatternChips.Count > 0;

    public ProfileHotkeyBehaviorOption? SelectedHotkeyBehaviorOption
    {
        get => HotkeyBehaviorOptions.FirstOrDefault(o => o.Value == EditHotkeyBehavior);
        set
        {
            var selected = value?.Value ?? ProfileHotkeyBehavior.StartDictation;
            if (selected == EditHotkeyBehavior)
            {
                return;
            }

            EditHotkeyBehavior = selected;
        }
    }

    public bool HasTargetApp => !string.IsNullOrWhiteSpace(EditTargetApp);

    public bool IsTargetAppInvalid => HasTargetApp && !ProfileTargetApp.IsValid(EditTargetApp);

    public ProfileAutoEnterModeOption? SelectedAutoEnterModeOption
    {
        get => AutoEnterModeOptions.FirstOrDefault(o => o.Value == EditAutoEnterMode);
        set
        {
            if (value is null || value.Value == EditAutoEnterMode)
            {
                return;
            }

            EditAutoEnterMode = value.Value;
        }
    }

    public NullableBooleanOption? SelectedWhisperModeOption
    {
        get => WhisperModeOptions.FirstOrDefault(option => option.Value == EditWhisperModeOverride);
        set
        {
            if (value?.Value == EditWhisperModeOverride)
            {
                return;
            }

            EditWhisperModeOverride = value?.Value;
            OnPropertyChanged();
        }
    }

    public NullableBooleanOption? SelectedDeveloperFormattingOverrideOption
    {
        get =>
            WhisperModeOptions.FirstOrDefault(option =>
                option.Value == EditDeveloperFormattingOverride
            );
        set
        {
            if (value?.Value == EditDeveloperFormattingOverride)
            {
                return;
            }

            EditDeveloperFormattingOverride = value?.Value;
            OnPropertyChanged();
        }
    }

    public NullableCleanupLevelOption? SelectedCleanupOverrideOption
    {
        get =>
            CleanupOverrideOptions.FirstOrDefault(option =>
                option.Value == EditCleanupLevelOverride
            );
        set
        {
            if (value?.Value == EditCleanupLevelOverride)
            {
                return;
            }

            EditCleanupLevelOverride = value?.Value;
            OnPropertyChanged();
        }
    }

    // Both reuse WhisperModeOptions (NullableBooleanOption list): inherit / on / off.
    public NullableBooleanOption? SelectedScreenContextOverrideOption
    {
        get =>
            WhisperModeOptions.FirstOrDefault(option => option.Value == EditScreenContextOverride);
        set
        {
            if (value is null || value.Value == EditScreenContextOverride)
            {
                return;
            }

            EditScreenContextOverride = value.Value;
            OnPropertyChanged();
        }
    }

    public NullableBooleanOption? SelectedClipboardContextOverrideOption
    {
        get =>
            WhisperModeOptions.FirstOrDefault(option =>
                option.Value == EditClipboardContextOverride
            );
        set
        {
            if (value is null || value.Value == EditClipboardContextOverride)
            {
                return;
            }

            EditClipboardContextOverride = value.Value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    ///     Re-polls providers when a model dropdown opens so newly added models appear
    ///     without a manual "Validate". Debounce/guard live in <see cref="PluginManager" />.
    /// </summary>
    public Task RefreshProviderModelsAsync()
    {
        return _pluginManager.RefreshProviderModelsAsync();
    }

    partial void OnSelectedProfileChanged(Profile? value)
    {
        if (_isKeepingDraft)
            return;

        NameRequired = false;
        HotkeyValidationError = null;
        ProcessNameChips.Clear();
        UrlPatternChips.Clear();
        ProcessNameInput = "";
        UrlPatternInput = "";
        _loadedProfile = null;

        if (value is null)
        {
            EditName = "";
            EditLanguage = null;
            EditTask = null;
            EditTranslationTarget = null;
            EditWhisperModeOverride = null;
            EditModelId = null;
            EditPromptActionId = null;
            EditMemorySourceId = null;
            EditHotkeyData = null;
            EditHotkeyBehavior = ProfileHotkeyBehavior.StartDictation;
            EditContextMatchMode = ProfileContextMatchMode.All;
            EditStylePreset = ProfileStylePreset.Raw;
            EditCleanupLevelOverride = null;
            EditDeveloperFormattingOverride = null;
            EditAutoEnterMode = ProfileAutoEnterMode.SpokenCommand;
            EditTargetApp = "";
            EditTargetAppSubmitWithoutFieldCheck = false;
            EditScreenContextOverride = null;
            EditClipboardContextOverride = null;
            EditPriority = 0;
            EditIsEnabled = true;
            NotifyStateChanged();
            return;
        }

        EditName = value.Name;
        EditLanguage = value.InputLanguage;
        // Drops an unlisted code the previous profile added.
        RefreshLanguageOptions();
        EditTask = value.SelectedTask;
        EditTranslationTarget = value.TranslationTarget;
        EditWhisperModeOverride = value.WhisperModeOverride;
        // A model the provider renamed since shows, and saves, under its current ID.
        EditModelId = ModelManagerService.ResolveCurrentModelId(
            _pluginManager.TranscriptionEngines,
            value.TranscriptionModelOverride
        );
        EditPromptActionId = value.PromptActionId;
        // Lists this profile's unavailable choices and drops the previous profile's.
        RefreshModelOptions();
        RefreshPromptActionOptions();
        EditMemorySourceId = value.MemorySourceId;
        EditHotkeyData = value.HotkeyData;
        EditHotkeyBehavior = value.HotkeyBehavior;
        EditContextMatchMode = value.ContextMatchMode;
        EditStylePreset = value.StylePreset;
        EditCleanupLevelOverride = value.CleanupLevelOverride;
        EditDeveloperFormattingOverride = value.DeveloperFormattingOverride;
        EditAutoEnterMode = value.AutoEnterMode;
        EditTargetApp = value.TargetAppProcessName ?? "";
        EditTargetAppSubmitWithoutFieldCheck = value.TargetAppSubmitWithoutFieldCheck;
        EditScreenContextOverride = value.ScreenContextOverride;
        EditClipboardContextOverride = value.ClipboardContextOverride;
        EditPriority = value.Priority;
        EditIsEnabled = value.IsEnabled;
        OnPropertyChanged(nameof(SelectedTranslationTargetOption));

        foreach (var processName in value.ProcessNames)
        {
            ProcessNameChips.Add(processName);
        }

        foreach (var urlPattern in value.UrlPatterns)
        {
            // Keep an invalid saved rule visible and removable. Silently dropping the
            // last website rule could turn a site-specific profile into a global one.
            var pattern = ProfileService.NormalizeUrlPattern(urlPattern) ?? urlPattern;
            if (!UrlPatternChips.Contains(pattern, StringComparer.OrdinalIgnoreCase))
                UrlPatternChips.Add(pattern);
        }

        _loadedProfile = ApplyEdits(value);
        NotifyStateChanged();
    }

    private Profile ApplyEdits(Profile profile)
    {
        var targetApp = HasTargetApp ? EditTargetApp.Trim() : null;
        return profile with
        {
            Name = EditName.Trim(),
            ProcessNames = [.. ProcessNameChips],
            UrlPatterns = [.. UrlPatternChips],
            InputLanguage = string.IsNullOrWhiteSpace(EditLanguage) ? null : EditLanguage,
            SelectedTask = string.IsNullOrWhiteSpace(EditTask) ? null : EditTask,
            TranslationTarget = EditTranslationTarget,
            WhisperModeOverride = EditWhisperModeOverride,
            TranscriptionModelOverride = string.IsNullOrWhiteSpace(EditModelId)
                ? null
                : EditModelId,
            PromptActionId = string.IsNullOrWhiteSpace(EditPromptActionId) ? null : EditPromptActionId.Trim(),
            MemorySourceId = string.IsNullOrWhiteSpace(EditMemorySourceId) ? null : EditMemorySourceId,
            HotkeyData = string.IsNullOrWhiteSpace(EditHotkeyData) ? null : EditHotkeyData,
            HotkeyBehavior = EditHotkeyBehavior,
            ContextMatchMode = EditContextMatchMode,
            StylePreset = EditStylePreset,
            CleanupLevelOverride = EditCleanupLevelOverride,
            DeveloperFormattingOverride = EditDeveloperFormattingOverride,
            AutoEnterMode = EditAutoEnterMode,
            TargetAppProcessName = targetApp,
            TargetAppSubmitWithoutFieldCheck = targetApp is not null && EditTargetAppSubmitWithoutFieldCheck,
            ScreenContextOverride = EditScreenContextOverride,
            ClipboardContextOverride = EditClipboardContextOverride,
            Priority = EditPriority,
            IsEnabled = EditIsEnabled,
        };
    }

    private bool HasSameSettings(Profile edited, Profile loaded) =>
        // Rules have no order, so one removed and added again is no change.
        edited.ProcessNames.ToHashSet().SetEquals(loaded.ProcessNames)
        && edited.UrlPatterns.ToHashSet().SetEquals(loaded.UrlPatterns)
        && ResolveModelId(edited.TranscriptionModelOverride) == ResolveModelId(loaded.TranscriptionModelOverride)
        && edited with
        {
            ProcessNames = loaded.ProcessNames,
            UrlPatterns = loaded.UrlPatterns,
            TranscriptionModelOverride = loaded.TranscriptionModelOverride,
        } == loaded;

    private string? ResolveModelId(string? modelId) =>
        ModelManagerService.ResolveCurrentModelId(_pluginManager.TranscriptionEngines, modelId);

    /// <summary>Runs <paramref name="proceed" />, first asking when it would discard unsaved edits.</summary>
    private void AskBeforeDiscardingEdits(Action proceed)
    {
        if (!HasUnsavedEdits)
        {
            proceed();
            return;
        }

        // The list has already moved. It can only be put back after it finishes its own change,
        // and before the dialog opens so that the focus returns to the right row.
        Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(ListSelection));
            _ = ConfirmDiscardAsync(proceed);
        });
    }

    private async Task ConfirmDiscardAsync(Action proceed)
    {
        // A second quick click can arrive before the first one's dialog blocks the window.
        if (_isAskingToDiscard || SelectedProfile is not { } edited)
            return;

        _isAskingToDiscard = true;
        try
        {
            await _uiOperations.RunAsync(
                "confirm discarding profile edits",
                Loc.Instance["Profiles.DiscardConfirm"],
                UiFailureKind.Window,
                async () =>
                {
                    // The page can change while the question waits; changed edits are asked about again.
                    while (SelectedProfile?.Id == edited.Id && HasUnsavedEdits)
                    {
                        var draft = ApplyEdits(edited);
                        var confirmed = await new MessageDialogWindow().ShowConfirmationAsync(
                            Loc.Instance["Profiles.DiscardTitle"],
                            Loc.Instance.GetString("Profiles.DiscardMessage", edited.Name),
                            Loc.Instance["Profiles.DiscardConfirm"],
                            Loc.Instance["Profiles.DiscardKeepEditing"]
                        );
                        if (!confirmed)
                            return;

                        if (SelectedProfile?.Id == edited.Id
                            && HasUnsavedEdits
                            && HasSameSettings(ApplyEdits(edited), draft))
                        {
                            proceed();
                            return;
                        }
                    }
                }
            );
        }
        finally
        {
            _isAskingToDiscard = false;
        }
    }

    partial void OnEditNameChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            NameRequired = false;
    }

    partial void OnEditIsEnabledChanged(bool value) => HotkeyValidationError = null;

    partial void OnEditLanguageChanged(string? value)
    {
        // A saved code outside the built-in list stays selectable instead of blanking the box.
        if (!string.IsNullOrWhiteSpace(value) && SelectedLanguageOption is null)
        {
            RefreshLanguageOptions();
            return;
        }

        OnPropertyChanged(nameof(SelectedLanguageOption));
    }

    partial void OnEditTaskChanged(string? value)
    {
        OnPropertyChanged(nameof(SelectedTaskOption));
    }

    partial void OnEditTranslationTargetChanged(string? value)
    {
        OnPropertyChanged(nameof(SelectedTranslationTargetOption));
    }

    partial void OnEditModelIdChanged(string? value)
    {
        // A saved model its engine no longer lists stays selected, so saving the profile keeps it.
        if (ModelOptions.All(option => option.Value != value) && FindEngine(value) is not null)
        {
            RefreshModelOptions();
        }

        OnPropertyChanged(nameof(SelectedModelOption));
    }

    partial void OnEditPromptActionIdChanged(string? value)
    {
        HotkeyValidationError = null;
        OnPropertyChanged(nameof(SelectedPromptActionOption));
    }

    partial void OnEditMemorySourceIdChanged(string? value)
    {
        // A saved source that is no longer installed or enabled stays listed as unavailable.
        if (MemorySourceOptions.All(option => option.Value != value))
        {
            RefreshMemorySourceOptions();
        }

        OnPropertyChanged(nameof(SelectedMemorySourceOption));
    }

    partial void OnEditStylePresetChanged(ProfileStylePreset value)
    {
        OnPropertyChanged(nameof(SelectedStylePresetOption));
    }

    partial void OnEditContextMatchModeChanged(ProfileContextMatchMode value)
    {
        OnPropertyChanged(nameof(SelectedContextMatchModeOption));
        OnPropertyChanged(nameof(SelectedContextMatchModeHint));
    }

    partial void OnEditHotkeyBehaviorChanged(ProfileHotkeyBehavior value)
    {
        HotkeyValidationError = null;
        OnPropertyChanged(nameof(SelectedHotkeyBehaviorOption));
    }

    partial void OnEditHotkeyDataChanged(string? value)
    {
        HotkeyValidationError = null;
        // A hotkey turns an empty-matcher profile into a hotkey-only profile,
        // which is no longer the global fallback — refresh the editor hint.
        OnPropertyChanged(nameof(IsGlobalFallbackProfile));
    }

    partial void OnEditCleanupLevelOverrideChanged(CleanupLevel? value)
    {
        OnPropertyChanged(nameof(SelectedCleanupOverrideOption));
    }

    partial void OnEditDeveloperFormattingOverrideChanged(bool? value)
    {
        OnPropertyChanged(nameof(SelectedDeveloperFormattingOverrideOption));
    }

    partial void OnEditAutoEnterModeChanged(ProfileAutoEnterMode value)
    {
        OnPropertyChanged(nameof(SelectedAutoEnterModeOption));
    }

    partial void OnEditScreenContextOverrideChanged(bool? value)
    {
        OnPropertyChanged(nameof(SelectedScreenContextOverrideOption));
    }

    partial void OnEditClipboardContextOverrideChanged(bool? value)
    {
        OnPropertyChanged(nameof(SelectedClipboardContextOverrideOption));
    }

    partial void OnEditWhisperModeOverrideChanged(bool? value)
    {
        OnPropertyChanged(nameof(SelectedWhisperModeOption));
    }

    [RelayCommand]
    private void AddProfile() => AskBeforeDiscardingEdits(AddNewProfile);

    private void AddNewProfile()
    {
        _uiOperations.Run(
            "add profile",
            Loc.Instance["Common.Add"],
            UiFailureKind.FileSystem,
            () =>
            {
                var profile = new Profile
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = Loc.Instance["Profiles.NewProfileName"],
                    IsEnabled = true,
                    Priority = 0,
                    ProcessNames = [],
                    UrlPatterns = [],
                    ContextMatchMode = ProfileContextMatchMode.Any,
                };

                _profiles.AddProfile(profile);
                RefreshProfiles();
                SelectById(profile.Id);
            },
            ResyncProfilesAfterFailure
        );
    }

    [RelayCommand]
    private void SaveProfile()
    {
        if (SelectedProfile is null || IsTargetAppInvalid)
            return;

        NameRequired = string.IsNullOrWhiteSpace(EditName);
        if (NameRequired)
            return;

        var promptActionId = string.IsNullOrWhiteSpace(EditPromptActionId)
            ? null
            : EditPromptActionId.Trim();
        // Disabled outcomes keep the draft chord unvalidated; the enable gates
        // (ToggleProfileEnabled here and the HTTP profile toggle) validate it
        // before it can ever bind.
        string? hotkeyData;
        if (!EditIsEnabled)
        {
            hotkeyData = string.IsNullOrWhiteSpace(EditHotkeyData) ? null : EditHotkeyData;
        }
        else
        {
            var hotkeyValidation = _hotkeys.ValidateProfileHotkeyCandidate(
                EditHotkeyData,
                EditHotkeyBehavior,
                promptActionId,
                SelectedProfile.Id,
                _promptActions.Actions,
                _profiles.Profiles
            );
            if (!hotkeyValidation.IsValid)
            {
                HotkeyValidationError = hotkeyValidation.Status;
                return;
            }

            hotkeyData = hotkeyValidation.NormalizedHotkey;
        }

        AddUrlPatternChip();
        if (HasInvalidUrlPattern)
            return;

        EditHotkeyData = hotkeyData;
        HotkeyValidationError = null;

        // Text not confirmed with Enter; a refused save above leaves it in the field.
        AddProcessNameChip();

        var updated = ApplyEdits(SelectedProfile);

        var selectedId = SelectedProfile.Id;
        _uiOperations.Run(
            "save profile",
            Loc.Instance["Common.Save"],
            UiFailureKind.FileSystem,
            () =>
            {
                _profiles.UpdateProfile(updated);
                RefreshProfiles();
                SelectById(selectedId);
            },
            ResyncProfilesAfterFailure
        );
    }

    [RelayCommand]
    private void DuplicateProfile() => AskBeforeDiscardingEdits(DuplicateSelectedProfile);

    private void DuplicateSelectedProfile()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var duplicate = SelectedProfile with
        {
            Id = Guid.NewGuid().ToString(),
            Name = Loc.Instance.GetString("Profiles.CopyName", SelectedProfile.Name),
            // Drop the hotkey: two profiles can't share a chord (SetProfileHotkeys rejects collisions),
            // so a copied hotkey would be silently dead.
            HotkeyData = null,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        _uiOperations.Run(
            "duplicate profile",
            Loc.Instance["Common.Copy"],
            UiFailureKind.FileSystem,
            () =>
            {
                _profiles.AddProfile(duplicate);
                RefreshProfiles();
                SelectById(duplicate.Id);
            },
            ResyncProfilesAfterFailure
        );
    }

    [RelayCommand]
    private void DeleteProfile(Profile? profile)
    {
        if (profile is null || _profiles.Profiles.All(existing => existing.Id != profile.Id))
        {
            return;
        }

        _uiOperations.Run(
            "delete profile",
            Loc.Instance["Common.Delete"],
            UiFailureKind.FileSystem,
            () =>
            {
                _profiles.DeleteProfile(profile.Id);
                RefreshProfiles();
            },
            ResyncProfilesAfterFailure
        );
    }

    [RelayCommand]
    private void ToggleProfileEnabled(Profile? profile)
    {
        if (profile is null)
        {
            return;
        }

        if (!profile.IsEnabled)
        {
            var hotkeyValidation = _hotkeys.ValidateProfileHotkeyCandidate(
                profile.HotkeyData,
                profile.HotkeyBehavior,
                profile.PromptActionId,
                profile.Id,
                _promptActions.Actions,
                _profiles.Profiles
            );
            if (!hotkeyValidation.IsValid)
            {
                // The click already moved the switch; new rows show the stored state again.
                RebuildList();
                if (profile.Id != SelectedProfile?.Id && HasUnsavedEdits)
                {
                    // The reason shows in the profile's own editor, which would replace the draft.
                    _ = new MessageDialogWindow().ShowMessageAsync(
                        profile.Name,
                        GetHotkeyValidationMessage(hotkeyValidation.Status)
                    );
                    return;
                }

                SelectById(profile.Id);
                HotkeyValidationError = hotkeyValidation.Status;
                return;
            }
        }

        _uiOperations.Run(
            "toggle profile",
            Loc.Instance["Common.Enabled"],
            UiFailureKind.FileSystem,
            () =>
            {
                _profiles.ToggleProfileEnabled(profile.Id);
                RefreshProfiles();
            },
            RefreshProfiles
        );
    }

    private static string GetHotkeyValidationMessage(HotkeyCandidateValidationStatus status)
    {
        return status switch
        {
            HotkeyCandidateValidationStatus.Malformed =>
                Loc.Instance["Profiles.HotkeyMalformed"],
            HotkeyCandidateValidationStatus.ReservedBySystem =>
                Loc.Instance["Shortcuts.HotkeyReservedBySystem"],
            HotkeyCandidateValidationStatus.MissingEnabledPromptAction =>
                Loc.Instance["Profiles.HotkeyPromptActionRequired"],
            _ => Loc.Instance["Profiles.HotkeyCollision"],
        };
    }

    [RelayCommand]
    private void AddProcessNameChip()
    {
        AddRule(ProcessNameChips, ProcessNameInput);
        ProcessNameInput = "";
    }

    [RelayCommand]
    private void RemoveProcessNameChip(string chip)
    {
        ProcessNameChips.Remove(chip);
        OnPropertyChanged(nameof(SelectedProfileSummary));
    }

    [RelayCommand]
    private void AddUrlPatternChip()
    {
        if (string.IsNullOrWhiteSpace(UrlPatternInput))
            return;

        var value = ProfileService.NormalizeUrlPattern(UrlPatternInput);
        if (value is null)
        {
            InvalidUrlPatternInput = true;
            return;
        }

        AddRule(UrlPatternChips, value);
        UrlPatternInput = "";
    }

    [RelayCommand]
    private void RemoveUrlPatternChip(string chip)
    {
        UrlPatternChips.Remove(chip);
        OnPropertyChanged(nameof(SelectedProfileSummary));
    }

    // Uses the live-context cache: TypeWhisper is focused now, so a fresh query would find itself.
    [RelayCommand]
    private void AddCurrentProcessRule()
    {
        if (HasCurrentProcess)
        {
            AddRule(ProcessNameChips, CurrentProcessName);
        }
    }

    [RelayCommand(CanExecute = nameof(CanAddCurrentUrlRule))]
    private void AddCurrentUrlRule()
    {
        AddRule(UrlPatternChips, CurrentUrlPattern);
    }

    private void AddRule(ObservableCollection<string> chips, string text)
    {
        var value = text.Trim();
        if (value.Length == 0 || chips.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        chips.Add(value);
        OnPropertyChanged(nameof(SelectedProfileSummary));
    }

    [RelayCommand]
    private void OpenLiveContextWindow()
    {
        if (_contextWindow is { IsVisible: true })
        {
            _contextWindow.Activate();
            return;
        }

        var contextWindow = new ProfilesContextWindow(this);
        _contextWindow = contextWindow;
        var liveContextActivated = false;
        contextWindow.Opened += (_, _) =>
        {
            if (liveContextActivated)
            {
                return;
            }

            liveContextActivated = true;
            ActivateLiveContext();
        };
        contextWindow.Closed += (_, _) =>
        {
            if (liveContextActivated)
            {
                liveContextActivated = false;
                DeactivateLiveContext();
            }

            if (ReferenceEquals(_contextWindow, contextWindow))
            {
                _contextWindow = null;
            }
        };

        if (MessageDialogWindow.AvailableOwner is { } owner)
        {
            contextWindow.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            contextWindow.Show(owner);
        }
        else
        {
            contextWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            contextWindow.Show();
        }
    }

    private void RefreshProfiles()
    {
        var selected = SelectedProfile;
        RebuildList();
        if (selected is null)
        {
            if (Profiles.Count > 0)
                SelectedProfile = Profiles[0];
            else
                NotifyStateChanged();
            return;
        }

        var replacement = Profiles.FirstOrDefault(profile => profile.Id == selected.Id);
        // A new name, on/off state or model arrives from outside the editor and keeps the draft.
        if (
            replacement is not null
            && selected with
            {
                Name = replacement.Name,
                IsEnabled = replacement.IsEnabled,
                TranscriptionModelOverride = replacement.TranscriptionModelOverride,
                UpdatedAt = replacement.UpdatedAt,
            } == replacement
        )
        {
            KeepDraft(selected, replacement);
        }
        else
        {
            SelectedProfile = replacement;
        }

        NotifyStateChanged();
    }

    private void KeepDraft(Profile selected, Profile replacement)
    {
        _isKeepingDraft = true;
        SelectedProfile = replacement;
        _isKeepingDraft = false;

        if (EditName == selected.Name)
            EditName = replacement.Name;
        if (selected.IsEnabled != replacement.IsEnabled)
            EditIsEnabled = replacement.IsEnabled;
        if (selected.TranscriptionModelOverride != replacement.TranscriptionModelOverride
            && ResolveModelId(EditModelId) == ResolveModelId(selected.TranscriptionModelOverride))
        {
            EditModelId = ResolveModelId(replacement.TranscriptionModelOverride);
            // Lists the new model even when its engine is unavailable.
            RefreshModelOptions();
        }

        _loadedProfile = _loadedProfile! with
        {
            Name = replacement.Name.Trim(),
            IsEnabled = replacement.IsEnabled,
            TranscriptionModelOverride = replacement.TranscriptionModelOverride,
        };
    }

    private void RebuildList()
    {
        _isRebuildingList = true;
        Profiles.Clear();
        foreach (var profile in _profiles.Profiles)
            Profiles.Add(profile);
        _isRebuildingList = false;
        OnPropertyChanged(nameof(ListSelection));
    }

    private void ResyncProfilesAfterFailure()
    {
        var selectedId = SelectedProfile?.Id;

        // Force the editor hooks to reload the service's committed snapshot even
        // when record value equality would otherwise suppress the assignment.
        SelectedProfile = null;
        RebuildList();

        SelectedProfile =
            selectedId is null
                ? Profiles.FirstOrDefault()
                : Profiles.FirstOrDefault(profile => profile.Id == selectedId)
                    ?? Profiles.FirstOrDefault();

        if (SelectedProfile is null)
        {
            NotifyStateChanged();
        }
    }

    private void OnInterfaceLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(WebsiteRules));
        var modelId = EditModelId;
        var promptActionId = EditPromptActionId;
        var stylePreset = EditStylePreset;
        var hotkeyBehavior = EditHotkeyBehavior;
        var hotkeyValidationError = HotkeyValidationError;
        var contextMatchMode = EditContextMatchMode;
        var cleanupLevelOverride = EditCleanupLevelOverride;
        var whisperModeOverride = EditWhisperModeOverride;
        var developerFormattingOverride = EditDeveloperFormattingOverride;
        var autoEnterMode = EditAutoEnterMode;
        var screenContextOverride = EditScreenContextOverride;
        var clipboardContextOverride = EditClipboardContextOverride;
        var language = EditLanguage;
        var task = EditTask;
        var translationTarget = EditTranslationTarget;

        RefreshModelOptions();
        RefreshPromptActionOptions();
        RefreshMemorySourceOptions();
        ReplaceCollection(StylePresetOptions, CreateStylePresetOptions());
        ReplaceCollection(HotkeyBehaviorOptions, CreateHotkeyBehaviorOptions());
        ReplaceCollection(ContextMatchModeOptions, CreateContextMatchModeOptions());
        ReplaceCollection(CleanupOverrideOptions, CreateCleanupOverrideOptions());
        ReplaceCollection(AutoEnterModeOptions, CreateAutoEnterModeOptions());
        ReplaceCollection(TaskOptions, CreateTaskOptions());
        ReplaceCollection(TranslationTargetOptions, TranslationTargetLabels.ProfileOptions());
        RefreshLanguageOptions();
        WhisperModeOptions = CreateNullableBooleanOptions();
        OnPropertyChanged(nameof(WhisperModeOptions));

        EditModelId = modelId;
        EditPromptActionId = promptActionId;
        EditStylePreset = stylePreset;
        EditHotkeyBehavior = hotkeyBehavior;
        EditContextMatchMode = contextMatchMode;
        EditCleanupLevelOverride = cleanupLevelOverride;
        EditWhisperModeOverride = whisperModeOverride;
        EditDeveloperFormattingOverride = developerFormattingOverride;
        EditAutoEnterMode = autoEnterMode;
        EditScreenContextOverride = screenContextOverride;
        EditClipboardContextOverride = clipboardContextOverride;
        EditLanguage = language;
        EditTask = task;
        EditTranslationTarget = translationTarget;
        HotkeyValidationError = hotkeyValidationError;

        OnPropertyChanged(nameof(HotkeyValidationMessage));
        OnPropertyChanged(nameof(SaveValidationMessage));
        OnPropertyChanged(nameof(SelectedModelOption));
        OnPropertyChanged(nameof(SelectedTranslationTargetOption));
        OnPropertyChanged(nameof(SelectedPromptActionOption));
        OnPropertyChanged(nameof(SelectedMemorySourceOption));
        OnPropertyChanged(nameof(SelectedStylePresetOption));
        OnPropertyChanged(nameof(SelectedHotkeyBehaviorOption));
        OnPropertyChanged(nameof(SelectedContextMatchModeOption));
        OnPropertyChanged(nameof(SelectedContextMatchModeHint));
        OnPropertyChanged(nameof(SelectedCleanupOverrideOption));
        OnPropertyChanged(nameof(SelectedWhisperModeOption));
        OnPropertyChanged(nameof(SelectedDeveloperFormattingOverrideOption));
        OnPropertyChanged(nameof(SelectedAutoEnterModeOption));
        OnPropertyChanged(nameof(SelectedScreenContextOverrideOption));
        OnPropertyChanged(nameof(SelectedClipboardContextOverrideOption));
        OnPropertyChanged(nameof(SelectedLanguageOption));
        OnPropertyChanged(nameof(SelectedTaskOption));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(SelectedProfileSummary));
        OnPropertyChanged(nameof(SelectedProfileDisplayName));
        OnPropertyChanged(nameof(MatchStatusText));
        if (_browserStatusResult is null)
        {
            RefreshBrowserAccessibilityStatus();
        }
        else
        {
            BrowserAccessibilityStatusMessage = _browserStatusResult();
        }
    }

    private static IReadOnlyList<ProfileStylePresetOption> CreateStylePresetOptions()
    {
        return
        [
            new(ProfileStylePreset.Raw, Loc.Instance["Profiles.StylePresetRaw"]),
            new(ProfileStylePreset.Clean, Loc.Instance["Profiles.StylePresetClean"]),
            new(ProfileStylePreset.Concise, Loc.Instance["Profiles.StylePresetConcise"]),
            new(ProfileStylePreset.FormalEmail, Loc.Instance["Profiles.StylePresetFormalEmail"]),
            new(ProfileStylePreset.CasualMessage, Loc.Instance["Profiles.StylePresetCasualMessage"]),
            new(ProfileStylePreset.Developer, Loc.Instance["Profiles.StylePresetDeveloper"]),
            new(ProfileStylePreset.TerminalSafe, Loc.Instance["Profiles.StylePresetTerminalSafe"]),
            new(ProfileStylePreset.MeetingNotes, Loc.Instance["Profiles.StylePresetMeetingNotes"]),
        ];
    }

    private static IReadOnlyList<ProfileContextMatchModeOption> CreateContextMatchModeOptions()
    {
        return
        [
            new(ProfileContextMatchMode.Any, Loc.Instance["Profiles.ContextMatchAny"]),
            new(ProfileContextMatchMode.All, Loc.Instance["Profiles.ContextMatchAll"]),
        ];
    }

    private static IReadOnlyList<ProfileAutoEnterModeOption> CreateAutoEnterModeOptions()
    {
        return
        [
            new(ProfileAutoEnterMode.SpokenCommand, Loc.Instance["Profiles.AutoEnterSpokenCommand"]),
            new(ProfileAutoEnterMode.Never, Loc.Instance["Profiles.AutoEnterNever"]),
            new(ProfileAutoEnterMode.Always, Loc.Instance["Profiles.AutoEnterAlways"]),
        ];
    }

    private static IReadOnlyList<ProfileHotkeyBehaviorOption> CreateHotkeyBehaviorOptions()
    {
        return
        [
            new(ProfileHotkeyBehavior.StartDictation, Loc.Instance["Profiles.HotkeyBehaviorStartDictation"]),
            new(ProfileHotkeyBehavior.ProcessSelectedText, Loc.Instance["Profiles.HotkeyBehaviorProcessSelectedText"]),
        ];
    }

    private static IReadOnlyList<NullableCleanupLevelOption> CreateCleanupOverrideOptions()
    {
        return
        [
            new(null, Loc.Instance["Profiles.CleanupUseStylePreset"]),
            new(CleanupLevel.None, Loc.Instance["Profiles.CleanupNone"]),
            new(CleanupLevel.Light, Loc.Instance["Profiles.CleanupLight"]),
            new(CleanupLevel.Medium, Loc.Instance["Profiles.CleanupMedium"]),
            new(CleanupLevel.High, Loc.Instance["Profiles.CleanupHigh"]),
        ];
    }

    private static IReadOnlyList<ProfileTaskOption> CreateTaskOptions()
    {
        return
        [
            new(null, Loc.Instance["Profiles.UseGlobalDefault"]),
            new("transcribe", Loc.Instance["Profiles.TaskTranscribe"]),
            new("translate", Loc.Instance["Profiles.TaskTranslate"]),
        ];
    }

    private void RefreshLanguageOptions()
    {
        var saved = string.IsNullOrWhiteSpace(EditLanguage) ? null : EditLanguage;
        var choices = DictationSectionViewModel.CreateLanguageChoices(
            saved is null ? s_languageCodes : [.. s_languageCodes, saved]
        );
        List<ProfileLanguageOption> options =
        [
            new(null, Loc.Instance["Profiles.UseGlobalDefault"]),
            .. choices.Select(choice => new ProfileLanguageOption(choice.Code, choice.DisplayName)),
        ];
        if (
            saved is not null
            && !options.Any(option =>
                string.Equals(option.Code, saved, StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            options.Add(new ProfileLanguageOption(saved, saved));
        }

        ReplaceCollection(LanguageOptions, options);
        OnPropertyChanged(nameof(SelectedLanguageOption));
    }

    private static IReadOnlyList<NullableBooleanOption> CreateNullableBooleanOptions()
    {
        return
        [
            new(null, Loc.Instance["Profiles.UseGlobalDefault"]),
            new(true, Loc.Instance["Common.Enabled"]),
            new(false, Loc.Instance["Common.Disabled"]),
        ];
    }

    private static void ReplaceCollection<T>(
        ObservableCollection<T> target,
        IEnumerable<T> items
    )
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private void RefreshModelOptions()
    {
        // The catalog can arrive after the profile was selected.
        var selected = ModelManagerService.ResolveCurrentModelId(_pluginManager.TranscriptionEngines, EditModelId);
        ModelOptions.Clear();
        ModelOptions.Add(new ProfileModelOption(null, Loc.Instance["Profiles.UseGlobalDefault"]));

        foreach (var engine in _pluginManager.TranscriptionEngines)
        {
            foreach (var model in engine.TranscriptionModels)
            {
                ModelOptions.Add(
                    new ProfileModelOption(
                        ModelManagerService.GetPluginModelId(engine.GetTranscriptionSelectionId(), model.Id),
                        $"{engine.ProviderDisplayName} — {model.DisplayName}"
                    )
                );
            }
        }

        if (selected is not null && ModelOptions.All(option => option.Value != selected))
        {
            var label = FindEngine(selected) is { } owner
                ? $"{owner.ProviderDisplayName} — {selected[ModelIdPrefix(owner).Length..]}"
                : Loc.Instance.GetString(
                    "Prompts.ProviderUnavailableFormat",
                    PromptProcessingService.DescribeSelection(selected)
                );
            ModelOptions.Add(new ProfileModelOption(selected, label));
        }

        EditModelId = selected;
        OnPropertyChanged(nameof(SelectedModelOption));
    }

    private ITranscriptionEngineRole? FindEngine(string? modelId) =>
        _pluginManager.TranscriptionEngines.FirstOrDefault(engine =>
            modelId?.StartsWith(ModelIdPrefix(engine), StringComparison.Ordinal) == true
        );

    private static string ModelIdPrefix(ITranscriptionEngineRole engine) =>
        ModelManagerService.GetPluginModelId(engine.GetTranscriptionSelectionId(), "");

    private void RefreshPromptActionOptions()
    {
        var selected = EditPromptActionId;
        PromptActionOptions.Clear();
        PromptActionOptions.Add(new PromptActionOption(null, Loc.Instance["Profiles.NoPromptAction"]));

        foreach (
            var action in _promptActions
                .Actions.Where(action => !action.IsManualOnly)
                .OrderBy(action => action.SortOrder)
                .ThenBy(action => action.Name, StringComparer.CurrentCulture)
        )
        {
            PromptActionOptions.Add(new PromptActionOption(action.Id, action.Name));
        }

        if (PromptActionOptions.All(option => option.Value != selected))
        {
            // A manual-only action still has a name; a deleted one has only an internal ID.
            var name = _promptActions.Actions.FirstOrDefault(action => action.Id == selected)?.Name
                ?? Loc.Instance["Profiles.PromptAction"];
            PromptActionOptions.Add(
                new PromptActionOption(
                    selected,
                    Loc.Instance.GetString("Profiles.MemorySourceUnavailable", name)
                )
            );
        }

        OnPropertyChanged(nameof(SelectedPromptActionOption));
    }

    private void RefreshMemorySourceOptions()
    {
        var selected = EditMemorySourceId;
        MemorySourceOptions.Clear();
        MemorySourceOptions.Add(new MemorySourceOption(null, Loc.Instance["Profiles.MemoryUseGlobal"]));
        MemorySourceOptions.Add(
            new MemorySourceOption(Profile.MemorySourceOff, Loc.Instance["Profiles.MemoryOff"])
        );
        foreach (
            var source in _pluginManager
                .GetPlugins<IMemoryStoragePlugin>()
                .OrderBy(source => source.PluginName, StringComparer.CurrentCultureIgnoreCase)
        )
        {
            MemorySourceOptions.Add(new MemorySourceOption(source.PluginId, source.PluginName));
        }

        if (MemorySourceOptions.All(option => option.Value != selected))
        {
            MemorySourceOptions.Add(
                new MemorySourceOption(
                    selected,
                    Loc.Instance.GetString("Profiles.MemorySourceUnavailable", selected!)
                )
            );
        }

        OnPropertyChanged(nameof(SelectedMemorySourceOption));
    }

    private void SelectById(string id)
    {
        var match = Profiles.FirstOrDefault(profile => profile.Id == id);
        if (match is not null)
        {
            SelectedProfile = match;
        }
        else
        {
            NotifyStateChanged();
        }
    }

    private void StartCurrentWindowUpdate()
    {
        if (_isWindowUpdateInProgress)
        {
            return;
        }

        CurrentWindowUpdateTask = UpdateCurrentWindowAsync();
    }

    internal async Task UpdateCurrentWindowAsync()
    {
        // Callers are UI-thread-only; the flag keeps timer ticks from stacking up
        // behind a slow AT-SPI walk.
        if (_isWindowUpdateInProgress || _liveContextCts is null)
        {
            return;
        }

        _isWindowUpdateInProgress = true;
        var generation = _liveContextGeneration;
        var token = _liveContextCts.Token;

        try
        {
            var result = await Task.Run(
                async () =>
                {
                    var snapshot = await _activeWindow
                        .GetActiveWindowSnapshotAsync(token)
                        .ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var url = _activeWindow.GetBrowserUrlForSnapshot(
                        snapshot,
                        isPolling: true
                    );
                    return (Snapshot: snapshot, Url: url);
                },
                token
            );

            if (token.IsCancellationRequested || generation != _liveContextGeneration)
            {
                return;
            }

            ApplyCurrentWindow(result.Snapshot, result.Url);
        }
        catch (OperationCanceledException)
        {
            // Deactivation invalidates the in-flight generation; no UI state is applied.
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Profiles] Active-window update failed: {ex.Message}");
        }
        finally
        {
            _isWindowUpdateInProgress = false;
            if (IsLiveContextActive && generation != _liveContextGeneration)
            {
                StartCurrentWindowUpdate();
            }
        }
    }

    private void ApplyCurrentWindow(ActiveWindowSnapshot? snapshot, string? url)
    {
        var processName = snapshot?.ProcessName is { Length: > 0 } name
            ? name
            : ActiveWindowService.TryInferBrowserProcessNameFromTitle(snapshot?.Title);
        var title = snapshot?.Title;

        if (
            string.IsNullOrWhiteSpace(processName)
            || string.Equals(processName, _hostProcessName, StringComparison.OrdinalIgnoreCase)
        )
        {
            processName = _lastExternalProcessName;
            title = _lastExternalWindowTitle;
            url = _lastExternalUrl;
        }
        else
        {
            _lastExternalProcessName = processName;
            _lastExternalWindowTitle = title ?? "-";
            _lastExternalUrl = url ?? "-";
        }

        CurrentProcessName = processName;
        CurrentWindowTitle = title ?? "-";
        CurrentUrl = url ?? "-";

        _lastMatchResult = _profiles.MatchProfile(processName, url);
        HasMatchedProfile = _lastMatchResult.Profile is not null;
        MatchedProfileName = _lastMatchResult.Profile?.Name ?? Loc.Instance["Profiles.NoProfile"];

        WaylandDetectionWarning = _failureTracker.ShouldShowPersistentBanner
            ? _failureTracker.LastFailureReason
            : null;

        CanInstallWindowCallsExtension =
            WaylandDetectionWarning is not null
            && _gnomeSetup.IsApplicable()
            && !_gnomeSetup.IsCurrentlyInstalled();

        NotifyStateChanged();
    }

    [RelayCommand]
    private void InstallWindowCallsExtension()
    {
        if (!_gnomeSetup.TryOpenInstallPage())
        {
            return;
        }

        // The provider picks up the extension on the next snapshot tick; recheck
        // so the button disappears as soon as the user finishes installing.
        Dispatcher.UIThread.Post(
            () =>
            {
                CanInstallWindowCallsExtension = !_gnomeSetup.IsCurrentlyInstalled();
            },
            DispatcherPriority.Background
        );
    }

    [RelayCommand]
    private async Task EnableBrowserAccessibility()
    {
        // Show every path we'll touch before acting — modifying browser launchers
        // and Firefox profile overrides deserves explicit consent. Already-done
        // items from prior runs are omitted so the dialog only shows what's left.
        var actions = _browserSetup.DescribePendingActions();
        if (actions.Count == 0)
        {
            RefreshBrowserAccessibilityStatus();
            return;
        }

        var message =
            Loc.Instance["Profiles.BrowserSetupIntro"]
            + "\n\n"
            + string.Join("\n\n", actions)
            + "\n\n"
            + Loc.Instance["Profiles.BrowserSetupOutro"];

        var dialog = new MessageDialogWindow();
        var confirmed = await dialog.ShowConfirmationAsync(
            Loc.Instance["Profiles.EnableBrowserUrlDetection"],
            message,
            Loc.Instance["Profiles.ApplyChanges"]
        );

        if (!confirmed)
        {
            return;
        }

        if (!_browserSetup.DescribePendingActions().SequenceEqual(actions))
        {
            RefreshBrowserAccessibilityStatus();
            return;
        }

        var result = await _browserSetup.SetUpAsync(CancellationToken.None).ConfigureAwait(true);
        // Re-evaluate panel state: Enable should disappear and Revert should appear together.
        RefreshBrowserAccessibilityStatus();
        ShowBrowserStatusResult(() => FormatBrowserSetupResult(result));
    }

    internal static string FormatBrowserSetupResult(BrowserAccessibilitySetupHelper.SetupResult result)
    {
        var skipped = result.SkippedFirefoxProfiles;
        var nonUtf8 = result.NonUtf8FirefoxProfiles;
        // Names its own profiles, so it can follow the permission wording or a failure.
        var encodingRetry = nonUtf8.Count > 0
            ? Loc.Instance.GetString("Profiles.BrowserSetupFirefoxEncodingRetry", string.Join(", ", nonUtf8))
            : null;
        if (result.Success)
        {
            if (skipped.Count == 0)
            {
                return nonUtf8.Count > 0
                    ? Loc.Instance.GetString(
                        "Profiles.BrowserSetupPartialFirefoxEncoding",
                        string.Join(", ", nonUtf8)
                    )
                    : Loc.Instance.GetString(
                        "Profiles.BrowserSetupSuccess",
                        Loc.Instance["Profiles.BrowserSetupEnabled"]
                    );
            }

            var partial = Loc.Instance.GetString(
                "Profiles.BrowserSetupPartialFirefox",
                string.Join(", ", skipped)
            );
            return encodingRetry is null ? partial : $"{partial} {encodingRetry}";
        }

        var failure = $"{result.Message} {result.Detail}";
        if (skipped.Count > 0)
        {
            failure += $" {Loc.Instance["Profiles.BrowserSetupFirefoxRetry"]}";
        }

        return encodingRetry is null ? failure : $"{failure} {encodingRetry}";
    }

    // Rewords the last setup/revert result on a language switch; null while the computed status shows.
    private Func<string>? _browserStatusResult;

    internal void ShowBrowserStatusResult(Func<string> format)
    {
        _browserStatusResult = format;
        BrowserAccessibilityStatusMessage = format();
    }

    private void RefreshBrowserAccessibilityStatus()
    {
        // AT-SPI browser setup is Wayland-only (X11 uses xdotool + xclip Ctrl+L).
        if (!BrowserAccessibilitySetupHelper.IsApplicable())
        {
            BrowserAccessibilityStatusMessage = null;
            CanEnableBrowserAccessibility = false;
            CanRevertBrowserAccessibility = false;
            return;
        }

        var status = BrowserAccessibilitySetupHelper.IsCurrentlyConfigured();
        var hasAnyInstall = BrowserAccessibilitySetupHelper.HasInstalledChanges();

        if (status.IsFullyConfigured)
        {
            BrowserAccessibilityStatusMessage = Loc.Instance["Profiles.BrowserStatusConfigured"];
            CanEnableBrowserAccessibility = false;
        }
        else if (hasAnyInstall)
        {
            // Partial state: new browser installed after Enable, or a multi-profile/launcher
            // piece was missed. The confirmation dialog lists only the missing pieces.
            BrowserAccessibilityStatusMessage = Loc.Instance["Profiles.BrowserStatusPartial"];
            CanEnableBrowserAccessibility = true;
        }
        else
        {
            BrowserAccessibilityStatusMessage = Loc.Instance["Profiles.BrowserStatusDisabled"];
            CanEnableBrowserAccessibility = true;
        }

        // Offer Revert whenever anything was installed, including partial state.
        CanRevertBrowserAccessibility = hasAnyInstall;
        _browserStatusResult = null;
    }

    [RelayCommand]
    private async Task RevertBrowserAccessibility()
    {
        var actions = BrowserAccessibilitySetupHelper.DescribeRevertActions();
        if (actions.Count == 0)
        {
            RefreshBrowserAccessibilityStatus();
            return;
        }

        var message =
            Loc.Instance["Profiles.BrowserRevertIntro"]
            + "\n\n"
            + string.Join("\n\n", actions)
            + "\n\n"
            + Loc.Instance["Profiles.BrowserRevertOutro"];

        var dialog = new MessageDialogWindow();
        var confirmed = await dialog.ShowConfirmationAsync(
            Loc.Instance["Profiles.RevertBrowserUrlDetection"],
            message,
            Loc.Instance["Common.Revert"]
        );

        if (!confirmed)
        {
            return;
        }

        if (!BrowserAccessibilitySetupHelper.DescribeRevertActions().SequenceEqual(actions))
        {
            RefreshBrowserAccessibilityStatus();
            return;
        }

        var result = await BrowserAccessibilitySetupHelper.RemoveAsync(CancellationToken.None).ConfigureAwait(true);
        // Refresh first so the state message doesn't overwrite the revert result.
        RefreshBrowserAccessibilityStatus();
        ShowBrowserStatusResult(() => FormatBrowserRevertResult(result));
    }

    internal static string FormatBrowserRevertResult(BrowserAccessibilitySetupHelper.SetupResult result)
    {
        if (!result.Success)
        {
            return $"{result.Message} {result.Detail}";
        }

        var parts = new List<string> { Loc.Instance["Profiles.BrowserRevertRemoved"] };
        if (result.LeftEnvFile)
        {
            parts.Add(Loc.Instance["Profiles.BrowserRevertLeftEnvFile"]);
        }

        AddNamedPart("Profiles.BrowserRevertRemovedLaunchers", result.RemovedLaunchers);
        AddNamedPart("Profiles.BrowserRevertCleanedProfiles", result.CleanedFirefoxProfiles);
        AddNamedPart("Profiles.BrowserRevertSkippedProfiles", result.SkippedFirefoxProfiles);
        return Loc.Instance.GetString("Profiles.BrowserRevertSuccess", string.Join(" ", parts));

        void AddNamedPart(string key, IReadOnlyList<string> names)
        {
            if (names.Count > 0)
            {
                parts.Add(Loc.Instance.GetString(key, string.Join(", ", names)));
            }
        }
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(SelectedContextMatchModeOption));
        OnPropertyChanged(nameof(SelectedContextMatchModeHint));
        OnPropertyChanged(nameof(IsContextMatchModeVisible));
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(ProfileCount));
        OnPropertyChanged(nameof(EnabledProfileCount));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(SelectedProfileDisplayName));
        OnPropertyChanged(nameof(SelectedProfileSummary));
        OnPropertyChanged(nameof(SelectedTranslationTargetOption));
        OnPropertyChanged(nameof(SelectedModelOption));
        OnPropertyChanged(nameof(SelectedPromptActionOption));
        OnPropertyChanged(nameof(SelectedMemorySourceOption));
        OnPropertyChanged(nameof(SelectedStylePresetOption));
        OnPropertyChanged(nameof(SelectedCleanupOverrideOption));
        OnPropertyChanged(nameof(SelectedDeveloperFormattingOverrideOption));
        OnPropertyChanged(nameof(SelectedAutoEnterModeOption));
        OnPropertyChanged(nameof(SelectedScreenContextOverrideOption));
        OnPropertyChanged(nameof(SelectedClipboardContextOverrideOption));
        OnPropertyChanged(nameof(SelectedWhisperModeOption));
        OnPropertyChanged(nameof(MatchStatusText));
        OnPropertyChanged(nameof(ShowLiveContextProfileHint));
        OnPropertyChanged(nameof(HasCurrentProcess));
        OnPropertyChanged(nameof(HasCurrentWindowTitle));
    }

    private static string TryExtractUrlPattern(string? rawUrl) =>
        ProfileService.NormalizeUrlPattern(rawUrl) ?? "";
}

public sealed record WebsiteRuleChip(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ProfileModelOption(string? Value, string Label) : IKeyedChoice
{
    // A collapsed ComboBox announces its selected item through ToString().
    public override string ToString() => Label;
}

public sealed record PromptActionOption(string? Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record MemorySourceOption(string? Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ProfileStylePresetOption(ProfileStylePreset Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ProfileContextMatchModeOption(ProfileContextMatchMode Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ProfileHotkeyBehaviorOption(ProfileHotkeyBehavior Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ProfileAutoEnterModeOption(ProfileAutoEnterMode Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ProfileLanguageOption(string? Code, string Label) : ISearchableChoice
{
    public override string ToString() => Label;

    string ISearchableChoice.SearchLabel => Label;
    string? ISearchableChoice.SearchCode => Code;
    IEnumerable<string> ISearchableChoice.SearchAliases => ChoiceSearch.LanguageAliases(Code);
}

public sealed record ProfileTaskOption(string? Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record NullableBooleanOption(bool? Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record NullableCleanupLevelOption(CleanupLevel? Value, string Label)
{
    public override string ToString() => Label;
}
