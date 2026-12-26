using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.ViewModels.Sections;

namespace TypeWhisper.Linux.Views.Sections;

// ReSharper disable UnusedMember.Local, UnusedParameter.Local -- the event handlers are used from DictionarySection.axaml.

// The entries list only builds the rows in view; this keeps its scroll position, focus and Tab order.
public partial class DictionarySection
{
    private DictionarySectionViewModel? _entriesSource;

    // From before a refresh; Top is relative to the viewport.
    private List<(DictionaryEntry Entry, double Top)> _rowsInView = [];

    private void OnEntriesListAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _entriesSource = DataContext as DictionarySectionViewModel;
        if (_entriesSource is null)
        {
            return;
        }

        _entriesSource.EntriesRefreshing += RememberRowsInView;
        _entriesSource.EntriesRefreshed += RestoreRowsInView;
        _entriesSource.FilteredEntries.CollectionChanged += OnEntriesChanged;
    }

    private void OnEntriesListDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_entriesSource is null)
        {
            return;
        }

        _entriesSource.EntriesRefreshing -= RememberRowsInView;
        _entriesSource.EntriesRefreshed -= RestoreRowsInView;
        _entriesSource.FilteredEntries.CollectionChanged -= OnEntriesChanged;
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            ReleaseFocusedRow();
        }
    }

    private void RememberRowsInView()
    {
        var offset = EntriesScroll.Offset.Y;
        // At the top, the list stays at the top.
        _rowsInView = offset <= 0
            ? []
            : [.. EntriesList.GetRealizedContainers()
                .Where(row => row.DataContext is DictionaryEntry
                    && row.Bounds.Bottom > offset
                    && row.Bounds.Top < offset + EntriesScroll.Viewport.Height)
                .OrderBy(row => row.Bounds.Top)
                .Select(row => ((DictionaryEntry)row.DataContext!, row.Bounds.Top - offset))];
    }

    // A refilled list only estimates where its rows are, so put a row that didn't change back where it was.
    private void RestoreRowsInView()
    {
        foreach (var (entry, top) in _rowsInView)
        {
            var index = _entriesSource!.FilteredEntries.IndexOf(entry);
            if (index < 0)
            {
                continue;
            }

            // Keeps the page around the list from scrolling too.
            EntriesScroll.AddHandler(RequestBringIntoViewEvent, StopBringIntoView);
            EntriesList.ScrollIntoView(index);
            EntriesScroll.RemoveHandler(RequestBringIntoViewEvent, StopBringIntoView);
            if (EntriesList.ContainerFromIndex(index) is { } row)
            {
                EntriesScroll.Offset = new Vector(0, row.Bounds.Top - top);
            }

            return;
        }

        return;

        static void StopBringIntoView(object? sender, RequestBringIntoViewEventArgs e) => e.Handled = true;
    }

    // Rows are added in the order they are scrolled to; Tab has to follow the list's order.
    private void OnEntryRowPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        KeyboardNavigation.SetTabNavigation(e.Container, KeyboardNavigationMode.Local);
        e.Container.TabIndex = e.Index;
    }

    // When the focus returns to a row that is out of view, ItemsControl would drop that row before OnEntryGotFocus runs.
    private void OnEntryGettingFocus(object? sender, FocusChangingEventArgs e)
    {
        if (KeyboardNavigation.GetTabOnceActiveElement(EntriesList) is Control row
            && row.IsVisualAncestorOf(e.NewFocusedElement as Visual)
            && !EntriesList.GetRealizedContainers().Contains(row))
        {
            EntriesList.ScrollIntoView(EntriesList.IndexFromContainer(row));
        }
    }

    private void OnEntryGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if ((e.Source as Control)?.DataContext is not DictionaryEntry entry
            || EntriesList.ContainerFromItem(entry) is not { } row)
        {
            return;
        }

        // Keeps the focused row, and so the focus, while it is scrolled out of view.
        KeyboardNavigation.SetTabOnceActiveElement(EntriesList, row);
    }

    private void OnEntryLostFocus(object? sender, FocusChangedEventArgs e)
    {
        // Switching to another window keeps the row, so the focus can return to it.
        if (e.NewFocusedElement is Visual focused
            && (TopLevel.GetTopLevel(focused) is not Window window || window == TopLevel.GetTopLevel(this))
            && (KeyboardNavigation.GetTabOnceActiveElement(EntriesList) as Visual)?.IsVisualAncestorOf(focused) != true)
        {
            ReleaseFocusedRow();
        }
    }

    // Otherwise Shift+Tab into the list looks for this row, and skips the list when it is out of view.
    private void ReleaseFocusedRow() => KeyboardNavigation.SetTabOnceActiveElement(EntriesList, null);

    // Tab moves on from the focused row, which may be scrolled out of view, to the next one, which may not exist yet.
    private void OnEntryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab
            || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)
            || KeyboardNavigation.GetTabOnceActiveElement(EntriesList) is not Control row)
        {
            return;
        }

        var index = EntriesList.IndexFromContainer(row);
        EntriesList.ScrollIntoView(index);
        var back = e.KeyModifiers == KeyModifiers.Shift;
        var stops = TabStops(row);
        index += back ? -1 : 1;
        if (!ReferenceEquals(e.Source, back ? stops.FirstOrDefault() : stops.LastOrDefault())
            || index < 0
            || index >= EntriesList.ItemCount)
        {
            return;
        }

        EntriesList.ScrollIntoView(index);
        if (EntriesList.ContainerFromIndex(index) is not { } next)
        {
            return;
        }

        stops = TabStops(next);
        e.Handled = (back ? stops.LastOrDefault() : stops.FirstOrDefault())?.Focus(NavigationMethod.Tab, e.KeyModifiers) == true;
        return;

        static List<Button> TabStops(Control row) =>
            [.. row.GetVisualDescendants().OfType<Button>().Where(button => button is { Focusable: true, IsEffectivelyVisible: true })];
    }
}
