using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.Telemetry;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

// ReSharper disable SuspiciousTypeConversion.Global
// ReSharper disable UnusedParameterInPartialMethod

namespace TypeWhisper.Linux.ViewModels.Sections;

public partial class PluginsSectionViewModel : ObservableObject
{
    private static readonly TimeSpan s_defaultPluginBoundaryTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_defaultPluginValidationTimeout = TimeSpan.FromMinutes(10);

    private readonly IDiagnosticsReporter? _diagnostics;
    private readonly IErrorLogService? _errorLog;
    private readonly Dictionary<string, LoadedPlugin> _pluginById = [];
    private readonly TimeSpan _pluginBoundaryTimeout;
    private readonly TimeSpan _pluginValidationTimeout;
    private readonly PluginManager _pluginManager;
    private readonly Action<Action> _postToUi;
    private readonly Dictionary<string, RunningSettingsAction> _runningActions = new(StringComparer.Ordinal);
    // Keyed by instance like _runningActions: a reload must not inherit the old instance's refresh.
    private readonly Dictionary<string, LoadedPlugin> _refreshingModelPlugins = new(StringComparer.Ordinal);

    // These two write their own files while off. Others get their storage on activation and skip the
    // write without an error, and nothing in the plugin interface tells the two apart.
    private static readonly HashSet<string> s_storesSettingsWhileOff = new(StringComparer.Ordinal)
    {
        "com.typewhisper.script",
        "com.typewhisper.webhook",
    };

    // Bumped by every page navigation so an older reveal still waiting for plugins to load
    // does not act after a newer one. UI thread only.
    private int _revealVersion;

    // The plugin a reveal should scroll to; the view may not exist yet, so it takes this on load.
    // An ID, because a queued refresh can replace the row before the view scrolls.
    private string? _revealedPluginId;

    [ObservableProperty]
    private string _headerSummary = "";

    // 0 = Enabled, 1 = Disabled. Drives which plugin list the section shows.
    [ObservableProperty]
    private int _selectedTab;

    [ObservableProperty]
    private string _summary = "";

    public PluginsSectionViewModel(
        PluginManager pluginManager,
        IErrorLogService? errorLog = null,
        IDiagnosticsReporter? diagnostics = null
    )
        : this(pluginManager, errorLog, s_defaultPluginBoundaryTimeout, diagnostics: diagnostics)
    {
    }

