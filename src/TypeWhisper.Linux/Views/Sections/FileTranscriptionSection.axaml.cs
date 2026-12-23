using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;

namespace TypeWhisper.Linux.Views.Sections;

public partial class FileTranscriptionSection : UserControl
{
    public FileTranscriptionSection()
    {
        InitializeComponent();
        // Avalonia requires drag-and-drop to be wired up in code-behind;
        // there is no XAML attribute equivalent for DragDrop event handlers.
        DragDrop.SetAllowDrop(DropZone, true);
        DragDrop.AddDragEnterHandler(DropZone, OnDragEnter);
        DragDrop.AddDragLeaveHandler(DropZone, OnDragLeave);
        DragDrop.AddDragOverHandler(DropZone, OnDragOver);
        DragDrop.AddDropHandler(DropZone, OnDrop);
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnSelectFile(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FileTranscriptionSectionViewModel viewModel)
        {
            return;
        }

        await UiOperations.RunAsync(
            "select transcription files",
            Loc.Instance["Dialog.SelectFiles"],
            UiFailureKind.StorageProvider | UiFailureKind.FileSystem,
            async () =>
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel?.StorageProvider is null)
                {
                    return;
                }

                var files = await topLevel.StorageProvider.OpenFilePickerAsync(
                    new FilePickerOpenOptions
                    {
                        Title = Loc.Instance["Dialog.SelectFiles"],
                        AllowMultiple = true,
                    }
                );

                var paths = files
                    .Select(file => file.TryGetLocalPath())
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Cast<string>()
                    .ToArray();
                if (paths.Length > 0)
                {
                    viewModel.AddFilesCommand.Execute(paths);
                }
            },
            presenter: message => PresentStatusAsync(viewModel, message)
        );
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FileTranscriptionSectionViewModel viewModel)
        {
            return;
        }

        await UiOperations.RunAsync(
            "copy transcription",
            Loc.Instance["Common.Copy"],
            UiFailureKind.Clipboard,
            async () =>
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (
                    topLevel?.Clipboard is not null
                    && !string.IsNullOrWhiteSpace(viewModel.ResultText)
                )
                {
                    await topLevel.Clipboard.SetTextAsync(viewModel.ResultText);
                }
            },
            presenter: message => PresentStatusAsync(viewModel, message)
        );
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnCopyItem(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is not FileTranscriptionSectionViewModel viewModel
            || (sender as Control)?.DataContext is not FileTranscriptionQueueItemViewModel item
        )
        {
            return;
        }

        await UiOperations.RunAsync(
            "copy transcription item",
            Loc.Instance["Common.Copy"],
            UiFailureKind.Clipboard,
            async () =>
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (
                    topLevel?.Clipboard is not null
                    && !string.IsNullOrWhiteSpace(item.ResultText)
                )
                {
                    await topLevel.Clipboard.SetTextAsync(item.ResultText);
                }
            },
            presenter: message => PresentStatusAsync(viewModel, message)
        );
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnExportText(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FileTranscriptionSectionViewModel viewModel)
        {
            return;
        }

        await UiOperations.RunAsync(
            "export transcription text",
            Loc.Instance["Common.Export"],
            UiFailureKind.StorageProvider | UiFailureKind.FileSystem,
            () => ExportTextAsync(viewModel, viewModel.SelectedItem),
            presenter: message => PresentStatusAsync(viewModel, message)
        );
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnExportItemText(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is not FileTranscriptionSectionViewModel viewModel
            || (sender as Control)?.DataContext is not FileTranscriptionQueueItemViewModel item
        )
        {
            return;
        }

        await UiOperations.RunAsync(
            "export transcription item text",
            Loc.Instance["Common.Export"],
            UiFailureKind.StorageProvider | UiFailureKind.FileSystem,
            () => ExportTextAsync(viewModel, item),
            presenter: message => PresentStatusAsync(viewModel, message)
        );
    }

    private async Task ExportTextAsync(
        FileTranscriptionSectionViewModel viewModel,
        FileTranscriptionQueueItemViewModel? item
    )
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            return;
        }

        var content = item is null ? viewModel.BuildExportText() : FileTranscriptionSectionViewModel.BuildExportText(item);
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        var baseName = viewModel.GetExportBaseName(item) ?? "transcription";

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = Loc.Instance["Dialog.ExportText"],
                SuggestedFileName = $"{baseName}.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType(Loc.Instance["Common.FileTypeText"]) { Patterns = ["*.txt"] }],
            }
        );

        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await File.WriteAllTextAsync(path, content);
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnExportItemSrt(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FileTranscriptionSectionViewModel viewModel)
        {
            return;
        }

        await UiOperations.RunAsync(
            "export transcription SRT subtitles",
            Loc.Instance["Common.Export"],
            UiFailureKind.StorageProvider | UiFailureKind.FileSystem,
            () => ExportSubtitleAsync(sender, "srt", "SRT"),
            presenter: message => PresentStatusAsync(viewModel, message)
        );
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnExportItemVtt(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FileTranscriptionSectionViewModel viewModel)
        {
            return;
        }

        await UiOperations.RunAsync(
            "export transcription WebVTT subtitles",
            Loc.Instance["Common.Export"],
            UiFailureKind.StorageProvider | UiFailureKind.FileSystem,
            () => ExportSubtitleAsync(sender, "vtt", "WebVTT"),
            presenter: message => PresentStatusAsync(viewModel, message)
        );
    }

    private async Task ExportSubtitleAsync(object? sender, string extension, string label)
    {
        if (
            DataContext is not FileTranscriptionSectionViewModel viewModel
            || (sender as Control)?.DataContext is not FileTranscriptionQueueItemViewModel item
        )
        {
            return;
        }

        var content = FileTranscriptionSectionViewModel.BuildSubtitleExport(item, extension);
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            return;
        }

        var baseName = viewModel.GetExportBaseName(item) ?? "transcription";
        var file = await topLevel.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = Loc.Instance.GetString("Dialog.ExportSubtitle", label),
                SuggestedFileName = $"{baseName}.{extension}",
                DefaultExtension = extension,
                FileTypeChoices = [new FilePickerFileType(label) { Patterns = [$"*.{extension}"] }],
            }
        );

        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await File.WriteAllTextAsync(path, content);
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnSelectWatchFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FileTranscriptionSectionViewModel viewModel)
        {
            return;
        }

        await UiOperations.RunAsync(
            "select watch folder",
            Loc.Instance["FileTranscription.WatchFolder"],
            // SetWatchFolderPath synchronously persists via SettingsService.Save
            // (File.WriteAllText/Move), so a disk-full/read-only write throws here too.
            UiFailureKind.StorageProvider | UiFailureKind.FileSystem,
            async () =>
            {
                var path = await PickFolderAsync(Loc.Instance["Dialog.SelectWatchFolder"]);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    viewModel.SetWatchFolderPath(path);
                }
            }
        );
        ResumePathEdit(WatchFolderPathBox, viewModel.WatchFolderPath);
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; the void return is required by the RoutedEventHandler delegate signature
    private async void OnSelectWatchFolderOutput(
        object? sender,
        RoutedEventArgs e
    )
    {
        if (DataContext is not FileTranscriptionSectionViewModel viewModel)
        {
            return;
        }

        await UiOperations.RunAsync(
            "select watch-folder output folder",
            Loc.Instance["FileTranscription.OutputFolderOptional"],
            // SetWatchFolderOutputPath synchronously persists via SettingsService.Save
            // (File.WriteAllText/Move), so a disk-full/read-only write throws here too.
            UiFailureKind.StorageProvider | UiFailureKind.FileSystem,
            async () =>
            {
                var path = await PickFolderAsync(Loc.Instance["Dialog.SelectOutputFolder"]);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    viewModel.SetWatchFolderOutputPath(path);
                }
            }
        );
        ResumePathEdit(WatchFolderOutputPathBox, viewModel.WatchFolderOutputPath);
    }

    private void OnWatchFolderPathLostFocus(object? sender, FocusChangedEventArgs e)
    {
        // Focus that moves to another window or the box's own menu does not finish the edit.
        if (
            DataContext is not FileTranscriptionSectionViewModel viewModel
            || e.NewFocusedElement is not Control target
            || TopLevel.GetTopLevel(target) != TopLevel.GetTopLevel(this)
        )
        {
            return;
        }

        // These replace the typed path or stop watching, so clicking them must not apply it.
        var isWatchPath = ReferenceEquals(sender, WatchFolderPathBox);
        Button[] ownButtons = isWatchPath
            ? [ChooseWatchFolderButton, StopWatchFolderButton]
            : [ChooseWatchFolderOutputButton, ClearWatchFolderOutputButton, StopWatchFolderButton];
        if (e.NavigationMethod == NavigationMethod.Pointer && ownButtons.Contains(target))
        {
            return;
        }

        if (isWatchPath)
        {
            viewModel.ApplyWatchFolderPath();
        }
        else
        {
            viewModel.ApplyWatchFolderOutputPath();
        }
    }

    // Returns to the edit that a canceled folder choice interrupted.
    private static void ResumePathEdit(TextBox box, string? appliedPath)
    {
        if ((box.Text ?? "") != (appliedPath ?? ""))
        {
            box.Focus();
        }
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            return null;
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = title, AllowMultiple = false }
        );

        return (folders.Count > 0 ? folders[0] : null)?.TryGetLocalPath();
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        UpdateDragState(e);
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        SetDragOver(false);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        UpdateDragState(e);
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        SetDragOver(false);

        if (DataContext is not FileTranscriptionSectionViewModel { CanImportFiles: true } viewModel)
        {
            return;
        }

        var items = e.DataTransfer.TryGetFiles();
        var paths = items
            ?.Select(item => item.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToArray();

        if (paths is { Length: > 0 })
        {
            viewModel.HandleFileDrop(paths);
        }
    }

    private void UpdateDragState(DragEventArgs e)
    {
        var canAccept =
            DataContext is FileTranscriptionSectionViewModel { CanImportFiles: true }
            && e.DataTransfer.Contains(DataFormat.File);

        e.DragEffects = canAccept ? DragDropEffects.Copy : DragDropEffects.None;
        SetDragOver(canAccept);
    }

    private void SetDragOver(bool isDragOver)
    {
        DropZone.Classes.Set("drag-over", isDragOver);
        if (DataContext is FileTranscriptionSectionViewModel viewModel)
        {
            viewModel.IsDragOver = isDragOver;
        }
    }

    private static UiOperationGuard UiOperations =>
        Program.Services.GetRequiredService<UiOperationGuard>();

    private static Task PresentStatusAsync(
        FileTranscriptionSectionViewModel viewModel,
        string message
    )
    {
        viewModel.StatusText = message;
        return Task.CompletedTask;
    }
}
