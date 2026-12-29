using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Controls;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.ViewModels.Sections;

// MVVM Toolkit [ObservableProperty] generates the On<Property>Changed(value) partial hooks; the
// value parameter is part of the generated signature and cannot be dropped even when ignored here.
// ReSharper disable UnusedParameterInPartialMethod
public partial class PromptsSectionViewModel : ObservableObject
{
    private readonly IErrorLogService? _errorLog;
    private readonly PluginManager _pluginManager;
    private readonly IProfileService _profiles;
    private readonly IPromptActionService _prompts;
    private readonly ISettingsService _settings;
    private readonly HotkeyService _hotkeys;

    [ObservableProperty]
    private string _errorText = "";

    // Set while hydrating the spoken-command properties from saved settings so the
    // generated On<Property>Changed hooks don't persist the value straight back.
    private bool _hydratingCommandSettings;

    [ObservableProperty]
    private bool _commandModeEnabled;

    [ObservableProperty]
    private string _commandKeyphrase = AppSettings.DefaultCommandKeyphrase;

    [ObservableProperty]
    private string? _editHotkeyKey;

    [ObservableProperty]
    private string? _hotkeyValidationMessage;

    [ObservableProperty]
    private string _editIcon = "\u2728";

    private string? _editingActionId;

    [ObservableProperty]
    private bool _editIsManualOnly;

    [ObservableProperty]
    private string _editName = "";

    [ObservableProperty]
    private string? _editProviderOverride;

    [ObservableProperty]
    private string _editSystemPrompt = "";

    [ObservableProperty]
    private string? _editTargetActionPluginId;

    [ObservableProperty]
    private bool _isCreatingNew;

    // Suppress picker setters while option lists rebuild and the ComboBoxes reselect, so a
    // transient null selection cannot clear a saved one.
    private bool _isRefreshingProviders;
    private bool _isRelabelingSelectedAction;
    private bool _isSelectingActionPlugin;
    private bool _isSelectingProvider;

    // Placeholder added for the editor's current unresolvable override, so it can be dropped again
    // when the editor moves on.
    private ProviderOption? _synthesizedProviderOption;
    private ActionPluginOption? _synthesizedActionPluginOption;

    [ObservableProperty]
    private PromptAction? _selectedAction;

    [ObservableProperty]
    private bool _showEditor;