    internal PluginsSectionViewModel(
        PluginManager pluginManager,
        IErrorLogService? errorLog,
        TimeSpan pluginBoundaryTimeout,
        TimeSpan? pluginValidationTimeout = null,
        Action<Action>? postToUi = null,
        IDiagnosticsReporter? diagnostics = null
    )
    {
        _pluginManager = pluginManager;
        _errorLog = errorLog;
        _diagnostics = diagnostics;
        _postToUi = postToUi ?? (action => Dispatcher.UIThread.Post(action));
        _pluginBoundaryTimeout = pluginBoundaryTimeout;
        if (_pluginBoundaryTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pluginBoundaryTimeout),
                "The plugin boundary timeout must be greater than zero."
            );
        }

        _pluginValidationTimeout = pluginValidationTimeout ?? s_defaultPluginValidationTimeout;
        if (_pluginValidationTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pluginValidationTimeout),
                "The plugin validation timeout must be greater than zero."
            );
        }

        _pluginManager.PluginStateChanged += (_, _) => _postToUi(Refresh);
        // Cards, the summary and plugin settings come from catalogs; a card with unsaved edits
        // is kept as is so its draft survives.
        Loc.Instance.LanguageChanged += (_, _) => _postToUi(RefreshForLanguage);
        RebuildPluginRows(PluginListRefreshKind.Initial);
    }

    /// <summary>A row was revealed by <c>--page plugin:&lt;id&gt;</c>; see <see cref="TakeRevealedPlugin" />.</summary>
    public event Action? PluginRevealed;

    public ObservableCollection<PluginCategoryGroup> EnabledGroups { get; } = [];
    public ObservableCollection<PluginCategoryGroup> DisabledGroups { get; } = [];
    public ObservableCollection<PluginFailureRow> LoadFailures { get; } = [];
    public bool HasLoadFailures => LoadFailures.Count > 0;

    public bool IsEnabledTabSelected => SelectedTab == 0;
    public bool IsDisabledTabSelected => SelectedTab == 1;

    public int EnabledCount => DistinctRows(EnabledGroups).Count();
    public int DisabledCount => DistinctRows(DisabledGroups).Count();
    public bool HasEnabledPlugins => EnabledCount > 0;
    public bool HasDisabledPlugins => DisabledCount > 0;

    public string EnabledTabLabel => Loc.Instance.GetString("Plugins.TabEnabled", EnabledCount);
    public string DisabledTabLabel => Loc.Instance.GetString("Plugins.TabDisabled", DisabledCount);

    // Rows live in whichever partition their IsEnabled state lands them in; several
    // operations (expand preservation, single-expand enforcement) need to see both.
    private IEnumerable<PluginRow> AllRows => DistinctRows(EnabledGroups.Concat(DisabledGroups));

    private static IEnumerable<PluginRow> DistinctRows(IEnumerable<PluginCategoryGroup> groups) =>
        groups.SelectMany(group => group.Plugins).DistinctBy(plugin => plugin.Id);

    /// <summary>
    ///     Re-polls providers so newly pulled models appear when a model dropdown opens, without
    ///     requiring "Validate". Debounce/guard live in <see cref="PluginManager" />.
    /// </summary>
    public Task RefreshProviderModelsAsync()
    {
        return _pluginManager.RefreshProviderModelsAsync();
    }

    private void Refresh()
    {
        RebuildPluginRows(PluginListRefreshKind.Ambient, keepStatus: true);
    }

    // A status line written in the previous language is replaced by the new language's default.
    private void RefreshForLanguage()
    {
        RebuildPluginRows(PluginListRefreshKind.Ambient, keepStatus: false);
    }

    private void RebuildPluginRows(PluginListRefreshKind refreshKind, bool keepStatus = false)
    {
        // Preserve expanded state across rebuilds so the user doesn't lose their open settings panel.
        var existingRows = AllRows.ToDictionary(plugin => plugin.Id, StringComparer.Ordinal);
        var expandedPluginId = existingRows.Values.FirstOrDefault(plugin => plugin.IsExpanded)?.Id;

        EnabledGroups.Clear();
        DisabledGroups.Clear();
        _pluginById.Clear();

        var plugins = new List<PluginRow>();
        foreach (var plugin in _pluginManager.AllPlugins)
        {
            _pluginById[plugin.Manifest.Id] = plugin;

            if (
                refreshKind == PluginListRefreshKind.Ambient
                && existingRows.TryGetValue(plugin.Manifest.Id, out var existingRow)
                && (existingRow.IsToggling || existingRow.HasUnsavedSettings || IsRefreshingModels(plugin.Manifest.Id, plugin))
                && ReferenceEquals(existingRow.LoadedPlugin, plugin)
            )
            {
                SetEnabledState(existingRow, _pluginManager.IsEnabled(plugin.Manifest.Id));
                if (!keepStatus)
                {
                    // The draft keeps its values; only the text around them follows the new language.
                    RelabelDraftRow(existingRow, plugin);
                    existingRow.Status = IsRefreshingModels(plugin.Manifest.Id, plugin)
                        ? Loc.Instance["Plugins.RefreshingModels"]
                        : DefaultSettingsStatus(existingRow);
                }

                plugins.Add(existingRow);
                continue;
            }

            try
            {
                var (name, description) = PluginLocalization.GetManifestText(plugin);
                var hasExpandableSettings = false;
                var settingsDefinitionFailed = false;

                if (plugin.Instance is IPluginSettingsProvider settingsProvider)
                {
                    var definitions = TryInvokePluginBoundary(
                        plugin,
                        new PluginOperation("read setting definitions"),
                        () => settingsProvider.GetSettingDefinitions().ToList()
                    );
                    if (definitions.IsSuccess)
                    {
                        hasExpandableSettings = definitions.Value!.Count > 0;
                    }
                    else
                    {
                        settingsDefinitionFailed = true;
                    }
                }

                if (
                    plugin.Instance
                    is IPluginCollectionSettingsProvider collectionSettingsProvider
                )
                {
                    var definitions = TryInvokePluginBoundary(
                        plugin,
                        new PluginOperation("read collection definitions"),
                        () => collectionSettingsProvider.GetCollectionDefinitions().ToList()
                    );
                    if (definitions.IsSuccess)
                    {
                        hasExpandableSettings |= definitions.Value!.Count > 0;
                    }
                    else
                    {
                        settingsDefinitionFailed = true;
                    }
                }

                hasExpandableSettings |= plugin.Instance is IPluginSettingsActions;

                var row = new PluginRow(
                    this,
                    plugin.Manifest.Id,
                    name,
                    plugin.Manifest.Version,
                    description,
                    plugin.Metadata,
                    hasExpandableSettings || settingsDefinitionFailed,
                    _pluginManager.IsEnabled(plugin.Manifest.Id)
                ) { LoadedPlugin = plugin };

                if (settingsDefinitionFailed)
                {
                    MarkSettingsLoadFailed(row);
                }
                // Validation can change capabilities; the rebuild that follows must keep its result.
                else if (
                    keepStatus
                    && existingRows.TryGetValue(plugin.Manifest.Id, out var previousRow)
                    && ReferenceEquals(previousRow.LoadedPlugin, plugin)
                    && !string.IsNullOrEmpty(previousRow.Status)
                    && !ShowsSettingsLoadFailure(previousRow)
                )
                {
                    // Empty lets the settings load write the default once the plugin is on again.
                    row.Status = row.IsEnabled && previousRow.StatusFailedWhileOff ? string.Empty : previousRow.Status;
                    row.StatusFailedWhileOff = !row.IsEnabled && previousRow.StatusFailedWhileOff;
                    if (previousRow.IsSaveRefused && row.CanStoreSettings)
                        row.ShowSaveRefusal(previousRow.Status);
                }

                plugins.Add(row);
            }
            catch (Exception ex)
            {
                ReportPluginBoundaryFailure(plugin, new PluginOperation("build settings card"), ex);
                var row = new PluginRow(
                    this,
                    plugin.Manifest.Id,
                    plugin.Manifest.Name,
                    plugin.Manifest.Version,
                    plugin.Manifest.Description ?? "",
                    plugin.Metadata,
                    plugin.Instance is IPluginSettingsProvider
                        or IPluginCollectionSettingsProvider
                        or IPluginSettingsActions,
                    _pluginManager.IsEnabled(plugin.Manifest.Id)
                ) { LoadedPlugin = plugin };
                MarkSettingsLoadFailed(row);
                plugins.Add(row);
            }
        }

        // Settings status belongs to the expander. Toggle feedback also belongs to
        // collapsed cards and survives refresh only for this plugin instance and state.
        foreach (var row in plugins)
        {
            if (existingRows.TryGetValue(row.Id, out var previous) && previous.ToggleMessageKey is { } key
                && ReferenceEquals(previous.LoadedPlugin, row.LoadedPlugin) && previous.IsEnabled == row.IsEnabled)
                row.SetToggleFeedback(key, previous.IsToggling);
        }

        // A kept row with unsaved edits can still belong to a plugin that was just disabled.
        foreach (var stale in existingRows.Values.Where(existing => !plugins.Contains(existing) || !existing.IsEnabled))
        {
            stale.CancelItemTests();
        }

        plugins = plugins
            .OrderBy(p => p.CategorySortOrder)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Partition by enabled state so each tab shows only what belongs there. The
        // list is already ordered by category sort order, so GroupBy yields categories
        // in that order within each partition.
        BuildGroups(EnabledGroups, plugins.Where(p => p.IsEnabled));
        BuildGroups(DisabledGroups, plugins.Where(p => !p.IsEnabled));
        foreach (var row in plugins)
        {
            ApplyRunningState(row.Id, row.LoadedPlugin!);
        }

        LoadFailures.Clear();
        foreach (var failure in _pluginManager.LoadFailures)
        {
            LoadFailures.Add(
                new PluginFailureRow(Path.GetFileName(failure.PluginDirectory), failure.Message)
            );
        }

        OnPropertyChanged(nameof(HasLoadFailures));
        OnPropertyChanged(nameof(ToggleSaveWarning));

        Summary = Loc.Instance.GetString("Plugins.SummaryLoaded", plugins.Count);
        if (LoadFailures.Count > 0)
        {
            Summary += Loc.Instance.GetString("Plugins.SummaryFailed", LoadFailures.Count);
        }

        var enabledCount = plugins.Count(p => p.IsEnabled);
        HeaderSummary = Loc.Instance.GetString("Plugins.HeaderSummary", plugins.Count, enabledCount);

        // An action must not keep running against a plugin that was disabled or replaced.
        foreach (var (pluginId, running) in _runningActions)
        {
            if (
                !_pluginById.TryGetValue(pluginId, out var current)
                || !ReferenceEquals(current, running.Plugin)
                || !_pluginManager.IsEnabled(pluginId)
            )
            {
                running.Cts.Cancel();
            }
        }

        OnPropertyChanged(nameof(EnabledCount));
        OnPropertyChanged(nameof(DisabledCount));
        OnPropertyChanged(nameof(HasEnabledPlugins));
        OnPropertyChanged(nameof(HasDisabledPlugins));
        OnPropertyChanged(nameof(EnabledTabLabel));
        OnPropertyChanged(nameof(DisabledTabLabel));

        if (expandedPluginId is null)
        {
            return;
        }

        var expandedPlugin = AllRows.FirstOrDefault(plugin => plugin.Id == expandedPluginId);
        if (expandedPlugin is null)
        {
            return;
        }

        expandedPlugin.IsExpanded = true;
        // The explicit refresh reloads once on completion. Ambient notifications must
        // not start overlapping loads or replace controls while the user edits them.
        if (expandedPlugin.IsToggling || IsRefreshingModels(expandedPlugin.Id, expandedPlugin.LoadedPlugin))
            return;
        BeginObservedSettingsLoad(
            expandedPlugin,
            refreshKind == PluginListRefreshKind.Ambient
                ? SettingsReloadKind.PreserveDraft
                : SettingsReloadKind.ResetBaseline,
            preserveStatus: keepStatus && !string.IsNullOrEmpty(expandedPlugin.Status)
        );
    }

    // A plugin appears under every category it declares, so the same row instance can sit
    // in several groups of one partition.
    private static void BuildGroups(
        ObservableCollection<PluginCategoryGroup> target,
        IEnumerable<PluginRow> rows
    )
    {
        var categoryMemberships = rows
            .SelectMany(plugin =>
                plugin.Categories.Select(category =>
                    new
                    {
                        Plugin = plugin,
                        Category = PluginCategories.Resolve(category),
                    }
                )
            )
            .OrderBy(item => item.Category.SortOrder)
            .ThenBy(item => item.Plugin.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var group in categoryMemberships.GroupBy(item => item.Category.Key))
        {
            var categoryPlugins = group.Select(item => item.Plugin).ToList();
            var categoryLabel = group.First().Category.DisplayName;
            target.Add(new PluginCategoryGroup(categoryLabel, categoryPlugins));
        }
    }

    /// <summary>
    ///     Waits for <paramref name="pluginsReady" />, then switches to the tab holding
    ///     <paramref name="pluginId" /> and opens its settings. A plugin not found by then gets
    ///     one more look once <paramref name="pluginsSettled" /> completes, since first-run
    ///     installs land after the installed plugins have loaded.
    /// </summary>
    internal async Task<PluginRevealResult> RevealPluginAsync(
        string pluginId,
        Task pluginsReady,
        Task pluginsSettled
    )
    {
        var version = ++_revealVersion;
        await pluginsReady;
        if (version != _revealVersion)
        {
            return PluginRevealResult.Superseded;
        }

        var row = FindRowAfterRefresh(pluginId);
        if (row is null && !pluginsSettled.IsCompleted)
        {
            await pluginsSettled;
            if (version != _revealVersion)
            {
                return PluginRevealResult.Superseded;
            }

            row = FindRowAfterRefresh(pluginId);
        }

        if (row is null)
        {
            return PluginRevealResult.NotInstalled;
        }

        SelectedTab = row.IsEnabled ? 0 : 1;
        var expand = row is { HasExpandableSettings: true, IsExpanded: false }
            ? ToggleExpandedAsync(row)
            : Task.CompletedTask;
        _revealedPluginId = row.Id;
        PluginRevealed?.Invoke();
        await expand;
        return PluginRevealResult.Revealed;
    }

    /// <summary>
    ///     Re-reads the open settings when the page is shown again, since other pages change values
    ///     such as the default model. Unsaved edits are kept.
    /// </summary>
    internal void RefreshExpandedSettings()
    {
        var row = AllRows.FirstOrDefault(plugin => plugin.IsExpanded);
        if (row is null || row.IsToggling || IsRefreshingModels(row.Id, row.LoadedPlugin))
        {
            return;
        }

        BeginObservedSettingsLoad(
            row,
            SettingsReloadKind.PreserveDraft,
            preserveStatus: !string.IsNullOrEmpty(row.Status) && !ShowsSettingsLoadFailure(row)
        );
    }

    // A failed load clears the fields and is retried; a failed validation is kept.
    private static bool ShowsSettingsLoadFailure(PluginRow row) =>
        !row.CanValidateSettings && row.Status == Loc.Instance["Plugins.UnableToLoadSettings"];

    /// <summary>Drops a pending reveal because the user was sent to another page.</summary>
    internal void CancelPendingReveal()
    {
        _revealVersion++;
        _revealedPluginId = null;
    }

    /// <summary>Returns the row to scroll into view once, then forgets it.</summary>
    public PluginRow? TakeRevealedPlugin()
    {
        var pluginId = _revealedPluginId;
        _revealedPluginId = null;
        return pluginId is null ? null : FindRow(pluginId);
    }

    private PluginRow? FindRow(string pluginId) =>
        AllRows.FirstOrDefault(row => string.Equals(row.Id, pluginId, StringComparison.Ordinal));

    private PluginRow? FindRowAfterRefresh(string pluginId)
    {
        var row = FindRow(pluginId);
        if (row is not null)
        {
            return row;
        }

        // A plugin-state refresh may still be queued behind this continuation.
        RebuildPluginRows(PluginListRefreshKind.Ambient, keepStatus: true);
        return FindRow(pluginId);
    }

    [RelayCommand]
    private void SetTab(object? tab)
    {
        SelectedTab = tab switch
        {
            int intValue => intValue,
            string stringValue when int.TryParse(stringValue, out var parsed) => parsed,
            // Leave the current tab unchanged for any other value; the
            // [ObservableProperty] setter's equality guard makes this a no-op.
            _ => SelectedTab,
        };
    }

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsEnabledTabSelected));
        OnPropertyChanged(nameof(IsDisabledTabSelected));
        OnPropertyChanged(nameof(ToggleSaveWarning));
    }

    private const string UnsavedToggleKey = "Plugins.ToggleNotSaved";

    // A successful lifecycle change moves the card to the opposite tab. Show
    // its warning here while that card is hidden, including after a refresh.
    public string? ToggleSaveWarning
    {
        get
        {
            var hidden = IsEnabledTabSelected ? DisabledGroups : EnabledGroups;
            var names = string.Join(" · ", DistinctRows(hidden)
                .Where(row => row.ToggleMessageKey == UnsavedToggleKey)
                .Select(row => row.Name));
            return names.Length == 0 ? null : names + Environment.NewLine + Loc.Instance[UnsavedToggleKey];
        }
    }

    private static bool CanToggle(PluginRow? row) => row is { IsToggling: false };

    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanToggle))]
    private async Task ToggleEnabled(PluginRow row)
    {
        if (!CanToggle(row) || !ReferenceEquals(row, FindRow(row.Id))
            || !ReferenceEquals(row.LoadedPlugin, _pluginManager.GetPlugin(row.Id)))
            return;

        var enable = !row.IsEnabled;
        if (_pluginManager.IsEnabled(row.Id) == enable)
        {
            Refresh();
            return;
        }

        var busy = !enable ? "Plugins.Disabling"
            : row.Id == PluginManager.CtcPluginId ? "Plugins.EnablingCtc" : "Plugins.Enabling";
        row.SetToggleFeedback(busy, true);
        ToggleEnabledCommand.NotifyCanExecuteChanged();
        var result = PluginToggleResult.Failed;
        try
        {
            result = await (enable
                ? _pluginManager.EnablePluginAsync(row.Id)
                : _pluginManager.DisablePluginAsync(row.Id));
        }
        catch (Exception ex)
        {
            // Unexpected host failures must not escape an async UI command.
            Trace.WriteLine($"[Plugins] Toggle of {row.Id} failed ({ex.GetType().Name}).");
        }
        finally
        {
            var actual = _pluginManager.IsEnabled(row.Id);
            SetEnabledState(row, actual);
            row.SetToggleFeedback(ToggleMessageKey(result, enable, actual), false);
            ToggleEnabledCommand.NotifyCanExecuteChanged();
            // The manager can announce a move before this continuation. An
            // ambient refresh retained the busy row, so reload its capabilities now.
            if (ReferenceEquals(row, FindRow(row.Id)) && (actual == enable || row.IsExpanded))
                Refresh();
        }
    }

    private static string? ToggleMessageKey(PluginToggleResult result, bool enable, bool actual)
    {
        if (actual == enable)
            return result == PluginToggleResult.NotSaved ? UnsavedToggleKey : null;
        // Switched again elsewhere, such as in the setup wizard.
        if (result is PluginToggleResult.Success or PluginToggleResult.NotSaved or PluginToggleResult.Superseded)
            return null;
        if (!enable)
            return "Plugins.DisableFailed";

        return result switch
        {
            PluginToggleResult.Timeout => "Plugins.EnableTimedOut",
            PluginToggleResult.Network => "Plugins.EnableNetworkFailed",
            PluginToggleResult.FileAccess => "Plugins.EnableFileFailed",
            _ => "Plugins.EnableFailed",
        };
    }

    [RelayCommand]
    private async Task ToggleExpandedAsync(PluginRow row)
    {
        if (row.IsToggling)
            return;
        if (row.IsExpanded)
        {
            row.IsExpanded = false;
            return;
        }

        foreach (var other in AllRows.Where(p => p != row))
        {
            other.IsExpanded = false;
        }

        row.IsExpanded = true;
        // Edits made during an in-flight model refresh survive until its completion reload.
        await LoadPluginSettingsAsync(
            row,
            IsRefreshingModels(row.Id, row.LoadedPlugin)
                ? SettingsReloadKind.PreserveDraft
                : SettingsReloadKind.ResetBaseline
        );
    }

    internal static bool StoresSettingsWhileOff(string pluginId) => s_storesSettingsWhileOff.Contains(pluginId);

    private bool CanStoreSettings(string pluginId) =>
        _pluginManager.IsEnabled(pluginId) || StoresSettingsWhileOff(pluginId);

    [RelayCommand]
    private async Task SaveSettingsAsync(PluginRow row)
    {
        if (!_pluginById.TryGetValue(row.Id, out var loaded) || !CanStoreSettings(row.Id))
        {
            return;
        }

        var catalogNotices = new List<string>();
        await TrySubmitSettingsAsync(row, loaded, catalogNotices, onStored: () =>
        {
            row.Status = catalogNotices.Count == 0
                ? Loc.Instance["Plugins.SettingsSaved"]
                : string.Join(Environment.NewLine, catalogNotices);
            return ReloadCurrentVisibleRowAsync(row, loaded, true);
        });
    }

    private async Task<bool> TrySubmitSettingsAsync(
        PluginRow row,
        LoadedPlugin loaded,
        List<string>? catalogNotices = null,
        Func<bool>? includeCollections = null,
        Func<Task>? onStored = null
    )
    {
        // Save, Validate and Refresh can overlap. Each must see the item IDs the previous one stored,
        // and not capture a row that the previous one's reload is still filling.
        await row.SettingsSubmission.WaitAsync();
        try
        {
            if (!CanStoreSettings(row.Id)
                || !await SubmitSettingsAsync(row, loaded, catalogNotices, includeCollections?.Invoke() ?? true))
            {
                return false;
            }

            if (onStored is not null)
            {
                await onStored();
            }

            return true;
        }
        finally
        {
            row.SettingsSubmission.Release();
        }
    }

    private async Task<bool> SubmitSettingsAsync(
        PluginRow row,
        LoadedPlugin loaded,
        List<string>? catalogNotices,
        bool includeCollections
    )
    {
        // Take both payloads before the first await. A later keystroke belongs
        // to the next submission, even if the current one is still saving.
        var submitted = row.CaptureSettingsDraft();
        var fields = FlatFieldValues(row).ToList();
        var collections = row.Collections.Select((collection, index) => new SubmittedCollection(
            index,
            collection,
            collection.Items.ToList(),
            collection.Items.Select(item => item.ToDraft()).ToList()
        )).ToList();
        foreach (var field in row.SettingFields.Concat(row.Collections.SelectMany(collection => collection.Items).SelectMany(item => item.Fields)))
        {
            field.MarkSubmitted();
        }

        if (loaded.Instance is IPluginSettingsProvider provider
            && !await TrySaveFlatSettingsAsync(row, loaded, provider, fields, submitted))
            return false;

        // Switched off during the save, so some values may not be stored.
        if (!CanStoreSettings(row.Id))
            return false;

        row.SetFlatSettingsBaseline(submitted);
        if (includeCollections
            && loaded.Instance is IPluginCollectionSettingsProvider collectionProvider
            && !await TrySaveCollectionSettingsAsync(row, loaded, collectionProvider, collections, submitted, catalogNotices))
        {
            return false;
        }

        // Only now: a refused collection keeps the whole draft as typed.
        await ShowStoredFlatSettingsAsync(row, loaded, submitted);
        return CanStoreSettings(row.Id);
    }

    private async Task<bool> TrySaveCollectionSettingsAsync(
        PluginRow row,
        LoadedPlugin loaded,
        IPluginCollectionSettingsProvider collectionProvider,
        IEnumerable<SubmittedCollection> collections,
        PluginRow.PluginSettingsDraftEntry[] submitted,
        List<string>? catalogNotices = null
    )
    {
        var stored = new List<SubmittedCollection>();
        foreach (var collection in collections)
        {
            var key = collection.Row.Key;
            var setResult = await TryInvokePluginBoundaryAsync(
                loaded,
                new PluginOperation("save collection", key),
                ct => collectionProvider.SetItemsAsync(key, collection.Items, ct)
            );
            if (!setResult.IsSuccess || setResult.Value is null)
            {
                if (setResult.IsSuccess)
                {
                    ReportPluginBoundaryFailure(
                        loaded,
                        new PluginOperation("save collection", key),
                        new InvalidOperationException(
                            "The plugin returned no collection validation result."
                        )
                    );
                }

                ShowSettingsFailure(row, loaded, Loc.Instance["Plugins.SettingsSaveFailed"]);
                // A save that threw or timed out may still have stored the items.
                stored.Add(collection);
                await AdoptStoredValuesAsync();
                await ReloadCurrentVisibleRowAsync(row, loaded, true);
                return false;
            }

            if (setResult.Value.IsSuccess)
            {
                await AdoptStoredCollectionAsync(row, loaded, collectionProvider, collection, submitted);
                stored.Add(collection);
                // A persisted endpoint can still fail to load its models. Keep the
                // provider's explanation while adopting the newly saved baseline.
                if (collectionProvider is IModelCatalogProvider && !string.IsNullOrWhiteSpace(setResult.Value.Message))
                    catalogNotices?.Add(setResult.Value.Message);
                continue;
            }

            // A refresh may replace the row while the plugin validates the submitted draft.
            var visible = AllRows.FirstOrDefault(candidate => ReferenceEquals(candidate.LoadedPlugin, loaded));
            if (visible is not null && CanStoreSettings(row.Id))
                await visible.ObservedSettingsLoad;
            var unedited = visible is not null && AllRows.Contains(visible)
                && Pending(submitted).SequenceEqual(Pending(visible.CaptureSettingsDraft()));

            // Before the message, which a change to the rows would replace.
            await AdoptStoredValuesAsync();
            // Switched off meanwhile: the values can no longer be corrected, so show it like other failures.
            if (!CanStoreSettings(row.Id))
                ShowSettingsFailure(row, loaded, setResult.Value.Message);
            else if (unedited)
                visible!.ShowSaveRefusal(setResult.Value.Message);
            return false;
        }

        return true;

        // Saving a collection already gave its rows their stored IDs and secrets.
        IEnumerable<PluginRow.PluginSettingsDraftEntry> Pending(PluginRow.PluginSettingsDraftEntry[] draft) =>
            draft.Where(entry => stored.All(collection => collection.Index != entry.CollectionIndex));

        // The draft can stay after a failure, so the baseline takes the values as the plugin stored them.
        async Task AdoptStoredValuesAsync()
        {
            foreach (var collection in stored)
            {
                await AdoptStoredCollectionAsync(row, loaded, collectionProvider, collection, null);
            }

            // The flat values were stored before the collections.
            if (loaded.Instance is IPluginSettingsProvider provider)
            {
                var flatCount = submitted.Count(entry => entry.Kind == PluginRow.PluginSettingsDraftEntryKind.FlatField);
                await AdoptStoredFlatSettingsAsync(row, loaded, provider, submitted, flatCount);
            }
        }
    }

    /// <summary>
    ///     Gives the saved items the IDs the plugin stored them under and moves the collection's
    ///     baseline to what was stored. <paramref name="submitted" /> is null when the save failed.
    ///     Edits made meanwhile stay in the row.
    /// </summary>
    private async Task AdoptStoredCollectionAsync(
        PluginRow row,
        LoadedPlugin loaded,
        IPluginCollectionSettingsProvider provider,
        SubmittedCollection collection,
        PluginRow.PluginSettingsDraftEntry[]? submitted
    )
    {
        var stored = await TryInvokePluginBoundaryAsync(
            loaded,
            new PluginOperation("read collection", collection.Row.Key),
            async ct =>
                (await provider.GetItemsAsync(collection.Row.Key, ct).ConfigureAwait(false))
                    .Select(item => (Item: item, HasId: !string.IsNullOrEmpty(item.Values.GetValueOrDefault("__id"))))
                    .ToList()
        );
        List<PluginCollectionItemRow> unseen = [];
        List<PluginCollectionItemRow> storedRows = [];
        if (stored.IsSuccess)
        {
            storedRows = stored.Value!.Select(entry => collection.Row.CreateItemRow(entry.Item)).ToList();
            var storedIds = storedRows.Select(item => item.HiddenId).ToHashSet(StringComparer.Ordinal);
            var submittedIds = collection.Items.Select(item => item.Values["__id"] ?? string.Empty).ToList();
            var knownIds = row.BaselineItemIds(collection.Index);
            knownIds.UnionWith(submittedIds);

            // Collections are ordered, so a replaced ID is found at its item's position.
            for (var i = 0; i < submittedIds.Count && storedRows.Count >= submittedIds.Count; i++)
            {
                if (
                    !storedIds.Contains(submittedIds[i])
                    // After a failed save the item there may be someone else's.
                    && (submitted is not null || collection.Rows[i].WasStoredAs(collection.Items[i], stored.Value![i].Item))
                    && knownIds.Add(storedRows[i].HiddenId)
                )
                {
                    collection.Rows[i].HiddenId = storedRows[i].HiddenId;
                }
            }

            // Items stored outside the editor must be shown, or the next save would delete them.
            unseen = storedRows
                .Where((item, index) => stored.Value![index].HasId && knownIds.Add(item.HiddenId))
                .ToList();
            foreach (var item in unseen)
            {
                collection.Row.AddItemRow(item);
            }

            if (submitted is not null)
            {
                submitted = ShowStoredValues(collection, storedRows, submitted);
            }
        }

        for (var i = 0; i < collection.Rows.Count; i++)
        {
            collection.Rows[i].TieUnconfirmedSecrets(collection.Items[i]);
        }

        if (!CanStoreSettings(row.Id))
        {
            return;
        }

        if (submitted is not null)
        {
            row.SetCollectionBaseline(collection.Index,
            [
                .. submitted
                    .Where(entry => entry.CollectionIndex == collection.Index)
                    .Select(entry => entry is { Kind: PluginRow.PluginSettingsDraftEntryKind.CollectionField, Key: "__id" }
                        ? entry with { Value = collection.Rows[entry.ItemIndex].HiddenId }
                        : entry),
                .. PluginRow.CaptureItems(collection.Index, unseen, collection.Rows.Count),
            ]);
        }
        else if (stored.IsSuccess)
        {
            row.SetCollectionBaseline(collection.Index,
            [
                PluginRow.CaptureCollection(collection.Index, collection.Row),
                .. PluginRow.CaptureItems(collection.Index, storedRows),
            ]);
        }
    }

    /// <summary>
    ///     Shows the saved items as a reload would and returns their baseline. Saved secrets are then not
    ///     sent again, for example to a server address changed meanwhile. A field edited since stays pending.
    /// </summary>
    private static PluginRow.PluginSettingsDraftEntry[] ShowStoredValues(
        SubmittedCollection collection,
        List<PluginCollectionItemRow> storedRows,
        PluginRow.PluginSettingsDraftEntry[] submitted
    ) =>
        submitted.Select(entry =>
        {
            if (entry.Kind != PluginRow.PluginSettingsDraftEntryKind.CollectionField || entry.CollectionIndex != collection.Index)
            {
                return entry;
            }

            var item = collection.Rows[entry.ItemIndex];
            var stored = storedRows.FirstOrDefault(candidate => candidate.HiddenId == item.HiddenId);
            if (stored is null)
            {
                return entry;
            }

            var storedField = stored.Fields[entry.FieldIndex];
            item.Fields[entry.FieldIndex].ShowStoredValue(entry, storedField.Value);
            return entry with { Value = storedField.Value, SelectedOption = storedField.SelectedOption, SecretModified = false };
        }).ToArray();

    [RelayCommand]
    private async Task ValidateSettingsAsync(PluginRow row)
    {
        if (!_pluginById.TryGetValue(row.Id, out var loaded) || !CanStoreSettings(row.Id))
        {
            return;
        }

        if (loaded.Instance is not IPluginSettingsProvider provider)
        {
            return;
        }

        // Catalog validation checks the edited profiles too. Keep unrelated
        // plugins' collection drafts untouched by their flat-field validation.
        if (!await TrySubmitSettingsAsync(row, loaded,
            includeCollections: () => provider is IModelCatalogProvider && row.HasUnsavedSettings))
        {
            return;
        }

        var validation = await TryInvokePluginBoundaryAsync(
            loaded,
            new PluginOperation("validate settings"),
            provider.ValidateAsync,
            _pluginValidationTimeout
        );
        if (!validation.IsSuccess)
        {
            ShowSettingsFailure(row, loaded, Loc.Instance["Plugins.UnableToLoadSettings"]);
            return;
        }

        if (validation.Value is { IsSuccess: false } rejected)
        {
            ShowSettingsFailure(row, loaded, rejected.Message);
        }
        else
        {
            row.Status = validation.Value?.Message ?? Loc.Instance["Plugins.NoValidationAvailable"];
        }

        await ReloadCurrentVisibleRowAsync(row, loaded, true);
    }

    // A refresh during the operation may have replaced the row, so the visible one gets the message too.
    private void ShowSettingsFailure(PluginRow row, LoadedPlugin loaded, string message, bool besideSave = false)
    {
        var currentRow = AllRows.FirstOrDefault(candidate => ReferenceEquals(candidate.LoadedPlugin, loaded));
        foreach (var target in new[] { row, currentRow ?? row })
        {
            // Once the plugin is off the values can't be corrected, so it shows like other failures.
            if (besideSave && CanStoreSettings(row.Id))
            {
                target.ShowSaveRefusal(message);
                continue;
            }

            target.Status = message;
            target.StatusFailedWhileOff = !CanStoreSettings(row.Id);
        }
    }

    // Concurrent so one plugin's refresh does not disable the button on the other rows.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshModelCatalogAsync(PluginRow row)
    {
        if (!_pluginById.TryGetValue(row.Id, out var loaded)
            || loaded.Instance is not IModelCatalogProvider provider
            || !_pluginManager.IsEnabled(row.Id)
            || !row.CanRefreshModels
            || IsRefreshingModels(row.Id, loaded))
        {
            return;
        }

        // Claimed before the first await so a second click during the save cannot start another.
        _refreshingModelPlugins[row.Id] = loaded;
        row.IsRefreshingModels = true;
        try
        {
            if (row.HasUnsavedSettings && !await TrySubmitSettingsAsync(row, loaded))
                return;

            // The saves awaited; the plugin may have been disabled or replaced meanwhile.
            if (
                !_pluginManager.IsEnabled(row.Id)
                || !_pluginManager.AllPlugins.Any(plugin => ReferenceEquals(plugin, loaded))
            )
            {
                return;
            }

            row.Status = Loc.Instance["Plugins.RefreshingModels"];
            var result = await TryInvokePluginBoundaryAsync(
                loaded,
                new PluginOperation("refresh model catalog"),
                async ct =>
                {
                    await provider.RefreshModelCatalogAsync(ct);
                    return true;
                },
                TimeSpan.FromSeconds(30)
            );
            var status = result.IsSuccess
                ? Loc.Instance["Plugins.ModelsRefreshed"]
                : Loc.Instance["Plugins.ModelRefreshFailed"];
            row.Status = status;

            var currentRow = AllRows.FirstOrDefault(candidate => ReferenceEquals(candidate.LoadedPlugin, loaded));
            if (currentRow is { HasUnsavedSettings: true })
            {
                currentRow.Status = row.Status;
                return;
            }

            await ReloadCurrentVisibleRowAsync(row, loaded, true);
            var refreshedRow = AllRows.FirstOrDefault(candidate => ReferenceEquals(candidate.LoadedPlugin, loaded));
            refreshedRow?.Status = status;
        }
        finally
        {
            if (ReferenceEquals(_refreshingModelPlugins.GetValueOrDefault(row.Id), loaded))
            {
                _refreshingModelPlugins.Remove(row.Id);
            }

            row.IsRefreshingModels = false;
            ApplyRunningState(row.Id, loaded);
        }
    }

    private bool IsRefreshingModels(string pluginId, LoadedPlugin? loaded) =>
        loaded is not null
        && ReferenceEquals(_refreshingModelPlugins.GetValueOrDefault(pluginId), loaded);

    // Concurrent so one plugin's long download does not block another plugin's actions.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RunSettingsActionAsync(PluginSettingsActionRow action)
    {
        if (action.ConfirmationMessage is null)
        {
            return ExecuteSettingsActionAsync(action);
        }

        // Only the confirmation's own button runs a confirmable action, so a double click cannot.
        if (action.CanRun)
        {
            action.Owner.PendingAction = action;
        }

        return Task.CompletedTask;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ConfirmSettingsActionAsync(PluginRow row)
    {
        var action = row.PendingAction;
        row.PendingAction = null;
        return action is null ? Task.CompletedTask : ExecuteSettingsActionAsync(action);
    }

    private async Task ExecuteSettingsActionAsync(PluginSettingsActionRow action)
    {
        var row = action.Owner;
        if (
            !_pluginById.TryGetValue(row.Id, out var loaded)
            || loaded.Instance is not IPluginSettingsActions provider
            || !_pluginManager.IsEnabled(row.Id)
            || _runningActions.ContainsKey(row.Id)
            || !action.CanRun
        )
        {
            return;
        }

        row.PendingAction = null;

        // Claimed before the first await so a second click cannot start an overlapping run.
        using var cts = new CancellationTokenSource();
        var running = new RunningSettingsAction(loaded, cts);
        _runningActions[row.Id] = running;
        ApplyRunningState(row.Id, loaded);

        var activity = loaded.Instance as IPluginSettingsActivity;
        // ReSharper disable once MoveLocalFunctionAfterJumpStatement -- kept beside the subscription it serves; the method's early returns sit inside try/catch.
        void OnActivity(string? message) => _postToUi(() =>
        {
            if (!ReferenceEquals(_runningActions.GetValueOrDefault(row.Id), running))
            {
                return;
            }

            running.Message = message;
            running.Progress = activity.SettingsProgress;
            ApplyRunningState(row.Id, loaded);
        });

        if (activity is not null)
        {
            activity.SettingsActivityChanged += OnActivity;
        }

        string status;
        try
        {
            // The action acts on saved state, e.g. a license box ticked just before Download.
            var submitted = row.CaptureSettingsDraft();
            foreach (var field in row.SettingFields)
            {
                field.MarkSubmitted();
            }

            if (
                loaded.Instance is IPluginSettingsProvider settingsProvider
                && !await TrySaveFlatSettingsAsync(row, loaded, settingsProvider, FlatFieldValues(row).ToList(), submitted)
            )
            {
                return;
            }

            // Only flat values were saved; collection edits stay unsaved.
            row.SetFlatSettingsBaseline(submitted);
            await ShowStoredFlatSettingsAsync(row, loaded, submitted);
            // The refresh that would cancel a disabled or replaced plugin is posted; ask the manager now.
            if (
                !_pluginManager.IsEnabled(row.Id)
                || !_pluginManager.AllPlugins.Any(plugin => ReferenceEquals(plugin, loaded))
            )
            {
                await cts.CancelAsync();
            }

            cts.Token.ThrowIfCancellationRequested();
            // No time limit: a model download legitimately takes minutes. The user can cancel.
            var result = await Task.Run(
                () => provider.ExecuteSettingsActionAsync(action.Id, cts.Token),
                CancellationToken.None
            );
            status = result.Message;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            status = Loc.Instance["Plugins.ActionCancelled"];
        }
        catch (Exception ex)
        {
            ReportPluginBoundaryFailure(loaded, new PluginOperation("run settings action", action.Id, action.Id), ex);
            status = Loc.Instance["Plugins.ActionFailed"];
        }
        finally
        {
            if (activity is not null)
            {
                activity.SettingsActivityChanged -= OnActivity;
            }

            if (ReferenceEquals(_runningActions.GetValueOrDefault(row.Id), running))
            {
                _runningActions.Remove(row.Id);
            }

            ApplyRunningState(row.Id, loaded);
        }

        row.Status = status;
        var currentRow = AllRows.FirstOrDefault(candidate => ReferenceEquals(candidate.LoadedPlugin, loaded));
        if (currentRow is { HasUnsavedSettings: true })
        {
            // Fields stay editable during a long action; keep edits made since it started.
            currentRow.Status = status;
            await LoadSettingsActionsAsync(currentRow, loaded, provider, currentRow.CurrentSettingsLoad);
            return;
        }

        await ReloadCurrentVisibleRowAsync(row, loaded, true);
    }

    [RelayCommand]
    private void CancelSettingsAction(PluginRow row)
    {
        if (_runningActions.TryGetValue(row.Id, out var running))
        {
            running.Cts.Cancel();
        }
    }

    // Concurrent so each item's test runs and cancels on its own.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RunCollectionItemTestAsync(PluginCollectionItemRow item)
    {
        var collection = item.OwnerCollection;
        var row = collection?.OwnerRow;
        if (
            collection is not { CanTestItems: true }
            || row is null
            || item.IsTestRunning
            || !_pluginById.TryGetValue(row.Id, out var loaded)
            || !ReferenceEquals(row.LoadedPlugin, loaded)
            || loaded.Instance is not IPluginCollectionItemTester tester
        )
        {
            return;
        }

        item.TestSucceeded = false;
        item.TestOutput = null;
        if (!_pluginManager.IsEnabled(row.Id))
        {
            item.TestMessage = Loc.Instance["Plugins.CollectionTestRequiresEnabled"];
            return;
        }

        // Claimed before the first await so a second click cannot start an overlapping run.
        using var cts = new CancellationTokenSource();
        item.TestCancellation = cts;
        item.IsTestRunning = true;
        item.TestMessage = Loc.Instance["Plugins.CollectionTestRunning"];
        var key = collection.Key;
        var draft = item.ToDraft();
        var input = item.TestInput;
        try
        {
            // No host time limit, like settings actions: the plugin bounds its test and the user can cancel.
            var result = await Task.Run(
                () => tester.TestItemAsync(key, draft, input, cts.Token),
                CancellationToken.None
            );
            // A plugin may ignore cancellation; its late result is stale.
            if (cts.IsCancellationRequested)
            {
                item.TestMessage = Loc.Instance["Plugins.CollectionTestCancelled"];
                return;
            }

            if (result is null)
            {
                throw new InvalidOperationException("The plugin returned no test result.");
            }

            item.TestSucceeded = result.IsSuccess;
            item.TestMessage = result.Message;
            item.TestOutput = result.Output;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            item.TestMessage = Loc.Instance["Plugins.CollectionTestCancelled"];
        }
        catch (Exception ex)
        {
            ReportPluginBoundaryFailure(loaded, new PluginOperation("test an item of collection", key), ex);
            item.TestMessage = Loc.Instance["Plugins.CollectionTestFailed"];
        }
        finally
        {
            if (ReferenceEquals(item.TestCancellation, cts))
            {
                item.TestCancellation = null;
            }

            item.IsTestRunning = false;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "kept instance: [RelayCommand] generates an instance command bound from the view")]
    [RelayCommand]
    private void CancelCollectionItemTest(PluginCollectionItemRow item)
    {
        item.CancelTest();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "kept instance: [RelayCommand] generates an instance command bound from the view")]
    [RelayCommand]
    private void DismissSettingsActionConfirmation(PluginRow row)
    {
        row.PendingAction = null;
    }

    // Rows are rebuilt while an action runs, so state is applied to whichever row shows the plugin.
    private void ApplyRunningState(string pluginId, LoadedPlugin loaded)
    {
        var row = AllRows.FirstOrDefault(candidate =>
            candidate.Id == pluginId && ReferenceEquals(candidate.LoadedPlugin, loaded)
        );
        if (row is null)
        {
            return;
        }

        var running = _runningActions.GetValueOrDefault(pluginId);
        if (running is not null && !ReferenceEquals(running.Plugin, loaded))
        {
            running = null;
        }

        row.IsActionRunning = running is not null;
        row.ActivityMessage = running?.Message ?? (running is null ? null : Loc.Instance["Plugins.ActionRunning"]);
        row.ActivityProgress = running?.Progress;
        row.IsRefreshingModels = IsRefreshingModels(pluginId, loaded);
    }

    private static IEnumerable<(string Key, string? Value)> FlatFieldValues(PluginRow row) =>
        row.SettingFields.Select<PluginSettingFieldRow, (string Key, string? Value)>(field => (field.Key, field.Value));

    private async Task<bool> TrySaveFlatSettingsAsync(
        PluginRow row,
        LoadedPlugin loaded,
        IPluginSettingsProvider provider,
        IEnumerable<(string Key, string? Value)> fields,
        PluginRow.PluginSettingsDraftEntry[] submitted
    )
    {
        // Check the same values that will be sent, even if a setter yields
        // and the user continues typing. No plugin writes precede this check.
        var values = fields.ToArray();
        var labels = row.SettingFields.Select(field => field.Label).ToArray();
        if (BundledPluginSettingsValidation.Check(loaded.Manifest.Id, values) is { } error)
        {
            ShowSettingsFailure(row, loaded, error, besideSave: true);
            return false;
        }

        for (var index = 0; index < values.Length; index++)
        {
            var field = values[index];
            var setResult = await TryInvokePluginBoundaryAsync(
                loaded,
                new PluginOperation("save setting", field.Key),
                async ct =>
                {
                    try
                    {
                        await provider.SetSettingValueAsync(field.Key, field.Value, ct)
                            .ConfigureAwait(false);
                        return true;
                    }
                    catch (ArgumentException)
                    {
                        // Untrusted exception messages can include the value, even for secrets.
                        return false;
                    }
                    catch (Exception ex)
                    {
                        // Keep diagnostics for unexpected failures without logging the payload.
                        throw new InvalidOperationException($"Setting write failed ({ex.GetType().Name}).");
                    }
                }
            );
            if (setResult is { IsSuccess: true, Value: true })
                continue;

            // A refresh may have replaced the row; its load would overwrite the message.
            if (AllRows.FirstOrDefault(candidate => ReferenceEquals(candidate.LoadedPlugin, loaded)) is { } loading)
                await loading.ObservedSettingsLoad;
            var visible = AllRows.FirstOrDefault(candidate => ReferenceEquals(candidate.LoadedPlugin, loaded));
            if (visible is null)
                return false;

            // The draft stays, so the baseline takes the values as the plugin stored them. Without them,
            // even a user who restores the old values must resubmit them.
            var adopted = await AdoptStoredFlatSettingsAsync(row, loaded, provider, submitted, index)
                && ReferenceEquals(row, visible);
            if (!setResult.IsSuccess && index == 0)
            {
                ShowSettingsFailure(row, loaded, Loc.Instance["Plugins.SettingsSaveFailed"], besideSave: true);
                if (!visible.HasUnsavedSettings)
                    await ReloadCurrentVisibleRowAsync(row, loaded, true);
                else if (!adopted)
                    visible.HasPartialSettingsWrite = row.HasPartialSettingsWrite = true;
                return false;
            }

            if (index > 0 && !adopted)
                visible.HasPartialSettingsWrite = row.HasPartialSettingsWrite = true;

            // The SDK writes one setting at a time. Only completed setters
            // can be reported as saved. A timed-out setter may still finish.
            var reason = Loc.Instance.GetString(
                setResult.IsSuccess ? "Plugins.SettingRejected" : "Plugins.SettingSaveUnconfirmed",
                labels[index]
            );
            ShowSettingsFailure(
                row,
                loaded,
                index == 0
                    ? reason
                    : reason + " " + Loc.Instance.GetString("Plugins.FieldsAccepted", string.Join(", ", labels.Take(index))),
                besideSave: true
            );
            return false;
        }

        return true;
    }

    /// <summary>
    ///     After a complete save, shows the stored values, except in fields edited since.
    ///     If they cannot be read, the submitted values stay the baseline.
    /// </summary>
    private async Task ShowStoredFlatSettingsAsync(
        PluginRow row,
        LoadedPlugin loaded,
        PluginRow.PluginSettingsDraftEntry[] submitted
    )
    {
        var saved = submitted.Where(entry => entry.Kind == PluginRow.PluginSettingsDraftEntryKind.FlatField).ToArray();
        if (loaded.Instance is not IPluginSettingsProvider provider
            || !await AdoptStoredFlatSettingsAsync(row, loaded, provider, submitted, saved.Length))
        {
            return;
        }

        row.ShowFlatSettingsBaseline(saved);
    }

    /// <summary>
    ///     Moves the flat baseline to the stored values and keeps the draft.
    ///     If they cannot be read, only the fields saved before the failure move and the result is false.
    /// </summary>
    private async Task<bool> AdoptStoredFlatSettingsAsync(
        PluginRow row,
        LoadedPlugin loaded,
        IPluginSettingsProvider provider,
        PluginRow.PluginSettingsDraftEntry[] submitted,
        int savedCount
    )
    {
        if (!CanStoreSettings(row.Id))
        {
            return false;
        }

        row.SetSavedFieldsBaseline(submitted, savedCount);
        var load = row.CurrentSettingsLoad;
        var stored = new List<PluginRow.PluginSettingsDraftEntry>();
        foreach (var (field, index) in row.SettingFields.Select((field, index) => (field, index)).ToList())
        {
            // A saved secret may read back masked; what was submitted is what is stored.
            if (index < savedCount && submitted[index].SecretModified && field.IsUserModified)
            {
                stored.Add(submitted[index]);
                continue;
            }

            var value = await TryInvokePluginBoundaryAsync(
                loaded,
                new PluginOperation("read setting", field.Key),
                ct => provider.GetSettingValueAsync(field.Key, ct)
            );
            if (!value.IsSuccess || !row.IsCurrentSettingsLoad(load))
            {
                return false;
            }

            var entry = PluginRow.CaptureFlatField(index, field.WithStoredValue(value.Value ?? string.Empty));
            // The plugin cleared the choice, for example a model of the previous server.
            if (index < savedCount && field.IsDropdownKind && string.IsNullOrEmpty(value.Value)
                && field.FindOption(string.Empty) is null)
            {
                entry = entry with { Value = string.Empty, SelectedOption = null };
            }

            stored.Add(entry);
        }

        if (!CanStoreSettings(row.Id))
        {
            return false;
        }

        row.SetFlatSettingsBaseline(stored.ToArray());
        return true;
    }

    private async Task ReloadCurrentVisibleRowAsync(
        PluginRow commandRow,
        LoadedPlugin loaded,
        bool preserveStatus
    )
    {
        if (
            !_pluginById.TryGetValue(commandRow.Id, out var currentLoaded)
            || !ReferenceEquals(currentLoaded, loaded)
        )
        {
            return;
        }

        var currentRow = AllRows.FirstOrDefault(row => ReferenceEquals(row.LoadedPlugin, loaded));
        if (currentRow is null)
        {
            return;
        }

        if (!ReferenceEquals(currentRow, commandRow))
        {
            currentRow.Status = commandRow.Status;
        }

        await LoadPluginSettingsAsync(
            currentRow,
            SettingsReloadKind.PreserveDraft,
            preserveStatus
        );
    }

    private async Task LoadPluginSettingsAsync(
        PluginRow row,
        SettingsReloadKind reloadKind,
        bool preserveStatus = false,
        bool? preserveStatusOnFailure = null
    )
    {
        var keepStatusOnFailure = preserveStatusOnFailure ?? preserveStatus;
        if (
            reloadKind == SettingsReloadKind.PreserveDraft
            && row.HasUnsavedSettings
        )
        {
            return;
        }

        // A reload that starts while this one awaits (Validate's completion reload after the
        // rebuild its catalog commit triggered) takes the row over; this one stops at its next await.
        var load = row.BeginSettingsLoad();
        row.SettingFields.Clear();
        row.CancelItemTests();
        row.Collections.Clear();
        row.Actions.Clear();
        row.PendingAction = null;
        row.CanEditSettings = false;
        row.CanValidateSettings = false;

        if (!_pluginById.TryGetValue(row.Id, out var loaded))
        {
            row.Status = Loc.Instance["Plugins.UnableToLoadSettings"];
            row.CaptureSettingsBaseline();
            return;
        }

        var flatProvider = loaded.Instance as IPluginSettingsProvider;
        var collectionProvider = loaded.Instance as IPluginCollectionSettingsProvider;
        var actionsProvider = loaded.Instance as IPluginSettingsActions;

        if (flatProvider is null && collectionProvider is null && actionsProvider is null)
        {
            row.Status = Loc.Instance["Plugins.NoHostNeutralSettings"];
            row.CaptureSettingsBaseline();
            return;
        }

        if (flatProvider is not null)
        {
            var definitions = await TryInvokePluginBoundaryAsync(
                loaded,
                new PluginOperation("read setting definitions"),
                _ => Task.FromResult(flatProvider.GetSettingDefinitions().ToList())
            );
            if (!row.IsCurrentSettingsLoad(load))
            {
                return;
            }

            if (!definitions.IsSuccess)
            {
                MarkSettingsLoadFailed(row, keepStatusOnFailure);
                return;
            }

            try
            {
                foreach (var definition in definitions.Value!)
                {
                    var settingValue = await TryInvokePluginBoundaryAsync(
                        loaded,
                        new PluginOperation("read setting", definition.Key),
                        ct => flatProvider.GetSettingValueAsync(definition.Key, ct)
                    );
                    if (!row.IsCurrentSettingsLoad(load))
                    {
                        return;
                    }

                    if (!settingValue.IsSuccess)
                    {
                        MarkSettingsLoadFailed(row, keepStatusOnFailure);
                        return;
                    }

                    row.SettingFields.Add(
                        new PluginSettingFieldRow(
                            definition.Key,
                            definition.Label,
                            definition.Description ?? string.Empty,
                            definition.Placeholder ?? string.Empty,
                            definition.Options ?? [],
                            definition.IsSecret,
                            definition.Kind,
                            settingValue.Value ?? string.Empty
                        )
                    );
                }
            }
            catch (Exception ex)
            {
                ReportPluginBoundaryFailure(loaded, new PluginOperation("read setting definitions"), ex);
                MarkSettingsLoadFailed(row, keepStatusOnFailure);
                return;
            }
        }

        if (collectionProvider is not null)
        {
            var definitions = await TryInvokePluginBoundaryAsync(
                loaded,
                new PluginOperation("read collection definitions"),
                _ => Task.FromResult(collectionProvider.GetCollectionDefinitions().ToList())
            );
            if (!row.IsCurrentSettingsLoad(load))
            {
                return;
            }

            if (!definitions.IsSuccess)
            {
                MarkSettingsLoadFailed(row, keepStatusOnFailure);
                return;
            }

            try
            {
                foreach (var definition in definitions.Value!)
                {
                    var collectionItems = await TryInvokePluginBoundaryAsync(
                        loaded,
                        new PluginOperation("read collection", definition.Key),
                        async ct =>
                            (
                                await collectionProvider
                                    .GetItemsAsync(definition.Key, ct)
                                    .ConfigureAwait(false)
                            ).ToList()
                    );
                    if (!row.IsCurrentSettingsLoad(load))
                    {
                        return;
                    }

                    if (!collectionItems.IsSuccess)
                    {
                        MarkSettingsLoadFailed(row, keepStatusOnFailure);
                        return;
                    }

                    row.Collections.Add(
                        new PluginCollectionRow(definition, row, collectionItems.Value!)
                    );
                }
            }
            catch (Exception ex)
            {
                ReportPluginBoundaryFailure(loaded, new PluginOperation("read collection settings"), ex);
                MarkSettingsLoadFailed(row, keepStatusOnFailure);
                return;
            }
        }

        if (actionsProvider is not null)
        {
            var actionsLoaded = await LoadSettingsActionsAsync(row, loaded, actionsProvider, load);
            if (!row.IsCurrentSettingsLoad(load))
            {
                return;
            }

            if (!actionsLoaded)
            {
                MarkSettingsLoadFailed(row, keepStatusOnFailure);
                return;
            }
        }

        var hasFlatFields = row.SettingFields.Count > 0;
        var hasCollections = row.Collections.Count > 0;

        row.CanEditSettings = hasFlatFields || hasCollections;
        row.CanValidateSettings = flatProvider is not null;
        if (!preserveStatus)
        {
            row.Status = DefaultSettingsStatus(row);
        }

        row.CaptureSettingsBaseline();
    }

    private static void SetEnabledState(PluginRow row, bool isEnabled)
    {
        if (isEnabled && (row.ShowsUnsavedWhileOffHint || row.StatusFailedWhileOff))
        {
            // An earlier "Settings saved." would reappear next to values that are not saved.
            row.Status = DefaultSettingsStatus(row);
        }

        row.IsEnabled = isEnabled;
    }

    private static string DefaultSettingsStatus(PluginRow row) =>
        row.SettingFields.Count > 0 || row.Collections.Count > 0
            ? Loc.Instance["Plugins.EditValuesHint"]
            : row.HasActions
                ? string.Empty
                : Loc.Instance["Plugins.NoEditableFields"];

    private void BeginObservedSettingsLoad(
        PluginRow row,
        SettingsReloadKind reloadKind,
        bool preserveStatus = false
    )
    {
        var loadTask = ObserveSettingsLoadAsync(row, reloadKind, preserveStatus);
        row.ObservedSettingsLoad = loadTask;
        _ = loadTask.ContinueWith(
            completedTask =>
                Trace.WriteLine(
                    $"[PluginsSectionViewModel] Failed to handle settings load for plugin "
                        + $"'{row.Id}': {completedTask.Exception!.GetBaseException().Message}"
                ),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted
                | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private async Task ObserveSettingsLoadAsync(
        PluginRow row,
        SettingsReloadKind reloadKind,
        bool preserveStatus
    )
    {
        try
        {
            // A failed reload still reports itself instead of keeping the earlier message.
            await LoadPluginSettingsAsync(row, reloadKind, preserveStatus, preserveStatusOnFailure: false);
        }
        catch (Exception ex)
        {
            if (_pluginById.TryGetValue(row.Id, out var loaded))
            {
                ReportPluginBoundaryFailure(loaded, new PluginOperation("load settings"), ex);
            }
            else
            {
                Trace.WriteLine(
                    $"[PluginsSectionViewModel] Failed to load settings for plugin "
                        + $"'{row.Id}': {ex}"
                );
            }

            MarkSettingsLoadFailed(row);
        }
    }

    private async Task<bool> LoadSettingsActionsAsync(
        PluginRow row,
        LoadedPlugin loaded,
        IPluginSettingsActions actionsProvider,
        int load
    )
    {
        var actions = await TryInvokePluginBoundaryAsync(
            loaded,
            new PluginOperation("read settings actions"),
            _ => Task.FromResult(actionsProvider.GetSettingsActions().ToList())
        );
        if (!actions.IsSuccess || !row.IsCurrentSettingsLoad(load))
        {
            return false;
        }

        row.Actions.Clear();
        foreach (var action in actions.Value!)
        {
            row.Actions.Add(new PluginSettingsActionRow(row, action));
        }

        ApplyRunningState(row.Id, loaded);
        return true;
    }

    private static void MarkSettingsLoadFailed(PluginRow row, bool preserveStatus = false)
    {
        row.SettingFields.Clear();
        row.CancelItemTests();
        row.Collections.Clear();
        row.Actions.Clear();
        row.PendingAction = null;
        row.CanEditSettings = false;
        row.CanValidateSettings = false;
        row.CaptureSettingsBaseline();

        if (preserveStatus || row.StatusFailedWhileOff)
        {
            return;
        }

        row.Status = Loc.Instance["Plugins.UnableToLoadSettings"];
        row.StatusFailedWhileOff = !row.CanStoreSettings;
    }

    private PluginBoundaryResult<T> TryInvokePluginBoundary<T>(
        LoadedPlugin plugin,
        PluginOperation operation,
        Func<T> boundary
    )
    {
        return TryInvokePluginBoundaryAsync(
                plugin,
                operation,
                _ => Task.FromResult(boundary())
            )
            .GetAwaiter()
            .GetResult();
    }

    private async Task<PluginBoundaryResult<T>> TryInvokePluginBoundaryAsync<T>(
        LoadedPlugin plugin,
        PluginOperation operation,
        Func<CancellationToken, Task<T>> boundary,
        TimeSpan? overrideTimeout = null
    )
    {
        var timeoutDuration = overrideTimeout ?? _pluginBoundaryTimeout;
        // Not disposed on the timeout path: the late boundary may still register on the token.
        var cancellation = new CancellationTokenSource();
        // ReSharper disable once AccessToDisposedClosure -- disposed only after boundaryTask completed, so the lambda has already run.
        var boundaryTask = Task.Run(
            () => boundary(cancellation.Token),
            CancellationToken.None
        );
        var completedTask = await Task.WhenAny(
                boundaryTask,
                Task.Delay(timeoutDuration, CancellationToken.None)
            )
            .ConfigureAwait(false);

        if (completedTask != boundaryTask)
        {
            // Off-thread and observed: a plugin's cancellation callback must not block or throw here.
            _ = Task.Run(() =>
            {
                try
                {
                    cancellation.Cancel();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine(
                        $"[PluginsSectionViewModel] cancelling {operation.Description} for plugin "
                            + $"'{plugin.Manifest.Id}' threw: {ex.GetBaseException().Message}"
                    );
                }
            }, CancellationToken.None);
            var timeout = new TimeoutException(
                $"The operation timed out after "
                    + $"{timeoutDuration.TotalSeconds:0.###} seconds."
            );
            ReportPluginBoundaryFailure(plugin, operation, timeout, timedOut: true);
            ObserveLatePluginBoundary(
                boundaryTask,
                plugin.Manifest.Id,
                operation.Description
            );
            return PluginBoundaryResult<T>.Failure;
        }

        cancellation.Dispose();
        try
        {
            var value = await boundaryTask.ConfigureAwait(false);
            return new PluginBoundaryResult<T>(true, value);
        }
        catch (Exception ex)
        {
            ReportPluginBoundaryFailure(plugin, operation, ex);
            return PluginBoundaryResult<T>.Failure;
        }
    }

    private void ReportPluginBoundaryFailure(
        LoadedPlugin plugin,
        PluginOperation operation,
        Exception exception,
        bool timedOut = false
    )
    {
        var failure = exception.GetBaseException();
        var message =
            $"Plugin '{plugin.Manifest.Name}' failed to {operation.Description}: {failure.Message}";
        _errorLog?.AddEntry(message, ErrorCategory.Plugin);
        Trace.WriteLine($"[PluginsSectionViewModel] {message}");
        ReportPluginDiagnostics(plugin, operation, exception, timedOut);
    }

    // Content-free: the plugin id, a fixed stage name and a reduced action name, never the key or message.
    private void ReportPluginDiagnostics(
        LoadedPlugin plugin,
        PluginOperation operation,
        Exception exception,
        bool timedOut
    )
    {
        if (_diagnostics is null)
        {
            return;
        }

        var tags = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["plugin.id"] = plugin.Manifest.Id,
            ["plugin.stage"] = operation.Stage,
        };
        if (operation.ActionId is { } actionId)
        {
            tags["plugin.action"] = DiagnosticActionName(actionId);
        }

        if (timedOut)
        {
            tags["outcome"] = "timed_out";
        }

        try
        {
            _diagnostics.CaptureException(exception, "plugin.settings", tags);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Telemetry] Plugin settings capture failed: {ex.GetType().Name}");
        }
    }

    // The bundled plugins' action names. Action ids are plugin text, so any other name is reported as "other".
    private static readonly HashSet<string> s_diagnosticActionNames = new(StringComparer.Ordinal)
    {
        "download",
        "download-model",
        "download-runtime",
        "recent-deliveries",
        "refresh",
        "refresh-voices",
        "remove",
        "remove-runtime",
        "test",
    };

    /// <summary>
    ///     Reduces a settings action id to a known action name: <c>"&lt;profile&gt;/refresh"</c> becomes
    ///     <c>refresh</c> and <c>"test:&lt;id&gt;"</c> becomes <c>test</c>, so item ids never reach diagnostics.
    /// </summary>
    internal static string DiagnosticActionName(string actionId)
    {
        var name = actionId[(actionId.LastIndexOf('/') + 1)..];
        var colon = name.IndexOf(':');
        if (colon >= 0)
        {
            name = name[..colon];
        }

        return s_diagnosticActionNames.Contains(name) ? name : "other";
    }

    private static void ObserveLatePluginBoundary(
        Task boundaryTask,
        string pluginId,
        string operation
    )
    {
        _ = boundaryTask.ContinueWith(
            completedTask =>
            {
                if (completedTask.IsFaulted)
                {
                    Trace.WriteLine(
                        $"[PluginsSectionViewModel] {operation} for plugin '{pluginId}' "
                            + $"faulted after timeout: "
                            + completedTask.Exception!.GetBaseException().Message
                    );
                }
                else if (completedTask.IsCanceled)
                {
                    Trace.WriteLine(
                        $"[PluginsSectionViewModel] {operation} for plugin '{pluginId}' "
                            + "canceled after timeout"
                    );
                }
                else
                {
                    Trace.WriteLine(
                        $"[PluginsSectionViewModel] {operation} for plugin '{pluginId}' "
                            + "completed after timeout"
                    );
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    // Name is a fixed phrase; Key and ActionId are plugin-defined, so only the reduced action name leaves the app.
    private readonly record struct PluginOperation(string Name, string? Key = null, string? ActionId = null)
    {
        public string Description => Key is null ? Name : $"{Name} '{Key}'";
        public string Stage => Name.Replace(' ', '-');
    }

    private readonly record struct PluginBoundaryResult<T>(bool IsSuccess, T? Value)
    {
        public static PluginBoundaryResult<T> Failure => new(false, default);
    }

    private sealed class RunningSettingsAction(LoadedPlugin plugin, CancellationTokenSource cts)
    {
        public LoadedPlugin Plugin { get; } = plugin;
        public CancellationTokenSource Cts { get; } = cts;
        public string? Message { get; set; }
        public double? Progress { get; set; }
    }

    private enum PluginListRefreshKind
    {
        Initial,
        Ambient,
    }

    /// <summary>A collection as it was when its save started; the rows may be edited meanwhile.</summary>
    private sealed record SubmittedCollection(
        int Index,
        PluginCollectionRow Row,
        List<PluginCollectionItemRow> Rows,
        List<PluginCollectionItem> Items
    );

    private enum SettingsReloadKind
    {
        PreserveDraft,
        ResetBaseline,
    }

    private void RelabelDraftRow(PluginRow row, LoadedPlugin plugin)
    {
        (row.Name, row.Description) = PluginLocalization.GetManifestText(plugin);

        if (plugin.Instance is IPluginSettingsProvider flatProvider)
        {
            var definitions = TryInvokePluginBoundary(
                plugin,
                new PluginOperation("read setting definitions"),
                () => flatProvider.GetSettingDefinitions().ToList()
            );
            if (definitions.IsSuccess)
            {
                foreach (var definition in definitions.Value!)
                {
                    row.SettingFields.FirstOrDefault(field => field.Key == definition.Key)?.Relabel(definition);
                }
            }
        }

        if (plugin.Instance is IPluginCollectionSettingsProvider collectionProvider)
        {
            var definitions = TryInvokePluginBoundary(
                plugin,
                new PluginOperation("read collection definitions"),
                () => collectionProvider.GetCollectionDefinitions().ToList()
            );
            if (definitions.IsSuccess)
            {
                foreach (var definition in definitions.Value!)
                {
                    row.Collections.FirstOrDefault(collection => collection.Key == definition.Key)?.Relabel(definition);
                }
            }
        }

        if (plugin.Instance is IPluginSettingsActions actionsProvider)
        {
            var actions = TryInvokePluginBoundary(
                plugin,
                new PluginOperation("read settings actions"),
                () => actionsProvider.GetSettingsActions().ToList()
            );
            if (actions.IsSuccess)
            {
                foreach (var action in actions.Value!)
                {
                    row.Actions.FirstOrDefault(candidate => candidate.Id == action.Id)?.Relabel(action);
                }
            }
        }

        row.RelabelSettingsBaseline();
    }
}

public sealed class PluginCategoryGroup
{
    public PluginCategoryGroup(string title, IEnumerable<PluginRow> plugins)
    {
        Title = title;
        Plugins = new ObservableCollection<PluginRow>(plugins);
    }

    public string Title { get; }
    public ObservableCollection<PluginRow> Plugins { get; }
}

public partial class PluginRow : ObservableObject
{
    private PluginSettingsDraftEntry[]? SettingsBaseline
    {
        get;
        set
        {
            field = value;
            NotifySettingsAccessChanged();
        }
    }

    [ObservableProperty]
    private bool _canEditSettings;

    [ObservableProperty]
    private bool _canValidateSettings;

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private bool _isToggling;

    internal string? ToggleMessageKey { get; private set; }
    public string? ToggleMessage => ToggleMessageKey is { } key ? Loc.Instance[key] : null;

    internal void SetToggleFeedback(string? key, bool busy)
    {
        ToggleMessageKey = key;
        IsToggling = busy;
        OnPropertyChanged(nameof(ToggleMessage));
        // ToggleSwitch flips before executing its command. Reassert the real
        // state even on failure, when the IsEnabled setter has no change to publish.
        OnPropertyChanged(nameof(IsEnabled));
    }

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string _status = Loc.Instance["Plugins.ExpandToEdit"];

    /// <summary>The status reports a failure from after the plugin was switched off, so it shows while off.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsStatus))]
    private bool _statusFailedWhileOff;

    [ObservableProperty]
    private bool _isActionRunning;

    [ObservableProperty]
    private bool _isRefreshingModels;

    [ObservableProperty]
    private string? _activityMessage;

    [ObservableProperty]
    private double? _activityProgress;

    [ObservableProperty]
    private PluginSettingsActionRow? _pendingAction;

    public PluginRow(
        PluginsSectionViewModel? owner,
        string id,
        string name,
        string version,
        string description,
        PluginMetadataDescriptor metadata,
        bool hasExpandableSettings,
        bool isEnabled
    )
    {
        Owner = owner;
        Id = id;
        Name = name;
        Version = version;
        Description = description;
        NetworkAccess = metadata.NetworkAccess;
        Categories = metadata.Categories;
        HasExpandableSettings = hasExpandableSettings;
        IsEnabled = isEnabled;

        var descriptor = Categories
            .Select(PluginCategories.Resolve)
            .OrderBy(category => category.SortOrder)
            .First();
        CategoryKey = descriptor.Key;
        CategorySortOrder = descriptor.SortOrder;
        Actions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasActions));
    }

    public string Id { get; }

    public string Name
    {
        get;
        internal set
        {
            if (!SetProperty(ref field, value))
            {
                return;
            }

            OnPropertyChanged(nameof(Monogram));
            OnPropertyChanged(nameof(ExpanderAccessibleName));
        }
    }

    public string Version { get; }

    public string Description
    {
        get;
        internal set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasDescription));
            }
        }
    }

    public string CategoryKey { get; }
    public int CategorySortOrder { get; }
    public IReadOnlySet<PluginCategory> Categories { get; }
    public PluginNetworkAccess NetworkAccess { get; }
    public bool RanLocally => NetworkAccess == PluginNetworkAccess.Local;
    public string LocationBadge => NetworkAccess switch
    {
        PluginNetworkAccess.Local => Loc.Instance["Plugins.BadgeLocal"],
        PluginNetworkAccess.Network => Loc.Instance["Plugins.BadgeCloud"],
        PluginNetworkAccess.Mixed => Loc.Instance["Plugins.BadgeMixed"],
        PluginNetworkAccess.UserControlled => Loc.Instance["Plugins.BadgeUserControlled"],
        _ => Loc.Instance["Plugins.BadgeCloud"],
    };
    public string StatusBadge =>
        IsEnabled ? Loc.Instance["Plugins.BadgeEnabled"] : Loc.Instance["Plugins.BadgeDisabled"];

    public string Monogram =>
        string.Concat(
            Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => char.IsLetterOrDigit(part[0]))
                .Take(2)
                .Select(part => char.ToUpperInvariant(part[0]))
        );

    public string ExpansionGlyph => IsExpanded ? "⌃" : "⌄";

    public string ExpanderAccessibleName =>
        Loc.Instance.GetString(IsExpanded ? "Plugins.HideSettingsName" : "Plugins.ShowSettingsName", Name);
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasExpandableSettings { get; }
    public bool HasModelCatalogProvider => LoadedPlugin?.Instance is IModelCatalogProvider;
    // Gated like Save/Validate: the completion reload must not overlap a settings load.
    public bool CanRefreshModels => IsEnabled
        && LoadedPlugin?.Instance is IModelCatalogProvider
        && !IsRefreshingModels
        && (CanEditSettings || CanValidateSettings);
    public ObservableCollection<PluginSettingFieldRow> SettingFields { get; } = [];
    public ObservableCollection<PluginCollectionRow> Collections { get; } = [];
    public ObservableCollection<PluginSettingsActionRow> Actions { get; } = [];
    public bool IsSaveRefused
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
                OnPropertyChanged(nameof(ShowsStatus));
        }
    }

    internal void ShowSaveRefusal(string message)
    {
        Status = string.IsNullOrWhiteSpace(message) ? Loc.Instance["Plugins.SettingsSaveFailed"] : message;
        IsSaveRefused = true;
    }

    internal void CollectionEdited()
    {
        if (IsSaveRefused)
            Status = Loc.Instance["Plugins.EditValuesHint"];
    }

    partial void OnStatusChanging(string value) => IsSaveRefused = false;

    public bool HasActions => Actions.Count > 0;
    public bool HasPendingAction => PendingAction is not null;

    // Plugin progress is 0–1; null (unknown) shows a spinning bar.
    public double ActivityPercent => (ActivityProgress ?? 0) * 100;
    public bool IsActivityIndeterminate => IsActionRunning && ActivityProgress is null;

    public PluginsSectionViewModel? Owner { get; }
    internal LoadedPlugin? LoadedPlugin { get; init; }
    partial void OnIsRefreshingModelsChanged(bool value) => OnPropertyChanged(nameof(CanRefreshModels));

    partial void OnStatusChanged(string value) => StatusFailedWhileOff = false;

    partial void OnCanEditSettingsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRefreshModels));
        NotifySettingsAccessChanged();
    }

    partial void OnCanValidateSettingsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRefreshModels));
        NotifySettingsAccessChanged();
    }

    /// <summary>False while the plugin is off and can't store a change until it is switched on.</summary>
    public bool CanStoreSettings => IsEnabled || PluginsSectionViewModel.StoresSettingsWhileOff(Id);
    public bool NeedsEnablingToSave => !CanStoreSettings && (CanEditSettings || CanValidateSettings);
    // Not NeedsEnablingToSave: it is false during a load, which would flash an old "Settings saved.".
    // A refused save is shown next to the Save button instead.
    public bool ShowsStatus => !IsSaveRefused
        && (CanStoreSettings || StatusFailedWhileOff
            || LoadedPlugin?.Instance is not (IPluginSettingsProvider or IPluginCollectionSettingsProvider));
    public bool ShowsSwitchOnHint => NeedsEnablingToSave && !HasUnsavedSettings;
    public bool ShowsUnsavedWhileOffHint => NeedsEnablingToSave && HasUnsavedSettings;
    public bool CanSave => CanEditSettings && CanStoreSettings;
    public bool CanValidate => CanValidateSettings && CanStoreSettings;

    private void NotifySettingsAccessChanged()
    {
        OnPropertyChanged(nameof(CanStoreSettings));
        OnPropertyChanged(nameof(NeedsEnablingToSave));
        OnPropertyChanged(nameof(ShowsStatus));
        OnPropertyChanged(nameof(ShowsSwitchOnHint));
        OnPropertyChanged(nameof(ShowsUnsavedWhileOffHint));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanValidate));
    }

    internal bool HasPartialSettingsWrite
    {
        get;
        set
        {
            field = value;
            NotifySettingsAccessChanged();
        }
    }

    internal bool HasUnsavedSettings =>
        HasPartialSettingsWrite || SettingsBaseline is not null
        && !SettingsBaseline.SequenceEqual(CaptureSettingsDraft());

    // Replaced item rows can no longer show a test result.
    internal void CancelItemTests()
    {
        foreach (var collection in Collections)
        {
            collection.CancelItemTests();
        }
    }

    internal void CaptureSettingsBaseline()
    {
        SetSettingsBaseline(CaptureSettingsDraft());
    }

    private void SetSettingsBaseline(PluginSettingsDraftEntry[] draft)
    {
        HasPartialSettingsWrite = false;
        SettingsBaseline = draft;
    }

    /// <summary>Held from capturing this row's draft until the row knows what was stored.</summary>
    internal SemaphoreSlim SettingsSubmission { get; } = new(1, 1);

    internal int CurrentSettingsLoad { get; private set; }

    /// <summary>The latest fire-and-forget settings load started for this row.</summary>
    internal Task ObservedSettingsLoad { get; set; } = Task.CompletedTask;

    /// <summary>Claims the row for a new settings load; see <see cref="IsCurrentSettingsLoad" />.</summary>
    internal int BeginSettingsLoad() => ++CurrentSettingsLoad;

    /// <summary>False once a later load has claimed the row, so the older one must stop appending.</summary>
    internal bool IsCurrentSettingsLoad(int load) => CurrentSettingsLoad == load;

    internal HashSet<string> BaselineItemIds(int collectionIndex) =>
        (SettingsBaseline ?? [])
            .Where(entry => entry.CollectionIndex == collectionIndex && entry is { Kind: PluginSettingsDraftEntryKind.CollectionField, Key: "__id" })
            .Select(entry => entry.Value ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Re-baselines one collection, keeping other edits unsaved.</summary>
    internal void SetCollectionBaseline(int collectionIndex, PluginSettingsDraftEntry[] collection)
    {
        var baseline = SettingsBaseline ?? [];
        SettingsBaseline = WithCurrentOptions(
        [
            .. baseline.Where(entry => entry.CollectionIndex < collectionIndex),
            .. collection,
            .. baseline.Where(entry => entry.CollectionIndex > collectionIndex),
        ]);
    }

    /// <summary>Re-baselines the first <paramref name="savedCount" /> flat fields only.</summary>
    internal void SetSavedFieldsBaseline(PluginSettingsDraftEntry[] draft, int savedCount)
    {
        if (SettingsBaseline is { } baseline)
        {
            SettingsBaseline = WithCurrentOptions(
                baseline
                    .Select(entry => entry.Kind == PluginSettingsDraftEntryKind.FlatField && entry.FieldIndex < savedCount
                        ? draft[entry.FieldIndex]
                        : entry)
                    .ToArray()
            );
        }
    }

    /// <summary>Re-baselines the flat fields only, keeping collection edits unsaved.</summary>
    internal void SetFlatSettingsBaseline(PluginSettingsDraftEntry[] draft)
    {
        HasPartialSettingsWrite = false;
        var current = WithCurrentOptions(draft);
        SettingsBaseline = SettingsBaseline is null
            ? current
            :
            [
                .. current.Where(entry => entry.Kind == PluginSettingsDraftEntryKind.FlatField),
                .. SettingsBaseline.Where(entry => entry.Kind != PluginSettingsDraftEntryKind.FlatField),
            ];
    }

    /// <summary>Shows the flat baseline in the fields that still hold what was <paramref name="submitted" />.</summary>
    internal void ShowFlatSettingsBaseline(PluginSettingsDraftEntry[] submitted)
    {
        foreach (var stored in (SettingsBaseline ?? []).Where(entry => entry is { Kind: PluginSettingsDraftEntryKind.FlatField, SecretModified: false }))
        {
            FindDraftField(stored)?.ShowStoredValue(submitted[stored.FieldIndex], stored.Value ?? string.Empty);
        }
    }

    /// <summary>
    ///     Swaps the baseline's dropdown options for the relabeled ones, so a draft edited back to
    ///     its saved values still compares equal after a language change.
    /// </summary>
    internal void RelabelSettingsBaseline()
    {
        if (SettingsBaseline is { } baseline)
        {
            SettingsBaseline = WithCurrentOptions(baseline);
        }
    }

    // A draft captured before a language change still holds the old option labels.
    private PluginSettingsDraftEntry[] WithCurrentOptions(PluginSettingsDraftEntry[] draft) =>
        draft
            .Select(entry => entry.SelectedOption is { } option && FindDraftField(entry)?.FindOption(option.Value) is { } relabeled
                ? entry with { SelectedOption = relabeled }
                : entry)
            .ToArray();

    private PluginSettingFieldRow? FindDraftField(PluginSettingsDraftEntry entry)
    {
        var field = entry.Kind switch
        {
            PluginSettingsDraftEntryKind.FlatField => SettingFields.ElementAtOrDefault(entry.FieldIndex),
            PluginSettingsDraftEntryKind.CollectionField => Collections.ElementAtOrDefault(entry.CollectionIndex)
                ?.Items.ElementAtOrDefault(entry.ItemIndex)
                ?.Fields.ElementAtOrDefault(entry.FieldIndex),
            _ => null,
        };
        return field?.Key == entry.Key ? field : null;
    }

    internal PluginSettingsDraftEntry[] CaptureSettingsDraft() =>
    [
        .. SettingFields.Select((field, index) => CaptureFlatField(index, field)),
        .. Collections.SelectMany((collection, index) =>
            CaptureItems(index, collection.Items).Prepend(CaptureCollection(index, collection))),
    ];

    internal static PluginSettingsDraftEntry CaptureFlatField(int fieldIndex, PluginSettingFieldRow field) =>
        CaptureField(PluginSettingsDraftEntryKind.FlatField, -1, -1, fieldIndex, field);

    internal static PluginSettingsDraftEntry CaptureCollection(int collectionIndex, PluginCollectionRow collection) =>
        new(PluginSettingsDraftEntryKind.Collection, collectionIndex, -1, -1, collection.Key, null, null, false);

    internal static IEnumerable<PluginSettingsDraftEntry> CaptureItems(
        int collectionIndex,
        IEnumerable<PluginCollectionItemRow> items,
        int firstItemIndex = 0
    ) =>
        items.SelectMany((item, itemIndex) => item.Fields.Select((field, fieldIndex) =>
            CaptureField(PluginSettingsDraftEntryKind.CollectionField, collectionIndex, firstItemIndex + itemIndex, fieldIndex, field)));

    private static PluginSettingsDraftEntry CaptureField(
        PluginSettingsDraftEntryKind kind,
        int collectionIndex,
        int itemIndex,
        int fieldIndex,
        PluginSettingFieldRow field
    ) =>
        new(
            kind,
            collectionIndex,
            itemIndex,
            fieldIndex,
            field.Key,
            field.Value,
            field.SelectedOption,
            field is { IsSecretKind: true, IsUserModified: true }
        );

    partial void OnIsActionRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsActivityIndeterminate));
        foreach (var action in Actions)
        {
            action.NotifyCanRunChanged();
        }
    }

    partial void OnActivityProgressChanged(double? value)
    {
        OnPropertyChanged(nameof(ActivityPercent));
        OnPropertyChanged(nameof(IsActivityIndeterminate));
    }

    partial void OnPendingActionChanged(PluginSettingsActionRow? value)
    {
        OnPropertyChanged(nameof(HasPendingAction));
    }

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpansionGlyph));
        OnPropertyChanged(nameof(ExpanderAccessibleName));
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!IsToggling && ToggleMessageKey is not null)
            SetToggleFeedback(null, false);
        if (!CanStoreSettings)
            IsSaveRefused = false;
        foreach (var action in Actions)
        {
            action.NotifyCanRunChanged();
        }

        OnPropertyChanged(nameof(StatusBadge));
        OnPropertyChanged(nameof(CanRefreshModels));
        NotifySettingsAccessChanged();
    }

    internal enum PluginSettingsDraftEntryKind
    {
        FlatField,
        Collection,
        CollectionField,
    }

    internal sealed record PluginSettingsDraftEntry(
        PluginSettingsDraftEntryKind Kind,
        int CollectionIndex,
        int ItemIndex,
        int FieldIndex,
        string Key,
        string? Value,
        PluginSettingOption? SelectedOption,
        // A secret edited back to its baseline text still differs from an
        // untouched one, and only the draft carries that distinction until save.
        bool SecretModified
    );
}

