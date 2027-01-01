using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;

namespace TypeWhisper.Linux.Views.Sections;

public partial class DictationSection : UserControl
{
    public DictationSection()
    {
        InitializeComponent();
        // Activate the live mic-level preview only while this section is
        // actually on screen; deactivate when navigated away from to avoid
        // holding the audio device open unnecessarily.
        AttachedToVisualTree += (_, _) =>
        {
            var viewModel = DataContext as DictationSectionViewModel;
            viewModel?.RefreshDroppedModel();
            viewModel?.ActivatePreview();
        };
        DetachedFromVisualTree += (_, _) =>
            (DataContext as DictationSectionViewModel)?.DeactivatePreview();
    }

    // Re-poll providers for current models whenever the model dropdown opens,
    // so newly added models appear without a manual "Validate".
    private void OnModelDropDownOpened(object? sender, EventArgs e)
    {
        if (DataContext is DictationSectionViewModel viewModel)
        {
            _ = viewModel.RefreshProviderModelsAsync();
        }
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; void return is mandated by the RoutedEventHandler/EventHandler delegate signature.
    private async void OnDeleteSelectedModel(
        object? sender,
        RoutedEventArgs e
    )
    {
        if (
            DataContext is not DictationSectionViewModel { SelectedModel: { } selected } viewModel
        )
        {
            return;
        }

        await ConfirmAndDeleteModelAsync(selected.DisplayLabel, () => viewModel.DeleteModelAsync(selected));
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; void return is mandated by the RoutedEventHandler/EventHandler delegate signature.
    private async void OnRemoveLocalModel(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DictationSectionViewModel viewModel
            || (sender as Control)?.DataContext is not LocalModelCard card)
        {
            return;
        }

        await ConfirmAndDeleteModelAsync(card.DisplayName, () => viewModel.DeleteLocalModelAsync(card));
    }

    // Only the dialogs are uncontained here; the view model catches its own
    // file-system failures, so Window alone is correct.
    private static Task<bool> ConfirmAndDeleteModelAsync(string label, Func<Task<string?>> delete) =>
        UiOperations.RunAsync(
            "confirm and delete model",
            Loc.Instance["Common.Delete"],
            UiFailureKind.Window,
            async () =>
            {
                var dialog = new MessageDialogWindow();
                var confirmed = await dialog.ShowConfirmationAsync(
                    Loc.Instance["Dictation.DeleteModelTitle"],
                    Loc.Instance.GetString("Dictation.DeleteModelMessage", label),
                    Loc.Instance["Common.Delete"]
                );

                if (confirmed && await delete() is { } error)
                {
                    await new MessageDialogWindow().ShowMessageAsync(Loc.Instance["Common.Delete"], error);
                }
            }
        );

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; void return is mandated by the RoutedEventHandler/EventHandler delegate signature.
    private async void OnChangeModelStorage(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DictationSectionViewModel viewModel)
        {
            return;
        }

        await UiOperations.RunAsync(
            "select model storage folder",
            Loc.Instance["Dictation.ModelStorage"],
            UiFailureKind.StorageProvider | UiFailureKind.FileSystem,
            async () =>
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel?.StorageProvider is null)
                {
                    return;
                }

                var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
                    new FolderPickerOpenOptions
                    {
                        Title = Loc.Instance["Dialog.ChooseModelStorageFolder"],
                        AllowMultiple = false,
                    }
                );

                var path = (folders.Count > 0 ? folders[0] : null)?.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    await viewModel.ChangeModelStorageAsync(path);
                }
            },
            presenter: message =>
            {
                viewModel.ModelStorageStatusText = message;
                return Task.CompletedTask;
            }
        );
    }

    private static UiOperationGuard UiOperations =>
        Program.Services.GetRequiredService<UiOperationGuard>();
}
