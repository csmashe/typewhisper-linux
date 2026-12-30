using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class CliUpdateTests(UiSession ui)
{
    private static readonly string[] s_otherLanguages = ["es", "ja", "ru", "zh", "de"];

    [Fact]
    public async Task General_offers_an_update_in_the_current_language_until_the_user_installs_it()
    {
        await ui.Session.Dispatch(() =>
        {
            var root = Directory.CreateDirectory(Path.Join(UiEnvironment.Root, "cli-upgrade")).FullName;
            var source = Path.Join(root, "fixture");
            var cli = new CliInstallService(() => source, () => Path.Join(root, "install"), () => Path.Join(root, "bin"),
                _ => new CliInstallService.CliVerificationResult(0, $"typewhisper-cli {AppVersion.Display}", ""));
            File.WriteAllText(source, "v1");
            var installed = cli.Install();
            File.WriteAllText(source, "v2");
            var settings = new SettingsService(Path.Join(root, "settings.json"));
            settings.Update(current => current with { ApiServerEnabled = true });
            var language = Loc.Instance.CurrentLanguage;
            var general = ActivatorUtilities.CreateInstance<GeneralSectionViewModel>(ui.Services, settings, cli);
            var window = new Window { Width = 720, Height = 640, Content = new GeneralSection { DataContext = general } };
            try
            {
                Loc.Instance.CurrentLanguage = "en";
                window.Show();
                MainWindowRenderTests.Settle();
                var button = window.GetVisualDescendants().OfType<Button>()
                    .Single(item => item.Command == general.InstallCliCommand);
                Assert.True(button.IsEffectivelyVisible);
                Assert.Equal("Update", button.Content);
                Assert.Contains("update available", general.CliStatusText, StringComparison.OrdinalIgnoreCase);

                foreach (var languageCode in s_otherLanguages)
                {
                    Loc.Instance.CurrentLanguage = languageCode;
                    MainWindowRenderTests.Settle();
                    Assert.Equal(Loc.Instance["General.CliUpdate"], button.Content);
                    Assert.NotEqual("Update", button.Content);
                    Assert.Equal(Loc.Instance.GetString("General.CliUpdateAvailable", installed.StatusText), general.CliStatusText);
                }
                Assert.Equal("v1", File.ReadAllText(installed.InstallPath));

                button.Command!.Execute(button.CommandParameter);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (general.InstallCliCommand.IsRunning && DateTime.UtcNow < deadline)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(10);
                }
                MainWindowRenderTests.Settle();

                Assert.False(general.InstallCliCommand.IsRunning);
                Assert.Equal("v2", File.ReadAllText(installed.InstallPath));
                Assert.Equal(Loc.Instance["Common.Install"], button.Content);
                Assert.Equal(installed.StatusText, general.CliStatusText);
            }
            finally
            {
                window.Close();
                Loc.Instance.CurrentLanguage = language;
                MainWindowRenderTests.Settle();
            }
        }, CancellationToken.None);
    }
}