public sealed record PluginFailureRow(string FolderName, string Message);

/// <summary>A plugin-defined command button in the plugin's settings panel.</summary>
public sealed class PluginSettingsActionRow : ObservableObject
{
    public PluginSettingsActionRow(PluginRow owner, PluginSettingsAction action)
    {
        Owner = owner;
        Id = action.Id;
        Label = action.Label;
        Description = action.Description ?? string.Empty;
        IsEnabled = action.IsEnabled;
        ConfirmationMessage = action.ConfirmationMessage;
    }

    public PluginRow Owner { get; }
    public string Id { get; }
    public string Label { get; private set; }
    public string Description { get; private set; }
    public bool HasDescription => Description.Length > 0;
    private bool IsEnabled { get; }
    public string? ConfirmationMessage { get; private set; }

    internal void Relabel(PluginSettingsAction action)
    {
        Label = action.Label;
        Description = action.Description ?? string.Empty;
        ConfirmationMessage = action.ConfirmationMessage;
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(ConfirmationMessage));
    }
    // A disabled plugin's running action is cancelled on the next refresh, so none may start.
    public bool CanRun => IsEnabled && Owner is { IsEnabled: true, IsActionRunning: false };

    internal void NotifyCanRunChanged() => OnPropertyChanged(nameof(CanRun));
}

