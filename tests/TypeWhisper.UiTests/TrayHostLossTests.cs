using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>
///     Simulate host and session transitions without accessing a session bus or desktop.
/// </summary>
[Collection("ui")]
[SupportedOSPlatform("linux")]
public sealed class TrayHostLossTests(UiSession ui)
{
    [Fact]
    public async Task WithoutGdbusStartupAndCloseUseFreshManagedHostChecks()
    {
        await ui.Session.Dispatch(() =>
        {
            var replies = new Queue<bool>([true, false, true]);
            var deadlines = new List<CancellationToken>();
            using var tray = new TrayIconService(new TrayHostRunner { GdbusMissing = true }, token =>
            {
                deadlines.Add(token);
                return Task.FromResult(replies.Dequeue());
            });
            tray.Initialize();
            Assert.True(tray.IsTrayAvailable);
            Assert.False(tray.RecheckAvailability());
            Assert.True(tray.RecheckAvailability());
            Assert.Empty(replies);
            Assert.All(deadlines, deadline => Assert.True(deadline.CanBeCanceled));
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HiddenWindowRecoversOnlyAfterAnUninterruptedUnlockedAbsence(bool useHide)
    {
        await ui.Session.Dispatch(() =>
        {
            var runner = new TrayHostRunner { HostRegistered = true };
            using var tray = new TrayIconService(runner, _ => Task.FromResult(true));
            tray.Initialize();
            var session = new HeadlessSessionActivityMonitor();
            var window = new Window();
            window.Show();
            var waits = new List<TaskCompletionSource<bool>>();
            var closing = new TaskCompletionSource();
            App.WatchTrayWindow(window, tray, session, useHide, () => closing.Task.IsCompleted, _ =>
            {
                var wait = new TaskCompletionSource<bool>();
                waits.Add(wait);
                return wait.Task;
            });
            try
            {
                Hide();
                Host(false);
                Assert.Single(waits);
                Host(true);
                waits[0].SetResult(false);
                AssertHidden();

                Host(false);
                session.SetInputAllowed(false);
                Dispatcher.UIThread.RunJobs();
                waits[1].SetResult(false);
                AssertHidden();
                session.SetInputAllowed(true);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, waits.Count);
                waits[2].SetResult(false);
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.IsVisible);
                Assert.True(window.ShowInTaskbar);
                if (!useHide)
                    Assert.Equal(WindowState.Minimized, window.WindowState);

                Host(true);
                Assert.True(window.IsVisible);
                Assert.True(window.ShowInTaskbar);
                Hide();
                Host(false);
                closing.SetResult();
                waits[3].SetResult(false);
                AssertHidden();
            }
            finally
            {
                window.Close();
            }

            return;

            void Host(bool registered)
            {
                runner.HostRegistered = registered;
                tray.RecheckAvailability();
                Dispatcher.UIThread.RunJobs();
            }

            void Hide()
            {
                if (useHide)
                    window.Hide();
                else
                {
                    window.WindowState = WindowState.Minimized;
                    window.ShowInTaskbar = false;
                }
            }

            void AssertHidden()
            {
                Dispatcher.UIThread.RunJobs();
                Assert.False(useHide ? window.IsVisible : window.ShowInTaskbar);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ManualReopenCancelsTheOldGracePeriodEvenIfTheWindowIsHiddenAgain()
    {
        await ui.Session.Dispatch(() =>
        {
            using var tray = new TrayIconService(new TrayHostRunner(), _ => Task.FromResult(true));
            tray.Initialize();
            var window = new Window();
            window.Show();
            var waits = new List<TaskCompletionSource<bool>>();
            App.WatchTrayWindow(window, tray, new HeadlessSessionActivityMonitor(), true, () => false, _ =>
            {
                var wait = new TaskCompletionSource<bool>();
                waits.Add(wait);
                return wait.Task;
            });
            try
            {
                window.Hide();
                window.Show();
                window.Hide();
                Assert.Equal(2, waits.Count);
                waits[0].SetResult(false);
                Dispatcher.UIThread.RunJobs();
                Assert.False(window.IsVisible);
                waits[1].SetResult(false);
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.IsVisible);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LateBackgroundProbeCannotOverwriteTheNewerCloseTimeResult()
    {
        await ui.Session.Dispatch(async () =>
        {
            var runner = new TrayHostRunner();
            using var tray = new TrayIconService(runner, _ => Task.FromResult(true));
            tray.Initialize();
            using var stop = new CancellationTokenSource();
            var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var watching = tray.MonitorHostAsync(_ => delayed.Task, StopAfterProbe(stop), stop.Token);

            runner.HostRegistered = true;
            Assert.True(tray.RecheckAvailability());
            delayed.SetResult(false);
            await watching.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            Assert.True(tray.IsTrayAvailable);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LateHostUpdatesTheOpenGeneralPageWithoutChangingThePreference()
    {
        await ui.Session.Dispatch(() =>
        {
            using var tray = new TrayIconService(new TrayHostRunner(), _ => Task.FromResult(true));
            tray.Initialize();
            var vm = ActivatorUtilities.CreateInstance<GeneralSectionViewModel>(ui.Services, tray);
            var preference = vm.CloseToTray;
            var window = new Window { Content = new GeneralSection { DataContext = vm } };
            window.Show();
            try
            {
                MainWindowRenderTests.Settle();
                var toggle = window.GetVisualDescendants().OfType<ToggleSwitch>().Single(control =>
                    Avalonia.Automation.AutomationProperties.GetName(control) == Loc.Instance["General.CloseToTray"]);
                Assert.False(toggle.IsEnabled);
                using var stop = new CancellationTokenSource();
                var watching = tray.MonitorHostAsync(_ => Task.FromResult(true), StopAfterProbe(stop), stop.Token);
                Assert.True(watching.IsCompletedSuccessfully);
                Dispatcher.UIThread.RunJobs();
                Assert.True(toggle.IsEnabled);
                Assert.False(vm.IsTrayUnavailable);
                Assert.Equal(preference, vm.CloseToTray);
                tray.RecheckAvailability();
                Dispatcher.UIThread.RunJobs();
                Assert.False(toggle.IsEnabled);
                Assert.True(vm.IsTrayUnavailable);
                Assert.Equal(preference, vm.CloseToTray);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RecheckReportsHostLossAndRecovery()
    {
        await ui.Session.Dispatch(() =>
        {
            var runner = new TrayHostRunner { HostRegistered = true };
            using var tray = new TrayIconService(runner, _ => Task.FromResult(true));
            var changes = 0;
            tray.AvailabilityChanged += (_, _) => changes++;

            tray.Initialize();
            Assert.True(tray.IsTrayAvailable);

            runner.HostRegistered = false;
            Assert.False(tray.RecheckAvailability());
            Assert.False(tray.IsTrayAvailable);
            Assert.Equal(1, changes);

            runner.HostRegistered = true;
            Assert.True(tray.RecheckAvailability());
            Assert.True(tray.IsTrayAvailable);
            Assert.Equal(2, changes);
        }, CancellationToken.None);
    }

    private static Func<CancellationToken, Task> StopAfterProbe(CancellationTokenSource stop) => _ =>
    {
        stop.Cancel();
        return Task.CompletedTask;
    };

    private sealed class TrayHostRunner : HeadlessProcessRunner
    {
        public bool HostRegistered { get; set; }
        public bool GdbusMissing { get; init; }

        public override Task<ProcessRunResult> RunAsync(
            string fileName,
            IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string>? environment = null,
            string? standardInput = null,
            TimeSpan? timeout = null,
            bool detachAfterExit = false,
            CancellationToken ct = default
        )
        {
            if (fileName == "gdbus" && GdbusMissing)
                return Task.FromResult(ProcessRunResult.NotStarted("gdbus not found"));

            return fileName == "gdbus"
                ? Task.FromResult(
                    new ProcessRunResult(true, false, 0, HostRegistered ? "(<true>,)\n" : "(<false>,)\n", "")
                )
                : base.RunAsync(fileName, args, environment, standardInput, timeout, detachAfterExit, ct);
        }
    }
}