    public PromptsSectionViewModel(
        IPromptActionService prompts,
        IProfileService profiles,
        HotkeyService hotkeys,
        PluginManager pluginManager,
        ISettingsService settings,
        IErrorLogService? errorLog = null
    )
    {
        _prompts = prompts;
        _profiles = profiles;
        _hotkeys = hotkeys;
        _pluginManager = pluginManager;
        _settings = settings;
        _errorLog = errorLog;
        var lastDefaultLlmProvider = settings.Current.DefaultLlmProvider;

        _prompts.ActionsChanged += () => Dispatcher.UIThread.Post(RefreshActions);
        _pluginManager.PluginStateChanged += (_, _) =>
            Dispatcher.UIThread.Post(RefreshPluginOptions);
        // Provider option labels ("Use default provider", "unavailable") are computed text.
        Loc.Instance.LanguageChanged += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(Summary));
            OnPropertyChanged(nameof(PromptsHint));
            OnPropertyChanged(nameof(ProviderWarningText));
            OnPropertyChanged(nameof(EditorTitle));
            RefreshPluginOptions();
            RefreshActions();
        });
        _settings.SettingsChanged += value =>
            Dispatcher.UIThread.Post(() =>
            {
                HydrateCommandSettings(value);
                if (!string.Equals(lastDefaultLlmProvider, value.DefaultLlmProvider, StringComparison.Ordinal))
                {
                    lastDefaultLlmProvider = value.DefaultLlmProvider;
                    RefreshProviderOptions();
                }
                OnPropertyChanged(nameof(DefaultLlmProvider));
                OnPropertyChanged(nameof(SelectedDefaultLlmProvider));
                OnPropertyChanged(nameof(SelectedSpokenCommandProvider));
            });

        HydrateCommandSettings(_settings.Current);
        RefreshPluginOptions();
        RefreshActions();
    }

    public ObservableCollection<PromptAction> Actions { get; } = [];
    public ObservableCollection<ProviderOption> AvailableProviders { get; } = [];
    public ObservableCollection<ProviderOption> DefaultProviderOptions { get; } = [];
    public ObservableCollection<ProviderOption> SpokenCommandProviderOptions { get; } = [];
    public ObservableCollection<ActionPluginOption> ActionPluginOptions { get; } = [];

    public ActionPluginOption? SelectedActionPlugin
    {
        get => ActionPluginOptions.FirstOrDefault(option => option.Value == EditTargetActionPluginId);
        set
        {
            // No selected item is a transient picker state, while the explicit "insert
            // normally" option has a null Value and intentionally clears the saved ID.
            if (_isRefreshingProviders || value is null)
                return;
            _isSelectingActionPlugin = true;
            try
            {
                EditTargetActionPluginId = value.Value;
            }
            finally
            {
                _isSelectingActionPlugin = false;
            }
        }
    }

    public bool HasSelectedAction => SelectedAction is not null || IsCreatingNew;
    public int ActionCount => Actions.Count;
    public int EnabledActionCount => Actions.Count(static action => action.IsEnabled);
    public string Summary =>
        Loc.Instance.GetString("Prompts.Summary", ActionCount, EnabledActionCount);

    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string PromptsHint => Loc.Instance["Prompts.Hint"];

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    public bool ShowProviderWarning =>
        !AvailableProviders.Any(option => option.Value is not null && !option.IsUnavailable);
    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string ProviderWarningText => Loc.Instance["Prompts.ProviderWarning"];
    public bool ShowEmptyState => ActionCount == 0;
    public string EditorTitle =>
        IsCreatingNew ? Loc.Instance["Prompts.NewPrompt"] : Loc.Instance["Prompts.EditPrompt"];
    public bool CanEditExistingAction => SelectedAction is not null;

    public string? DefaultLlmProvider
    {
        get => _settings.Current.DefaultLlmProvider;
        set
        {
            if (
                string.Equals(_settings.Current.DefaultLlmProvider, value, StringComparison.Ordinal)
            )
            {
                return;
            }

            _settings.Update(current => current with { DefaultLlmProvider = value });
            OnPropertyChanged();
        }
    }

    /// <summary>The provider and model used by automatic LLM cleanup and default prompt actions.</summary>
    public ProviderOption? SelectedDefaultLlmProvider
    {
        get => DefaultProviderOptions.FirstOrDefault(option =>
            string.Equals(option.Value, _settings.Current.DefaultLlmProvider, StringComparison.Ordinal));
        set
        {
            if (_isRefreshingProviders
                || string.Equals(_settings.Current.DefaultLlmProvider, value?.Value, StringComparison.Ordinal))
            {
                return;
            }

            DefaultLlmProvider = value?.Value;
        }
    }

    public ProviderOption? SelectedEditProvider
    {
        get =>
            AvailableProviders.FirstOrDefault(option => option.Value == ResolveSelection(EditProviderOverride))
            ?? AvailableProviders.FirstOrDefault();
        set
        {
            // No selected item is a transient picker state; "Use default provider" is an option
            // with a null Value.
            if (_isRefreshingProviders || value is null)
            {
                return;
            }

            if (string.Equals(ResolveSelection(EditProviderOverride), value.Value, StringComparison.Ordinal))
            {
                return;
            }

            _isSelectingProvider = true;
            try
            {
                EditProviderOverride = value.Value;
            }
            finally
            {
                _isSelectingProvider = false;
            }
        }
    }

    /// <summary>
    ///     Model used for spoken commands. The null "use
    ///     default" option persists as no override, deferring to <see cref="DefaultLlmProvider" />.
    /// </summary>
    public ProviderOption? SelectedSpokenCommandProvider
    {
        get =>
            SpokenCommandProviderOptions.FirstOrDefault(option =>
                option.Value == _settings.Current.SpokenCommandLlmProvider)
            ?? SpokenCommandProviderOptions.FirstOrDefault();
        set
        {
            if (_isRefreshingProviders)
            {
                return;
            }

            if (string.Equals(
                    _settings.Current.SpokenCommandLlmProvider,
                    value?.Value,
                    StringComparison.Ordinal))
            {
                return;
            }

            _settings.Update(current => current with { SpokenCommandLlmProvider = value?.Value });
            OnPropertyChanged();
        }
    }

    /// <summary>
    ///     Re-polls providers for their current model list so new server-side models
    ///     appear without a manual "Validate". The dropdown rebuilds via
    ///     <c>PluginStateChanged</c> once the fetch lands; debounce lives in
    ///     <see cref="PluginManager" />.
    /// </summary>
    public Task RefreshProviderModelsAsync()
    {
        return _pluginManager.RefreshProviderModelsAsync();
    }

    private void HydrateCommandSettings(AppSettings settings)
    {
        _hydratingCommandSettings = true;
        try
        {
            CommandModeEnabled = settings.CommandModeEnabled;
            CommandKeyphrase = string.IsNullOrWhiteSpace(settings.CommandKeyphrase)
                ? AppSettings.DefaultCommandKeyphrase
                : settings.CommandKeyphrase;
        }
        finally
        {
            _hydratingCommandSettings = false;
        }
    }

    partial void OnCommandModeEnabledChanged(bool value)
    {
        if (_hydratingCommandSettings || _settings.Current.CommandModeEnabled == value)
        {
            return;
        }

        _settings.Update(current => current with { CommandModeEnabled = value });
    }

    partial void OnCommandKeyphraseChanged(string value)
    {
        if (_hydratingCommandSettings)
        {
            return;
        }

        // Guard empty: an unset keyphrase would match every dictation, so fall back to the
        // default. Normalizing re-enters this hook once with the trimmed value, which persists.
        var normalized = string.IsNullOrWhiteSpace(value)
            ? AppSettings.DefaultCommandKeyphrase
            : value.Trim();
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            CommandKeyphrase = normalized;
            return;
        }

        if (string.Equals(_settings.Current.CommandKeyphrase, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _settings.Update(current => current with { CommandKeyphrase = normalized });
    }

    partial void OnSelectedActionChanged(PromptAction? value)
    {
        if (_isRelabelingSelectedAction)
            return;

        HotkeyValidationMessage = null;
        if (value is null)
        {
            if (!IsCreatingNew)
            {
                ClearEditor();
            }

            NotifyStateChanged();
            return;
        }

        IsCreatingNew = false;
        ShowEditor = true;
        _editingActionId = value.Id;
        EditName = value.Name;
        EditSystemPrompt = value.SystemPrompt;
        EditIcon = value.Icon;
        EditProviderOverride = value.ProviderOverride;
        EditTargetActionPluginId = value.TargetActionPluginId;
        EditHotkeyKey = value.HotkeyKey;
        EditIsManualOnly = value.IsManualOnly;
        NotifyStateChanged();
    }

    partial void OnEditHotkeyKeyChanged(string? value)
    {
        HotkeyValidationMessage = null;
    }

    // A missing plugin belongs to the current draft only. Keep its ID selectable without
    // offering that unavailable plugin when the user opens another prompt.
    partial void OnEditTargetActionPluginIdChanged(string? value)
    {
        if (_isRefreshingProviders)
            return;

        _isRefreshingProviders = true;
        try
        {
            RefreshActionPluginOption(value);
        }
        finally
        {
            _isRefreshingProviders = false;
        }
        OnPropertyChanged(nameof(SelectedActionPlugin));
    }

    private void RefreshActionPluginOption(string? value)
    {
        if (_synthesizedActionPluginOption is not null
            && !string.Equals(_synthesizedActionPluginOption.Value, value, StringComparison.Ordinal))
        {
            var obsoleteOption = _synthesizedActionPluginOption;
            if (_isSelectingActionPlugin)
            {
                // Avalonia is still committing SelectedItem. Removing a row now invalidates
                // its selection indices. Only this removal must wait until the commit ends.
                Dispatcher.UIThread.Post(() => RemoveObsoleteActionPluginOption(obsoleteOption),
                    DispatcherPriority.Background);
            }
            else
            {
                RemoveObsoleteActionPluginOption(obsoleteOption);
            }
        }

        if (string.IsNullOrWhiteSpace(value) || ActionPluginOptions.Any(option => option.Value == value))
            return;

        _synthesizedActionPluginOption = new ActionPluginOption(
            value, Loc.Instance.GetString("Prompts.ProviderUnavailableFormat", value));
        ActionPluginOptions.Add(_synthesizedActionPluginOption);
    }

    private void RemoveObsoleteActionPluginOption(ActionPluginOption option)
    {
        // A queued removal must not affect a reopened draft or a relocalized option list.
        if (!ReferenceEquals(_synthesizedActionPluginOption, option)
            || string.Equals(option.Value, EditTargetActionPluginId, StringComparison.Ordinal))
            return;

        ActionPluginOptions.Remove(option);
        _synthesizedActionPluginOption = null;
    }

    // Hydrating an action whose override no longer resolves (uninstalled plugin, signed-out CLI)
    // must not leave the picker showing "Use default provider": the action still carries the
    // override and would fail on it. The option list only rebuilds on plugin state changes, so
    // add the placeholder here too — and drop the one synthesized for the previous action, which
    // otherwise stays listed and selectable for every action visited since the last refresh.
    partial void OnEditProviderOverrideChanged(string? value)
    {
        if (_isRefreshingProviders)
        {
            return;
        }

        if (_synthesizedProviderOption is not null
            && !string.Equals(_synthesizedProviderOption.Value, value, StringComparison.Ordinal))
        {
            var obsoleteOption = _synthesizedProviderOption;
            if (_isSelectingProvider)
            {
                // Avalonia is still committing SelectedItem; removing a row now invalidates its
                // selection indices.
                Dispatcher.UIThread.Post(() => RemoveObsoleteProviderOption(obsoleteOption),
                    DispatcherPriority.Background);
            }
            else
            {
                RemoveObsoleteProviderOption(obsoleteOption);
            }
        }

        if (!string.IsNullOrWhiteSpace(value)
            && AvailableProviders.All(option =>
                !string.Equals(option.Value, ResolveSelection(value), StringComparison.Ordinal)))
        {
            _synthesizedProviderOption = MissingSelectionOption(value);
            AvailableProviders.Add(_synthesizedProviderOption);
        }

        OnPropertyChanged(nameof(SelectedEditProvider));
    }

    private void RemoveObsoleteProviderOption(ProviderOption option)
    {
        // A queued removal must not affect a reselected option or a rebuilt option list.
        if (!ReferenceEquals(_synthesizedProviderOption, option)
            || string.Equals(option.Value, EditProviderOverride, StringComparison.Ordinal))
            return;

        AvailableProviders.Remove(option);
        _synthesizedProviderOption = null;
    }

    [RelayCommand]
    private void StartCreate()
    {
        HotkeyValidationMessage = null;
        IsCreatingNew = true;
        ShowEditor = true;
        SelectedAction = null;
        _editingActionId = null;
        EditName = "";
        EditSystemPrompt = "";
        EditIcon = "\u2728";
        EditProviderOverride = null;
        EditTargetActionPluginId = null;
        EditHotkeyKey = null;
        EditIsManualOnly = false;
        NotifyStateChanged();
    }

    [RelayCommand]
    private void SaveAction()
    {
        if (string.IsNullOrWhiteSpace(EditName) || string.IsNullOrWhiteSpace(EditSystemPrompt))
        {
            return;
        }

        var existing = _editingActionId is null
            ? null
            : _prompts.Actions.FirstOrDefault(action => action.Id == _editingActionId);
        if (!IsCreatingNew && existing is null)
        {
            return;
        }

        // Disabled outcomes keep the draft chord unvalidated; the enable gate
        // (ToggleEnabled here) validates it before it can ever bind.
        string? hotkeyKey;
        if (!IsCreatingNew && existing is { IsEnabled: false })
        {
            hotkeyKey = string.IsNullOrWhiteSpace(EditHotkeyKey) ? null : EditHotkeyKey;
        }
        else
        {
            var hotkeyValidation = _hotkeys.ValidatePromptActionHotkeyCandidate(
                EditHotkeyKey,
                _editingActionId,
                _prompts.Actions,
                _profiles.Profiles
            );
            if (!hotkeyValidation.IsValid)
            {
                HotkeyValidationMessage = GetHotkeyValidationMessage(hotkeyValidation.Status);
                return;
            }

            hotkeyKey = hotkeyValidation.NormalizedHotkey;
        }

        EditHotkeyKey = hotkeyKey;
        HotkeyValidationMessage = null;

        if (IsCreatingNew)
        {
            var action = new PromptAction
            {
                Id = Guid.NewGuid().ToString(),
                Name = EditName.Trim(),
                SystemPrompt = EditSystemPrompt.Trim(),
                Icon = EditIcon,
                ProviderOverride = EditProviderOverride,
                TargetActionPluginId = EditTargetActionPluginId,
                HotkeyKey = hotkeyKey,
                IsManualOnly = EditIsManualOnly,
                IsEnabled = true,
                SortOrder = _prompts.Actions.Count,
            };

            if (!TryMutate(() => _prompts.AddAction(action), "add a prompt action"))
            {
                return;
            }

            RefreshActions();
            SelectById(action.Id);
            return;
        }

        if (existing is null)
        {
            return;
        }

        if (
            !TryMutate(
                () =>
                    _prompts.UpdateAction(
                        existing with
                        {
                            Name = EditName.Trim(),
                            SystemPrompt = EditSystemPrompt.Trim(),
                            Icon = EditIcon,
                            ProviderOverride = EditProviderOverride,
                            TargetActionPluginId = EditTargetActionPluginId,
                            HotkeyKey = hotkeyKey,
                            IsManualOnly = EditIsManualOnly,
                        }
                    ),
                "update a prompt action"
            )
        )
        {
            return;
        }

        RefreshActions();
        SelectById(existing.Id);
    }

    [RelayCommand]
    private void EditAction(PromptAction? action)
    {
        if (action is null)
        {
            return;
        }

        SelectedAction = action;
    }

    [RelayCommand]
    private void DeleteSelectedAction()
    {
        if (SelectedAction is null || SelectedAction.IsPreset)
        {
            return;
        }

        if (!TryMutate(() => _prompts.DeleteAction(SelectedAction.Id), "delete a prompt action"))
        {
            return;
        }

        RefreshActions();
        SelectedAction = null;
        ShowEditor = false;
    }

    [RelayCommand]
    private void ToggleEnabled(PromptAction? action)
    {
        if (action is null)
        {
            return;
        }

        if (!action.IsEnabled)
        {
            var hotkeyValidation = _hotkeys.ValidatePromptActionHotkeyCandidate(
                action.HotkeyKey,
                action.Id,
                _prompts.Actions,
                _profiles.Profiles
            );
            if (!hotkeyValidation.IsValid)
            {
                SelectById(action.Id);
                HotkeyValidationMessage = GetHotkeyValidationMessage(hotkeyValidation.Status);
                return;
            }
        }

        if (
            !TryMutate(
                () =>
                {
                    // The row can still hold the previous language's default name until the
                    // posted refresh runs; saving it would mark the name as customized.
                    var current = _prompts.Actions.FirstOrDefault(a => a.Id == action.Id) ?? action;
                    _prompts.UpdateAction(current with { IsEnabled = !action.IsEnabled });
                },
                "toggle a prompt action"
            )
        )
        {
            return;
        }

        RefreshActions();
    }

    private static string GetHotkeyValidationMessage(HotkeyCandidateValidationStatus status)
    {
        return status switch
        {
            HotkeyCandidateValidationStatus.Malformed =>
                Loc.Instance["Prompts.HotkeyMalformed"],
            HotkeyCandidateValidationStatus.ReservedBySystem =>
                Loc.Instance["Shortcuts.HotkeyReservedBySystem"],
            _ => Loc.Instance["Prompts.HotkeyCollision"],
        };
    }

    [RelayCommand]
    private void MoveUp(PromptAction? action)
    {
        if (action is null)
        {
            return;
        }

        var orderedIds = _prompts
            .Actions.OrderBy(prompt => prompt.SortOrder)
            .Select(prompt => prompt.Id)
            .ToList();
        var index = orderedIds.IndexOf(action.Id);
        if (index <= 0)
        {
            return;
        }

        (orderedIds[index], orderedIds[index - 1]) = (orderedIds[index - 1], orderedIds[index]);
        if (!TryMutate(() => _prompts.Reorder(orderedIds), "reorder prompt actions"))
        {
            return;
        }

        RefreshActions();
    }

    [RelayCommand]
    private void MoveDown(PromptAction? action)
    {
        if (action is null)
        {
            return;
        }

        var orderedIds = _prompts
            .Actions.OrderBy(prompt => prompt.SortOrder)
            .Select(prompt => prompt.Id)
            .ToList();
        var index = orderedIds.IndexOf(action.Id);
        if (index < 0 || index >= orderedIds.Count - 1)
        {
            return;
        }

        (orderedIds[index], orderedIds[index + 1]) = (orderedIds[index + 1], orderedIds[index]);
        if (!TryMutate(() => _prompts.Reorder(orderedIds), "reorder prompt actions"))
        {
            return;
        }

        RefreshActions();
    }

    [RelayCommand]
    private void SeedPresets()
    {
        if (!TryMutate(_prompts.SeedPresets, "seed prompt presets"))
        {
            return;
        }

        RefreshActions();
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsCreatingNew = false;
        ShowEditor = false;
        SelectedAction = null;
        ClearEditor();
        NotifyStateChanged();
    }

    private void RefreshActions()
    {
        var selected = SelectedAction;
        var selectedId = selected?.Id ?? _editingActionId;
        var current = _prompts.Actions.OrderBy(action => action.SortOrder).ToArray();
        var replacement = current.FirstOrDefault(action => action.Id == selectedId);
        var preserveDraft = selected is not null && replacement is not null
            && selected with { Name = replacement.Name, DefaultNameKey = replacement.DefaultNameKey } == replacement;

        _isRelabelingSelectedAction = preserveDraft;
        try
        {
            Actions.Clear();
            foreach (var action in current)
                Actions.Add(action);

            if (selectedId is not null && ShowEditor)
            {
                SelectById(selectedId);
                return;
            }

            NotifyStateChanged();
        }
        finally
        {
            _isRelabelingSelectedAction = false;
            if (preserveDraft)
            {
                if (EditName == selected!.Name)
                    EditName = replacement!.Name;
                NotifyStateChanged();
            }
        }
    }

    private bool TryMutate(Action mutation, string operation)
    {
        try
        {
            mutation();
            ErrorText = "";
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PromptsSectionViewModel] Failed to {operation}: {ex}");
            _errorLog?.AddEntry($"Could not {operation}: {ex.Message}", ErrorCategory.Prompt);
            ErrorText = Loc.Instance.GetString("Prompts.SaveFailed", ex.Message);
            RefreshActions();
            return false;
        }
    }

    partial void OnErrorTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasError));
    }

    private void RefreshPluginOptions()
    {
        var selectedActionPlugin = EditTargetActionPluginId;
        RefreshProviderOptions();

        _isRefreshingProviders = true;
        try
        {
            _synthesizedActionPluginOption = null;
            ActionPluginOptions.Clear();
            ActionPluginOptions.Add(
                new ActionPluginOption(null, Loc.Instance["Prompts.InsertTextNormally"])
            );
            foreach (
                var actionPlugin in _pluginManager.ActionPlugins.OrderBy(plugin => plugin.ActionName)
            )
            {
                ActionPluginOptions.Add(
                    new ActionPluginOption(actionPlugin.PluginId, actionPlugin.ActionName)
                );
            }

            RefreshActionPluginOption(selectedActionPlugin);
        }
        finally
        {
            _isRefreshingProviders = false;
        }

        OnPropertyChanged(nameof(SelectedActionPlugin));
    }

    // Rebuilds only the provider pickers, so a provider-setting change never touches the
    // editor's action-plugin selection.
    private void RefreshProviderOptions()
    {
        var selectedProvider = EditProviderOverride;

        _isRefreshingProviders = true;
        try
        {
            // Build the resolved list first to determine whether the "Use default
            // provider" placeholder needs a fallback suffix.
            var resolvedOptions = new List<ProviderOption>();
            ProviderOption? firstAvailableOption = null;
            foreach (var provider in _pluginManager.LlmProviders)
            {
                // Use the provider's selection ID rather than mapping back to a loaded
                // plugin by reference — additional provider roles (e.g. OpenAI-compatible
                // profiles) are not themselves plugin instances, so a ReferenceEquals
                // lookup would skip them. For normal plugins the selection ID is the
                // plugin/manifest ID, so existing selections are unchanged.
                var selectionId = provider.GetLlmSelectionId();
                foreach (var model in provider.SupportedModels)
                {
                    // A provider that is installed but not ready (signed out, no key) stays
                    // listed and labelled — dropping it would silently reset a selection the
                    // user made, and PromptProcessingService now reports it by name instead
                    // of falling through to another provider.
                    var label = $"{provider.ProviderName} / {model.DisplayName}";
                    var option = new ProviderOption(
                        $"plugin:{selectionId}:{model.Id}",
                        provider.IsAvailable
                            ? label
                            : Loc.Instance.GetString("Prompts.ProviderUnavailableFormat", label),
                        !provider.IsAvailable
                    );
                    resolvedOptions.Add(option);
                    if (provider.IsAvailable)
                    {
                        firstAvailableOption ??= option;
                    }
                }
            }

            // Each picker owns its missing selection. Editor-only options must never become
            // global or spoken-command choices.
            _synthesizedProviderOption = null;
            ReplaceProviderOptions(DefaultProviderOptions, resolvedOptions,
                firstAvailableOption is null
                    ? Loc.Instance["Prompts.AutomaticProvider"]
                    : Loc.Instance.GetString("Prompts.AutomaticProviderFormat", firstAvailableOption.Label),
                _settings.Current.DefaultLlmProvider);
            var defaultLabel = DefaultProviderPlaceholderLabel(resolvedOptions, firstAvailableOption);
            ReplaceProviderOptions(SpokenCommandProviderOptions, resolvedOptions, defaultLabel,
                _settings.Current.SpokenCommandLlmProvider);
            ReplaceProviderOptions(AvailableProviders, resolvedOptions, defaultLabel, null);
            if (!string.IsNullOrWhiteSpace(selectedProvider)
                && AvailableProviders.All(option => option.Value != ResolveSelection(selectedProvider)))
            {
                _synthesizedProviderOption = MissingSelectionOption(selectedProvider);
                AvailableProviders.Add(_synthesizedProviderOption);
            }
        }
        finally
        {
            _isRefreshingProviders = false;
        }

        OnPropertyChanged(nameof(SelectedEditProvider));
        OnPropertyChanged(nameof(SelectedDefaultLlmProvider));
        OnPropertyChanged(nameof(SelectedSpokenCommandProvider));
        OnPropertyChanged(nameof(ShowProviderWarning));
    }

    // Keeps a saved selection selectable after the provider behind it disappears, so a refresh
    // never silently rewrites the user's choice.
    private void ReplaceProviderOptions(
        ObservableCollection<ProviderOption> options,
        IReadOnlyList<ProviderOption> resolvedOptions,
        string placeholderLabel,
        string? value)
    {
        options.Clear();
        options.Add(new ProviderOption(null, placeholderLabel));
        foreach (var option in resolvedOptions)
        {
            options.Add(option);
        }
        if (string.IsNullOrWhiteSpace(value)
            || options.Any(option => string.Equals(option.Value, value, StringComparison.Ordinal)))
        {
            return;
        }

        options.Add(MissingSelectionOption(value));
    }

    // A saved override the provider now lists under another ID (an alias or a retired model)
    // shows as that model; the action keeps its saved value, so an open draft is never reloaded.
    private string? ResolveSelection(string? value) =>
        LlmSelectionMigration.Migrate(value, _pluginManager.LlmProviders);

    private ProviderOption MissingSelectionOption(string value)
    {
        if (value.Split(':', 3) is not ["plugin", var selectionId, var modelId] || string.IsNullOrWhiteSpace(modelId))
            return Unavailable(PromptProcessingService.DescribeSelection(value));

        var provider = _pluginManager.LlmProviders.FirstOrDefault(p => p.GetLlmSelectionId() == selectionId);
        if (provider is null)
        {
            var inactive = _pluginManager.FindInactiveLlmProvider(selectionId);
            return inactive is null
                ? Unavailable(PromptProcessingService.DescribeSelection(value))
                : Unavailable($"{inactive.Name} / {modelId}", inactive.Disabled);
        }

        var label = $"{provider.ProviderName} / {modelId}";
        if (!provider.IsAvailable || provider.ModelForUnlistedSelection(modelId) is not { Length: > 0 } used)
            return Unavailable(label);

        var usedName = provider.SupportedModels.FirstOrDefault(m => m.Id == used)?.DisplayName ?? used;
        return new ProviderOption(
            value,
            used == modelId ? label : Loc.Instance.GetString("Prompts.ModelNotListedFormat", label, usedName)
        );

        ProviderOption Unavailable(string name, bool disabled = false) => new(
            value,
            Loc.Instance.GetString(disabled ? "Prompts.ProviderDisabledFormat" : "Prompts.ProviderUnavailableFormat", name),
            true
        );
    }

    private string DefaultProviderPlaceholderLabel(
        IReadOnlyList<ProviderOption> resolvedOptions,
        ProviderOption? firstAvailableOption
    )
    {
        var baseLabel = Loc.Instance["Prompts.UseDefaultProvider"];
        var configured = _settings.Current.DefaultLlmProvider;
        var configuredOption = string.IsNullOrWhiteSpace(configured)
            ? null
            : resolvedOptions.FirstOrDefault(option =>
                string.Equals(option.Value, configured, StringComparison.Ordinal))
                ?? MissingSelectionOption(configured);
        if (configuredOption is not null)
        {
            // A configured default that can't serve the request is named, not hidden — the
            // placeholder is the only place the default provider is shown.
            return configuredOption.IsUnavailable
                ? Loc.Instance.GetString(
                    "Prompts.UseDefaultProviderFallback",
                    baseLabel,
                    configuredOption.Label
                )
                : baseLabel;
        }

        // Mirrors PromptProcessingService.ResolveProvider: first available LLM provider.
        return firstAvailableOption is null
            ? baseLabel
            : Loc.Instance.GetString(
                "Prompts.UseDefaultProviderFallback",
                baseLabel,
                firstAvailableOption.Label
            );
    }

    private void SelectById(string id)
    {
        var match = Actions.FirstOrDefault(action => action.Id == id);
        if (match is not null)
        {
            SelectedAction = match;
        }
        else
        {
            NotifyStateChanged();
        }
    }

    private void ClearEditor()
    {
        HotkeyValidationMessage = null;
        _editingActionId = null;
        EditName = "";
        EditSystemPrompt = "";
        EditIcon = "\u2728";
        EditProviderOverride = null;
        EditTargetActionPluginId = null;
        EditHotkeyKey = null;
        EditIsManualOnly = false;
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(HasSelectedAction));
        OnPropertyChanged(nameof(ActionCount));
        OnPropertyChanged(nameof(EnabledActionCount));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ShowProviderWarning));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(CanEditExistingAction));
        OnPropertyChanged(nameof(SelectedEditProvider));
    }
}

/// <summary>
///     One entry of the provider dropdown. IsUnavailable marks a provider that is listed but
///     cannot serve a request (signed out, missing key, no longer installed).
/// </summary>
public sealed record ProviderOption(string? Value, string Label, bool IsUnavailable = false) : IKeyedChoice
{
    // A collapsed ComboBox announces its selected item through ToString().
    public override string ToString() => Label;
}

public sealed record ActionPluginOption(string? Value, string Label)
{
    public override string ToString() => Label;
}