public sealed partial class PluginSettingFieldRow : ObservableObject
{
    private readonly PluginSettingOption[] _advertisedOptions;

    [ObservableProperty]
    private bool _boolValue;

    private readonly ObservableCollection<PluginSettingOption> _options;

    [ObservableProperty]
    private PluginSettingOption? _selectedOption;

    // Prevents infinite cycling: Value↔BoolValue two-way sync would otherwise loop.
    private bool _syncingBoolValue;

    // Keeps dropdown Value↔SelectedOption changes atomic and prevents recursive synchronization.
    private bool _syncingOptionValue;

    private PluginSettingOption? _unavailableOption;

    [ObservableProperty]
    private string _value;

    public PluginSettingFieldRow(
        string key,
        string label,
        string description,
        string placeholder,
        IReadOnlyList<PluginSettingOption> options,
        bool isSecret,
        PluginSettingKind kind,
        string value
    )
    {
        Key = key;
        Label = label;
        Description = description;
        Placeholder = placeholder;
        Kind = ResolveKind(kind, options, isSecret);
        IsSecretMultiline = isSecret && Kind == PluginSettingKind.Multiline;
        MultilinePasswordChar = IsSecretMultiline ? '•' : '\0';
        _advertisedOptions = options.ToArray();
        _options = new ObservableCollection<PluginSettingOption>(_advertisedOptions);
        Options = new ReadOnlyObservableCollection<PluginSettingOption>(_options);
        _value = value;
        _selectedOption = _advertisedOptions.FirstOrDefault(option => option.Value == value);
        if (
            _selectedOption is null
            && Kind == PluginSettingKind.Dropdown
            && !string.IsNullOrEmpty(_value)
        )
        {
            _unavailableOption = new PluginSettingOption(_value, _value);
            _options.Insert(0, _unavailableOption);
            _selectedOption = _unavailableOption;
        }

        _selectedOption ??= Options.Count > 0 ? Options[0] : null;
        if (_selectedOption is not null && string.IsNullOrEmpty(_value))
        {
            _value = _selectedOption.Value;
        }

        _boolValue = string.Equals(_value, "true", StringComparison.OrdinalIgnoreCase);
    }

