using System.ComponentModel;
using System.Reflection;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.Telemetry;
using TypeWhisper.Linux.Tests.Telemetry;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>
///     Covers plugin settings actions in <see cref="PluginsSectionViewModel" />: loading the
///     buttons, confirmation, saving pending settings first, running without the validation
///     time limit, cancellation, activity progress and rows rebuilt while an action runs.
/// </summary>
public sealed class PluginSettingsActionsViewModelTests : IDisposable
{
    private const string TestPluginId = "com.test.actions";
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromSeconds(5);

    private readonly string _tempDir = Path.Join(Path.GetTempPath(), "tw-vm-actions-" + Guid.NewGuid().ToString("N"));

    public PluginSettingsActionsViewModelTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch
        {
            // Best-effort cleanup for temp test directories.
        }
    }

    [Fact]
    public async Task Expand_LoadsActionsWithTheirState()
    {
        var plugin = new FakeActionsPlugin();
        var (vm, row) = await CreateExpandedAsync(plugin);

        Assert.True(row.HasActions);
        Assert.Equal(["download", "remove"], row.Actions.Select(action => action.Id));
        Assert.Equal("Download files", row.Actions[0].Label);
        Assert.True(row.Actions[0].HasDescription);
        Assert.True(row.Actions[0].CanRun);
        Assert.False(row.Actions[1].CanRun);
        Assert.False(row.IsActionRunning);
        Assert.Same(vm, row.Owner);
    }

    [Fact]
    public async Task RunAction_SavesPendingSettingsFirstThenShowsResultAndReloadsActions()
    {
        var plugin = new FakeActionsPlugin();
        var (vm, row) = await CreateExpandedAsync(plugin);
        row.SettingFields.Single().Value = "accepted";
        var reads = plugin.ActionReads;

        await vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);

        Assert.Equal(["set value=accepted", "run download"], plugin.Calls);
        var current = CurrentRow(vm);
        Assert.Equal("download done", current.Status);
        Assert.True(plugin.ActionReads > reads);
        Assert.False(current.IsActionRunning);
    }

    [Fact]
    public async Task ConfirmableAction_RunsOnlyAfterConfirmation()
    {
        var plugin = new FakeActionsPlugin { RemoveEnabled = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        var remove = row.Actions[1];

        await vm.RunSettingsActionCommand.ExecuteAsync(remove);
        Assert.Same(remove, row.PendingAction);
        Assert.True(row.HasPendingAction);
        Assert.DoesNotContain("run remove", plugin.Calls);

        vm.DismissSettingsActionConfirmationCommand.Execute(row);
        Assert.False(row.HasPendingAction);

        // A double click on the original button only asks again.
        await vm.RunSettingsActionCommand.ExecuteAsync(remove);
        await vm.RunSettingsActionCommand.ExecuteAsync(remove);
        Assert.DoesNotContain("run remove", plugin.Calls);
        Assert.Same(remove, row.PendingAction);

        await vm.ConfirmSettingsActionCommand.ExecuteAsync(row);

        Assert.Contains("run remove", plugin.Calls);
        Assert.Equal("remove done", CurrentRow(vm).Status);
    }

    [Fact]
    public async Task RunningAction_DisablesActionsShowsActivityAndCanBeCancelled()
    {
        var plugin = new FakeActionsPlugin { HoldUntilCancelled = true };
        var (vm, row) = await CreateExpandedAsync(plugin);

        var run = vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);
        await plugin.Started.Task.WaitAsync(s_hangGuard);

        Assert.True(row.IsActionRunning);
        Assert.All(row.Actions, action => Assert.False(action.CanRun));
        Assert.Equal(Loc.Instance["Plugins.ActionRunning"], row.ActivityMessage);
        Assert.True(row.IsActivityIndeterminate);

        plugin.ReportActivity("Downloading", 0.5);
        Assert.Equal("Downloading", row.ActivityMessage);
        Assert.Equal(50, row.ActivityPercent);
        Assert.False(row.IsActivityIndeterminate);

        vm.CancelSettingsActionCommand.Execute(row);
        await run.WaitAsync(s_hangGuard);

        var current = CurrentRow(vm);
        Assert.Equal(Loc.Instance["Plugins.ActionCancelled"], current.Status);
        Assert.False(current.IsActionRunning);
        Assert.Null(current.ActivityMessage);
        Assert.True(current.Actions[0].CanRun);
    }

    [Fact]
    public async Task SecondClickWhileSettingsSave_DoesNotStartAnotherRun()
    {
        var saveGate = new TaskCompletionSource();
        var plugin = new FakeActionsPlugin { SaveGate = saveGate.Task };
        var (vm, row) = await CreateExpandedAsync(plugin);

        var first = vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);
        var second = vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);
        Assert.True(row.IsActionRunning);
        saveGate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(s_hangGuard);

        Assert.Single(plugin.Calls, call => call == "run download");
        Assert.False(CurrentRow(vm).IsActionRunning);
    }

    [Fact]
    public async Task EditsMadeWhileAnActionRuns_AreKept()
    {
        var plugin = new FakeActionsPlugin { HoldUntilCancelled = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        var run = vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);
        await plugin.Started.Task.WaitAsync(s_hangGuard);
        var reads = plugin.ActionReads;

        row.SettingFields.Single().Value = "edited during download";
        vm.CancelSettingsActionCommand.Execute(row);
        await run.WaitAsync(s_hangGuard);

        var current = CurrentRow(vm);
        Assert.Equal("edited during download", current.SettingFields.Single().Value);
        Assert.Equal(Loc.Instance["Plugins.ActionCancelled"], current.Status);
        Assert.True(plugin.ActionReads > reads);
        Assert.False(current.IsActionRunning);
    }

    [Fact]
    public async Task ActionSave_ShowsTheValueThePluginStored()
    {
        var plugin = new FakeActionsPlugin { HoldUntilCancelled = true, NormalizeValue = value => value.Trim() };
        var (vm, row) = await CreateExpandedAsync(plugin);
        row.SettingFields.Single().Value = " edited ";

        var run = vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);
        await plugin.Started.Task.WaitAsync(s_hangGuard);

        Assert.Equal("edited", row.SettingFields.Single().Value);
        Assert.False(row.HasUnsavedSettings);
        row.SettingFields.Single().Value = " edited ";
        Assert.True(row.HasUnsavedSettings);
        vm.CancelSettingsActionCommand.Execute(row);
        await run.WaitAsync(s_hangGuard);
    }

    [Fact]
    public async Task UnsavedCollectionEdits_SurviveAnAction()
    {
        var plugin = new FakeCollectionActionsPlugin();
        var (vm, row) = await CreateExpandedAsync(plugin);
        row.SettingFields.Single().Value = "saved by the action";
        row.Collections.Single().Items.Single().Fields.Single(field => field.Key == "name").Value = "draft";

        await vm.RunSettingsActionCommand.ExecuteAsync(row.Actions.Single());

        var current = CurrentRow(vm);
        Assert.Equal("ran", current.Status);
        Assert.Equal("saved by the action", plugin.Value);
        Assert.Equal(0, plugin.CollectionSaves);
        Assert.Equal("draft", current.Collections.Single().Items.Single().Fields.Single(field => field.Key == "name").Value);
        Assert.True(current.HasUnsavedSettings);
    }

    [Fact]
    public async Task ValuesSavedByTheAction_AreReloadedFromThePlugin()
    {
        var plugin = new FakeActionsPlugin { NormalizeValue = value => value.Trim() };
        var (vm, row) = await CreateExpandedAsync(plugin);
        row.SettingFields.Single().Value = "  padded  ";

        await vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);

        var current = CurrentRow(vm);
        Assert.Equal("padded", current.SettingFields.Single().Value);
        Assert.False(current.HasUnsavedSettings);
    }

    [Fact]
    public async Task DisabledPlugin_DoesNotStartActions()
    {
        var plugin = new FakeActionsPlugin();
        var (vm, row) = await CreateExpandedAsync(plugin, enabled: false);

        Assert.False(row.Actions[0].CanRun);
        await vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);

        Assert.DoesNotContain("run download", plugin.Calls);
        Assert.False(row.IsActionRunning);
    }

    [Fact]
    public async Task PluginReplacedWhileSettingsSave_IsNotRun()
    {
        var saveGate = new TaskCompletionSource();
        var plugin = new FakeActionsPlugin { SaveGate = saveGate.Task };
        var (vm, row) = await CreateExpandedAsync(plugin);

        var run = vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);
        // The manager changes first; the view model's refresh has not run yet.
        ReplaceLoadedPlugins(vm, new FakeActionsPlugin());
        saveGate.SetResult();
        await run.WaitAsync(s_hangGuard);

        Assert.DoesNotContain("run download", plugin.Calls);
        Assert.Equal(Loc.Instance["Plugins.ActionCancelled"], row.Status);
    }

    [Fact]
    public async Task RunAction_IsNotBoundByTheValidationTimeout()
    {
        var plugin = new FakeActionsPlugin { Delay = TimeSpan.FromMilliseconds(200) };
        var (vm, row) = await CreateExpandedAsync(plugin, validationTimeout: TimeSpan.FromMilliseconds(40));

        await vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);

        Assert.Equal("download done", CurrentRow(vm).Status);
    }

    [Fact]
    public async Task FailingAction_IsLoggedAndReported()
    {
        var plugin = new FakeActionsPlugin { Failure = new InvalidOperationException("boom") };
        var errorLog = new ErrorLogService(_tempDir);
        var (vm, row) = await CreateExpandedAsync(plugin, errorLog: errorLog);

        await vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);

        Assert.Equal(Loc.Instance["Plugins.ActionFailed"], CurrentRow(vm).Status);
        Assert.Contains(errorLog.Entries, entry => entry.Message.Contains("boom"));
    }

    [Fact]
    public async Task FailingAction_ReachesDiagnosticsWithoutItsMessageOrItemId()
    {
        var reporter = new RecordingReporter();
        var plugin = new FakeActionsPlugin
        {
            ActionPrefix = "profile-7/",
            Failure = new InvalidOperationException("secret response body",
                new Win32Exception(2)),
        };
        var (vm, row) = await CreateExpandedAsync(plugin, diagnostics: reporter);

        await vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);

        var capture = Assert.Single(reporter.Captures);
        Assert.Same(plugin.Failure, capture.Exception);
        Assert.Equal("plugin.settings", capture.Operation);
        Assert.Equal(new Dictionary<string, string>
        {
            ["plugin.id"] = TestPluginId,
            ["plugin.stage"] = "run-settings-action",
            ["plugin.action"] = "download",
        }, capture.Tags);
    }

    [Fact]
    public async Task TimedOutBoundary_ReachesDiagnosticsAsATimeout()
    {
        var reporter = new RecordingReporter();
        var plugin = new FakeActionsPlugin { HangValidation = true };
        var (vm, row) = await CreateExpandedAsync(
            plugin, validationTimeout: TimeSpan.FromMilliseconds(40), diagnostics: reporter);

        await vm.ValidateSettingsCommand.ExecuteAsync(row);

        var capture = Assert.Single(reporter.Captures);
        Assert.IsType<TimeoutException>(capture.Exception);
        Assert.Equal("validate-settings", capture.Tags!["plugin.stage"]);
        Assert.Equal("timed_out", capture.Tags["outcome"]);
        Assert.False(capture.Tags.ContainsKey("plugin.action"));
    }

    [Theory]
    [InlineData("download", "download")]
    [InlineData("<profile>/refresh", "refresh")]
    [InlineData("test:0f8fad5b", "test")]
    [InlineData("a/b/remove-runtime", "remove-runtime")]
    [InlineData("test:private/customer-name", "other")]
    [InlineData("customer-name", "other")]
    [InlineData("Refresh", "other")]
    [InlineData("", "other")]
    public void ActionIds_AreReducedToTheirActionName(string actionId, string expected) =>
        Assert.Equal(expected, PluginsSectionViewModel.DiagnosticActionName(actionId));

    [Fact]
    public async Task RowsRebuiltDuringAnAction_KeepShowingItAsRunning()
    {
        var plugin = new FakeActionsPlugin { HoldUntilCancelled = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        var run = vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);
        await plugin.Started.Task.WaitAsync(s_hangGuard);

        InvokeRefresh(vm);
        var rebuilt = CurrentRow(vm);
        await WaitUntilAsync(() => rebuilt.HasActions);

        Assert.NotSame(row, rebuilt);
        Assert.True(rebuilt.IsActionRunning);
        Assert.False(plugin.Cancelled);

        vm.CancelSettingsActionCommand.Execute(rebuilt);
        await run.WaitAsync(s_hangGuard);
        Assert.False(CurrentRow(vm).IsActionRunning);
    }

    [Fact]
    public async Task ReplacedPlugin_CancelsItsRunningAction()
    {
        var plugin = new FakeActionsPlugin { HoldUntilCancelled = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        var run = vm.RunSettingsActionCommand.ExecuteAsync(row.Actions[0]);
        await plugin.Started.Task.WaitAsync(s_hangGuard);

        ReplaceLoadedPlugins(vm, new FakeActionsPlugin());
        InvokeRefresh(vm);
        await run.WaitAsync(s_hangGuard);

        Assert.True(plugin.Cancelled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogSettings_SaveAndValidateSubmitOneSnapshotAndKeepLaterEdits(bool validate)
    {
        var plugin = new FakeCatalogPlugin { HoldFlatSave = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        var fields = row.Collections.Single().Items.Single().Fields;
        var name = fields.Single(field => field.Key == "name");
        var key = fields.Single(field => field.Key == "api-key");
        name.Value = "submitted";
        key.Value = "submitted-key";
        var operation = validate
            ? vm.ValidateSettingsCommand.ExecuteAsync(row)
            : vm.SaveSettingsCommand.ExecuteAsync(row);
        await plugin.SaveStarted.Task.WaitAsync(s_hangGuard);
        row.SettingFields.Single().Value = "next-model";
        name.Value = "later";
        key.Value = "later-key";
        plugin.SaveRelease.SetResult();
        await operation.WaitAsync(s_hangGuard);

        Assert.Equal("submitted", plugin.CollectionValue);
        Assert.Equal("submitted-key", plugin.CollectionKey);
        Assert.Equal(validate ? "submitted-key" : null, plugin.ValidatedKey);
        Assert.Equal("old-model", plugin.SelectedModel);
        Assert.Equal("next-model", CurrentRow(vm).SettingFields.Single().Value);
        var current = CurrentRow(vm).Collections.Single().Items.Single().Fields;
        Assert.Equal("later", current.Single(field => field.Key == "name").Value);
        Assert.Equal("later-key", current.Single(field => field.Key == "api-key").Value);
        Assert.True(CurrentRow(vm).HasUnsavedSettings);
    }

    [Fact]
    public async Task CatalogSettings_ValidateKeepsNewSecretTypedDuringValidation()
    {
        var plugin = new FakeCatalogPlugin { HoldValidation = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        var key = row.Collections.Single().Items.Single().Fields.Single(field => field.Key == "api-key");
        key.Value = "submitted-key";
        var operation = vm.ValidateSettingsCommand.ExecuteAsync(row);
        await plugin.Started.Task.WaitAsync(s_hangGuard);
        key.Value = "next-key";
        InvokeRefresh(vm);
        plugin.Release.SetResult();
        await operation.WaitAsync(s_hangGuard);

        Assert.Equal("submitted-key", plugin.ValidatedKey);
        Assert.Equal("next-key", CurrentRow(vm).Collections.Single().Items.Single()
            .Fields.Single(field => field.Key == "api-key").Value);
        Assert.True(CurrentRow(vm).HasUnsavedSettings);
    }

    [Fact]
    public async Task SaveSettings_SavedCatalogWarningSurvivesReloadAndClearsOnRetry()
    {
        const string warning = "Profiles saved. Office rejected the key.";
        var plugin = new FakeCatalogPlugin { SaveMessage = warning };
        var (vm, row) = await CreateExpandedAsync(plugin);
        row.Collections.Single().Items.Single().Fields.Single(field => field.Key == "name").Value = "Office";

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal(warning, CurrentRow(vm).Status);
        Assert.Equal("Office", plugin.CollectionValue);
        Assert.False(CurrentRow(vm).HasUnsavedSettings);
        plugin.SaveMessage = "";
        await vm.SaveSettingsCommand.ExecuteAsync(CurrentRow(vm));
        Assert.Equal(Loc.Instance["Plugins.SettingsSaved"], CurrentRow(vm).Status);
    }

    [Fact]
    public async Task ExpandingSettings_DoesNotRefreshOrSaveProviderModelCatalog()
    {
        var plugin = new FakeCatalogPlugin();
        var loaded = TestPluginManagerFactory.CreateLoadedPlugin(_tempDir, plugin.PluginId, plugin);
        var manager = TestPluginManagerFactory.Create(
            loadedPlugins: [loaded],
            activatedPluginIds: [plugin.PluginId]
        );
        var vm = new PluginsSectionViewModel(
            manager,
            new ErrorLogService(_tempDir),
            TimeSpan.FromSeconds(5),
            postToUi: action => action()
        );
        var row = vm.EnabledGroups.Concat(vm.DisabledGroups)
            .SelectMany(group => group.Plugins)
            .Single(candidate => candidate.Id == plugin.PluginId);

        await vm.ToggleExpandedCommand.ExecuteAsync(row);

        Assert.Equal(0, plugin.RefreshCount);
        Assert.Equal(0, plugin.SaveCount);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(row);
        Assert.Equal(1, plugin.RefreshCount);
        Assert.Equal(0, plugin.SaveCount);
        Assert.Equal("current-model", plugin.SelectedModel);
        Assert.Contains(plugin.CachedModels, model => model == "current-model");

        plugin.FailRefresh = true;
        await vm.RefreshModelCatalogCommand.ExecuteAsync(row);
        Assert.Equal(Loc.Instance["Plugins.ModelRefreshFailed"], row.Status);
        Assert.Equal(["current-model"], plugin.CachedModels);
    }

    [Fact]
    public async Task RefreshCatalog_PreservesEditsAndRunningStateAcrossAmbientRebuild()
    {
        var plugin = new FakeCatalogPlugin { HoldRefresh = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        row.Collections.Single().Items.Single().Fields.Single(field => field.Key == "name").Value = "saved-before-refresh";
        var refresh = vm.RefreshModelCatalogCommand.ExecuteAsync(row);
        await plugin.Started.Task.WaitAsync(s_hangGuard);
        Assert.Equal("saved-before-refresh", plugin.CollectionValue);
        InvokeRefresh(vm);
        var rebuilt = CurrentRow(vm);
        Assert.Same(row, rebuilt);
        Assert.True(rebuilt.IsRefreshingModels);
        Assert.False(rebuilt.CanRefreshModels);
        rebuilt.SettingFields.Single().Value = "draft-during-refresh";
        rebuilt.Collections.Single().Items.Single().Fields.Single(field => field.Key == "name").Value = "collection-draft";
        InvokeRefresh(vm);
        Assert.Same(rebuilt, CurrentRow(vm));
        plugin.Release.SetResult();
        await refresh.WaitAsync(s_hangGuard);
        Assert.Equal("draft-during-refresh", CurrentRow(vm).SettingFields.Single().Value);
        Assert.Equal("collection-draft", CurrentRow(vm).Collections.Single().Items.Single().Fields.Single(field => field.Key == "name").Value);
        Assert.True(CurrentRow(vm).HasUnsavedSettings);
        Assert.False(CurrentRow(vm).IsRefreshingModels);
    }

    [Fact]
    public async Task RefreshCatalog_ReplacedPluginRowDoesNotInheritTheRefresh()
    {
        var plugin = new FakeCatalogPlugin { HoldRefresh = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        var refresh = vm.RefreshModelCatalogCommand.ExecuteAsync(row);
        await plugin.Started.Task.WaitAsync(s_hangGuard);
        ReplaceLoadedPlugins(vm, new FakeCatalogPlugin());
        InvokeRefresh(vm);
        var replaced = CurrentRow(vm);
        Assert.NotSame(row, replaced);
        Assert.False(replaced.IsRefreshingModels);
        await WaitUntilAsync(() => replaced.CanEditSettings);
        Assert.True(replaced.CanRefreshModels);
        plugin.Release.SetResult();
        await refresh.WaitAsync(s_hangGuard);
        Assert.Same(replaced, CurrentRow(vm));
        Assert.False(replaced.IsRefreshingModels);
        Assert.True(replaced.CanRefreshModels);
    }

    [Fact]
    public async Task RefreshCatalog_RefusalBelongsToTheDraftTakenBeforeSavingFlatFields()
    {
        var plugin = new FakeCatalogPlugin { HoldFlatSave = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        var name = row.Collections.Single().Items.Single().Fields.Single(field => field.Key == "name");
        name.Value = "";
        var refresh = vm.RefreshModelCatalogCommand.ExecuteAsync(row);
        await plugin.SaveStarted.Task.WaitAsync(s_hangGuard);
        name.Value = "corrected";
        plugin.SaveRelease.SetResult();
        await refresh.WaitAsync(s_hangGuard);

        Assert.Equal(0, plugin.RefreshCount);
        Assert.False(row.IsSaveRefused);
        Assert.Equal("corrected", name.Value);
        Assert.True(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task RefreshCatalog_EditsMadeDuringTheSaveStayUnsaved()
    {
        var plugin = new FakeCatalogPlugin { HoldSave = true };
        var (vm, row) = await CreateExpandedAsync(plugin);
        row.Collections.Single().Items.Single().Fields.Single(field => field.Key == "name").Value = "submitted";
        var refresh = vm.RefreshModelCatalogCommand.ExecuteAsync(row);
        await plugin.SaveStarted.Task.WaitAsync(s_hangGuard);
        row.SettingFields.Single().Value = "typed-during-save";
        plugin.SaveRelease.SetResult();
        await refresh.WaitAsync(s_hangGuard);
        Assert.Equal("submitted", plugin.CollectionValue);
        Assert.Equal(1, plugin.RefreshCount);
        Assert.Equal("typed-during-save", CurrentRow(vm).SettingFields.Single().Value);
        Assert.True(CurrentRow(vm).HasUnsavedSettings);
    }

    private async Task<(PluginsSectionViewModel Vm, PluginRow Row)> CreateExpandedAsync(
        ITypeWhisperPlugin plugin,
        TimeSpan? validationTimeout = null,
        ErrorLogService? errorLog = null,
        bool enabled = true,
        IDiagnosticsReporter? diagnostics = null)
    {
        var loaded = TestPluginManagerFactory.CreateLoadedPlugin(_tempDir, TestPluginId, plugin);
        var manager = TestPluginManagerFactory.Create(
            loadedPlugins: [loaded],
            activatedPluginIds: enabled ? [TestPluginId] : []);
        var vm = new PluginsSectionViewModel(
            manager,
            errorLog ?? new ErrorLogService(_tempDir),
            TimeSpan.FromSeconds(5),
            validationTimeout,
            // Synchronous post: mirrors the real Dispatcher.UIThread serialization
            // without a headless dispatcher to pump.
            action => action(),
            diagnostics);
        var row = CurrentRow(vm);
        await vm.ToggleExpandedCommand.ExecuteAsync(row);
        return (vm, row);
    }

    private static PluginRow CurrentRow(PluginsSectionViewModel vm) =>
        vm.EnabledGroups.Concat(vm.DisabledGroups).SelectMany(group => group.Plugins).First(row => row.Id == TestPluginId);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + s_hangGuard;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    private static void InvokeRefresh(PluginsSectionViewModel vm) =>
        (typeof(PluginsSectionViewModel).GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)
         ?? throw new MissingMethodException(nameof(PluginsSectionViewModel), "Refresh")).Invoke(vm, null);

    // PluginManager has no public seam for swapping a loaded instance; reflection mirrors a reload.
    private void ReplaceLoadedPlugins(PluginsSectionViewModel vm, ITypeWhisperPlugin replacement)
    {
        var manager = (PluginManager)typeof(PluginsSectionViewModel)
            .GetField("_pluginManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!;
        var field = typeof(PluginManager).GetField("_allPlugins", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new MissingFieldException(nameof(PluginManager), "_allPlugins");
        field.SetValue(manager, new List<LoadedPlugin> { TestPluginManagerFactory.CreateLoadedPlugin(_tempDir, TestPluginId, replacement) });
    }

    private sealed class FakeCollectionActionsPlugin
        : ITypeWhisperPlugin, IPluginSettingsProvider, IPluginCollectionSettingsProvider, IPluginSettingsActions
    {
        public string Value { get; private set; } = "initial";
        public int CollectionSaves { get; private set; }
        public string PluginId => TestPluginId;
        public string PluginName => "Collection actions";
        public string PluginVersion => "1.0.0";

        public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
            [new("value", "Value", Kind: PluginSettingKind.Text)];

        public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(Value);

        public Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
        {
            Value = value ?? string.Empty;
            return Task.CompletedTask;
        }

        public IReadOnlyList<PluginCollectionDefinition> GetCollectionDefinitions() =>
            [new("items", "Items", null, [new PluginSettingDefinition("name", "Name", Kind: PluginSettingKind.Text)], "name")];

        public Task<IReadOnlyList<PluginCollectionItem>> GetItemsAsync(string collectionKey, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PluginCollectionItem>>(
                [new PluginCollectionItem(new Dictionary<string, string?> { ["name"] = "saved" })]);

        public Task<PluginSettingsValidationResult> SetItemsAsync(
            string collectionKey,
            IReadOnlyList<PluginCollectionItem> items,
            CancellationToken ct = default)
        {
            CollectionSaves++;
            return Task.FromResult(new PluginSettingsValidationResult(true, "saved"));
        }

        public IReadOnlyList<PluginSettingsAction> GetSettingsActions() => [new("log", "Show log")];

        public Task<PluginSettingsValidationResult> ExecuteSettingsActionAsync(string actionId, CancellationToken ct) =>
            Task.FromResult(new PluginSettingsValidationResult(true, "ran"));

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class FakeActionsPlugin
        : ITypeWhisperPlugin, IPluginSettingsProvider, IPluginSettingsActions, IPluginSettingsActivity
    {
        private string _value = "initial";

        public bool RemoveEnabled { get; init; }
        public Task? SaveGate { get; init; }
        public Func<string, string>? NormalizeValue { get; init; }
        public bool HoldUntilCancelled { get; init; }
        public bool HangValidation { get; init; }
        public string ActionPrefix { get; init; } = "";
        public TimeSpan Delay { get; init; }
        public Exception? Failure { get; init; }
        public List<string> Calls { get; } = [];
        public int ActionReads { get; private set; }
        public bool Cancelled { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PluginId => TestPluginId;
        public string PluginName => "Actions";
        public string PluginVersion => "1.0.0";
        public double? SettingsProgress { get; private set; }

        public event Action<string?>? SettingsActivityChanged;

        public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
            [new("value", "Value", Kind: PluginSettingKind.Text)];

        public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(_value);

        public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
        {
            if (SaveGate is not null)
                await SaveGate;
            _value = NormalizeValue?.Invoke(value ?? string.Empty) ?? value ?? string.Empty;
            lock (Calls)
                Calls.Add($"set {key}={value}");
        }

        public IReadOnlyList<PluginSettingsAction> GetSettingsActions()
        {
            ActionReads++;
            return
            [
                new PluginSettingsAction(ActionPrefix + "download", "Download files", "Fetches the files."),
                new PluginSettingsAction(ActionPrefix + "remove", "Remove files", IsEnabled: RemoveEnabled, ConfirmationMessage: "Really remove?"),
            ];
        }

        public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
        {
            if (HangValidation)
                await Task.Delay(Timeout.Infinite, ct);
            return null;
        }

        public async Task<PluginSettingsValidationResult> ExecuteSettingsActionAsync(string actionId, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add($"run {actionId}");
            Started.TrySetResult();
            if (Failure is not null)
                throw Failure;
            try
            {
                if (HoldUntilCancelled)
                    await Task.Delay(Timeout.Infinite, ct);
                if (Delay > TimeSpan.Zero)
                    await Task.Delay(Delay, ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            return new PluginSettingsValidationResult(true, $"{actionId} done");
        }

        public void ReportActivity(string? message, double? progress)
        {
            SettingsProgress = progress;
            // Plugins report from worker threads.
            Task.Run(() => SettingsActivityChanged?.Invoke(message)).Wait(s_hangGuard);
        }

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class FakeCatalogPlugin : ITypeWhisperPlugin, IPluginSettingsProvider, IModelCatalogProvider, IPluginCollectionSettingsProvider
    {
        private readonly List<string> _cachedModels = ["old-model"];

        public string PluginId => "com.test.catalog";
        public string PluginName => "Catalog";
        public string PluginVersion => "1.0.0";
        public int RefreshCount { get; private set; }
        public int SaveCount { get; private set; }
        public bool FailRefresh { get; set; }
        public string SaveMessage { get; set; } = "";
        public bool HoldRefresh { get; init; }
        public bool HoldSave { get; init; }
        public bool HoldFlatSave { get; init; }
        public bool HoldValidation { get; init; }
        public string? CollectionKey { get; private set; }
        public string? ValidatedKey { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SaveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SaveRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string SelectedModel { get; private set; } = "old-model";
        public IReadOnlyList<string> CachedModels => _cachedModels;
        public string CollectionValue { get; private set; } = "saved";

        public IReadOnlyList<PluginCollectionDefinition> GetCollectionDefinitions() =>
            [new("items", "Items", null, [
                new PluginSettingDefinition("name", "Name", Kind: PluginSettingKind.Text),
                new PluginSettingDefinition("api-key", "Key", IsSecret: true),
            ], "name")];

        public Task<IReadOnlyList<PluginCollectionItem>> GetItemsAsync(string collectionKey, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PluginCollectionItem>>(
                [new PluginCollectionItem(new Dictionary<string, string?> { ["name"] = CollectionValue })]);

        public async Task<PluginSettingsValidationResult> SetItemsAsync(string collectionKey, IReadOnlyList<PluginCollectionItem> items, CancellationToken ct = default)
        {
            SaveStarted.TrySetResult();
            if (HoldSave)
                await SaveRelease.Task.WaitAsync(ct);
            if (string.IsNullOrEmpty(items.Single().Values["name"]))
                return new PluginSettingsValidationResult(false, "Name required");
            CollectionKey = items.Single().Values["api-key"] ?? CollectionKey;
            CollectionValue = items.Single().Values["name"] ?? "";
            return new PluginSettingsValidationResult(true, SaveMessage);
        }

        public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                "selectedModel",
                "Model",
                Options: _cachedModels.Select(model => new PluginSettingOption(model, model)).ToList(),
                Kind: PluginSettingKind.Dropdown
            ),
        ];

        public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(SelectedModel);

        public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
        {
            SaveCount++;
            if (HoldFlatSave)
            {
                SaveStarted.TrySetResult();
                await SaveRelease.Task.WaitAsync(ct);
            }
            SelectedModel = value ?? "";
        }

        public async Task RefreshModelCatalogAsync(CancellationToken ct = default)
        {
            RefreshCount++;
            Started.TrySetResult();
            if (HoldRefresh)
                await Release.Task.WaitAsync(ct);
            if (FailRefresh)
                throw new HttpRequestException("Controlled catalog failure");
            _cachedModels.Clear();
            _cachedModels.Add("current-model");
            SelectedModel = "current-model";
        }

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public void Dispose() { }
        public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
        {
            ValidatedKey = CollectionKey;
            Started.TrySetResult();
            if (HoldValidation)
                await Release.Task.WaitAsync(ct);
            return new PluginSettingsValidationResult(true, "Checked");
        }
    }

}
