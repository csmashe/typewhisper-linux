using System.Collections.Specialized;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>Types into the History search box in the real window: the results wait for a pause and always match the last text.</summary>
[Collection("ui")]
public sealed class HistorySearchTypingTests(UiSession ui)
{
    private const string Word = "project";

    [Fact]
    public Task TypingAWord_DoesNotRebuildTheResultsForEveryKey() => Run(async page =>
    {
        var rebuilds = 0;
        page.ViewModel.Groups.CollectionChanged += Count;
        try
        {
            page.Type(Word);
            Assert.Equal(Word, page.SearchBox.Text);
            await page.WaitForResults("match-1", "match-2");
            Assert.Equal(Word, page.ViewModel.SearchQuery);
        }
        finally
        {
            page.ViewModel.Groups.CollectionChanged -= Count;
        }

        // Once for the pause; a stalled test machine can add a pause, but never one for each key.
        Assert.True(rebuilds < Word.Length, $"{Word.Length} keys rebuilt the results {rebuilds} times.");
        return;

        void Count(object? sender, NotifyCollectionChangedEventArgs e) =>
            rebuilds += e.Action == NotifyCollectionChangedAction.Reset ? 1 : 0;
    });

    [Fact]
    public Task CollapsedEntries_DoNotBuildTheirHiddenDetails() => Run(page =>
    {
        // Only an entry's details hold a text box, for editing the transcript.
        var cards = page.Cards();
        Assert.NotEmpty(cards);
        Assert.Equal(0, cards.Sum(card => card.GetVisualDescendants().OfType<TextBox>().Count()));

        var opened = cards[0];
        var row = (HistoryRecordRow)opened.DataContext!;
        row.IsExpanded = true;
        row.StartEditCommand.Execute(null);
        MainWindowRenderTests.Settle();

        Assert.Equal(row.Record.FinalText, Assert.Single(opened.GetVisualDescendants().OfType<TextBox>(), box => box.IsEffectivelyVisible).Text);
        return Task.CompletedTask;
    });

