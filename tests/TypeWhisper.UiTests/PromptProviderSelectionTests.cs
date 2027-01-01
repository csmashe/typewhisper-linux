using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Controls;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class PromptProviderSelectionTests(UiSession ui)
{
    // Picking a new provider for a prompt whose saved provider is gone drops the editor-only
    // "unavailable" row. Doing that while the ComboBox is still committing the pointer
    // selection threw ArgumentOutOfRangeException from Avalonia's SelectionModel.
    [Theory]
    [InlineData(null)]
    [InlineData("plugin:compatible:gemma4-e2b-it-q4")]
    public async Task MissingProvider_PointerSelectionCommitsAndSaves(string? targetValue)
    {
        await ui.Session.Dispatch(() =>
        {
            var pluginManager = ui.Services.GetRequiredService<PluginManager>();
            var llmProviders = typeof(PluginManager).GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var originalProviders = llmProviders.GetValue(pluginManager);
            llmProviders.SetValue(pluginManager, new List<ILlmProviderRole> { new CompatibleProvider() });
            var path = Path.Join(UiEnvironment.Root, $"prompts-{Guid.NewGuid():N}.json");
            var prompts = new PromptActionService(path);
            var missing = new PromptAction
            {
                Id = "missing-provider", Name = "Missing provider", SystemPrompt = "x",
                ProviderOverride = "plugin:disabled.gemma:gemma",
            };
            prompts.AddAction(missing);
            var vm = new PromptsSectionViewModel(prompts,
                ui.Services.GetRequiredService<IProfileService>(),
                ui.Services.GetRequiredService<HotkeyService>(),
                pluginManager,
                ui.Services.GetRequiredService<ISettingsService>())
            {
                SelectedAction = missing,
            };
            var combo = new ComboBox { DataContext = vm, Width = 300 };
            combo.Bind(ItemsControl.ItemsSourceProperty, new Binding(nameof(vm.AvailableProviders)));
            combo.Bind(SelectingItemsControl.SelectedItemProperty, new Binding(nameof(vm.SelectedEditProvider)) { Mode = BindingMode.TwoWay });
            var window = new Window { Width = 400, Height = 200, Content = combo };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var synthesized = Assert.IsType<ProviderOption>(combo.SelectedItem);
                Assert.Equal("plugin:disabled.gemma:gemma", synthesized.Value);
                Assert.True(synthesized.IsUnavailable);
                combo.IsDropDownOpen = true;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var target = vm.AvailableProviders.Single(option => option.Value == targetValue);
                var row = combo.ContainerFromIndex(vm.AvailableProviders.IndexOf(target))!;
                var popup = TopLevel.GetTopLevel(row)!;
                popup.UpdateLayout();
                var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), popup)!.Value;
                popup.MouseDown(point, MouseButton.Left);
                popup.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                Assert.False(combo.IsDropDownOpen);
                Assert.Same(target, combo.SelectedItem);
                Assert.Equal(targetValue, vm.EditProviderOverride);
                Assert.DoesNotContain(vm.AvailableProviders, option => option.Value == "plugin:disabled.gemma:gemma");
                vm.SaveActionCommand.Execute(null);
                var saved = new PromptActionService(path);
                Assert.Equal(targetValue, saved.Actions.Single(a => a.Id == missing.Id).ProviderOverride);
            }
            finally
            {
                window.Close();
                llmProviders.SetValue(pluginManager, originalProviders);
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
    }

    // Opening another prompt drops the previous prompt's "unavailable" row while the picker still
    // has it selected, so the picker reports an empty selection for the prompt being opened.
    [Theory]
    [InlineData("plugin:compatible:gemma4-e2b-it-q4", false)]
    [InlineData("plugin:compatible:gemma4-e2b-it-q4", true)]
    [InlineData("plugin:other.disabled:other", false)]
    public async Task OpeningAnotherPromptAfterAMissingProvider_KeepsItsOwnProvider(string nextOverride, bool saveMissingFirst)
    {
        await ui.Session.Dispatch(() =>
        {
            var pluginManager = ui.Services.GetRequiredService<PluginManager>();
            var llmProviders = typeof(PluginManager).GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var originalProviders = llmProviders.GetValue(pluginManager);
            llmProviders.SetValue(pluginManager, new List<ILlmProviderRole> { new CompatibleProvider() });
            var path = Path.Join(UiEnvironment.Root, $"prompts-{Guid.NewGuid():N}.json");
            var prompts = new PromptActionService(path);
            prompts.AddAction(new PromptAction
            {
                Id = "missing", Name = "Missing", SystemPrompt = "x", ProviderOverride = "plugin:disabled.gemma:gemma",
            });
            prompts.AddAction(new PromptAction
            {
                Id = "next", Name = "Next", SystemPrompt = "x", ProviderOverride = nextOverride,
            });
            var vm = new PromptsSectionViewModel(prompts,
                ui.Services.GetRequiredService<IProfileService>(),
                ui.Services.GetRequiredService<HotkeyService>(),
                pluginManager,
                ui.Services.GetRequiredService<ISettingsService>());
            var window = new Window { Width = 1200, Height = 900, Content = new PromptsSection { DataContext = vm } };
            window.Show();
            try
            {
                vm.EditActionCommand.Execute(vm.Actions.Single(a => a.Id == "missing"));
                Dispatcher.UIThread.RunJobs();
                var picker = window.GetVisualDescendants().OfType<SearchableComboBox>()
                    .Single(combo => ReferenceEquals(combo.ItemsSource, vm.AvailableProviders));
                Assert.Equal("plugin:disabled.gemma:gemma", Assert.IsType<ProviderOption>(picker.SelectedItem).Value);
                if (saveMissingFirst)
                {
                    vm.SaveActionCommand.Execute(null);
                    Dispatcher.UIThread.RunJobs();
                }

                vm.EditActionCommand.Execute(vm.Actions.Single(a => a.Id == "next"));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(nextOverride, Assert.IsType<ProviderOption>(picker.SelectedItem).Value);
                vm.SaveActionCommand.Execute(null);
                var saved = new PromptActionService(path);
                Assert.Equal(nextOverride, saved.Actions.Single(a => a.Id == "next").ProviderOverride);
                Assert.Equal("plugin:disabled.gemma:gemma", saved.Actions.Single(a => a.Id == "missing").ProviderOverride);
            }
            finally
            {
                window.Close();
                llmProviders.SetValue(pluginManager, originalProviders);
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task UnlistedAdditionalProfileModel_ShowsTheProfileNameInAllThreePickersAndKeepsTheIds()
    {
        await ui.Session.Dispatch(() =>
        {
            const string saved = "plugin:openai-compatible-bbbb:mistral:small";
            var settings = new SettingsService(Path.Join(UiEnvironment.Root, $"settings-{Guid.NewGuid():N}.json"));
            settings.Update(s => s with { DefaultLlmProvider = saved, SpokenCommandLlmProvider = saved });
            var path = Path.Join(UiEnvironment.Root, $"prompts-{Guid.NewGuid():N}.json");
            var prompts = new PromptActionService(path);
            prompts.AddAction(new PromptAction { Id = "test", Name = "Test", SystemPrompt = "x", ProviderOverride = saved });
            var manager = ui.Services.GetRequiredService<PluginManager>();
            var providers = typeof(PluginManager).GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var original = providers.GetValue(manager);
            providers.SetValue(manager, new List<ILlmProviderRole>
            {
                new CompatibleProvider(),
                new CompatibleProvider("openai-compatible-bbbb", "Second server"),
            });
            var window = new Window { Width = 1200, Height = 900 };
            try
            {
                var vm = new PromptsSectionViewModel(prompts, ui.Services.GetRequiredService<IProfileService>(),
                    ui.Services.GetRequiredService<HotkeyService>(), manager, settings);
                window.Content = new PromptsSection { DataContext = vm };
                window.Show();
                vm.EditActionCommand.Execute(vm.Actions.Single(a => a.Id == "test"));
                Dispatcher.UIThread.RunJobs();
                var pickers = window.GetVisualDescendants().OfType<SearchableComboBox>().ToList();
                foreach (var options in new[] { vm.AvailableProviders, vm.DefaultProviderOptions, vm.SpokenCommandProviderOptions })
                {
                    var picker = pickers.Single(combo => ReferenceEquals(combo.ItemsSource, options));
                    var selected = Assert.IsType<ProviderOption>(picker.SelectedItem);
                    Assert.Equal("Second server / mistral:small (unavailable)", selected.Label);
                    Assert.True(selected.IsUnavailable);
                    Assert.Equal(saved, selected.Value);
                }

                vm.SaveActionCommand.Execute(null);
                Assert.Equal(saved, new PromptActionService(path).Actions.Single(a => a.Id == "test").ProviderOverride);
                Assert.Equal(saved, settings.Current.DefaultLlmProvider);
                Assert.Equal(saved, settings.Current.SpokenCommandLlmProvider);
            }
            finally
            {
                window.Close();
                providers.SetValue(manager, original);
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [MemberData(nameof(MainWindowRenderTests.Languages), MemberType = typeof(MainWindowRenderTests))]
    public async Task DefaultLlmLabelFitsTheSmallestWindow(string language)
    {
        await ui.Session.Dispatch(() =>
        {
            var originalLanguage = Loc.Instance.CurrentLanguage;
            Loc.Instance.CurrentLanguage = language;
            var main = ui.Services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow(main) { Height = 600 };
            window.Width = window.MinWidth;
            window.Show();
            try
            {
                main.SelectedItem = main.NavItems.Single(item => item.Content is PromptsSectionViewModel);
                MainWindowRenderTests.Settle();
                var label = window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Text == Loc.Instance["Prompts.CleanupProvider"]);

                Assert.True(label.TextLayout.Width <= label.Bounds.Width + 0.5);
                Assert.True(label.TextLayout.Height <= label.Bounds.Height + 0.5);
            }
            finally
            {
                window.Close();
                Loc.Instance.CurrentLanguage = originalLanguage;
            }
        }, CancellationToken.None);
    }

    private sealed class CompatibleProvider(string id = "compatible", string name = "OpenAI Compatible")
        : ILlmProviderRole, ILlmProviderSelectionIdentity
    {
        public string PluginId => "compatible";
        public string LlmSelectionId => id;
        public string ProviderName => name;
        public bool IsAvailable => true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new("gemma4-e2b-it-q4", "gemma4-e2b-it-q4")];

        public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct) =>
            Task.FromResult(userText);
    }
}
