using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.Setup;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>
///     Rows only render when there is something to list, so this seeds a profile, a history entry
///     (on the Dashboard and in History), a dictionary entry and a plugin with an expanded settings
///     card, and checks every control a screen reader reaches, also in the wizard and the palettes.
///     It also checks the opened profile editor for clipped text at every window size; clipping
///     elsewhere and stale text are left to <see cref="MainWindowRenderTests" />.
/// </summary>
[Collection("ui")]
public sealed class SeededContentAccessibilityTests(UiSession ui)
{
    public static TheoryData<string> Languages => MainWindowRenderTests.Languages;

    [Theory]
    [MemberData(nameof(Languages))]
    public async Task SeededRows_HaveReadableAccessibleNames(string language)
    {
        var findings = await ui.Session.Dispatch(() => Render(language), CancellationToken.None);

        Assert.True(findings.Count == 0, string.Join("\n", findings.Distinct()));
    }

    [Fact]
    public async Task WizardStepsAndPalettes_HaveReadableAccessibleNames()
    {
        var findings = await ui.Session.Dispatch(RenderWizardAndPalettes, CancellationToken.None);

        Assert.True(findings.Count == 0, string.Join("\n", findings.Distinct()));
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public async Task ProfileEditor_FitsInEverySize(string language)
    {
        var findings = await ui.Session.Dispatch(() => RenderProfileEditor(language), CancellationToken.None);

        Assert.True(findings.Count == 0, string.Join("\n", findings.Distinct()));
    }

    // Clipping is measured across the row, so the scrolled-out part of the editor is checked too.
    private List<string> RenderProfileEditor(string language)
    {
        Loc.Instance.CurrentLanguage = language;
        try
        {
            Seed();
            var viewModel = ui.Services.GetRequiredService<MainWindowViewModel>();
            var findings = new List<string>();
            foreach (var (sizeName, width, height) in MainWindowRenderTests.s_sizes)
            {
                var window = new MainWindow(viewModel) { Width = width, Height = height };
                window.Show();
                try
                {
                    var profiles = viewModel.NavItems.Single(item => item.Content is ProfilesSectionViewModel);
                    viewModel.SelectedItem = profiles;
                    var section = (ProfilesSectionViewModel)profiles.Content!;
                    section.SelectedProfile = section.Profiles.Single(profile => profile.Id == ProfileId);
                    MainWindowRenderTests.Settle();
                    Assert.Contains(window.GetVisualDescendants().OfType<ComboBox>(), combo =>
                        combo.IsEffectivelyVisible
                        && AutomationProperties.GetName(combo) == Loc.Instance["Profiles.Language"]);
                    window.CaptureRenderedFrame()?.Save(
                        Path.Join(UiEnvironment.SnapshotDir, $"ProfileEditor-{language}-{sizeName}.png"), PngBitmapEncoderOptions.Default);
                    findings.AddRange(UiInspector.Inspect(window, new HashSet<string>())
                        .Where(finding => finding.Kind == UiInspector.ClippedText)
                        .Select(finding => $"{sizeName}: {finding.Control} {finding.Detail} at {finding.Location}"));
                }
                finally
                {
                    window.Close();
                }
            }

            return findings;
        }
        finally
        {
            try
            {
                Unseed();
            }
            finally
            {
                Loc.Instance.CurrentLanguage = "en";
            }
        }
    }

    private List<string> Render(string language)
    {
        Loc.Instance.CurrentLanguage = language;
        try
        {
            Seed();
            var viewModel = ui.Services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow(viewModel) { Width = 1200, Height = 780 };
            window.Show();
            try
            {
                var findings = new List<string>();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in viewModel.NavItems.Where(item =>
                             item.Content is DashboardSectionViewModel or ProfilesSectionViewModel or HistorySectionViewModel
                                 or DictionarySectionViewModel or PluginsSectionViewModel))
                {
                    viewModel.SelectedItem = item;
                    MainWindowRenderTests.Settle();
                    if (item.Content is PluginsSectionViewModel plugins)
                    {
                        Assert.Equal(PluginRevealResult.Revealed,
                            Await(plugins.RevealPluginAsync(UiSettingsPlugin.Id, Task.CompletedTask, Task.CompletedTask)));
                    }
                    names.UnionWith(window.GetVisualDescendants().OfType<Control>()
                        .Select(AutomationProperties.GetName).OfType<string>());
                    findings.AddRange(NameFindings(window, item.Content!.GetType().Name));
                }
                // The seeded rows and the expanded settings card were actually rendered.
                Assert.Contains("Email", names);
                Assert.Contains(names, name => name.EndsWith("Hello world.", StringComparison.Ordinal));
                Assert.Contains(Loc.Instance.GetString("Plugins.EnabledToggleName", "Settings Sample"), names);
                Assert.Contains("Endpoint", names);
                Assert.Contains(Loc.Instance["Dictionary.IncreasePriority"], names);
                return findings;
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            // Cleanup also covers a partial Seed, and the language is reset even if it fails.
            try
            {
                Unseed();
            }
            finally
            {
                Loc.Instance.CurrentLanguage = "en";
            }
        }
    }

    private List<string> RenderWizardAndPalettes()
    {
        var findings = new List<string>();
        try
        {
            SeedPlugin();
            var viewModel = ActivatorUtilities.CreateInstance<WelcomeWizardViewModel>(ui.Services);
            var setupItem = new SetupTaskRow(new CopyCommandTask());
            setupItem.Apply(CopyCommandTask.s_state);
            viewModel.SetupItems.Add(setupItem);
            InspectWindow(new WelcomeWizard { DataContext = viewModel }, wizard =>
            {
                var steps = wizard.GetVisualDescendants().OfType<TabControl>().Single().ItemCount;
                for (var step = 0; step < steps; step++)
                {
                    viewModel.StepIndex = step;
                    MainWindowRenderTests.Settle();
                    // The inspector only sees what is shown, so check the seeded rows are.
                    switch (step)
                    {
                        case 1:
                            Assert.Contains(wizard.GetVisualDescendants(), visual => visual is ToggleSwitch { IsEffectivelyVisible: true });
                            break;
                        case 3:
                            Assert.Contains(wizard.GetVisualDescendants(), visual => visual is TextBox { IsEffectivelyVisible: true, Text: "sudo true" });
                            break;
                    }

                    findings.AddRange(NameFindings(wizard, $"Wizard step {step + 1}"));
                }
            });

            InspectWindow(new PromptPaletteWindow(), palette => findings.AddRange(NameFindings(palette, "Prompt palette")));
            InspectWindow(new RecentTranscriptionsPaletteWindow(new RecentTranscriptionsPaletteViewModel([], _ => { })),
                palette => findings.AddRange(NameFindings(palette, "Recent transcriptions palette")));
            return findings;
        }
        finally
        {
            UnseedPlugin();
        }
    }

    private static void InspectWindow(Window window, Action<Window> inspect)
    {
        window.Show();
        try
        {
            MainWindowRenderTests.Settle();
            inspect(window);
        }
        finally
        {
            window.Close();
        }
    }

    private static IEnumerable<string> NameFindings(Window window, string where) =>
        UiInspector.Inspect(window, new HashSet<string>())
            .Where(finding => finding.Kind is UiInspector.UnnamedControl or UiInspector.CodeLikeName)
            .Select(finding => $"{where}: {finding.Kind} {finding.Control} {finding.Detail} at {finding.Location}");

    private void Seed()
    {
        ui.Services.GetRequiredService<IProfileService>().AddProfile(new Profile
        {
            Id = ProfileId,
            Name = "Email",
            ProcessNames = ["thunderbird"],
            UrlPatterns = ["mail.example.com"],
        });
        ui.Services.GetRequiredService<IHistoryService>().AddRecord(new TranscriptionRecord
        {
            Id = RecordId,
            Timestamp = DateTime.UtcNow,
            RawText = "hello world",
            FinalText = "Hello world.",
        });
        ui.Services.GetRequiredService<IDictionaryService>().AddEntry(new DictionaryEntry
        {
            Id = EntryId,
            EntryType = DictionaryEntryType.Term,
            Original = "TypeWhisper",
        });
        SeedPlugin();
    }

    private void SeedPlugin()
    {
        var plugin = new UiSettingsPlugin();
        var directory = Path.Join(UiEnvironment.Root, "plugins", UiSettingsPlugin.Id);
        Directory.CreateDirectory(directory);
        var manifest = new PluginManifest
        {
            Id = UiSettingsPlugin.Id,
            Name = plugin.PluginName,
            Version = plugin.PluginVersion,
            AssemblyName = "ui-settings.dll",
            PluginClass = typeof(UiSettingsPlugin).FullName!,
            NetworkAccess = PluginNetworkAccess.Local,
            Categories = [PluginCategory.Utility],
        };
        PluginManagerTestAccess.SetLoadedPlugins(
            ui.Services.GetRequiredService<PluginManager>(),
            [new LoadedPlugin(manifest, plugin, new PluginAssemblyLoadContext(directory), directory, PluginLoader.ResolveMetadata(manifest))],
            [UiSettingsPlugin.Id]);
        MainWindowRenderTests.Settle();
    }

    private void Unseed()
    {
        ui.Services.GetRequiredService<IProfileService>().DeleteProfile(ProfileId);
        ui.Services.GetRequiredService<IHistoryService>().DeleteRecord(RecordId);
        ui.Services.GetRequiredService<IDictionaryService>().DeleteEntry(EntryId);
        UnseedPlugin();
    }

    private void UnseedPlugin()
    {
        PluginManagerTestAccess.SetLoadedPlugins(ui.Services.GetRequiredService<PluginManager>(), [], []);
        MainWindowRenderTests.Settle();
        // The Plugins page dropped the card, so the other render tests never see it.
        Assert.Equal(PluginRevealResult.NotInstalled, Await(ui.Services.GetRequiredService<PluginsSectionViewModel>()
            .RevealPluginAsync(UiSettingsPlugin.Id, Task.CompletedTask, Task.CompletedTask)));
    }

    private static T Await<T>(Task<T> task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert.True(task.IsCompleted, "Timed out after 10 s waiting for the plugin reveal.");
        var result = task.GetAwaiter().GetResult();
        MainWindowRenderTests.Settle();
        return result;
    }

    private const string ProfileId = "ui-seeded-profile";
    private const string RecordId = "ui-seeded-record";
    private const string EntryId = "ui-seeded-entry";

    // A setup item with a command to copy, whatever is installed on the machine running the test.
    private sealed class CopyCommandTask : ISetupTask
    {
        internal static readonly SetupTaskState s_state = new(SetupTaskStatusKind.NeedsAction, "Summary", CopyCommand: "sudo true");

        public string Id => "ui-copy-command";
        public string Title => "Paste helper";
        public SetupTaskSeverity Severity => SetupTaskSeverity.Recommended;
        public bool AppliesToThisMachine() => true;
        public Task<SetupTaskState> EvaluateAsync(CancellationToken ct) => Task.FromResult(s_state);
        public Task<SetupActionOutcome> RunActionAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
