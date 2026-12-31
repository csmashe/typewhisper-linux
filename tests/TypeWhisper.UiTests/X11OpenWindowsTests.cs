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
                Assert.Superset(all.ToHashSet<WindowBase>(), X11OpenWindows.Visible.ToHashSet());

                separate.Hide();
                Assert.DoesNotContain(separate, X11OpenWindows.Visible);
            }
            finally
            {
                foreach (var window in all.Reverse())
                {
                    window.Close();
                }
            }

            Assert.Empty(X11OpenWindows.Visible.Intersect(all));
        }, CancellationToken.None);
}
