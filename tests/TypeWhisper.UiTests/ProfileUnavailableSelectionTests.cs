using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.UiTests;

// Driven through the real page: its pickers clear their selection while their rows are replaced.
[Collection("ui")]
public sealed class ProfileUnavailableSelectionTests(UiSession ui)
{
    private const string ModelId = "plugin:com.typewhisper.ui-local:available";
    private const string OtherModelId = "plugin:com.typewhisper.ui-local:recommended";

    [Fact]
    public Task SavedModel_SurvivesItsProviderGoingAwayAndComingBack() => RunAsync(page =>
    {
        page.Add(new Profile { Id = "p1", Name = "One", TranscriptionModelOverride = ModelId });
        page.Select("p1");
        var model = page.Picker("Profiles.Model");
        Assert.Equal("Local engine — Available model", model.SelectedItem?.ToString());

        page.SetEngines();
        page.Profiles.EditName = "Renamed";
        page.Profiles.SaveProfileCommand.Execute(null);
        MainWindowRenderTests.Settle();
        Assert.Equal("Renamed", page.Saved("p1").Name);
        Assert.Equal(ModelId, page.Saved("p1").TranscriptionModelOverride);
        AssertUnavailable(ModelId, model);

        page.SetEngines(new UiLocalModelEngine());
        Assert.Equal("Local engine — Available model", model.SelectedItem?.ToString());
        Assert.Single(page.Profiles.ModelOptions, option => option.Value == ModelId);
        page.Profiles.SaveProfileCommand.Execute(null);
        Assert.Equal(ModelId, page.Saved("p1").TranscriptionModelOverride);
    });

    [Theory]
    [InlineData(null)]
    [InlineData(OtherModelId)]
    public Task UnavailableModel_IsReplacedByTheUsersChoice(string? choice) => RunAsync(page =>
    {
        page.Add(new Profile { Id = "p1", Name = "One", TranscriptionModelOverride = "plugin:gone:model" });
        page.Select("p1");
        var model = page.Picker("Profiles.Model");
        AssertUnavailable("plugin:gone:model", model);

        model.SelectedItem = page.Profiles.ModelOptions.Single(option => option.Value == choice);
        MainWindowRenderTests.Settle();
        page.Profiles.SaveProfileCommand.Execute(null);
        MainWindowRenderTests.Settle();

        Assert.Equal(choice, page.Saved("p1").TranscriptionModelOverride);
        Assert.Equal(choice, Assert.IsType<ProfileModelOption>(model.SelectedItem).Value);
        Assert.DoesNotContain(page.Profiles.ModelOptions, option => option.Value == "plugin:gone:model");
    });

    [Fact]
    public Task ModelChangedElsewhereToAnUnavailableOne_IsShownAndKeepsTheDraft() => RunAsync(page =>
    {
        page.Add(new Profile { Id = "p1", Name = "One", TranscriptionModelOverride = ModelId });
        page.Select("p1");
        page.Profiles.EditPriority = 7;

        page.Update(page.Saved("p1") with { TranscriptionModelOverride = "plugin:gone:model" });

        AssertUnavailable("plugin:gone:model", page.Picker("Profiles.Model"));
        Assert.Equal(7, page.Profiles.EditPriority);
        page.Profiles.SaveProfileCommand.Execute(null);
        MainWindowRenderTests.Settle();
        Assert.Equal("plugin:gone:model", page.Saved("p1").TranscriptionModelOverride);
    });

    [Fact]
    public Task UnavailableChoices_AreOfferedOnlyToTheirOwnProfile() => RunAsync(page =>
    {
        page.Add(new Profile
        {
            Id = "p1", Name = "One", TranscriptionModelOverride = "plugin:gone:model", PromptActionId = "gone",
        });
        page.Add(new Profile { Id = "p2", Name = "Two", TranscriptionModelOverride = ModelId });
        page.Select("p1");
        page.Select("p2");
        Assert.Equal(ModelId, page.Profiles.EditModelId);
        AssertNoUnavailableRows();

        page.Select("p1");
        AssertUnavailable("plugin:gone:model", page.Picker("Profiles.Model"));
        page.Profiles.AddProfileCommand.Execute(null);
        MainWindowRenderTests.Settle();
        Assert.Null(page.Profiles.EditModelId);
        Assert.Null(page.Profiles.EditPromptActionId);
        AssertNoUnavailableRows();
        Assert.Equal("plugin:gone:model", page.Saved("p1").TranscriptionModelOverride);
        return;

        void AssertNoUnavailableRows()
        {
            Assert.DoesNotContain("plugin:gone:model", page.Profiles.ModelOptions.Select(option => option.Value));
            Assert.DoesNotContain("gone", page.Profiles.PromptActionOptions.Select(option => option.Value));
        }
    });

