using Avalonia.Controls;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Views;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class X11OpenWindowsTests(UiSession ui)
{
    // The unmapping itself and separate popup windows need an X server.
    [Fact]
    public async Task EveryVisibleWindow_IsListed() =>
        await ui.Session.Dispatch(() =>
        {
            var main = new Window();
            var separate = new Window();
            var dialog = new MessageDialogWindow();
            Window[] all = [main, separate, dialog];
            try
            {
                main.Show();
                separate.Show();
                _ = dialog.ShowDialog(main);
                Assert.Superset(all.ToHashSet<WindowBase>(), Visible());

                separate.Hide();
                Assert.DoesNotContain(separate, Visible());
            }
            finally
            {
                foreach (var window in all.Reverse())
                {
                    window.Close();
                }
            }

            Assert.Empty(Visible().Intersect(all));
        }, CancellationToken.None);

    [Fact]
    public async Task WindowThatNeverGetsTheFocus_IsUnmappedLater() =>
        await ui.Session.Dispatch(() =>
        {
            var main = new Window();
            var overlay = new Window { ShowActivated = false };
            try
            {
                overlay.Show();
                main.Show();

                var first = ToUnmap(TimeSpan.Zero);
                Assert.Contains(main, first);
                Assert.DoesNotContain(overlay, first);
                Assert.Contains(overlay, Visible());
            }
            finally
            {
                main.Close();
                overlay.Close();
            }
        }, CancellationToken.None);

    private static HashSet<WindowBase> Visible() => ToUnmap(TimeSpan.FromSeconds(1));

    // Not on the UI thread, as at a logout.
    private static HashSet<WindowBase> ToUnmap(TimeSpan elapsed) =>
        Task.Run(() => X11OpenWindows.ToUnmap(elapsed).Select(entry => entry.Key).ToHashSet())
            .GetAwaiter().GetResult();
}