    public string Key { get; }
    public string Label { get; private set; }
    public string Description { get; private set; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string Placeholder { get; private set; }
    public ReadOnlyObservableCollection<PluginSettingOption> Options { get; }

    internal PluginSettingOption? FindOption(string value) =>
        Options.FirstOrDefault(option => option.Value == value);

    /// <summary>Shows what the plugin stored for <paramref name="submitted" />, unless the field was edited since.</summary>
    internal void ShowStoredValue(PluginRow.PluginSettingsDraftEntry submitted, string stored)
    {
        // Typed again is an edit, even with the same text.
        if (IsEditedSinceSubmission || Value != submitted.Value)
        {
            return;
        }

        Value = stored;
        ResetUserModifiedState();
    }

    /// <summary>An untouched field showing <paramref name="value" />, as a settings load would build it.</summary>
    internal PluginSettingFieldRow WithStoredValue(string value) =>
        new(Key, Label, Description, Placeholder, Options, IsSecretKind || IsSecretMultiline, Kind, value);

    /// <summary>
    ///     Takes the definition's text in the current language and keeps the value and the option
    ///     set as they are; only options whose value is still advertised get the new label.
    /// </summary>
    internal void Relabel(PluginSettingDefinition definition)
    {
        Label = definition.Label;
        Description = definition.Description ?? string.Empty;
        Placeholder = definition.Placeholder ?? string.Empty;
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(Placeholder));

        var selected = SelectedOption;
        // Replacing the selected item makes the ComboBox push null; the guard keeps that from clearing Value.
        _syncingOptionValue = true;
        try
        {
            for (var i = 0; i < _advertisedOptions.Length; i++)
            {
                var current = _advertisedOptions[i];
                var replacement = definition.Options?.FirstOrDefault(option => option.Value == current.Value);
                if (replacement is null || replacement == current)
                {
                    continue;
                }

                _advertisedOptions[i] = replacement;
                var index = _options.IndexOf(current);
                if (index >= 0)
                {
                    _options[index] = replacement;
                }

                if (selected == current)
                {
                    selected = replacement;
                }
            }

            SelectedOption = selected;
        }
        finally
        {
            _syncingOptionValue = false;
        }
    }
    public PluginSettingKind Kind { get; }
    public char MultilinePasswordChar { get; }
    public bool IsSecretMultiline { get; }

