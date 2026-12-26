using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.Views;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class WelcomeWizardTests(UiSession ui)
{
    [Fact]
    public async Task OpensOnFirstStep()
    {
        await ui.Session.Dispatch(() =>
        {
            var vm = ui.Services.GetRequiredService<WelcomeWizardViewModel>();
            var wizard = ui.Services.GetRequiredService<WelcomeWizard>();
            wizard.DataContext = vm;
            wizard.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                wizard.UpdateLayout();

                var steps = wizard.GetVisualDescendants().OfType<TabControl>().Single();
                Assert.Equal(0, vm.StepIndex);
                Assert.Equal(0, steps.SelectedIndex);
                Assert.NotNull(steps.SelectedContent);
                Assert.True(vm.IsFirstStep);
                Assert.All(steps.Items.OfType<TabItem>(), tab => Assert.False(tab.IsEffectivelyVisible));

                vm.StepIndex = 1;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, steps.SelectedIndex);
                Assert.Same(((TabItem)steps.Items[1]!).Content, steps.SelectedContent);
            }
            finally
            {
                wizard.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StuckAudioStartup_IsReported_AndMicrophonesAppearOnceItFinishes()
    {
        using var stuck = new ManualResetEventSlim();
        using var recovered = new ManualResetEventSlim();
        var portAudio = new PortAudioLifetime(stuck.Wait, static () => { }, TimeSpan.FromMilliseconds(200));
        AudioInputDevice[] mics = [new(0, "Default Mic", 1, true, "Default Mic|1")];
        using var audio = new AudioRecordingService(
            () => AudioRecordingService.GetInputDevices(portAudio, () => mics),
            static _ => { },
            static () => 0,
            static () => { },
            portAudio: portAudio
        );
        try
        {
            await ui.Session.Dispatch(() =>
            {
                var vm = ActivatorUtilities.CreateInstance<WelcomeWizardViewModel>(ui.Services, audio);
                Assert.Empty(vm.Mics);
                Assert.Equal(Loc.Instance[SoundServiceNotRespondingException.MessageKey], vm.MicTestStatus);

                audio.InputDevicesRecovered += recovered.Set;
                stuck.Set();
                Assert.True(recovered.Wait(TimeSpan.FromSeconds(10)));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(mics, vm.Mics);
                Assert.Equal("Default Mic", vm.SelectedMic?.Name);
                Assert.Equal(Loc.Instance["Wizard.MicTestIdle"], vm.MicTestStatus);

                // Stuck later, with the devices renumbered by the time it answers.
                recovered.Reset();
                stuck.Reset();
                audio.FollowSystemDefault = true;
                vm.ToggleMicTestCommand.Execute(null);
                Assert.Equal(Loc.Instance["Wizard.MicTestStartFailed"], vm.MicTestStatus);
                mics =
                [
                    new AudioInputDevice(0, "New Mic", 1, true, "New Mic|1"),
                    new AudioInputDevice(1, "Default Mic", 1, false, "Default Mic|1"),
                ];
                stuck.Set();
                Assert.True(recovered.Wait(TimeSpan.FromSeconds(10)));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(mics[1], vm.SelectedMic);
                Assert.Equal(Loc.Instance["Wizard.MicTestIdle"], vm.MicTestStatus);
                vm.Cleanup();
            }, CancellationToken.None);
        }
        finally
        {
            stuck.Set();
        }
    }
}
