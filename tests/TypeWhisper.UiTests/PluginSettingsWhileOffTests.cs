using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using System.Windows.Input;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>A plugin only gets its storage when it is switched on, so its settings can't be saved before that.</summary>
[Collection("ui")]
public sealed class PluginSettingsWhileOffTests(UiSession ui)
{
    private const string SampleId = "com.typewhisper.ui-host-storage";
    private const string Saved = "Settings saved.";
    private const string SaveFailed = "Settings could not be saved. See the error log for details.";
    private const string LoadFailed = "Unable to load plugin settings.";
    private const string Rejected = "The sample rejected these values.";
    private const string EditHint = "Edit the values below and click Save.";
    private const string SwitchOnHint = "Switch the plugin on to change its settings.";
    private const string UnsavedHint = "These changes are not saved. Switch the plugin on to save them.";

    [Fact]
    public async Task SaveWhileOff_IsNotOfferedAndNeverReachesThePlugin()
    {
        await Run(SampleId, (page, plugin) =>
        {
            page.Toggle();
            page.Edit("old-key");
            page.Click(page.Plugins.SaveSettingsCommand);
            Assert.Contains(Saved, page.VisibleText);
            page.Toggle();
            Assert.False(page.Row.IsEnabled);

            page.Edit("new-key");
            plugin.SaveCalls = 0;
            page.Run(page.Plugins.SaveSettingsCommand);
            page.Run(page.Plugins.ValidateSettingsCommand);

            Assert.DoesNotContain(Saved, page.VisibleText);
            Assert.Equal(0, plugin.SaveCalls);
            Assert.Equal("old-key", plugin.StoredKey);
            Assert.False(page.Button(page.Plugins.SaveSettingsCommand).IsEffectivelyEnabled);
            Assert.False(page.Button(page.Plugins.ValidateSettingsCommand).IsEffectivelyEnabled);
        });
    }

    [Fact]
    public async Task SwitchingOn_RemovesTheMessageAndSaveWorksWithoutReopening()
    {
        await Run(SampleId, (page, plugin) =>
        {
            Assert.Contains(SwitchOnHint, page.VisibleText);
            Assert.DoesNotContain(EditHint, page.VisibleText);
            Assert.All(page.TextBoxes, box => Assert.False(box.IsEffectivelyEnabled));

            page.Toggle();

            Assert.True(page.Row.IsEnabled);
            Assert.True(page.Row.IsExpanded);
            Assert.DoesNotContain(SwitchOnHint, page.VisibleText);
            Assert.All(page.TextBoxes, box => Assert.True(box.IsEffectivelyEnabled));
            page.Edit("new-key");
            page.Click(page.Plugins.SaveSettingsCommand);
            Assert.Contains(Saved, page.VisibleText);
            Assert.Equal("new-key", plugin.StoredKey);
            Assert.Equal("new-key", plugin.StoredItem);
        });
    }

    [Fact]
    public async Task SwitchedOffWithUnsavedEdits_KeepsThemAndSaysTheyAreNotSaved()
    {
        await Run(SampleId, (page, plugin) =>
        {
            page.Toggle();
            page.Edit("old-key");
            page.Click(page.Plugins.SaveSettingsCommand);
            page.Edit("draft");

            page.Toggle();

            Assert.Contains(UnsavedHint, page.VisibleText);
            Assert.Equal("draft", page.Row.SettingFields.Single().Value);
            Assert.False(page.Button(page.Plugins.SaveSettingsCommand).IsEffectivelyEnabled);

            page.Toggle();

            Assert.DoesNotContain(UnsavedHint, page.VisibleText);
            Assert.DoesNotContain(Saved, page.VisibleText);
            Assert.Equal("draft", page.Row.SettingFields.Single().Value);
            Assert.Equal("old-key", plugin.StoredKey);
            page.Click(page.Plugins.SaveSettingsCommand);
            Assert.Equal("draft", plugin.StoredKey);
            Assert.Equal("draft", plugin.StoredItem);
        });
    }

