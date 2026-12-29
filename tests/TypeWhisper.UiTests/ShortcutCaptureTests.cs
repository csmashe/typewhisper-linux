using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class ShortcutCaptureTests(UiSession ui)
{
    [Theory]
    [InlineData("MainHotkey")]
    [InlineData("PromptPalette")]
    [InlineData("TransformSelection")]
    [InlineData("RecentTranscriptions")]
    [InlineData("CopyLastTranscription")]
    [InlineData("ReadLastTranscription")]
    [InlineData("PasteLastTranscription")]
    public async Task ApplyShowsFeedbackInTheEditedRowAndRestoresARejectedShortcut(string shortcut)
    {
        await ui.Session.Dispatch(() =>
        {
            var settings = new SettingsService(Path.Join(UiEnvironment.Root, $"shortcuts-{Guid.NewGuid():N}.json"));
            settings.Load();
            using var hotkey = new HotkeyService();
            using var vm = new ShortcutsSectionViewModel(hotkey, settings);
            var section = new ShortcutsSection { DataContext = vm };
            var window = new Window { Width = 1200, Height = 780, Content = section };
            window.Show();
            try
            {
                MainWindowRenderTests.Settle();
                var field = section.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box) == Loc.Instance["Shortcuts." + shortcut]);
                var row = field.GetVisualAncestors().OfType<Border>().First(border => border.Classes.Contains("section-row"));
                var apply = row.GetVisualDescendants().OfType<Button>()
                    .Single(button => Equals(button.Content, Loc.Instance["Common.Apply"]));
                var original = field.Text;
                var saved = settings.Current;
                Apply("Ctrl+Alt+F1");
                Assert.Equal(saved, settings.Current);
                AssertFeedback(Loc.Instance["Shortcuts.HotkeyReservedBySystem"]);
                Assert.Equal(original, field.Text);
                if (shortcut == "PromptPalette")
                    window.CaptureRenderedFrame()?.Save(
                        Path.Join(UiEnvironment.SnapshotDir, "Shortcut-refused.png"), PngBitmapEncoderOptions.Default);

                Apply("Ctrl+Shift+F9");
                Assert.Equal("Ctrl+Shift+F9", field.Text);
                Assert.Contains("Ctrl+Shift+F9", vm.StatusMessage);
                AssertFeedback(vm.StatusMessage);
                var updated = settings.Current;
                Assert.NotEqual(saved, updated);
                field.Text = "F7";
                MainWindowRenderTests.Settle();
                Assert.DoesNotContain(row.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.IsEffectivelyVisible && text.Text?.Contains("Ctrl+Shift+F9") == true);

                Apply("Ctrl+Alt+F1");
                Assert.Equal(updated, settings.Current);
                Assert.Equal("Ctrl+Shift+F9", field.Text);
                AssertFeedback(Loc.Instance["Shortcuts.HotkeyReservedBySystem"]);
                window.Content = null;
                window.Content = section;
                MainWindowRenderTests.Settle();
                Assert.Equal("Ctrl+Shift+F9", field.Text);
                Assert.Empty(vm.StatusMessage);

                void Apply(string chord)
                {
                    field.Text = chord;
                    apply.BringIntoView();
                    MainWindowRenderTests.Settle();
                    var viewer = apply.FindAncestorOfType<ScrollViewer>()!;
                    var bottom = apply.TranslatePoint(new Point(0, apply.Bounds.Height), viewer)!.Value.Y;
                    viewer.Offset += new Vector(0, bottom - viewer.Viewport.Height + 2);
                    MainWindowRenderTests.Settle();
                    var center = apply.TranslatePoint(new Point(apply.Bounds.Width / 2, apply.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(center, MouseButton.Left);
                    window.MouseUp(center, MouseButton.Left);
                    MainWindowRenderTests.Settle();
                }

                void AssertFeedback(string message)
                {
                    var feedback = Assert.Single(row.GetVisualDescendants().OfType<TextBlock>(),
                        text => text.IsEffectivelyVisible && text.Text == message);
                    var top = feedback.TranslatePoint(default, window)!.Value.Y;
                    Assert.InRange(top, 0, window.ClientSize.Height - feedback.Bounds.Height);
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReusedSectionReleasesSingletonClipboardSubscriptionOnDetach()
    {
        await ui.Session.Dispatch(() =>
        {
            var vm = ui.Services.GetRequiredService<ShortcutsSectionViewModel>();
            var field = typeof(ShortcutsSectionViewModel).GetField("CopyCustomShortcutRequested", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var before = ViewSubscribers();
            var section = new ShortcutsSection { DataContext = vm };
            var window = new Window { Content = section };
            window.Show();
            Assert.Equal(before + 1, ViewSubscribers());
            window.Content = null;
            Assert.Equal(before, ViewSubscribers());
            window.Content = section;
            Assert.Equal(before + 1, ViewSubscribers());
            window.Close();
            Assert.Equal(before, ViewSubscribers());
            return;

            int ViewSubscribers() => ((Delegate?)field.GetValue(vm))?.GetInvocationList().Count(d => d.Target is ShortcutsSection) ?? 0;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("detach")]
    [InlineData("focus")]
    [InlineData("hide")]
    public async Task LeavingCaptureResumesShortcuts(string exit)
    {
        await ui.Session.Dispatch(() =>
        {
            var vm = ui.Services.GetRequiredService<ShortcutsSectionViewModel>();
            var hotkey = ui.Services.GetRequiredService<HotkeyService>();
            var section = new ShortcutsSection { DataContext = vm };
            var other = new Button { Content = "Other" };
            var panel = new StackPanel { Children = { section, other } };
            var window = new Window { Content = panel };
            window.Show();
            section.Focus();
            vm.StartHotkeyCaptureCommand.Execute(null);
            Assert.True(vm.IsCapturingHotkey);
            Assert.True(hotkey.IsSuspended);
            switch (exit)
            {
                case "detach":
                    panel.Children.Remove(section);
                    break;
                case "focus":
                    other.Focus();
                    break;
                case "hide":
                    window.Hide();
                    break;
            }
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsCapturingHotkey);
            Assert.False(hotkey.IsSuspended);
            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LoneTypingKeyShowsModifierHintAndKeepsCapturing()
    {
        await ui.Session.Dispatch(() =>
        {
            var vm = ui.Services.GetRequiredService<ShortcutsSectionViewModel>();
            var hotkey = ui.Services.GetRequiredService<HotkeyService>();
            var before = hotkey.CurrentHotkeyString;
            var section = new ShortcutsSection { DataContext = vm };
            var window = new Window { Width = 800, Height = 400, Content = section };
            window.Show();
            section.Focus();
            vm.StartHotkeyCaptureCommand.Execute(null);

            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            MainWindowRenderTests.Settle();

            var hint = Loc.Instance["Shortcuts.CaptureKeyNeedsModifier"];
            Assert.Equal(hint, vm.StatusMessage);
            var feedback = Assert.Single(section.GetLogicalDescendants().OfType<TextBlock>(),
                text => text.Text == hint && text.IsEffectivelyVisible);
            var top = feedback.TranslatePoint(default, window)!.Value.Y;
            Assert.InRange(top, 0, window.ClientSize.Height - feedback.Bounds.Height);
            Assert.True(vm.IsCapturingHotkey);
            Assert.Equal(before, hotkey.CurrentHotkeyString);

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsCapturingHotkey);
            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SocketStartAndToggleReturnCaptureErrorWithoutRecording()
    {
        var services = ui.Services;
        var hotkey = services.GetRequiredService<HotkeyService>();
        using var server = new ControlSocketServer(services.GetRequiredService<DictationOrchestrator>(), hotkey, null);
        var path = SocketPathResolver.ResolveControlSocketPath();
        try
        {
            hotkey.IsSuspended = true;
            server.Start();
            foreach (var command in new[] { "record.start", "record.toggle" })
            {
                using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await client.ConnectAsync(new UnixDomainSocketEndPoint(path));
                await using var stream = new NetworkStream(client);
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"{{\"v\":1,\"cmd\":\"{command}\"}}\n"));
                using var reader = new StreamReader(stream);
                var response = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                using var json = JsonDocument.Parse(response!);
                Assert.False(json.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("shortcut_capture_active", json.RootElement.GetProperty("error").GetString());
                Assert.False(services.GetRequiredService<DictationOrchestrator>().IsRecording);
            }
        }
        finally
        {
            hotkey.IsSuspended = false;
        }
    }
}