    [Fact]
    public Task SavedPrompt_SurvivesBecomingUnavailable() => RunAsync(page =>
    {
        var prompt = new PromptAction { Id = "p-action", Name = "Tidy", SystemPrompt = "x" };
        page.Prompts.AddAction(prompt);
        page.Add(new Profile { Id = "p1", Name = "One", PromptActionId = prompt.Id });
        page.Select("p1");
        var picker = page.Picker("Profiles.PromptAction");
        Assert.Equal("Tidy", picker.SelectedItem?.ToString());

        page.Prompts.UpdateAction(prompt with { IsManualOnly = true });
        MainWindowRenderTests.Settle();
        page.Profiles.EditName = "Manual";
        page.Profiles.SaveProfileCommand.Execute(null);
        MainWindowRenderTests.Settle();
        Assert.Equal("Manual", page.Saved("p1").Name);
        Assert.Equal(prompt.Id, page.Saved("p1").PromptActionId);
        Assert.Equal("Tidy (unavailable)", picker.SelectedItem?.ToString());

        page.Prompts.UpdateAction(prompt);
        MainWindowRenderTests.Settle();
        Assert.Equal("Tidy", picker.SelectedItem?.ToString());

        page.Prompts.DeleteAction(prompt.Id);
        MainWindowRenderTests.Settle();
        Assert.Equal("Prompt Action (unavailable)", picker.SelectedItem?.ToString());
        page.Profiles.EditName = "Deleted";
        page.Profiles.SaveProfileCommand.Execute(null);
        MainWindowRenderTests.Settle();
        Assert.Equal("Deleted", page.Saved("p1").Name);
        Assert.Equal(prompt.Id, page.Saved("p1").PromptActionId);

        picker.SelectedItem = page.Profiles.PromptActionOptions.Single(option => option.Value is null);
        MainWindowRenderTests.Settle();
        page.Profiles.SaveProfileCommand.Execute(null);
        Assert.Null(page.Saved("p1").PromptActionId);
    });

    private static void AssertUnavailable(string modelId, ComboBox picker)
    {
        var option = Assert.IsType<ProfileModelOption>(picker.SelectedItem);
        Assert.Equal(modelId, option.Value);
        Assert.EndsWith("(unavailable)", option.Label, StringComparison.Ordinal);
    }

    private async Task RunAsync(Action<Page> test) => await ui.Session.Dispatch(() =>
    {
        using var page = new Page(ui.Services);
        test(page);
    }, CancellationToken.None);

    private sealed class Page : IDisposable
    {
        private readonly PluginManager _plugins;
        private readonly ITranscriptionEngineRole[] _originalEngines;
        private readonly IProfileService _service;
        private readonly HashSet<string> _originalProfiles;
        private readonly HashSet<string> _originalPrompts;
        private readonly MainWindow _window;

        public Page(IServiceProvider services)
        {
            Loc.Instance.CurrentLanguage = "en";
            _plugins = services.GetRequiredService<PluginManager>();
            _originalEngines = [.. _plugins.TranscriptionEngines];
            _service = services.GetRequiredService<IProfileService>();
            _originalProfiles = [.. _service.Profiles.Select(profile => profile.Id)];
            Prompts = services.GetRequiredService<IPromptActionService>();
            _originalPrompts = [.. Prompts.Actions.Select(action => action.Id)];
            Profiles = services.GetRequiredService<ProfilesSectionViewModel>();
            var main = services.GetRequiredService<MainWindowViewModel>();
            _window = new MainWindow(main) { Width = 1200, Height = 900 };
            _window.Show();
            main.SelectedItem = main.NavItems.Single(item => ReferenceEquals(item.Content, Profiles));
            SetEngines(new UiLocalModelEngine());
        }

        public ProfilesSectionViewModel Profiles { get; }
        public IPromptActionService Prompts { get; }

        public void Add(Profile profile)
        {
            _service.AddProfile(profile);
            MainWindowRenderTests.Settle();
        }

        public void Update(Profile profile)
        {
            _service.UpdateProfile(profile);
            MainWindowRenderTests.Settle();
        }

        public void Select(string id)
        {
            Profiles.SelectedProfile = Profiles.Profiles.Single(profile => profile.Id == id);
            MainWindowRenderTests.Settle();
        }

        public Profile Saved(string id) => _service.Profiles.Single(profile => profile.Id == id);

        public ComboBox Picker(string nameKey) => Assert.Single(
            _window.GetVisualDescendants().OfType<ComboBox>(),
            box => AutomationProperties.GetName(box) == Loc.Instance[nameKey]);

        public void SetEngines(params ITranscriptionEngineRole[] engines)
        {
            PluginManagerTestAccess.SetTranscriptionEngines(_plugins, engines);
            PluginManagerTestAccess.SetLoadedPlugins(_plugins, _plugins.AllPlugins,
                [.. _plugins.AllPlugins.Select(plugin => plugin.Manifest.Id).Where(_plugins.IsEnabled)]);
            MainWindowRenderTests.Settle();
        }

        public void Dispose()
        {
            foreach (var profile in _service.Profiles.Where(profile => !_originalProfiles.Contains(profile.Id)))
                _service.DeleteProfile(profile.Id);
            foreach (var action in Prompts.Actions.Where(action => !_originalPrompts.Contains(action.Id)))
                Prompts.DeleteAction(action.Id);
            SetEngines(_originalEngines);
            _window.Close();
        }
    }
}