    // Fluent's built-in reveal button cannot attach to a multiline TextBox
    // (its style requires AcceptsReturn=False), so secret multiline fields get
    // an explicit toggle bound to RevealPassword instead.
    [ObservableProperty]
    private bool _revealSecretMultiline;

    public bool IsTextKind => Kind == PluginSettingKind.Text;
    public bool IsSecretKind => Kind == PluginSettingKind.Secret;
    public bool IsDropdownKind => Kind == PluginSettingKind.Dropdown;
    public bool IsBooleanKind => Kind == PluginSettingKind.Boolean;
    public bool IsMultilineKind => Kind == PluginSettingKind.Multiline;

    public bool IsHidden => Key.StartsWith("__", StringComparison.Ordinal);

    private static PluginSettingKind ResolveKind(
        PluginSettingKind kind,
        IReadOnlyList<PluginSettingOption> options,
        bool isSecret
    )
    {
        if (kind != PluginSettingKind.Auto)
        {
            return kind;
        }

        if (options.Count > 0)
        {
            return PluginSettingKind.Dropdown;
        }

        return isSecret ? PluginSettingKind.Secret : PluginSettingKind.Text;
    }

    partial void OnSelectedOptionChanged(PluginSettingOption? value)
    {
        if (_syncingOptionValue)
        {
            return;
        }

        if (Kind != PluginSettingKind.Dropdown)
        {
            if (value is not null && _value != value.Value)
            {
                Value = value.Value;
            }

            return;
        }

        _syncingOptionValue = true;
        try
        {
            Value = value?.Value ?? string.Empty;
            RemoveUnavailableOptionIfDeselected(value);
        }
        finally
        {
            _syncingOptionValue = false;
        }
    }

