using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;

namespace TypeWhisper.Linux.Views.Sections;

public partial class RecorderSection : UserControl
{
    public RecorderSection()
    {
        InitializeComponent();
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; void return is mandated by the RoutedEventHandler/EventHandler delegate signature.
    private async void OnCopyTranscript(object? sender, RoutedEventArgs e)
    {
        if (
            sender is not Button { Tag: string transcript }
            || string.IsNullOrWhiteSpace(transcript)
        )
        {
            return;
        }

        await UiOperations.RunAsync(
            "copy recorder transcript",
            Loc.Instance["Common.Copy"],
            UiFailureKind.Clipboard,
            async () =>
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel?.Clipboard is not null)
                {
                    await topLevel.Clipboard.SetTextAsync(transcript);
                }
            },
            presenter: message =>
            {
                if (DataContext is RecorderSectionViewModel viewModel)
                {
                    viewModel.StatusText = message;
                }

                return Task.CompletedTask;
            }
        );
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; void return is mandated by the RoutedEventHandler/EventHandler delegate signature.
    private async void OnSaveUnsavedAs(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RecorderSectionViewModel viewModel
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var sessionId = viewModel.UnsavedSessionId;
        try
        {
            var path = await storage.PickExportPathAsync(
                new FilePickerSaveOptions
                {
                    Title = Loc.Instance["Recorder.SaveAsTitle"],
                    SuggestedFileName = $"recording-{DateTime.Now:yyyy-MM-dd-HHmmss}.wav",
                    DefaultExtension = "wav",
                    FileTypeChoices = [new FilePickerFileType("WAV") { Patterns = ["*.wav"] }],
                }
            );
            if (!string.IsNullOrWhiteSpace(path))
            {
                await viewModel.SaveUnsavedAsAsync(sessionId, path);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Recorder] Save dialog failed: {ex.GetType().Name}");
            var dialog = new MessageDialogWindow();
            await dialog.ShowMessageAsync(
                Loc.Instance["Common.OperationFailedTitle"],
                Loc.Instance.GetString("Common.OperationFailed", Loc.Instance["Recorder.SaveAsTitle"], ex.Message)
            );
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; void return is mandated by the RoutedEventHandler/EventHandler delegate signature.
    private async void OnDiscardUnsaved(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RecorderSectionViewModel viewModel)
        {
            return;
        }

        var sessionId = viewModel.UnsavedSessionId;
        try
        {
            if (await new MessageDialogWindow().ShowConfirmationAsync(
                    Loc.Instance["Recorder.DiscardTitle"],
                    Loc.Instance["Recorder.DiscardMessage"],
                    Loc.Instance["Recorder.DiscardConfirm"]
                ))
            {
                await viewModel.DiscardUnsavedAsync(sessionId);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Recorder] Discard failed: {ex.GetType().Name}");
        }
    }

    private static UiOperationGuard UiOperations =>
        Program.Services.GetRequiredService<UiOperationGuard>();
}
