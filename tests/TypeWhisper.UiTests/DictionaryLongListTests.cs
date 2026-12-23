using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>A dictionary of 1,000 entries in the real window: few rows are built, and changes don't move the reader.</summary>
[Collection("ui")]
public sealed class DictionaryLongListTests(UiSession ui)
{
    // The list shows about 300px, so even with rows built ahead of a scroll this is far more than it needs.
    private const int MostRows = 30;

    [Theory]
    [InlineData(800, 600)]
    [InlineData(1280, 731)]
    [InlineData(1920, 2400)]
    public Task OnlyRowsNearTheViewAreBuilt(double width, double height) => Run(width, height, page =>
    {
        page.AssertFewRows("opening the page");
        page.Scroll.BringIntoView();
        MainWindowRenderTests.Settle();
        page.Click(Page.Star(page.VisibleRows()[1]));
        page.AssertFewRows("starring an entry");
        page.ViewModel.SearchText = "e";
        MainWindowRenderTests.Settle();
        Assert.Equal(1000, page.ViewModel.FilteredEntries.Count);
        page.AssertFewRows("searching");
    });

    // At 800px the rows wrap and differ much more in height.
    [Theory]
    [InlineData("switch", 1280)]
    [InlineData("star", 1280)]
    [InlineData("raise priority", 1280)]
    [InlineData("delete", 1280)]
    [InlineData("edit above", 1280)]
    [InlineData("add above", 1280)]
    [InlineData("add below", 1280)]
    [InlineData("switch", 800)]
    [InlineData("star", 800)]
    [InlineData("raise priority", 800)]
    [InlineData("delete", 800)]
    [InlineData("edit above", 800)]
    [InlineData("add above", 800)]
    [InlineData("add below", 800)]
    public Task ChangingAnEntryFarDownTheList_KeepsTheRowsAroundItInPlace(string change, double width) => Run(width, 731, page =>
    {
        page.ScrollTo(page.Scroll.Extent.Height * 0.6);
        // The list's first row is above the window's view, so bringing it into view would move the page.
        var outer = page.Scroll.FindAncestorOfType<ScrollViewer>()!;
        outer.Offset += new Vector(0, page.Scroll.TranslatePoint(default, outer)!.Value.Y + 60);
        MainWindowRenderTests.Settle();
        var pageOffset = outer.Offset;
        var row = page.VisibleRows()[^1];
        var changed = Page.Entry(row);
        var others = page.Rows().Select(other => (Page.Entry(other).Id, Top: page.Top(Page.Entry(other).Id)))
            .Where(other => other.Top < page.Top(changed.Id)).ToList();
        Assert.NotEmpty(others);

        switch (change)
        {
            case "switch":
                page.Click(row.GetVisualDescendants().OfType<ToggleSwitch>().Single());
                Assert.False(Page.Entry(page.Row(changed.Id)!).IsEnabled);
                break;
            case "star":
                page.Click(Page.Star(row));
                Assert.Equal(changed.Id, page.ViewModel.FilteredEntries[0].Id);
                break;
            case "raise priority":
                page.Click(Page.Button(row, "+"));
                Assert.Equal(changed.Id, page.ViewModel.FilteredEntries[0].Id);
                break;
            case "delete":
                page.Click(Page.Button(row, Loc.Instance["Common.Delete"]));
                Assert.Equal(999, page.ViewModel.FilteredEntries.Count);
                break;
            case "edit above":
                page.Dictionary.UpdateEntry(page.Dictionary.Entries.First(entry => entry.Id == "long-0010") with { UsageCount = 9 });
                break;
            default:
                page.Dictionary.AddEntry(new DictionaryEntry
                {
                    Id = "long-added", Original = change == "add above" ? "entry 0000a" : "entry 9999", EntryType = DictionaryEntryType.Term,
                });
                break;
        }

        MainWindowRenderTests.Settle();
        foreach (var (id, top) in others)
        {
            Assert.True(page.Top(id) is { } now && Math.Abs(now - top!.Value) < 1, $"{id} moved from {top} to {page.Top(id)} (empty: out of view).");
        }

        Assert.Equal(pageOffset, outer.Offset);
    });