    partial void OnValueChanged(string value)
    {
        // Only edits routed through the bound setter reach here; initial population
        // assigns the backing field directly and then resets this flag.
        IsUserModified = true;
        IsEditedSinceSubmission = true;

        if (Kind == PluginSettingKind.Dropdown && !_syncingOptionValue)
        {
            _syncingOptionValue = true;
            try
            {
                SynchronizeDropdownSelection(value);
            }
            finally
            {
                _syncingOptionValue = false;
            }
        }
        else if (Kind != PluginSettingKind.Dropdown && Options.Count > 0)
        {
            var option = Options.FirstOrDefault(candidate => candidate.Value == value);
            if (!Equals(_selectedOption, option))
            {
                SelectedOption = option;
            }
        }

        if (_syncingBoolValue)
        {
            return;
        }

        _syncingBoolValue = true;
        BoolValue = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        _syncingBoolValue = false;
    }

    partial void OnBoolValueChanged(bool value)
    {
        if (_syncingBoolValue)
        {
            return;
        }

        _syncingBoolValue = true;
        Value = value ? "true" : "false";
        _syncingBoolValue = false;
    }

    private void SynchronizeDropdownSelection(string value)
    {
        var advertisedOption = _advertisedOptions.FirstOrDefault(
            option => option.Value == value
        );
        if (advertisedOption is not null)
        {
            SelectedOption = advertisedOption;
            RemoveUnavailableOptionIfDeselected(advertisedOption);
            return;
        }

        if (string.IsNullOrEmpty(value))
        {
            SelectedOption = null;
            RemoveUnavailableOptionIfDeselected(null);
            return;
        }

        if (_unavailableOption?.Value == value)
        {
            SelectedOption = _unavailableOption;
            return;
        }

        var previousUnavailableOption = _unavailableOption;
        _unavailableOption = new PluginSettingOption(value, value);
        _options.Insert(0, _unavailableOption);
        SelectedOption = _unavailableOption;
        if (previousUnavailableOption is not null)
        {
            _options.Remove(previousUnavailableOption);
        }
    }

