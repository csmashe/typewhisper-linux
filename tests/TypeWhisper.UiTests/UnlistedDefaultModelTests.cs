using System.Collections.Specialized;
using Avalonia.Automation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Controls;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class UnlistedDefaultModelTests(UiSession ui)
{
    [Fact]
    public async Task ModelGoneFromTheList_StaysNamedAndMarkedWhileDictationUsesIt() =>
        await WithDictationPage((page, engine) =>
        {
            Assert.Equal("Test server / old-model", page.Shown);
            Assert.True(page.ViewModel.ModelReady);

            engine.ReplaceModels();
            page.NotifyPluginsChanged();

            Assert.Equal("old-model", page.ModelUsedByDictation());
            Assert.Contains("old-model", page.Shown);
            Assert.NotEqual("Test server / old-model", page.Shown);
            Assert.Equal("Test server", page.ViewModel.EngineName);
            Assert.NotEqual(Loc.Instance["Dictation.StatusNotSelected"], page.ViewModel.ModelStatusText);
            Assert.NotEqual(Loc.Instance["Dictation.StatusReady"], page.ViewModel.ModelStatusText);
            Assert.Equal(FakeServerEngine.OldModel, page.SavedDefault);

            engine.ReplaceModels("new-model", "old-model");
            page.NotifyPluginsChanged();

            Assert.Equal("Test server / old-model", page.Shown);
            Assert.Equal(Loc.Instance["Dictation.StatusReady"], page.ViewModel.ModelStatusText);
            Assert.Equal(2, page.ViewModel.ModelOptions.Count(option => option.EngineName == "Test server"));
        });

    [Fact]
    public async Task ModelReplacedByAnother_NamesTheReplacementOnceDictationUsesIt() =>
        await WithDictationPage((page, engine) =>
        {
            engine.Substitute = "new-model";
            Assert.Equal("old-model", page.ModelUsedByDictation());

            // As on a shutdown date: the list changes without a plugin notification.
            engine.ReplaceModels("new-model");
            Assert.Equal("new-model", page.ModelUsedByDictation());
            MainWindowRenderTests.Settle();

            AssertNamesTheReplacement(page);
        });

    [Fact]
    public async Task ModelReplacedByAnother_NamesTheReplacementWhenThePageIsReopened() =>
        await WithDictationPage((page, engine) =>
        {
            engine.Substitute = "new-model";
            engine.ReplaceModels("new-model");
            page.Reopen();

            AssertNamesTheReplacement(page);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementItselfReplaced_NamesTheNewOneWithoutAPluginNotification(bool reopen) =>
        await WithDictationPage((page, engine) =>
        {
            engine.Substitute = "new-model";
            engine.ReplaceModels("new-model");
            page.NotifyPluginsChanged();
            AssertNamesTheReplacement(page);

            engine.Substitute = "newest-model";
            engine.ReplacementName = "Newest Model";
            engine.ReplaceModels("newest-model");
            if (reopen)
            {
                page.Reopen();
            }
            else
            {
                Assert.Equal("newest-model", page.ModelUsedByDictation());
                MainWindowRenderTests.Settle();
            }

            AssertNamesTheReplacement(page, "Newest Model");
        });

    [Theory]
    [InlineData(null)]
    [InlineData("new-model")]
    public async Task UnlistedModelWithTheSameReplacement_DoesNotRebuildTheList(string? substitute) =>
        await WithDictationPage((page, engine) =>
        {
            engine.Substitute = substitute;
            engine.ReplaceModels("new-model");
            page.NotifyPluginsChanged();
            Assert.True(page.ViewModel.SelectedModel?.IsUnlisted);
            var changes = 0;
            page.ViewModel.ModelOptions.CollectionChanged += CountChange;
            try
            {
                Assert.Equal(substitute ?? "old-model", page.ModelUsedByDictation());
                MainWindowRenderTests.Settle();
                page.Reopen();

                Assert.Equal(0, changes);
            }
            finally
            {
                page.ViewModel.ModelOptions.CollectionChanged -= CountChange;
            }

            return;

            void CountChange(object? sender, NotifyCollectionChangedEventArgs e) => changes++;
        });

    private static void AssertNamesTheReplacement(DictationPage page, string name = "New Model")
    {
        Assert.Equal(
            "Test server / " + Loc.Instance.GetString("Dictation.ModelReplacedFormat", "old-model", name),
            page.ViewModel.SelectedModel?.DisplayLabel);
        Assert.Equal(
            Loc.Instance.GetString("Dictation.StatusReplacedFormat", name), page.ViewModel.ModelStatusText);
        Assert.Equal(FakeServerEngine.OldModel, page.SavedDefault);
    }

    [Fact]
    public async Task ProviderRejectsTheUnlistedModel_ShowsItsError() =>
        await WithDictationPage((page, engine) =>
        {
            engine.ReplaceModels("new-model");
            engine.RejectsUnlistedModels = true;
            Assert.Throws<ArgumentException>(page.ModelUsedByDictation);
            page.NotifyPluginsChanged();

            Assert.Contains("old-model", page.Shown);
            Assert.Equal("Unknown model: old-model", page.ViewModel.ModelStatusText);

            // Clears the error, which the shared model manager would keep for the next test.
            engine.RejectsUnlistedModels = false;
            Assert.Equal("old-model", page.ModelUsedByDictation());
        });

    [Fact]
    public async Task UnlistedModelInUse_KeepsTheEnginesLanguages() =>
        await WithDictationPage((page, engine) =>
        {
            Assert.Equal("old-model", page.ModelUsedByDictation());
            page.NotifyPluginsChanged();
            var languages = page.ViewModel.LanguageChoices.Select(option => option.Code).ToList();
            Assert.Equal(["auto", "de", "en"], languages.Order());

            engine.ReplaceModels();
            page.NotifyPluginsChanged();

            Assert.Equal(languages, page.ViewModel.LanguageChoices.Select(option => option.Code));
        });

    [Fact]
    public async Task ServerAddressCleared_NamesTheModelButIsNotReady() =>
        await WithDictationPage((page, engine) =>
        {
            Assert.Equal("old-model", page.ModelUsedByDictation());

            engine.ReplaceModels();
            engine.IsConfigured = false;
            page.NotifyPluginsChanged();

            Assert.Contains("old-model", page.Shown);
            Assert.Equal(Loc.Instance["Dictation.StatusNotReady"], page.ViewModel.ModelStatusText);
            Assert.False(page.ViewModel.ModelReady);

            Assert.Throws<InvalidOperationException>(page.ModelUsedByDictation);
            engine.IsConfigured = true;
            page.NotifyPluginsChanged();

            Assert.Equal(Loc.Instance["Dictation.StatusNotListed"], page.ViewModel.ModelStatusText);
            Assert.Equal("old-model", page.ModelUsedByDictation());
        });

    [Fact]
    public async Task ListedModelWhosePluginLostItsKey_IsNotReady() =>
        await WithDictationPage((page, engine) =>
        {
            Assert.Equal("old-model", page.ModelUsedByDictation());

            engine.IsConfigured = false;
            page.NotifyPluginsChanged();

            Assert.Equal("Test server / old-model", page.Shown);
            Assert.Equal(Loc.Instance["Dictation.StatusNotReady"], page.ViewModel.ModelStatusText);
        });

    [Fact]
    public async Task ChoosingAnotherModel_SavesItAndDropsTheMarkedRow() =>
        await WithDictationPage((page, engine) =>
        {
            engine.ReplaceModels("new-model");
            page.NotifyPluginsChanged();
            Assert.Contains("old-model", page.Shown);

            page.Picker.SelectedItem = page.ViewModel.ModelOptions.Single(option => option.ModelId == FakeServerEngine.NewModel);
            MainWindowRenderTests.Settle();

            Assert.Equal(FakeServerEngine.NewModel, page.SavedDefault);
            Assert.Equal("Test server / new-model", page.Shown);
            Assert.DoesNotContain(page.ViewModel.ModelOptions, option => option.ModelId == FakeServerEngine.OldModel);
            Assert.Equal("new-model", page.ModelUsedByDictation());
        });

    [Fact]
    public async Task PluginOff_ShowsNothingSelectedAndKeepsTheSavedDefault() =>
        await WithDictationPage((page, engine) =>
        {
            page.SetEngines();
            page.NotifyPluginsChanged();

            Assert.Null(page.Picker.SelectedItem);
            Assert.Equal(Loc.Instance["Dictation.StatusNotSelected"], page.ViewModel.ModelStatusText);
            Assert.Equal(FakeServerEngine.OldModel, page.SavedDefault);

            page.SetEngines(engine);
            page.NotifyPluginsChanged();

            Assert.Equal("Test server / old-model", page.Shown);
        });

    [Fact]
    public async Task ListRefreshBeforeThePageSawANewDefault_KeepsTheNewDefault() =>
        await WithDictationPage((page, _) =>
        {
            page.RaisePluginsChanged();
            page.SaveDefault(FakeServerEngine.NewModel);
            MainWindowRenderTests.Settle();

            Assert.Equal(FakeServerEngine.NewModel, page.SavedDefault);
            Assert.Equal("Test server / new-model", page.Shown);
        });

    [Fact]
    public async Task DefaultChangedDuringTheListRefresh_IsNotOverwritten() =>
        await WithDictationPage((page, engine) =>
        {
            // Saved from another thread, such as the local API, after the refresh read the old default.
            engine.ReplaceModels();
            engine.NameRead = () =>
            {
                engine.NameRead = null;
                page.SaveDefault(FakeServerEngine.NewModel);
            };
            page.NotifyPluginsChanged();

            Assert.Null(engine.NameRead);
            Assert.Equal(FakeServerEngine.NewModel, page.SavedDefault);
            Assert.Contains("new-model", page.Shown);
        });

    private async Task WithDictationPage(Action<DictationPage, FakeServerEngine> test) =>
        await ui.Session.Dispatch(() =>
        {
            var settings = ui.Services.GetRequiredService<ISettingsService>();
            var originalDefault = settings.Current.SelectedModelId;
            var pluginManager = ui.Services.GetRequiredService<PluginManager>();
            var originalEngines = pluginManager.TranscriptionEngines.ToList();
            var viewModel = ui.Services.GetRequiredService<MainWindowViewModel>();
            var dictation = ui.Services.GetRequiredService<DictationSectionViewModel>();
            var engine = new FakeServerEngine();
            var window = new MainWindow(viewModel) { Width = 1200, Height = 780 };
            window.Show();
            try
            {
                viewModel.SelectedItem = viewModel.NavItems.Single(item => ReferenceEquals(item.Content, dictation));
                MainWindowRenderTests.Settle();
                var picker = window.GetVisualDescendants().OfType<SearchableComboBox>()
                    .Single(combo => AutomationProperties.GetName(combo) == Loc.Instance["Dictation.DefaultModel"]);
                var page = new DictationPage(
                    viewModel, dictation, picker, settings, pluginManager, ui.Services.GetRequiredService<ModelManagerService>());
                page.SetEngines(engine);
                page.SaveDefault(FakeServerEngine.OldModel);
                page.NotifyPluginsChanged();

                test(page, engine);
            }
            finally
            {
                PluginManagerTestAccess.SetTranscriptionEngines(pluginManager, originalEngines);
                Wait(ui.Services.GetRequiredService<ModelManagerService>().UnloadModelAsync);
                settings.Update(current => current with { SelectedModelId = originalDefault });
                PluginManagerTestAccess.RaisePluginStateChanged(pluginManager);
                MainWindowRenderTests.Settle();
                window.Close();
            }
        }, CancellationToken.None);

    // Runs the dispatcher meanwhile: a selection made on the page finishes loading there.
    private static void Wait(Func<Task> work)
    {
        var task = Task.Run(work);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return task.IsCompleted;
        }, TimeSpan.FromSeconds(10)));
        task.GetAwaiter().GetResult();
    }

    private sealed class DictationPage(
        MainWindowViewModel window,
        DictationSectionViewModel viewModel,
        SearchableComboBox picker,
        ISettingsService settings,
        PluginManager pluginManager,
        ModelManagerService models)
    {
        public DictationSectionViewModel ViewModel => viewModel;
        public SearchableComboBox Picker => picker;
        public string? Shown => picker.SelectedItem?.ToString();
        public string? SavedDefault => settings.Current.SelectedModelId;

        public void SetEngines(params ITranscriptionEngineRole[] engines) =>
            PluginManagerTestAccess.SetTranscriptionEngines(pluginManager, engines);

        public void SaveDefault(string modelId) =>
            settings.Update(current => current with { SelectedModelId = modelId });

        public void RaisePluginsChanged() => PluginManagerTestAccess.RaisePluginStateChanged(pluginManager);

        public void NotifyPluginsChanged()
        {
            RaisePluginsChanged();
            MainWindowRenderTests.Settle();
        }

        public void Reopen()
        {
            var dictationItem = window.SelectedItem;
            window.SelectedItem = window.NavItems.First(item => item.Content is AppearanceSectionViewModel);
            MainWindowRenderTests.Settle();
            window.SelectedItem = dictationItem;
            MainWindowRenderTests.Settle();
        }

        // Dictation acquires the saved default this way.
        public string? ModelUsedByDictation()
        {
            string? model = null;
            Wait(async () =>
            {
                await using var lease = await models.AcquireTranscriptionAsync();
                model = lease.Plugin.SelectedModelId;
            });
            return model;
        }
    }

    /// <summary>A server whose list can change under the saved default, like OpenAI Compatible.</summary>
    private sealed class FakeServerEngine : ITranscriptionEngineRole
    {
        internal const string OldModel = "plugin:com.typewhisper.ui-server:old-model";
        internal const string NewModel = "plugin:com.typewhisper.ui-server:new-model";

        public string PluginId => "com.typewhisper.ui-server";
        public string ProviderId => "ui-server";
        public Action? NameRead { get; set; }

        public string ProviderDisplayName
        {
            get
            {
                NameRead?.Invoke();
                return "Test server";
            }
        }

        public bool IsConfigured { get; set; } = true;
        public bool SupportsTranslation => false;
        public bool RejectsUnlistedModels { get; set; }
        public string? Substitute { get; set; }
        public string ReplacementName { get; set; } = "New Model";
        public string? SelectedModelId { get; private set; }
        public IReadOnlyList<string> SupportedLanguages => ["en", "de"];

        public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; private set; } =
            [new("old-model", "old-model"), new("new-model", "new-model")];

        public void ReplaceModels(params string[] ids)
        {
            TranscriptionModels = [.. ids.Select(id => new PluginModelInfo(id, id == Substitute ? ReplacementName : id))];
            if (!ids.Contains(SelectedModelId))
                SelectedModelId = null;
        }

        public void SelectModel(string modelId)
        {
            if (RejectsUnlistedModels && TranscriptionModels.All(model => model.Id != modelId))
                throw new ArgumentException($"Unknown model: {modelId}");
            SelectedModelId = Substitute is not null && TranscriptionModels.All(model => model.Id != modelId)
                ? Substitute
                : modelId;
        }

        public string? TranscriptionModelForUnlistedSelection(string modelId) => Substitute;

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