    [Fact]
    public Task EntriesChangedWhileASearchIsPending_ShowInItsResults() => Run(async page =>
    {
        page.Type(Word);
        page.History.AddRecord(Record("match-3", "another project"));
        page.History.UpdateRecord("other", "now a project too");
        page.History.UpdateRecord("match-1", "no longer matching");
        page.History.DeleteRecord("match-2");

        await page.WaitForResults("match-3", "other");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClickingAnEntryWhileASearchIsPending_StillOpensIt(bool holdPastTheDelay) => Run(async page =>
    {
        page.Type(Word);
        var row = page.Row("match-2");
        var point = page.PointIn(page.Toggle(row));

        page.Window.MouseDown(point, MouseButton.Left);
        MainWindowRenderTests.Settle();
        if (holdPastTheDelay)
        {
            await page.WaitForSearchTimer();
        }

        page.Window.MouseUp(point, MouseButton.Left);

        await page.WaitForResults("match-1", "match-2");
        Assert.Equal(Word, page.ViewModel.SearchQuery);
        Assert.True(row.IsExpanded, "The click was lost.");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SelectAllShown_WithFocusInTheTimelineWhileASearchIsPending_SelectsOnlyTheMatches(bool byScreenReader) => Run(page =>
    {
        page.ViewModel.IsSelecting = true;
        MainWindowRenderTests.Settle();
        page.Type(Word);
        page.Toggle(page.Row("match-2")).Focus();
        var selectAll = page.Window.GetVisualDescendants().OfType<Button>()
            .Single(button => ReferenceEquals(button.Command, page.ViewModel.SelectAllShownCommand));
        if (byScreenReader)
        {
            Invoke(selectAll);
        }
        else
        {
            page.Click(selectAll);
        }

        Assert.Equal(["match-1", "match-2"], page.ViewModel.SnapshotSelectedIds());
        return Task.CompletedTask;
    });

    [Fact]
    public Task Export_WithFocusInTheTimelineWhileASearchIsPending_AppliesTheSearch() => Run(page =>
    {
        page.Type(Word);
        page.Toggle(page.Row("match-2")).Focus();
        var opened = new List<Window>();
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => opened.Add(window));
        try
        {
            Invoke(page.Window.GetVisualDescendants().OfType<Button>()
                .First(button => button.IsEffectivelyVisible && Equals(button.Content, Loc.Instance["Common.Export"])));

            Assert.Equal(Word, page.ViewModel.SearchQuery);
        }
        finally
        {
            MainWindowRenderTests.Settle();
            opened.ForEach(window => window.Close());
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task EditingAnEntryWhileASearchIsPending_KeepsTheEditorUntilItIsLeft() => Run(async page =>
    {
        var row = page.Row("match-1");
        row.IsExpanded = true;
        row.StartEditCommand.Execute(null);
        MainWindowRenderTests.Settle();
        page.Type(Word);
        page.Click(page.Card(row).GetVisualDescendants().OfType<TextBox>().Single(box => box.IsEffectivelyVisible));

        page.Type("a");
        await page.WaitForSearchTimer();
        page.Type("b");

        Assert.Contains("ab", row.EditText);

        page.Toggle(page.Row("match-2")).Focus();
        await page.WaitForResults("match-1", "match-2");
        Assert.Equal(Word, page.ViewModel.SearchQuery);
    });

    [Fact]
    public Task UsingTheEditorsMenuWhileASearchIsPending_KeepsTheEditor() => Run(async page =>
    {
        var row = page.Row("match-1");
        row.IsExpanded = true;
        row.StartEditCommand.Execute(null);
        MainWindowRenderTests.Settle();
        page.Type(Word);
        var editor = page.Card(row).GetVisualDescendants().OfType<TextBox>().Single(box => box.IsEffectivelyVisible);
        page.Click(editor);

        page.Click(editor, MouseButton.Right);
        MainWindowRenderTests.Settle();
        Assert.True(editor.ContextFlyout!.IsOpen);
        await page.WaitForSearchTimer();
        Assert.True(editor.ContextFlyout.IsOpen, "The menu closed.");

        page.Press(PhysicalKey.Escape);
        await page.WaitForSearchTimer();
        page.Type("typed after the menu");
        Assert.Contains("typed after the menu", row.EditText);

        page.Toggle(page.Row("match-2")).Focus();
        await page.WaitForResults("match-1", "match-2");
        Assert.Equal(Word, page.ViewModel.SearchQuery);
    });

    [Theory]
    [InlineData("save")]
    [InlineData("save by keyboard")]
    [InlineData("cancel")]
    [InlineData("delete")]
    [InlineData("leave the page")]
    public Task EndingAnEditWhileASearchIsPending_AppliesTheSearch(string ending) => Run(async page =>
    {
        var row = page.Row("match-1");
        row.IsExpanded = true;
        row.StartEditCommand.Execute(null);
        MainWindowRenderTests.Settle();
        var card = page.Card(row);
        page.Type(Word);
        card.GetVisualDescendants().OfType<TextBox>().Single(box => box.IsEffectivelyVisible).Focus();
        await page.WaitForSearchTimer();
        Assert.Equal("", page.ViewModel.SearchQuery);

        switch (ending)
        {
            case "save":
                page.Click(card.GetVisualDescendants().OfType<Button>().Single(button => ReferenceEquals(button.Command, row.SaveEditCommand)));
                break;
            case "save by keyboard":
                page.Type("edited ");
                page.Press(PhysicalKey.Tab);
                await page.WaitForSearchTimer();
                page.Press(PhysicalKey.Enter);
                Assert.Contains("edited ", page.History.Records.Single(record => record.Id == "match-1").FinalText);
                break;
            case "cancel":
                page.Click(card.GetVisualDescendants().OfType<Button>().Single(button => ReferenceEquals(button.Command, row.CancelEditCommand)));
                break;
            case "delete":
                page.History.DeleteRecord(row.Record.Id);
                break;
            default:
                page.Main.Navigate<DashboardSectionViewModel>();
                MainWindowRenderTests.Settle();
                page.Main.Navigate<HistorySectionViewModel>();
                MainWindowRenderTests.Settle();
                break;
        }

        await page.WaitForResults(ending == "delete" ? ["match-2"] : ["match-1", "match-2"]);
        Assert.Equal(Word, page.ViewModel.SearchQuery);
        Assert.Equal(Word, page.SearchBox.Text);
    });

    [Fact]
    public Task ClearingTheBox_ShowsEveryEntryWithoutWaiting() => Run(async page =>
    {
        page.Type(Word);
        await page.WaitForResults("match-1", "match-2");

        page.SearchBox.Clear();
        MainWindowRenderTests.Settle();

        Assert.Equal("", page.ViewModel.SearchQuery);
        Assert.Equal(["match-1", "match-2", "other"], page.ShownIds());
    });

    [Fact]
    public Task LeavingTheBoxOrThePage_AppliesAPendingSearch() => Run(page =>
    {
        page.Type(Word);
        page.Window.GetVisualDescendants().OfType<Button>()
            .First(button => button is { IsEffectivelyVisible: true, Focusable: true }).Focus();
        Assert.Equal(Word, page.ViewModel.SearchQuery);

        page.SearchBox.Focus();
        page.Type("ion");
        page.Main.Navigate<DashboardSectionViewModel>();
        MainWindowRenderTests.Settle();
        Assert.Equal(Word + "ion", page.ViewModel.SearchQuery);

        page.Main.Navigate<HistorySectionViewModel>();
        MainWindowRenderTests.Settle();
        Assert.Equal(Word + "ion", page.SearchBox.Text);
        Assert.Empty(page.ShownIds());
        return Task.CompletedTask;
    });

    private Task<bool> Run(Func<Page, Task> act) => ui.Session.Dispatch(async () =>
    {
        var history = ui.Services.GetRequiredService<IHistoryService>();
        history.ClearAll();
        history.AddRecord(Record("other", "weather report", minutesAgo: 3));
        history.AddRecord(Record("match-2", "older project", minutesAgo: 2));
        history.AddRecord(Record("match-1", "newer project", minutesAgo: 1));
        var main = ui.Services.GetRequiredService<MainWindowViewModel>();
        var viewModel = ui.Services.GetRequiredService<HistorySectionViewModel>();
        var window = new MainWindow(main) { Width = 1200, Height = 780 };
        window.Show();
        try
        {
            main.Navigate<HistorySectionViewModel>();
            MainWindowRenderTests.Settle();
            var page = new Page(window, main, viewModel, history);
            page.SearchBox.Focus();
            await act(page);
            return true;
        }
        finally
        {
            window.Close();
            viewModel.SearchQuery = "";
            viewModel.IsSelecting = false;
            history.ClearAll();
            main.Navigate<DashboardSectionViewModel>();
            MainWindowRenderTests.Settle();
        }
    }, CancellationToken.None);

    /// <summary>Presses a button as a screen reader does: unlike a click, the focus stays where it is.</summary>
    private static void Invoke(Button button) =>
        ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(button)).Invoke();

    private static TranscriptionRecord Record(string id, string text, int minutesAgo = 0) => new()
    {
        Id = id,
        Timestamp = DateTime.UtcNow.AddMinutes(-minutesAgo),
        RawText = "as heard",
        FinalText = text,
    };

    private sealed record Page(MainWindow Window, MainWindowViewModel Main, HistorySectionViewModel ViewModel, IHistoryService History)
    {
        internal TextBox SearchBox => Window.GetVisualDescendants().OfType<HistorySection>().Single()
            .GetVisualDescendants().OfType<TextBox>().First();

        internal void Type(string text)
        {
            foreach (var key in text)
            {
                Window.KeyTextInput(key.ToString());
            }
        }

        internal List<Border> Cards() => Window.GetVisualDescendants().OfType<Border>()
            .Where(border => border.Classes.Contains("timeline-card")).ToList();

        internal HistoryRecordRow Row(string id) =>
            ViewModel.Groups.SelectMany(group => group.Entries).Single(row => row.Record.Id == id);

        internal Border Card(HistoryRecordRow row) => Cards().Single(card => ReferenceEquals(card.DataContext, row));

        internal Button Toggle(HistoryRecordRow row) => Card(row).GetVisualDescendants().OfType<Button>()
            .Single(button => button.Classes.Contains("card-toggle"));

        internal Point PointIn(Control control) =>
            control.TranslatePoint(new Point(20, control.Bounds.Height / 2), Window)!.Value;

        internal void Press(PhysicalKey key)
        {
            Window.KeyPressQwerty(key, RawInputModifiers.None);
            Window.KeyReleaseQwerty(key, RawInputModifiers.None);
        }

        internal void Click(Control control, MouseButton button = MouseButton.Left)
        {
            var point = PointIn(control);
            Window.MouseDown(point, button);
            Window.MouseUp(point, button);
        }

        internal IEnumerable<string> ShownIds() => Cards()
            .Where(card => card.IsEffectivelyVisible)
            .Select(card => ((HistoryRecordRow)card.DataContext!).Record.Id);

        /// <summary>Waits until the page's search timer has run and decided whether to apply the search.</summary>
        internal async Task WaitForSearchTimer()
        {
            var section = Window.GetVisualDescendants().OfType<HistorySection>().Single();
            var timer = (DispatcherTimer)typeof(HistorySection)
                .GetField("_searchDelay", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(section)!;
            var ran = new TaskCompletionSource();
            timer.Tick += OnTick;
            try
            {
                await ran.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                timer.Tick -= OnTick;
            }

            MainWindowRenderTests.Settle();
            return;

            void OnTick(object? sender, EventArgs e) => ran.TrySetResult();
        }

        internal async Task WaitForResults(params string[] ids)
        {
            var waited = Stopwatch.StartNew();
            while (!ShownIds().SequenceEqual(ids) && waited.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(20);
                MainWindowRenderTests.Settle();
            }

            Assert.Equal(ids, ShownIds());
        }
    }
}