    [Theory]
    [InlineData("com.typewhisper.webhook")]
    [InlineData("com.typewhisper.script")]
    public async Task PluginThatStoresWhileOff_StillSaves(string pluginId)
    {
        await Run(pluginId, (page, plugin) =>
        {
            plugin.StoresWhileOff = true;
            Assert.DoesNotContain(SwitchOnHint, page.VisibleText);

            page.Edit("new-key");
            page.Click(page.Plugins.SaveSettingsCommand);

            Assert.Contains(Saved, page.VisibleText);
            Assert.Equal("new-key", plugin.StoredItem);
        });
    }

    [Theory]
    [InlineData("setting", true, SaveFailed)]
    [InlineData("collection", true, SaveFailed)]
    [InlineData("rejected collection", true, Rejected)]
    [InlineData("rejected collection", false, Rejected)]
    [InlineData("validation", true, LoadFailed)]
    [InlineData("rejected validation", true, Rejected)]
    public async Task FailureAfterSwitchingOff_IsShownUntilThePluginIsOnAgain(string failure, bool edited, string message)
    {
        await Run(SampleId, (page, plugin) =>
        {
            page.Toggle();
            page.Edit("old-key");
            page.Click(page.Plugins.SaveSettingsCommand);
            if (edited)
            {
                page.Edit("new-key");
            }

            plugin.Failure = failure;
            var command = failure.EndsWith("validation", StringComparison.Ordinal)
                ? page.Plugins.ValidateSettingsCommand
                : page.Plugins.SaveSettingsCommand;
            var operation = command.ExecuteAsync(page.Row);
            Page.Pump(plugin.FailureReached.Task);
            page.Toggle();
            Assert.False(page.Row.IsEnabled);
            Assert.DoesNotContain(Saved, page.VisibleText);

            plugin.FailureRelease.SetResult();
            Page.Pump(operation);
            Page.Pump(page.Row.ObservedSettingsLoad);

            Assert.Contains(message, page.VisibleText);
            Assert.DoesNotContain(Saved, page.VisibleText);

            plugin.Failure = null;
            page.Toggle();

            Assert.True(page.Row.IsEnabled);
            Assert.DoesNotContain(message, page.VisibleText);
            Assert.Contains(EditHint, page.VisibleText);
        });
    }