    private void RemoveUnavailableOptionIfDeselected(PluginSettingOption? selectedOption)
    {
        if (
            _unavailableOption is null
            || ReferenceEquals(selectedOption, _unavailableOption)
        )
        {
            return;
        }

        var unavailableOption = _unavailableOption;
        _unavailableOption = null;
        _options.Remove(unavailableOption);
    }
}

internal sealed record PluginCategoryInfo(string Key, string DisplayName, int SortOrder);

internal static class PluginCategories
{
    public static PluginCategoryInfo Resolve(PluginCategory category)
    {
        return category switch
        {
            PluginCategory.Transcription => new PluginCategoryInfo(
                "transcription",
                Loc.Instance["Plugins.CategoryTranscription"],
                0
            ),
            PluginCategory.Llm => new PluginCategoryInfo(
                "llm",
                Loc.Instance["Plugins.CategoryLlm"],
                1
            ),
            PluginCategory.Tts => new PluginCategoryInfo(
                "tts",
                Loc.Instance["Plugins.CategoryTts"],
                2
            ),
            PluginCategory.PostProcessing => new PluginCategoryInfo(
                "post-processing",
                Loc.Instance["Plugins.CategoryPostProcessing"],
                3
            ),
            PluginCategory.Action => new PluginCategoryInfo(
                "action",
                Loc.Instance["Plugins.CategoryAction"],
                4
            ),
            PluginCategory.Memory => new PluginCategoryInfo(
                "memory",
                Loc.Instance["Plugins.CategoryMemory"],
                5
            ),
            PluginCategory.Integration => new PluginCategoryInfo(
                "integration",
                Loc.Instance["Plugins.CategoryIntegration"],
                6
            ),
            PluginCategory.Utility => new PluginCategoryInfo(
                "utility",
                Loc.Instance["Plugins.CategoryUtility"],
                7
            ),
            _ => new PluginCategoryInfo(
                "unknown",
                Loc.Instance["Plugins.CategoryUnknown"],
                8
            ),
        };
    }
}

internal enum PluginRevealResult
{
    Revealed,
    NotInstalled,
    Superseded,
}
