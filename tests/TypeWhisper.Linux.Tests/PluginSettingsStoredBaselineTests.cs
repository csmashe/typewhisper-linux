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
        Assert.Equal(["false", "secret", "soon", "old-1"], row.SettingFields.Select(field => field.Value));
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
        Assert.Equal("New", Name(server));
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
    public async Task SaveThatClearsAChoice_ShowsNoChoice()
    {
        var plugin = new FakeStoringPlugin { ClearsModel = true };
        var (vm, row) = await ExpandAsync(plugin);
        Field(row, "model").Value = "old-2";
        row.Collections[0].AddItemCommand.Execute(null);
        SetName(row.Collections[0].Items.Single(), "New");
        plugin.DuringSetItems = _ => SetName(row.Collections[0].Items.Single(), "Renamed");

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal("", Field(row, "model").Value);
        SetName(row.Collections[0].Items.Single(), "New");
        Assert.False(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task SavesAfterAClearedChoice_KeepNoChoice()
    {
        var plugin = new FakeStoringPlugin { ClearsModel = true };
        var (vm, row) = await ExpandAsync(plugin);
        row.Collections[0].AddItemCommand.Execute(null);
        var server = row.Collections[0].Items.Single();
        // An edit during each save keeps the card from reloading.
        plugin.DuringSetItems = key =>
        {
            if (key == "servers")
            {
                SetName(server, Name(server) + "+");
            }
        };
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        plugin.ClearsModel = false;

        for (var save = 0; save < 2; save++)
        {
            await vm.SaveSettingsCommand.ExecuteAsync(row);

            Assert.Equal("", Field(row, "model").Value);
            Assert.Equal("", plugin.Values["model"]);
        }
    }

    [Theory]
    [InlineData("http://mine", "http://outside")]
    [InlineData("http://host/team2", "http://host/team")]
    [InlineData("http://same", "http://same")]
    public async Task FailedSaveWhileAnItemWithTheSameNameWasStored_KeepsBoth(string mine, string outside)
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var servers = row.Collections[0];
        servers.AddItemCommand.Execute(null);
        SetName(servers.Items.Single(), "New");
        Field(servers.Items.Single(), "url").Value = mine;
        Field(servers.Items.Single(), "limit").Value = "3000";
        plugin.DuringSetItems = _ =>
        {
            plugin.Store("servers", "stored-outside", "New", outside, "120");
            throw new InvalidOperationException("disk full");
        };

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal([mine, outside], servers.Items.Select(item => Field(item, "url").Value));
        plugin.DuringSetItems = null;
        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal([mine, outside], plugin.LastServers.Select(item => item.Values["url"]));
        Assert.Equal(["3000", "120"], plugin.LastServers.Select(item => item.Values["limit"]));
        Assert.Equal("stored-outside", plugin.LastServers[1].Values["__id"]);
    }

    [Fact]
    public async Task FailedSaveThatStoredAdjustedValues_TheNextSaveUpdatesTheSameItem()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var servers = row.Collections[0];
        servers.AddItemCommand.Execute(null);
        Field(servers.Items.Single(), "url").Value = "http://a/v1";
        Field(servers.Items.Single(), "limit").Value = "0300";
        plugin.AfterSetItems = _ => throw new TimeoutException();

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.StartsWith("stored-", servers.Items.Single().HiddenId, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UnconfirmedKey_IsNotSentToAnotherAddress(bool unreadable, bool changedDuringSave)
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var server = AddServerWithKey(row);
        plugin.AfterSetItems = _ =>
        {
            plugin.ThrowOnGetItems = unreadable;
            if (changedDuringSave)
            {
                Field(server, "url").Value = "http://b";
            }

            throw new TimeoutException();
        };
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        Field(server, "url").Value = "http://b";
        plugin.AfterSetItems = null;
        plugin.ThrowOnGetItems = false;

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal("http://b", plugin.LastServers.Single().Values["url"]);
        Assert.Null(plugin.LastServers.Single().Values["key"]);
    }

    [Fact]
    public async Task SavedKeyThatCouldNotBeReadBack_IsNotSentToAnotherAddress()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var server = AddServerWithKey(row);
        plugin.AfterSetItems = _ =>
        {
            plugin.ThrowOnGetItems = true;
            SetName(server, "Renamed");
        };
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        plugin.AfterSetItems = null;
        plugin.ThrowOnGetItems = false;
        Assert.Equal("secret", Field(server, "key").Value);

        Field(server, "url").Value = "http://b";
        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Null(plugin.LastServers.Single().Values["key"]);
    }

    [Theory]
    [InlineData(false, "for b")]
    [InlineData(true, "for b")]
    [InlineData(true, "secret")]
    public async Task KeyTypedDuringOrAfterAFailedSave_IsSentToTheNewAddress(bool duringSave, string key)
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var server = AddServerWithKey(row);
        plugin.AfterSetItems = _ =>
        {
            if (!duringSave)
            {
                throw new TimeoutException();
            }

            Field(server, "key").Value = "";
            Field(server, "key").Value = key;
            throw new TimeoutException();
        };
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        plugin.AfterSetItems = null;
        if (!duringSave)
        {
            Field(server, "key").Value = key;
        }

        Field(server, "url").Value = "http://b";

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal(key, plugin.LastServers.Single().Values["key"]);
    }

    [Fact]
    public async Task UnconfirmedKey_IsSentAgainWhenOnlyTheNameChanged()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var server = AddServerWithKey(row);
        plugin.DuringSetItems = _ => throw new TimeoutException();
        await vm.SaveSettingsCommand.ExecuteAsync(row);
        plugin.DuringSetItems = null;
        SetName(server, "Renamed");

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal("secret", plugin.LastServers.Single().Values["key"]);
    }

    [Fact]
    public async Task EditDuringSave_OtherValuesShowWhatThePluginStored()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        var server = AddServerWithKey(row);
        Field(server, "url").Value = "http://a/v1";
        Field(row, "timeout").Value = "9999";
        plugin.DuringSetItems = _ => SetName(server, "Renamed");

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal("3600", Field(row, "timeout").Value);
        Assert.Equal("http://a", Field(server, "url").Value);
        Assert.Equal("Renamed", Name(server));
        Assert.True(row.HasUnsavedSettings);
        SetName(server, "New");
        Assert.False(row.HasUnsavedSettings);
        Field(row, "timeout").Value = "9999";
        Assert.True(row.HasUnsavedSettings);
    }

    [Fact]
    public async Task ValueTypedAgainDuringSave_StaysUnsaved()
    {
        var plugin = new FakeStoringPlugin();
        var (vm, row) = await ExpandAsync(plugin);
        Field(row, "timeout").Value = "9999";
        plugin.DuringSetItems = _ =>
        {
            Field(row, "timeout").Value = "";
            Field(row, "timeout").Value = "9999";
        };

        await vm.SaveSettingsCommand.ExecuteAsync(row);

        Assert.Equal("9999", Field(row, "timeout").Value);
        Assert.True(row.HasUnsavedSettings);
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

    private static PluginCollectionItemRow AddServerWithKey(PluginRow row)
    {
        row.Collections[0].AddItemCommand.Execute(null);
        var server = row.Collections[0].Items.Single();
        SetName(server, "New");
        Field(server, "url").Value = "http://a";
        Field(server, "key").Value = "secret";
        return server;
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
            new() { ["streaming"] = "true", ["token"] = "", ["timeout"] = "300", ["model"] = "old-1" };
        public bool ClearsModel { get; set; }
        public Action<string>? DuringSetItems { get; set; }
        public Action<string>? AfterSetItems { get; set; }
        public string? RejectKey { get; set; }
        public List<string> Writes { get; } = [];
        public IReadOnlyList<PluginCollectionItem> LastServers { get; private set; } = [];
        public bool ThrowOnGetValue { get; set; }
        public bool ThrowOnGetItems { get; set; }
        public string PluginId => "com.test.storing";
        public string PluginName => "Storing";
        public string PluginVersion => "1.0.0";
        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public Task RefreshModelCatalogAsync(CancellationToken ct) => Task.CompletedTask;
        public void Dispose() { }

        public void Store(string key, string id, string name, string? url = null, string? limit = null) =>
            _items[key].Add(new PluginCollectionItem(new Dictionary<string, string?>
            {
                ["name"] = name,
                ["url"] = url,
                ["limit"] = limit,
                ["__id"] = id,
            }));

        public string? StoredId(string key, string name) =>
            _items[key].Single(item => item.Values["name"] == name).Values["__id"];

        public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new("streaming", "Streaming", Kind: PluginSettingKind.Boolean),
            new("token", "Token", IsSecret: true),
            new("timeout", "Timeout", Kind: PluginSettingKind.Text),
            new("model", "Model", Options: [new PluginSettingOption("old-1", "Old 1"), new PluginSettingOption("old-2", "Old 2")], Kind: PluginSettingKind.Dropdown),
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

            Values[key] = key == "model" && ClearsModel ? null : value;
            return Task.CompletedTask;
        }

        public IReadOnlyList<PluginCollectionDefinition> GetCollectionDefinitions() =>
            _items.Keys.Select(key => new PluginCollectionDefinition(key, key, null,
            [
                new PluginSettingDefinition("name", "Name", Kind: PluginSettingKind.Text),
                new PluginSettingDefinition("url", "URL", Kind: PluginSettingKind.Text),
                new PluginSettingDefinition("limit", "Limit", Kind: PluginSettingKind.Text),
                new PluginSettingDefinition("key", "Key", IsSecret: true),
            ])).ToList();

        public Task<IReadOnlyList<PluginCollectionItem>> GetItemsAsync(string collectionKey, CancellationToken ct = default) =>
            ThrowOnGetItems
                ? throw new InvalidOperationException("unreadable")
                : Task.FromResult<IReadOnlyList<PluginCollectionItem>>(_items[collectionKey].ToList());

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
                    item.Values["name"]!.Trim(),
                    item.Values["url"]?.Replace("/v1", ""),
                    int.TryParse(item.Values["limit"], out var limit) ? Math.Min(limit, 3600).ToString() : null
                );
            }

            AfterSetItems?.Invoke(collectionKey);
            return Task.FromResult(new PluginSettingsValidationResult(true, ""));
        }
    }
}
