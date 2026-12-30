using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>An edited row must still learn what its save stored.</summary>
public sealed class PluginSettingsStoredBaselineTests : IDisposable
{
    private readonly string _tempDir = Path.Join(Path.GetTempPath(), $"tw-stored-baseline-{Guid.NewGuid():N}");

    public PluginSettingsStoredBaselineTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose() => Directory.Delete(_tempDir, true);

    [Fact]
    public async Task EditDuringSave_KeepsTheEditAndTheNextSaveUpdatesTheSameItem()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var servers = row.Collections[0];
        servers.AddItemCommand.Execute(null);
        var server = servers.Items.Single();
        SetName(server, "First");
        plugin.DuringSetItems = _ => SetName(server, "Renamed");

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        var storedId = plugin.StoredId("servers", "First");
        Assert.Same(server, servers.Items.Single());
        Assert.Equal(storedId, server.HiddenId);
        Assert.Equal("Renamed", Name(server));
        Assert.True(row.HasUnsavedSettings);
        SetName(server, "First");
        Assert.False(row.HasUnsavedSettings);

        SetName(server, "Renamed");
        plugin.DuringSetItems = null;
        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal(storedId, plugin.StoredId("servers", "Renamed"));
        Assert.False(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task ItemsAddedRemovedAndReorderedDuringSave_EachSavedItemGetsItsOwnId()
    {
        var plugin = new FakeStoringPlugin();
        plugin.Store("servers", "stored-old", "Old");
        var (vm, row) = await ExpandAsync(plugin);
        var servers = row.Collections[0];
        var old = servers.Items.Single();
        var added = new List<PluginCollectionItemRow>();
        foreach (var name in new[] { "A", "B", "C" })
        {
            servers.AddItemCommand.Execute(null);
            added.Add(servers.Items[^1]);
            SetName(added[^1], name);
        }

        PluginCollectionItemRow? late = null;
        plugin.DuringSetItems = key =>
        {
            if (key != "servers")
            {
                return;
            }

            servers.RemoveItemCommand.Execute(added[0]);
            servers.MoveUpCommand.Execute(added[2]);
            servers.AddItemCommand.Execute(null);
            late = servers.Items[^1];
            SetName(late, "Late");
        };

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal(["Old", "C", "B", "Late"], servers.Items.Select(Name));
        Assert.Equal("stored-old", old.HiddenId);
        Assert.Equal(plugin.StoredId("servers", "B"), added[1].HiddenId);
        Assert.Equal(plugin.StoredId("servers", "C"), added[2].HiddenId);
        Assert.False(late!.HiddenId.StartsWith("stored-", StringComparison.Ordinal));
        Assert.True(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task ItemStoredOutsideTheEditor_IsShownAfterAnEditedSave()
    {
        var plugin = new FakeStoringPlugin();
        plugin.Store("servers", "stored-old", "Old");
        var (vm, row) = await ExpandAsync(plugin);
        var servers = row.Collections[0];
        SetName(servers.Items.Single(), "Changed");
        plugin.DuringSetItems = _ => SetName(servers.Items[0], "Changed again");
        plugin.AfterSetItems = _ => plugin.Store("servers", "stored-outside", "Outside");

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal(["Changed again", "Outside"], servers.Items.Select(Name));
        SetName(servers.Items[0], "Changed");
        Assert.False(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task PartialFlatSave_RestoredValuesStayUnsaved()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        Field(row, "streaming").Value = "false";
        Field(row, "token").Value = "secret";
        Field(row, "timeout").Value = "soon";

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal("false", plugin.Values["streaming"]);
        Assert.StartsWith(
            Loc.Instance.GetString("Plugins.SettingSaveUnconfirmed", Field(row, "timeout").Label), row.Status);
        Assert.Equal(["false", "secret", "soon"], row.SettingFields.Select(field => field.Value));
        Assert.True(row.HasUnsavedSettings);

        Field(row, "timeout").Value = "300";
        Assert.False(row.HasUnsavedSettings);
        Field(row, "streaming").Value = "true";
        Assert.True(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task PartialFlatSave_UnreadableValues_StillMovesTheSavedFields()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        plugin.ThrowOnGetValue = true;
        Field(row, "streaming").Value = "false";
        Field(row, "timeout").Value = "soon";

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Field(row, "streaming").Value = "true";
        Field(row, "timeout").Value = "300";
        Assert.True(row.HasUnsavedSettings);
        Assert.StartsWith(
            Loc.Instance.GetString("Plugins.SettingSaveUnconfirmed", Field(row, "timeout").Label), row.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondCollectionFails_FirstIsKnownAsSaved(bool rejected)
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        Field(row, "streaming").Value = "false";
        foreach (var collection in row.Collections)
        {
            collection.AddItemCommand.Execute(null);
            SetName(collection.Items.Single(), "New ");
        }

        plugin.RejectKey = rejected ? "rules" : null;
        plugin.DuringSetItems = key =>
        {
            if (!rejected && key == "rules")
            {
                throw new InvalidOperationException("disk full");
            }
        };

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        var server = row.Collections[0].Items.Single();
        Assert.Equal(plugin.StoredId("servers", "New"), server.HiddenId);
        Assert.Equal("New ", Name(row.Collections[1].Items.Single()));
        Assert.Equal(rejected ? "rejected" : Loc.Instance["Plugins.SettingsSaveFailed"], row.Status);
        Assert.True(row.HasUnsavedSettings);

        // Without the unsaved second collection, the row matches what is stored.
        row.Collections[1].RemoveItemCommand.Execute(row.Collections[1].Items.Single());
        Assert.True(row.HasUnsavedSettings);
        SetName(server, "New");
        Assert.False(row.HasUnsavedSettings);
        Field(row, "streaming").Value = "true";
        Assert.True(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task CollectionStoredBeforeItsSaveThrows_TheNextSaveUpdatesTheSameItem()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        row.Collections[0].AddItemCommand.Execute(null);
        SetName(row.Collections[0].Items.Single(), "New");
        Field(row.Collections[0].Items.Single(), "key").Value = "secret";
        plugin.AfterSetItems = _ => throw new TimeoutException();

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        var storedId = plugin.StoredId("servers", "New");
        Assert.Equal(storedId, row.Collections[0].Items.Single().HiddenId);
        Assert.Equal("secret", Field(row.Collections[0].Items.Single(), "key").Value);
        Assert.True(row.HasUnsavedSettings);
        plugin.AfterSetItems = null;
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        Assert.Equal(storedId, plugin.StoredId("servers", "New"));
        Assert.False(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task SecretSavedBeforeAnEdit_IsNotSentAgain()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var servers = row.Collections[0];
        foreach (var name in new[] { "A", "B" })
        {
            servers.AddItemCommand.Execute(null);
            SetName(servers.Items[^1], name);
            Field(servers.Items[^1], "key").Value = "first";
        }

        plugin.DuringSetItems = key =>
        {
            if (key != "servers")
            {
                return;
            }

            SetName(servers.Items[0], "Renamed");
            Field(servers.Items[1], "key").Value = "second";
        };
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        plugin.DuringSetItems = null;
        Assert.True(row.HasUnsavedSettings);

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal([null, "second"], plugin.LastServers.Select(item => item.Values["key"]));
        Assert.False(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task CollectionRejectedAfterAFlatValueWasAdjusted_ComparesWithTheStoredValue()
    {
        var plugin = new FakeStoringPlugin { RejectKey = "servers" };
        var (vm, row) = await ExpandAsync(plugin);
        Field(row, "timeout").Value = "9999";
        row.Collections[0].AddItemCommand.Execute(null);

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal("rejected", row.Status);
        row.Collections[0].RemoveItemCommand.Execute(row.Collections[0].Items.Single());
        Assert.Equal("9999", Field(row, "timeout").Value);
        Assert.True(row.HasUnsavedSettings);
        Field(row, "timeout").Value = "3600";
        Assert.False(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task ValidateDuringSave_SubmitsAfterTheSaveFinished()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        row.Collections[0].AddItemCommand.Execute(null);
        SetName(row.Collections[0].Items.Single(), "New");
        var validate = Task.CompletedTask;
        plugin.DuringSetItems = key =>
        {
            if (key != "servers")
            {
                return;
            }

            validate = vm.ValidateSettingsCommand.ExecuteAsync(row);
            Thread.Sleep(100);
        };

        await vm.SaveSettingsCommand.ExecuteAsync(row);
        await validate;

        // The save left no profile edits, so validation sends only the flat fields.
        Assert.Equal(["timeout", "servers", "rules", "timeout"], plugin.Writes);
    }

    [Fact]
    public async Task FailedSaveWhileAnotherItemWasStored_DoesNotTakeItsId()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var servers = row.Collections[0];
        servers.AddItemCommand.Execute(null);
        SetName(servers.Items.Single(), "New");
        plugin.DuringSetItems = _ =>
        {
            plugin.Store("servers", "stored-outside", "Outside");
            throw new InvalidOperationException("disk full");
        };

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal(["New", "Outside"], servers.Items.Select(Name));
        Assert.NotEqual("stored-outside", servers.Items[0].HiddenId);
    }

    [Fact]
    public async Task FailedSaveAfterReplacingAnItem_DoesNotGiveTheNewItemTheOldId()
    {
        var plugin = new FakeStoringPlugin();
        plugin.Store("servers", "stored-old", "Old");
        var (vm, row) = await ExpandAsync(plugin);
        var servers = row.Collections[0];
        servers.RemoveItemCommand.Execute(servers.Items.Single());
        servers.AddItemCommand.Execute(null);
        SetName(servers.Items.Single(), "New");
        plugin.DuringSetItems = _ => throw new InvalidOperationException("disk full");

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal("New", Name(servers.Items.Single()));
        Assert.NotEqual("stored-old", servers.Items.Single().HiddenId);
        Assert.True(row.HasUnsavedSettings);
    }

    private async Task<(PluginsSectionViewModel Vm, PluginRow Row)> ExpandAsync(FakeStoringPlugin plugin)
    {
        var loaded = TestPluginManagerFactory.CreateLoadedPlugin(_tempDir, plugin.PluginId, plugin);
        var vm = new PluginsSectionViewModel(TestPluginManagerFactory.Create(
            loadedPlugins: [loaded],
            activatedPluginIds: [plugin.PluginId]
        ));
        var row = vm.EnabledGroups.SelectMany(group => group.Plugins).Single();
        await vm.ToggleExpandedCommand.ExecuteAsync(row);
        return (vm, row);
    }

    private static PluginSettingFieldRow Field(PluginRow row, string key) =>
        row.SettingFields.Single(field => field.Key == key);

    private static PluginSettingFieldRow Field(PluginCollectionItemRow item, string key) =>
        item.Fields.Single(field => field.Key == key);

    private static string Name(PluginCollectionItemRow item) => Field(item, "name").Value;

    private static void SetName(PluginCollectionItemRow item, string name) => Field(item, "name").Value = name;

    /// <summary>Stores new items under its own IDs, like OpenAI Compatible.</summary>
    private sealed class FakeStoringPlugin : ITypeWhisperPlugin, IPluginSettingsProvider, IPluginCollectionSettingsProvider, IModelCatalogProvider
    {
        private readonly Dictionary<string, List<PluginCollectionItem>> _items = new() { ["servers"] = [], ["rules"] = [] };
        private int _lastId;

        public Dictionary<string, string?> Values { get; } =
            new() { ["streaming"] = "true", ["token"] = "", ["timeout"] = "300" };
        public Action<string>? DuringSetItems { get; set; }
        public Action<string>? AfterSetItems { get; set; }
        public string? RejectKey { get; set; }
        public List<string> Writes { get; } = [];
        public IReadOnlyList<PluginCollectionItem> LastServers { get; private set; } = [];
        public bool ThrowOnGetValue { get; set; }
        public string PluginId => "com.test.storing";
        public string PluginName => "Storing";
        public string PluginVersion => "1.0.0";
        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public Task RefreshModelCatalogAsync(CancellationToken ct) => Task.CompletedTask;
        public void Dispose() { }

        public void Store(string key, string id, string name) =>
            _items[key].Add(new PluginCollectionItem(new Dictionary<string, string?> { ["name"] = name, ["__id"] = id }));

        public string? StoredId(string key, string name) =>
            _items[key].Single(item => item.Values["name"] == name).Values["__id"];

        public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new("streaming", "Streaming", Kind: PluginSettingKind.Boolean),
            new("token", "Token", IsSecret: true),
            new("timeout", "Timeout", Kind: PluginSettingKind.Text),
        ];

        public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
            ThrowOnGetValue
                ? throw new InvalidOperationException("unreadable")
                : Task.FromResult(key == "token" ? "" : Values[key]);

        public Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
        {
            if (key == "timeout")
            {
                value = Math.Min(int.Parse(value!), 3600).ToString();
                Writes.Add(key);
            }

            Values[key] = value;
            return Task.CompletedTask;
        }

        public IReadOnlyList<PluginCollectionDefinition> GetCollectionDefinitions() =>
            _items.Keys.Select(key => new PluginCollectionDefinition(key, key, null,
            [
                new PluginSettingDefinition("name", "Name", Kind: PluginSettingKind.Text),
                new PluginSettingDefinition("key", "Key", IsSecret: true),
            ])).ToList();

        public Task<IReadOnlyList<PluginCollectionItem>> GetItemsAsync(string collectionKey, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PluginCollectionItem>>(_items[collectionKey].ToList());

        public Task<PluginSettingsValidationResult> SetItemsAsync(
            string collectionKey,
            IReadOnlyList<PluginCollectionItem> items,
            CancellationToken ct = default
        )
        {
            DuringSetItems?.Invoke(collectionKey);
            Writes.Add(collectionKey);
            if (collectionKey == RejectKey)
            {
                return Task.FromResult(new PluginSettingsValidationResult(false, "rejected"));
            }

            if (collectionKey == "servers")
            {
                LastServers = items;
            }

            _items[collectionKey].Clear();
            foreach (var item in items)
            {
                var id = item.Values["__id"]!;
                Store(
                    collectionKey,
                    id.StartsWith("stored-", StringComparison.Ordinal) ? id : $"stored-{++_lastId}",
                    item.Values["name"]!.Trim()
                );
            }

            AfterSetItems?.Invoke(collectionKey);
            return Task.FromResult(new PluginSettingsValidationResult(true, ""));
        }
    }
}