    [Theory]
    [InlineData(1280)]
    [InlineData(800)]
    public Task Tab_WalksThroughTheEntriesInOrder(double width) => Run(width, 731, page =>
    {
        var star = Page.Star(page.VisibleRows()[0]);
        star.Focus(NavigationMethod.Tab);
        List<string> expected = [.. page.ViewModel.FilteredEntries.Take(12).Select(entry => entry.Id)];
        List<string> forward = [expected[0]];
        while (forward.Count < expected.Count && page.Tab() is { } id)
        {
            if (forward[^1] != id)
            {
                forward.Add(id);
            }
        }

        Assert.Equal(expected, forward);

        List<string> back = [forward[^1]];
        while (back.Count < expected.Count && page.Tab(RawInputModifiers.Shift) is { } id)
        {
            if (back[^1] != id)
            {
                back.Add(id);
            }
        }

        Assert.Equal(Enumerable.Reverse(expected), back);
    });

    [Fact]
    public Task ScrollingAFocusedEntryOutOfView_KeepsTheFocusOnIt() => Run(1280, 731, page =>
    {
        var star = Page.Star(page.VisibleRows()[1]);
        var id = Page.Entry(page.VisibleRows()[1]).Id;
        star.Focus();
        page.ScrollTo(20000);
        page.ScrollTo(0);
        Assert.Same(star, page.Window.FocusManager.GetFocusedElement());
        Assert.Equal(id, page.FocusedEntry);
        Assert.Same(star, Page.Star(page.Row(id)!));

        // Tab goes on from there, not from the rows in view.
        page.ScrollTo(20000);
        Assert.Equal(id, page.Tab());
        string? next;
        do
        {
            next = page.Tab();
        } while (next == id);

        Assert.Equal(page.ViewModel.FilteredEntries[2].Id, next);

        // Scrolled away again and focus moved on: the list can still be entered from below.
        page.ScrollTo(20000);
        page.Window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == Loc.Instance["History.Original"])
            .Focus(NavigationMethod.Tab);
        MainWindowRenderTests.Settle();
        Assert.NotNull(page.Tab(RawInputModifiers.Shift));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SwitchingWindows_KeepsTheFocusOnAnEntryScrolledOutOfView(bool otherHasFocus) => Run(1280, 731, page =>
    {
        var star = Page.Star(page.VisibleRows()[1]);
        star.Focus();
        page.ScrollTo(20000);
        page.SwitchWindows(() => Assert.False(star.IsFocused), otherHasFocus);
        Assert.Same(star, page.Window.FocusManager.GetFocusedElement());
        page.ScrollTo(0);
        Assert.Same(star, Page.Star(page.VisibleRows()[1]));
    });

    [Theory]
    [InlineData("delete")]
    [InlineData("search")]
    public Task RefillingTheListWithTheWindowInactive_LetsGoOfTheFocusedRow(string change) => Run(1280, 731, page =>
    {
        var row = page.VisibleRows()[1];
        var id = Page.Entry(row).Id;
        Page.Star(row).Focus();
        page.ScrollTo(20000);
        page.SwitchWindows(() =>
        {
            if (change == "delete")
            {
                page.Dictionary.DeleteEntry(id);
            }
            else
            {
                page.ViewModel.SearchText = "e";
            }

            MainWindowRenderTests.Settle();
        });
        Assert.Null(KeyboardNavigation.GetTabOnceActiveElement(page.Scroll.FindDescendantOfType<ItemsControl>()!));
    });

    private static IEnumerable<DictionaryEntry> Entries(int count) => Enumerable.Range(0, count).Select(i => new DictionaryEntry
    {
        Id = $"long-{i:0000}",
        Original = $"entry {i:0000}",
        // Every third row is a correction that wraps, so rows differ in height; one is taller than the list.
        EntryType = i % 3 == 0 ? DictionaryEntryType.Correction : DictionaryEntryType.Term,
        Replacement = i % 3 == 0 ? string.Join(" ", Enumerable.Repeat("a replacement that wraps", i == 3 ? 80 : 1 + i % 7)) : null,
    });

    private Task Run(double width, double height, Action<Page> test) => ui.Session.Dispatch(() =>
    {
        var dictionary = ui.Services.GetRequiredService<IDictionaryService>();
        var main = ui.Services.GetRequiredService<MainWindowViewModel>();
        var previous = dictionary.Entries.ToList();
        dictionary.DeleteEntries(previous.Select(entry => entry.Id));
        dictionary.AddEntries(Entries(1000));
        var window = new MainWindow(main) { Width = width, Height = height };
        var nav = main.NavItems.First(item => item.Content is DictionarySectionViewModel);
        var viewModel = (DictionarySectionViewModel)nav.Content!;
        window.Show();
        try
        {
            main.SelectedItem = nav;
            MainWindowRenderTests.Settle();
            var page = new Page(window, viewModel, dictionary);
            test(page);
        }
        finally
        {
            window.Close();
            viewModel.SearchText = "";
            dictionary.DeleteEntries(dictionary.Entries.Select(entry => entry.Id));
            dictionary.AddEntries(previous);
            MainWindowRenderTests.Settle();
        }
    }, CancellationToken.None);

    private sealed class Page(MainWindow window, DictionarySectionViewModel viewModel, IDictionaryService dictionary)
    {
        public MainWindow Window => window;
        public DictionarySectionViewModel ViewModel => viewModel;
        public IDictionaryService Dictionary => dictionary;
        public ScrollViewer Scroll { get; } = window.GetVisualDescendants().OfType<Border>()
            .First(border => border.Classes.Contains("entry-card")).FindAncestorOfType<ScrollViewer>()!;

        public string? FocusedEntry => ((window.FocusManager.GetFocusedElement() as Control)?.DataContext as DictionaryEntry)?.Id;

        public List<Border> Rows() => [.. window.GetVisualDescendants().OfType<Border>()
            .Where(border => border.Classes.Contains("entry-card") && border.IsEffectivelyVisible)];

        public List<Border> VisibleRows() => [.. Rows()
            .Where(row => row.TranslatePoint(default, Scroll) is { Y: > -1 } at && at.Y + row.Bounds.Height <= Scroll.Viewport.Height + 1)
            .OrderBy(row => row.TranslatePoint(default, Scroll)!.Value.Y)];

        public static DictionaryEntry Entry(Border row) => (DictionaryEntry)row.DataContext!;

        public Border? Row(string id) => Rows().FirstOrDefault(row => Entry(row).Id == id);

        public double? Top(string id) => Row(id)?.TranslatePoint(default, Scroll)?.Y;

        public static Button Star(Border row) => Button(row, "☆");

        public static Button Button(Border row, string content) =>
            row.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, content));