    [Fact]
    public async Task FailureBeforeSwitchingOff_IsNotShownWhileOff()
    {
        await Run(SampleId, (page, plugin) =>
        {
            page.Toggle();
            plugin.Failure = "setting";
            plugin.FailureRelease.SetResult();
            page.Click(page.Plugins.SaveSettingsCommand);
            Assert.Contains(SaveFailed, page.VisibleText);

            page.Toggle();

            Assert.DoesNotContain(SaveFailed, page.VisibleText);
            Assert.Contains(SwitchOnHint, page.VisibleText);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReloadWhileOff_NeverShowsAnOldStatusButReportsItsOwnFailure(bool readFails)
    {
        await Run(SampleId, (page, plugin) =>
        {
            page.Toggle();
            page.Edit("old-key");
            page.Click(page.Plugins.SaveSettingsCommand);
            Assert.Contains(Saved, page.VisibleText);

            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            plugin.PendingRead = read.Task;
            page.Toggle(waitForLoad: false);
            Assert.False(page.Row.IsEnabled);
            Assert.False(page.Row.ObservedSettingsLoad.IsCompleted);
            Assert.DoesNotContain(Saved, page.VisibleText);

            if (readFails)
            {
                read.SetException(new InvalidOperationException("Sample failure."));
            }
            else
            {
                read.SetResult();
            }

            Page.Pump(page.Row.ObservedSettingsLoad);
            Assert.DoesNotContain(Saved, page.VisibleText);
            Assert.Contains(readFails ? LoadFailed : SwitchOnHint, page.VisibleText);
        });
    }

    [Fact]
    public async Task FailureDuringTheReloadWhileOff_IsKeptWhenThatReloadFails()
    {
        await Run(SampleId, (page, plugin) =>
        {
            page.Toggle();
            plugin.Failure = "rejected collection";
            var save = page.Plugins.SaveSettingsCommand.ExecuteAsync(page.Row);
            Page.Pump(plugin.FailureReached.Task);
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            plugin.PendingRead = read.Task;
            page.Toggle(waitForLoad: false);

            plugin.FailureRelease.SetResult();
            Page.Pump(save);
            Assert.False(page.Row.ObservedSettingsLoad.IsCompleted);
            read.SetException(new InvalidOperationException("Sample failure."));
            Page.Pump(page.Row.ObservedSettingsLoad);

            Assert.Contains(Rejected, page.VisibleText);
        });
    }

    private async Task Run(string pluginId, Action<Page, HostStoragePlugin> test)
    {
        await ui.Session.Dispatch(() =>
        {
            var manager = ui.Services.GetRequiredService<PluginManager>();
            // Switching a plugin on or off rebuilds the capability lists the shared services were seeded with.
            var engines = manager.TranscriptionEngines.ToList();
            var plugin = new HostStoragePlugin(pluginId);
            var directory = Path.Join(UiEnvironment.Root, "plugins", pluginId);
            Directory.CreateDirectory(directory);
            var manifest = new PluginManifest
            {
                Id = pluginId,
                Name = plugin.PluginName,
                Version = plugin.PluginVersion,
                AssemblyName = "ui-host-storage.dll",
                PluginClass = typeof(HostStoragePlugin).FullName!,
                NetworkAccess = PluginNetworkAccess.Network,
                Categories = [PluginCategory.Utility],
            };
            var context = new PluginAssemblyLoadContext(directory);
            PluginManagerTestAccess.SetLoadedPlugins(
                manager,
                [new LoadedPlugin(manifest, plugin, context, directory, PluginLoader.ResolveMetadata(manifest))],
                []);
            MainWindowRenderTests.Settle();
            var viewModel = ui.Services.GetRequiredService<PluginsSectionViewModel>();
            var window = new Window { Width = 1200, Height = 900, Content = new PluginsSection { DataContext = viewModel } };
            window.Show();
            try
            {
                var page = new Page(window, viewModel, pluginId);
                Page.Pump(viewModel.RevealPluginAsync(pluginId, Task.CompletedTask, Task.CompletedTask));
                test(page, plugin);
            }
            finally
            {
                window.Close();
                PluginManagerTestAccess.SetTranscriptionEngines(manager, engines);
                PluginManagerTestAccess.SetLoadedPlugins(manager, [], []);
                MainWindowRenderTests.Settle();
                context.Unload();
            }
        }, CancellationToken.None);
    }

    private sealed class Page(Window window, PluginsSectionViewModel plugins, string pluginId)
    {
        public PluginsSectionViewModel Plugins => plugins;

        public PluginRow Row => plugins.EnabledGroups.Concat(plugins.DisabledGroups)
            .SelectMany(group => group.Plugins).Single(row => row.Id == pluginId);

        public string?[] VisibleText => window.GetVisualDescendants().OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToArray();

        public TextBox[] TextBoxes
        {
            get
            {
                var boxes = window.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible).ToArray();
                Assert.Equal(2, boxes.Length);
                return boxes;
            }
        }

        public Button Button(ICommand command) => window.GetVisualDescendants().OfType<Button>()
            .Single(button => ReferenceEquals(button.Command, command) && button.IsEffectivelyVisible);

        public void Click(IAsyncRelayCommand command)
        {
            Assert.True(Button(command).IsEffectivelyEnabled);
            Run(command);
        }

        public void Run(IAsyncRelayCommand command) => Pump(command.ExecuteAsync(Row));

        /// <summary>Switches the plugin on or off and shows the tab its card moved to.</summary>
        public void Toggle(bool waitForLoad = true)
        {
            Pump(plugins.ToggleEnabledCommand.ExecuteAsync(Row));
            if (waitForLoad)
            {
                Pump(Row.ObservedSettingsLoad);
            }

            plugins.SelectedTab = Row.IsEnabled ? 0 : 1;
            MainWindowRenderTests.Settle();
        }

        public void Edit(string value)
        {
            Row.SettingFields.Single().Value = value;
            Row.Collections.Single().Items.Single().Fields.Single(field => field.Key == "name").Value = value;
            MainWindowRenderTests.Settle();
        }

        public static void Pump(Task task)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!task.IsCompleted && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Assert.True(task.IsCompleted, "Timed out after 10 s.");
            task.GetAwaiter().GetResult();
            MainWindowRenderTests.Settle();
        }
    }

    /// <summary>Skips the write without an error while it is off, like the bundled cloud plugins.</summary>
    private sealed class HostStoragePlugin(string id) : ITypeWhisperPlugin, IPluginSettingsProvider, IPluginCollectionSettingsProvider
    {
        private bool _hasHost;
        private string _key = "";
        private string _item = "";

        public bool StoresWhileOff { get; set; }
        public int SaveCalls { get; set; }
        public Task PendingRead { get; set; } = Task.CompletedTask;

        /// <summary>The step that fails once <see cref="FailureRelease" /> completes.</summary>
        public string? Failure { get; set; }
        public TaskCompletionSource FailureReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FailureRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string StoredKey { get; private set; } = "";
        public string StoredItem { get; private set; } = "";

        public string PluginId => id;
        public string PluginName => "Host Storage Sample";
        public string PluginVersion => "1.0.0";

        public Task ActivateAsync(IPluginHostServices host)
        {
            _hasHost = true;
            _key = StoredKey;
            _item = StoredItem;
            return Task.CompletedTask;
        }

        public Task DeactivateAsync()
        {
            _hasHost = false;
            return Task.CompletedTask;
        }

        public void Dispose() { }

        public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() => [new("api-key", "API key")];

        public async Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default)
        {
            await PendingRead;
            return _key;
        }

        private async Task<bool> FailsAsync(string step)
        {
            if (Failure != step)
            {
                return false;
            }

            FailureReached.TrySetResult();
            await FailureRelease.Task;
            return true;
        }

        public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
        {
            if (await FailsAsync("validation"))
            {
                throw new InvalidOperationException("Sample failure.");
            }

            return await FailsAsync("rejected validation") ? new PluginSettingsValidationResult(false, Rejected) : null;
        }

        public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
        {
            SaveCalls++;
            if (await FailsAsync("setting"))
            {
                throw new InvalidOperationException("Sample failure.");
            }

            _key = value ?? "";
            if (_hasHost || StoresWhileOff)
            {
                StoredKey = _key;
            }
        }

        public IReadOnlyList<PluginCollectionDefinition> GetCollectionDefinitions() =>
            [new("items", "Items", null, [new PluginSettingDefinition("name", "Name", Kind: PluginSettingKind.Text)], ItemLabelFieldKey: "name")];

        public Task<IReadOnlyList<PluginCollectionItem>> GetItemsAsync(string collectionKey, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PluginCollectionItem>>(
                [new PluginCollectionItem(new Dictionary<string, string?> { ["__id"] = "item-1", ["name"] = _item })]);

        public async Task<PluginSettingsValidationResult> SetItemsAsync(
            string collectionKey, IReadOnlyList<PluginCollectionItem> items, CancellationToken ct = default)
        {
            SaveCalls++;
            if (await FailsAsync("collection"))
            {
                throw new InvalidOperationException("Sample failure.");
            }

            if (await FailsAsync("rejected collection"))
            {
                return new PluginSettingsValidationResult(false, Rejected);
            }

            _item = items.Single().Values["name"] ?? "";
            if (_hasHost || StoresWhileOff)
            {
                StoredItem = _item;
            }

            return new PluginSettingsValidationResult(true, "");
        }
    }
}
