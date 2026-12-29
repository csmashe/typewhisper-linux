using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TypeWhisper.Linux.Controls;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class DropDownWheelTests(UiSession ui)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClosedDropDown_WheelScrollsThePageAndKeepsTheValue(bool searchable, bool focused) =>
        await WithPage(searchable, (window, page, combo) =>
        {
            if (focused)
            {
                Click(window, combo);
                Assert.True(combo.IsDropDownOpen);
                Press(window, Key.Escape, PhysicalKey.Escape);
                Assert.False(combo.IsDropDownOpen);
                Assert.True(combo.IsFocused);
            }

            Wheel(window, combo, -1);
            Assert.Equal(10, combo.SelectedIndex);
            var scrolled = page.Offset.Y;
            Assert.True(scrolled > 0, "The page did not scroll down.");

            Wheel(window, combo, 1);
            Assert.Equal(10, combo.SelectedIndex);
            Assert.True(page.Offset.Y < scrolled, "The page did not scroll up.");
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDropDown_WheelScrollsTheListOnly(bool searchable) =>
        await WithPage(searchable, (window, page, combo) =>
        {
            Click(window, combo);
            var item = OpenItems(combo).First();
            var list = item.FindAncestorOfType<ScrollViewer>()!;
            var before = list.Offset.Y;

            Wheel(window, list, -1);

            Assert.True(list.Offset.Y > before, "The list did not scroll.");
            Assert.True(combo.IsDropDownOpen);
            Assert.Equal(10, combo.SelectedIndex);
            Assert.Equal(0, page.Offset.Y);

            if (combo is not SearchableComboBox { SearchBox: { } search })
                return;
            Wheel(window, search, -1);
            Assert.Equal(10, combo.SelectedIndex);
            Assert.Equal(0, page.Offset.Y);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosedDropDown_ArrowKeysStillChangeTheValue(bool searchable) =>
        await WithPage(searchable, (window, _, combo) =>
        {
            combo.Focus();
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Equal(11, combo.SelectedIndex);
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Equal(10, combo.SelectedIndex);
        });

    private async Task WithPage(bool searchable, Action<Window, ScrollViewer, ComboBox> test) =>
        await ui.Session.Dispatch(() =>
        {
            var combo = searchable ? new SearchableComboBox() : new ComboBox();
            combo.Width = 200;
            combo.MaxDropDownHeight = 200;
            combo.ItemsSource = Enumerable.Range(0, 40).Select(i => $"Choice {i}").ToList();
            combo.SelectedIndex = 10;
            var page = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Children = { new Border { Height = 100 }, combo, new Border { Height = 2000 } },
                },
            };
            var window = new Window { Width = 400, Height = 600, Content = page };
            window.Show();
            try
            {
                Settle();
                test(window, page, combo);
            }
            finally
            {
                window.Close();
                Settle();
            }
        }, CancellationToken.None);

    private static IEnumerable<ListBoxItem> OpenItems(ComboBox combo) =>
        combo is SearchableComboBox searchable
            ? searchable.GetLogicalListItems()
            : combo.GetRealizedContainers().OfType<ComboBoxItem>();

    private static void Click(Window window, Control target)
    {
        var point = Center(window, target);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle();
    }

    private static void Wheel(Window window, Control target, double delta)
    {
        window.MouseWheel(Center(window, target), new Vector(0, delta));
        Settle();
    }

    private static Point Center(Window window, Control target) =>
        target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        Settle();
    }

    private static void Settle()
    {
        for (var i = 0; i < 3; i++)
            Dispatcher.UIThread.RunJobs();
    }
}