        public void ScrollTo(double offset)
        {
            Scroll.Offset = new Vector(0, offset);
            MainWindowRenderTests.Settle();
        }

        /// <summary>Presses Tab and returns the id of the entry that then has the focus.</summary>
        public string? Tab(RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPressQwerty(PhysicalKey.Tab, modifiers);
            MainWindowRenderTests.Settle();
            return FocusedEntry;
        }

        /// <summary>Activates another window, runs <paramref name="whileInactive"/> and comes back.</summary>
        public void SwitchWindows(Action whileInactive, bool otherHasFocus = false)
        {
            var box = new TextBox();
            var other = new Window { Content = box };
            if (otherHasFocus)
            {
                other.Opened += (_, _) => box.Focus();
            }

            other.Show();
            try
            {
                MainWindowRenderTests.Settle();
                Assert.Equal(otherHasFocus, box.IsFocused);
                whileInactive();
            }
            finally
            {
                other.Close();
            }

            window.Activate();
            MainWindowRenderTests.Settle();
        }

        private Point PointIn(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

        public void Click(Control control)
        {
            var point = PointIn(control);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            MainWindowRenderTests.Settle();
        }

        public void AssertFewRows(string after)
        {
            var rows = Rows().Count;
            Assert.True(rows is > 0 and <= MostRows, $"After {after}, {rows} rows are built for {viewModel.FilteredEntries.Count} entries; at most {MostRows} fit near the view.");
        }
    }
}
