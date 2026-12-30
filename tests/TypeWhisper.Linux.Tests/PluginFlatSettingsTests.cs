using System.Reflection;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class PluginFlatSettingsTests : IDisposable
{
    private const string Compatible = "com.typewhisper.openai-compatible";
    private readonly string _directory = Directory.CreateTempSubdirectory("tw-flat-settings-").FullName;
    private PluginManager? _manager;

    [Theory]
    [InlineData(Compatible, "9", "save", "2")]
    [InlineData(Compatible, "-1", "validate", "2")]
    [InlineData(Compatible, "-0.1", "refresh", "2")]
    [InlineData(Compatible, "2.1", "save", "2")]
    [InlineData(Compatible, "0,7", "save", "2")]
    [InlineData("com.typewhisper.cerebras", "NaN", "save", "2")]
    [InlineData("com.typewhisper.fireworks", "Infinity", "save", "2")]
    [InlineData("com.typewhisper.voxtral", "1.6", "save", "1.5")]
    public async Task InvalidTemperature_RejectsWholeFormBeforeAnySetter(
        string id, string invalid, string command, string maximum)
    {
        var plugin = new TestProvider(id);
        var (vm, row, log) = await ExpandAsync(plugin);
        Field(row, "textApi").Value = "responses";
        Field(row, "api-key").Value = "synthetic-key";
        Field(row, "temperature").Value = invalid;

        await (command switch
        {
            "validate" => vm.ValidateSettingsCommand.ExecuteAsync(row),
            "refresh" => vm.RefreshModelCatalogCommand.ExecuteAsync(row),
            _ => vm.SaveSettingsCommand.ExecuteAsync(row),
        });

        Assert.Empty(plugin.Writes);
        Assert.False(plugin.Contacted);
        Assert.False(row.IsRefreshingModels);
        Assert.Contains($"Enter a temperature from 0 to {maximum} using a decimal point.", row.Status);
        Assert.DoesNotContain("synthetic-key", row.Status);
        Assert.True(row.IsSaveRefused);
        Assert.False(row.ShowsStatus);
        Assert.Empty(log.Entries);
        Assert.True(row.HasUnsavedSettings);
        vm.RefreshExpandedSettings();
        Assert.Equal("responses", Field(row, "textApi").Value);
        Assert.Equal("synthetic-key", Field(row, "api-key").Value);
        Assert.Equal(invalid, Field(row, "temperature").Value);

        Field(row, "temperature").Value = maximum;
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        Assert.Equal(maximum, plugin.Writes["temperature"]);
        Assert.Equal("responses", plugin.Writes["textApi"]);
        Assert.Equal(Loc.Instance["Plugins.SettingsSaved"], row.Status);
        Assert.False(row.IsSaveRefused);
        Assert.False(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task InvalidTimeout_KeepsLaterDraftAndSavesNothing()
    {
        var plugin = new TestProvider(Compatible);
        var (vm, row, _) = await ExpandAsync(plugin);
        Field(row, "llmRequestTimeoutSeconds").Value = "abc";
        Field(row, "temperature").Value = "0.9";
        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Empty(plugin.Writes);
        Assert.Contains("LLM Request Timeout", row.Status);
        Assert.Contains("whole number", row.Status);
        Assert.DoesNotContain("abc", row.Status);
        Assert.Equal("abc", Field(row, "llmRequestTimeoutSeconds").Value);
        Assert.Equal("0.9", Field(row, "temperature").Value);

        // This provider accepts integer inputs and clamps them to its supported range.
        Field(row, "llmRequestTimeoutSeconds").Value = "7200";
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        Assert.Equal("0.9", plugin.Writes["temperature"]);
    }

    [Fact]
    public async Task DeploymentWithoutDatedVersion_StopsBeforeAnySetter()
    {
        var plugin = new TestProvider(Compatible);
        var (vm, row, _) = await ExpandAsync(plugin);
        Field(row, "apiVersion").Value = "2025-02-30";
        Field(row, "batchEndpoint").Value = "deployment-scoped";
        await vm.ValidateSettingsCommand.ExecuteAsync(row);

        Assert.Empty(plugin.Writes);
        Assert.False(plugin.Contacted);
        Assert.Contains("dated API version", row.Status);
        Field(row, "apiVersion").Value = "2025-03-01-preview";
        await vm.ValidateSettingsCommand.ExecuteAsync(row);
        Assert.True(plugin.Contacted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderFailure_ReportsSavedFieldsAndKeepsDraftWithoutEchoingSecrets(bool unexpected)
    {
        var plugin = new TestProvider("com.test.other") { RefuseKey = true, Unexpected = unexpected };
        var (vm, row, log) = await ExpandAsync(plugin);
        Field(row, "textApi").Value = "submitted-value";
        Field(row, "api-key").Value = "synthetic-key";
        Field(row, "temperature").Value = "provider-specific";
        await vm.ValidateSettingsCommand.ExecuteAsync(row);

        Assert.False(plugin.Contacted);
        Assert.Equal("textApi", Assert.Single(plugin.Writes).Key);
        Assert.Contains("The plugin accepted these fields before the error: Text API.", row.Status);
        Assert.Contains("API key", row.Status);
        Assert.Contains(unexpected ? "did not confirm" : "rejected", row.Status);
        Assert.True(row.IsSaveRefused);
        Assert.DoesNotContain("submitted-value", row.Status);
        Assert.DoesNotContain("synthetic-key", row.Status);
        Assert.DoesNotContain("raw provider detail", row.Status);
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains("synthetic-key")
            || entry.Message.Contains("raw provider detail"));
        Assert.Equal("synthetic-key", Field(row, "api-key").Value);
        Assert.Equal("provider-specific", Field(row, "temperature").Value);
        Assert.True(row.HasUnsavedSettings);

        plugin.RefuseKey = false;
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        Assert.Equal("provider-specific", plugin.Writes["temperature"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstFieldFailure_ShowsBesideSave(bool edited)
    {
        var plugin = new TestProvider("com.test.other") { FailFirst = true };
        var (vm, row, _) = await ExpandAsync(plugin);
        if (edited)
            Field(row, "textApi").Value = "draft";
        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.True(row.IsSaveRefused);
        Assert.Equal(Loc.Instance["Plugins.SettingsSaveFailed"], row.Status);
        Assert.Equal(edited ? "draft" : "", Field(row, "textApi").Value);

        vm.RefreshExpandedSettings();
        await row.ObservedSettingsLoad;
        Assert.True(row.IsSaveRefused);
        Refresh(vm);
        var visible = vm.EnabledGroups.SelectMany(group => group.Plugins).Single();
        await visible.ObservedSettingsLoad;
        Assert.True(visible.IsSaveRefused);
        Assert.Equal(Loc.Instance["Plugins.SettingsSaveFailed"], visible.Status);
    }

    [Fact]
    public async Task RefusalBeforeSwitchingOff_IsNotShownWhileOff()
    {
        var plugin = new TestProvider("com.test.other") { RefuseKey = true };
        var (vm, row, _) = await ExpandAsync(plugin);
        Field(row, "api-key").Value = "draft";
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        Assert.True(row.IsSaveRefused);

        await _manager!.DisablePluginAsync(plugin.PluginId);
        Refresh(vm);

        var visible = vm.DisabledGroups.SelectMany(group => group.Plugins).Single();
        Assert.Equal("draft", Field(visible, "api-key").Value);
        Assert.False(visible.IsSaveRefused);
        Assert.False(visible.ShowsStatus);
        Assert.True(visible.ShowsUnsavedWhileOffHint);
    }

    [Fact]
    public async Task RefusalAfterARefresh_ShowsBesideSaveOnTheVisibleRow()
    {
        var plugin = new TestProvider("com.test.other") { RefuseKey = true, HoldKey = NewSignal() };
        var (vm, row, _) = await ExpandAsync(plugin);
        var saving = vm.SaveSettingsCommand.ExecuteAsync(row);
        plugin.HoldRead = NewSignal();
        Refresh(vm);
        var visible = vm.EnabledGroups.SelectMany(group => group.Plugins).Single();
        Assert.NotSame(row, visible);

        plugin.HoldKey.SetResult();
        // Lets the refusal arrive while the replacement row is still loading.
        await Task.WhenAny(saving, Task.Delay(100));
        plugin.HoldRead.SetResult();
        await saving.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(visible.IsSaveRefused);
        Assert.Contains("rejected", visible.Status);
        Assert.True(visible.HasUnsavedSettings);
    }

    [Fact]
    public async Task RefusalAfterSwitchingOff_StaysInTheStatusLine()
    {
        var plugin = new TestProvider("com.test.other") { RefuseKey = true, HoldKey = NewSignal() };
        var (vm, row, _) = await ExpandAsync(plugin);
        var saving = vm.SaveSettingsCommand.ExecuteAsync(row);
        await _manager!.DisablePluginAsync(plugin.PluginId);
        Refresh(vm);
        plugin.HoldKey.SetResult();
        await saving.WaitAsync(TimeSpan.FromSeconds(10));

        var visible = vm.DisabledGroups.SelectMany(group => group.Plugins).Single();
        Assert.False(visible.IsSaveRefused);
        Assert.True(visible.StatusFailedWhileOff);
        Assert.True(visible.ShowsStatus);
        Assert.Contains("rejected", visible.Status);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Refresh(PluginsSectionViewModel vm) =>
        typeof(PluginsSectionViewModel).GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, null);

    [Fact]
    public async Task RefreshAfterPartialSaveResubmitsEvenWhenDraftMatchesTheOldBaseline()
    {
        var plugin = new TestProvider("com.test.other") { RefuseKey = true };
        var (vm, row, _) = await ExpandAsync(plugin);
        var original = Field(row, "textApi").Value;
        Field(row, "textApi").Value = "responses";
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        Assert.Equal("responses", plugin.Writes["textApi"]);

        Field(row, "textApi").Value = original;
        plugin.RefuseKey = false;
        await vm.RefreshModelCatalogCommand.ExecuteAsync(row);

        Assert.Equal(original, plugin.Writes["textApi"]);
        Assert.True(plugin.Contacted);
        Assert.False(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task UnsupportedFireworksTemperatureModeCannotPartiallySave()
    {
        var plugin = new TestProvider("com.typewhisper.fireworks");
        var (vm, row, _) = await ExpandAsync(plugin);
        Field(row, "textApi").Value = "responses";
        Field(row, "temperatureMode").Value = "unknown";
        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Empty(plugin.Writes);
        Assert.Contains("temperature mode", row.Status, StringComparison.OrdinalIgnoreCase);
    }

    private static PluginSettingFieldRow Field(PluginRow row, string key) =>
        row.SettingFields.Single(field => field.Key == key);

    private async Task<(PluginsSectionViewModel, PluginRow, ErrorLogService)> ExpandAsync(TestProvider plugin)
    {
        var log = new ErrorLogService(_directory);
        var loaded = TestPluginManagerFactory.CreateLoadedPlugin(_directory, plugin.PluginId, plugin);
        _manager = TestPluginManagerFactory.Create(loadedPlugins: [loaded], activatedPluginIds: [plugin.PluginId]);
        var vm = new PluginsSectionViewModel(_manager, log, TimeSpan.FromSeconds(5), postToUi: action => action());
        var row = vm.EnabledGroups.SelectMany(group => group.Plugins).Single();
        await vm.ToggleExpandedCommand.ExecuteAsync(row);
        return (vm, row, log);
    }

    public void Dispose() => Directory.Delete(_directory, true);

    private sealed class TestProvider(string id) : ITypeWhisperPlugin, IPluginSettingsProvider, IModelCatalogProvider
    {
        public string PluginId => id;
        public string PluginName => "Test provider";
        public string PluginVersion => "1.0.0";
        public Dictionary<string, string?> Writes { get; } = [];
        public bool Contacted { get; private set; }
        public bool RefuseKey { get; set; }
        public bool Unexpected { get; init; }
        public bool FailFirst { get; init; }
        public TaskCompletionSource? HoldKey { get; init; }
        public TaskCompletionSource? HoldRead { get; set; }

        public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new("textApi", "Text API"),
            new("api-key", "API key", IsSecret: true),
            new("llmRequestTimeoutSeconds", "LLM Request Timeout"),
            new("apiVersion", "API version"),
            new("batchEndpoint", "Batch endpoint"),
            new("temperature", "Temperature value"),
            new("temperatureMode", "Temperature mode"),
        ];

        public async Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default)
        {
            if (HoldRead is { } hold)
                await hold.Task;
            return Writes.GetValueOrDefault(key, key switch
            {
                "temperature" => "0.3",
                "temperatureMode" => "provider-default",
                "llmRequestTimeoutSeconds" => "300",
                _ => "",
            });
        }

        public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
        {
            if (FailFirst)
                throw new IOException("first field failed");
            if (key == "api-key" && HoldKey is not null)
                await HoldKey.Task;
            if (key == "api-key" && RefuseKey)
            {
                var detail = $"raw provider detail {value}";
                if (Unexpected)
                    throw new IOException(detail);
                throw new ArgumentException(detail);
            }
            Writes[key] = value;
        }

        public Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
        {
            Contacted = true;
            return Task.FromResult<PluginSettingsValidationResult?>(new PluginSettingsValidationResult(true, "Validated"));
        }

        public Task RefreshModelCatalogAsync(CancellationToken ct = default)
        {
            Contacted = true;
            return Task.CompletedTask;
        }

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public void Dispose() { }
    }
}
