using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Diagnostics;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;

namespace TypeWhisper.Linux.Views.Sections;

public partial class HistorySection : UserControl
{
    // Listing results blocks the search box, so a search waits for a pause in typing.
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private HistorySectionViewModel? _viewModel;

    public HistorySection()
    {
        InitializeComponent();
        _searchDelay.Tick += OnSearchDelayElapsed;
        // A Dashboard click that switched to this section revealed its entry before the view existed.
        Loaded += (_, _) => ScrollToRevealedRecord();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.RecordRevealed -= ScrollToRevealedRecord;
        }

        _viewModel = DataContext as HistorySectionViewModel;
        if (_viewModel is not null)
        {
            _viewModel.RecordRevealed += ScrollToRevealedRecord;
        }
    }

    // Wait for the new page and the expanded row to lay out.
    private void ScrollToRevealedRecord()
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!IsLoaded || _viewModel?.TakeRevealedRecord() is not { } row)
                {
                    return;
                }

                var card = this.GetVisualDescendants()
                    .OfType<Border>()
                    .FirstOrDefault(border => border.Classes.Contains("timeline-card") && ReferenceEquals(border.DataContext, row));
                card?.BringIntoView();
                card?.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Classes.Contains("card-toggle"))
                    ?.Focus();
            },
            DispatcherPriority.Loaded
        );
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        _searchDelay.Stop();
        if (string.IsNullOrEmpty(SearchBox.Text))
        {
            ApplySearch();
        }
        else
        {
            _searchDelay.Start();
        }
    }

    // Leaving for the app filter, a toolbar button or another page. The logical tree also holds the
    // menus opened from an entry.
    private void OnPageLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (e.NewFocusedElement is not ILogical focused || !HistoryScroll.IsLogicalAncestorOf(focused))
        {
            ApplySearch();
        }
    }

    private void OnSearchDelayElapsed(object? sender, EventArgs e)
    {
        // New results replace the entries, which would lose a click or interrupt an edit, so the
        // timer tries again.
        if (!IsEditingEntry() && !HistoryScroll.GetVisualDescendants().Any(control => control is Button { IsPressed: true }))
        {
            ApplySearch();
        }
    }

    // The focused editor, its Save and Cancel buttons and its menu all belong to the edited entry.
    private bool IsEditingEntry() =>
        TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement()
            is StyledElement { DataContext: HistoryRecordRow { IsEditing: true } or CorrectionSuggestionRow };

    private void ApplySearch()
    {
        _searchDelay.Stop();
        BindingOperations.GetBindingExpressionBase(SearchBox, TextBox.TextProperty)?.UpdateSource();
    }

    // Runs before the button's command. A screen reader can press it without moving the focus.
    private void OnSelectAllShown(object? sender, RoutedEventArgs e) => ApplySearch();

    private void OnHistoryScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        LoadMoreIfNearBottom();
    }

    // Loads further pages while the bottom of the content is within the
    // threshold of the viewport. Appending rows only grows the extent on the
    // next layout pass, so the follow-up check is posted: this keeps loading
    // when a page is too short to fill the viewport (which would otherwise
    // leave no scrollbar and fire no further ScrollChanged to resume loading).
    private void LoadMoreIfNearBottom()
    {
        if (DataContext is not HistorySectionViewModel { HasMore: true } viewModel)
        {
            return;
        }

        const double threshold = 300;
        var distanceToBottom =
            HistoryScroll.Extent.Height
            - (HistoryScroll.Offset.Y + HistoryScroll.Viewport.Height);
        if (distanceToBottom > threshold)
        {
            return;
        }

        viewModel.LoadMore();

        if (viewModel.HasMore)
        {
            Dispatcher.UIThread.Post(LoadMoreIfNearBottom, DispatcherPriority.Background);
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnCopyRecord(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string text } || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.Clipboard is null)
        {
            return;
        }

        try
        {
            await topLevel.Clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HistorySection] Copy to clipboard failed: {ex.Message}");
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnExport(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HistorySectionViewModel viewModel)
        {
            return;
        }

        ApplySearch();
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            return;
        }

        var exportSelection = viewModel is { IsSelecting: true, HasSelection: true };
        var selectedIds = exportSelection ? viewModel.SnapshotSelectedIds() : null;
        if (exportSelection && selectedIds!.Count == 0)
        {
            // Never fall back to exporting everything visible when the selection has vanished.
            viewModel.Notice = Loc.Instance["History.ExportSelectionMissing"];
            return;
        }

        try
        {
            var file = await topLevel.StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title = Loc.Instance["Dialog.ExportHistory"],
                    SuggestedFileName = selectedIds is { Count: > 0 }
                        ? $"typewhisper-history-selection-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
                        : $"typewhisper-history-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                    DefaultExtension = "txt",
                    FileTypeChoices =
                    [
                        new FilePickerFileType(Loc.Instance["Common.FileTypeText"]) { Patterns = ["*.txt"] },
                        new FilePickerFileType("CSV") { Patterns = ["*.csv"] },
                        new FilePickerFileType("Markdown") { Patterns = ["*.md"] },
                        new FilePickerFileType("JSON") { Patterns = ["*.json"] },
                    ],
                }
            );

            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var extension = Path.GetExtension(path);
            if (string.IsNullOrWhiteSpace(extension))
            {
                // Some Linux file choosers omit the extension when the user types a
                // bare filename; default to .txt so the export has the right format.
                extension = ".txt";
                path += extension;
            }

            var content = viewModel.BuildExportContent(extension, selectedIds, out var exportedCount);
            await File.WriteAllTextAsync(path, content);
            if (selectedIds is { Count: > 0 })
            {
                viewModel.Notice = Loc.Instance.GetString("History.ExportedSelected", exportedCount);
            }
        }
        catch (InvalidOperationException ex) when (selectedIds is { Count: > 0 })
        {
            viewModel.Notice = ex.Message;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HistorySection] Export failed: {ex.Message}");
            var dialog = new MessageDialogWindow();
            await dialog.ShowMessageAsync(
                Loc.Instance["Common.OperationFailedTitle"],
                Loc.Instance.GetString("Common.OperationFailed", Loc.Instance["Common.Export"], ex.Message)
            );
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnClearAll(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HistorySectionViewModel viewModel)
        {
            return;
        }

        try
        {
            var dialog = new MessageDialogWindow();
            var confirmed = await dialog.ShowConfirmationAsync(
                "Clear all history",
                "Delete all transcription history entries? This will also remove any session audio still attached to those records.",
                "Clear all"
            );

            if (confirmed)
            {
                viewModel.ClearAll();
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HistorySection] Clear all failed: {ex.Message}");
            var dialog = new MessageDialogWindow();
            await dialog.ShowMessageAsync(
                Loc.Instance["Common.OperationFailedTitle"],
                Loc.Instance.GetString("Common.OperationFailed", Loc.Instance["History.ClearAll"], ex.Message)
            );
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler requires a void return
    private async void OnDeleteSelected(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HistorySectionViewModel viewModel)
        {
            return;
        }

        var snapshot = viewModel.SnapshotSelectedIds();
        if (snapshot.Count == 0)
        {
            return;
        }

        try
        {
            var dialog = new MessageDialogWindow();
            var confirmed = await dialog.ShowConfirmationAsync(
                Loc.Instance.GetString("History.DeleteSelectedTitle", snapshot.Count),
                Loc.Instance["History.DeleteSelectedMessage"],
                Loc.Instance["Common.Delete"]
            );

            if (confirmed)
            {
                await viewModel.DeleteSelectedAsync(snapshot);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HistorySection] Delete selected failed: {ex.Message}");
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnDeleteRecord(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is not HistorySectionViewModel viewModel
            || sender is not Button { Tag: HistoryRecordRow row }
        )
        {
            return;
        }

        try
        {
            var dialog = new MessageDialogWindow();
            var confirmed = await dialog.ShowConfirmationAsync(
                "Delete history entry",
                "Delete this history entry? Any session audio still attached to it will also be removed.",
                "Delete"
            );

            if (confirmed)
            {
                viewModel.DeleteRecordCommand.Execute(row);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HistorySection] Delete record failed: {ex.Message}");
        }
    }
}