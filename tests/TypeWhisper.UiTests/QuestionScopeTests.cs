using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.UserData;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>An answer applies to what was asked, even when the page changed while the question waited.</summary>
[Collection("ui")]
public sealed class QuestionScopeTests(UiSession ui)
{
    [Fact]
    public Task Restored_by_the_window_manager_the_window_owns_its_questions() =>
        OnPage<ProfilesSectionViewModel>((window, viewModel, dialogs) =>
        {
            window.WindowState = WindowState.Minimized;
            window.ShowInTaskbar = false;
            window.WindowState = WindowState.Normal;
            Assert.True(window.ShowInTaskbar);

            AddProfiles();
            Select(viewModel, "a");
            Invoke<ProfilesSection>(window, "OnDeleteProfile");
            Assert.Same(window, Assert.Single(dialogs).Owner);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Deleting_a_profile_deletes_the_one_asked_about(bool alreadyGone) =>
        OnPage<ProfilesSectionViewModel>((window, viewModel, dialogs) =>
        {
            var service = AddProfiles();
            Select(viewModel, "a");
            Invoke<ProfilesSection>(window, "OnDeleteProfile");
            Assert.Equal(Loc.Instance.GetString("Profiles.DeleteMessage", "A"),
                dialogs[0].FindControl<TextBlock>("MessageTextBlock")!.Text);
            window.Hide();
            if (alreadyGone)
            {
                service.DeleteProfile("a");
            }

            Select(viewModel, "b");
            viewModel.EditName = "B edited";
            Confirm(dialogs);

            Assert.Equal(["b", "c"], service.Profiles.Select(profile => profile.Id).Order());
            Assert.Equal("b", viewModel.SelectedProfile?.Id);
            Assert.Equal("B edited", viewModel.EditName);
        });

    [Theory]
    [InlineData("c")]
    [InlineData("a")]
    public Task Discarding_edits_leaves_later_edits_alone(string editedLater) =>
        OnPage<ProfilesSectionViewModel>((window, viewModel, dialogs) =>
        {
            AddProfiles();
            Select(viewModel, "a");
            viewModel.EditName = "A edited";
            viewModel.ListSelection = viewModel.Profiles.Single(profile => profile.Id == "b");
            MainWindowRenderTests.Settle();
            window.Hide();
            viewModel.SaveProfileCommand.Execute(null);
            MainWindowRenderTests.Settle();
            Select(viewModel, editedLater);
            viewModel.EditName = "Edited later";
            Confirm(dialogs);

            Assert.Equal(editedLater, viewModel.SelectedProfile?.Id);
            Assert.Equal("Edited later", viewModel.EditName);
        });

    [Fact]
    public Task Discard_asks_again_when_the_profile_changed_outside_the_editor() =>
        OnPage<ProfilesSectionViewModel>((window, viewModel, dialogs) =>
        {
            var service = AddProfiles();
            Select(viewModel, "a");
            viewModel.EditName = "A edited";
            viewModel.ListSelection = viewModel.Profiles.Single(profile => profile.Id == "b");
            MainWindowRenderTests.Settle();
            var profile = service.Profiles.Single(profile => profile.Id == "a");
            service.UpdateProfile(profile with { IsEnabled = !profile.IsEnabled });
            MainWindowRenderTests.Settle();

            Confirm(dialogs);
            MainWindowRenderTests.Settle();
            Assert.Equal("a", viewModel.SelectedProfile?.Id);
            Assert.Equal(2, dialogs.Count);
            Confirm([dialogs[1]]);
            MainWindowRenderTests.Settle();

            Assert.Equal("b", viewModel.SelectedProfile?.Id);
            Assert.Equal(2, dialogs.Count);
        });

    [Fact]
    public Task Reset_deletes_models_only_when_the_question_said_so() =>
        ui.Session.Dispatch(async () =>
        {
            var viewModel = ui.Services.GetRequiredService<AboutSectionViewModel>();
            var restart = typeof(AboutSectionViewModel).GetField("_requestRestart", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var originalRestart = restart.GetValue(viewModel);
            var asked = new TaskCompletionSource();
            restart.SetValue(viewModel, (Func<bool>)(() => asked.TrySetResult()));
            var marker = Path.Join(TypeWhisperEnvironment.BasePath, LocalDataResetService.PendingMarkerName);
            try
            {
                Page<AboutSectionViewModel>((window, about, dialogs) =>
                {
                    about.DeleteModelsOnReset = false;
                    Invoke<AboutSection>(window, "OnDeleteAllData");
                    window.Hide();
                    about.DeleteModelsOnReset = true;
                    Confirm(dialogs);
                });
                await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.Contains("\"deleteModels\": false", await File.ReadAllTextAsync(marker));
            }
            finally
            {
                restart.SetValue(viewModel, originalRestart);
                viewModel.DeleteModelsOnReset = false;
                viewModel.IsBackupBusy = false;
                File.Delete(marker);
            }

            return true;
        }, CancellationToken.None);

    [Fact]
    public Task Browser_revert_touches_only_the_files_it_listed() =>
        WithBrowserFiles((config, home) =>
            Page<ProfilesSectionViewModel>((window, viewModel, dialogs) =>
            {
                WriteOwned(config);
                viewModel.RevertBrowserAccessibilityCommand.Execute(null);
                window.Hide();
                WriteOwned(home);
                Confirm(dialogs);
                WaitFor(viewModel.RevertBrowserAccessibilityCommand);

                Assert.True(File.Exists(config));
                Assert.True(File.Exists(home));
            }));

    [Fact]
    public Task Browser_setup_does_not_run_when_its_plan_changed() =>
        WithBrowserFiles((config, _) =>
            Page<ProfilesSectionViewModel>((window, viewModel, dialogs) =>
            {
                viewModel.EnableBrowserAccessibilityCommand.Execute(null);
                window.Hide();
                // The user installs a browser meanwhile.
                var launcher = Path.Join(UiEnvironment.Root, "data", "applications", "firefox.desktop");
                Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
                File.WriteAllText(launcher, "[Desktop Entry]\nExec=firefox %u\n");
                try
                {
                    Confirm(dialogs);
                    WaitFor(viewModel.EnableBrowserAccessibilityCommand);
                    Assert.False(File.Exists(config));
                    Assert.DoesNotContain("env ", File.ReadAllText(launcher));
                }
                finally
                {
                    File.Delete(launcher);
                }
            }));

    private Task OnPage<T>(Action<MainWindow, T, List<MessageDialogWindow>> test) where T : class =>
        ui.Session.Dispatch(() => Page(test), CancellationToken.None);

    private void Page<T>(Action<MainWindow, T, List<MessageDialogWindow>> test) where T : class
    {
        // The sections resolve their operation guard through the application service provider.
        var services = typeof(Program).GetProperty(nameof(Program.Services))!;
        var previousServices = Program.Services;
        services.SetValue(null, ui.Services);
        var dialogs = new List<MessageDialogWindow>();
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<MessageDialogWindow>((dialog, _) => dialogs.Add(dialog));
        var main = ui.Services.GetRequiredService<MainWindowViewModel>();
        var item = main.NavItems.Single(nav => nav.Content is T);
        main.SelectedItem = item;
        var window = new MainWindow(main) { Width = 1200, Height = 780 };
        UiTestApp.SetMainWindow(window);
        window.Show();
        MainWindowRenderTests.Settle();
        try
        {
            test(window, (T)item.Content!, dialogs);
        }
        finally
        {
            foreach (var dialog in dialogs.ToList())
            {
                dialog.Close();
            }

            window.Close();
            UiTestApp.SetMainWindow(null);
            var profiles = ui.Services.GetRequiredService<IProfileService>();
            foreach (var profile in profiles.Profiles.ToArray())
            {
                profiles.DeleteProfile(profile.Id);
            }

            MainWindowRenderTests.Settle();
            services.SetValue(null, previousServices);
        }
    }

    // HOME too, so that nothing outside the test's folder can be touched.
    private Task WithBrowserFiles(Action<string, string> test) =>
        ui.Session.Dispatch(() =>
        {
            var home = Path.Join(UiEnvironment.Root, $"home-{Guid.NewGuid():N}");
            var oldHome = Environment.GetEnvironmentVariable("HOME");
            var oldSession = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            var file = Path.Join("environment.d", "typewhisper-accessibility.conf");
            var config = Path.Join(UiEnvironment.Root, "config", file);
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "wayland");
            // A browser installed on this computer would already be in the plan.
            BrowserAccessibilitySetupHelper.SystemLauncherDirectoriesOverride = [];
            try
            {
                test(config, Path.Join(home, ".config", file));
            }
            finally
            {
                if (File.Exists(config))
                    File.Delete(config);
                BrowserAccessibilitySetupHelper.SystemLauncherDirectoriesOverride = null;
                Environment.SetEnvironmentVariable("HOME", oldHome);
                Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", oldSession);
            }
        }, CancellationToken.None);

    private static void WriteOwned(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Only the exact text counts as TypeWhisper's own; a changed file is kept anyway.
        File.WriteAllText(path, (string)typeof(BrowserAccessibilitySetupHelper)
            .GetField("EnvFileContent", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!);
    }

    private IProfileService AddProfiles()
    {
        var service = ui.Services.GetRequiredService<IProfileService>();
        foreach (var id in new[] { "a", "b", "c" })
        {
            service.AddProfile(new Profile { Id = id, Name = id.ToUpperInvariant() });
        }

        MainWindowRenderTests.Settle();
        return service;
    }

    private static void Select(ProfilesSectionViewModel viewModel, string id)
    {
        viewModel.SelectedProfile = viewModel.Profiles.Single(profile => profile.Id == id);
        MainWindowRenderTests.Settle();
        Assert.Equal(id, viewModel.SelectedProfile?.Id);
    }

    private static void Invoke<T>(MainWindow window, string handler) where T : Control
    {
        typeof(T).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(
            window.GetVisualDescendants().OfType<T>().Single(), [null, new RoutedEventArgs()]);
        MainWindowRenderTests.Settle();
    }

    private static void WaitFor(IAsyncRelayCommand command)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return !command.IsRunning;
        }, TimeSpan.FromSeconds(10)));
    }

    private static void Confirm(List<MessageDialogWindow> dialogs)
    {
        MainWindowRenderTests.Settle();
        var dialog = Assert.Single(dialogs);
        Assert.True(dialog.IsVisible);
        dialog.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        MainWindowRenderTests.Settle();
    }
}
