using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;

namespace TypeWhisper.Linux.Views.Sections;

public partial class ProfilesSection : UserControl
{
    public ProfilesSection()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
            (DataContext as ProfilesSectionViewModel)?.ActivateLiveContext();
        DetachedFromVisualTree += (_, _) =>
            (DataContext as ProfilesSectionViewModel)?.DeactivateLiveContext();
    }

    // Re-poll providers for current models whenever the per-profile model
    // dropdown opens, so newly added models appear without a manual "Validate".
    private void OnModelDropDownOpened(object? sender, EventArgs e)
    {
        if (DataContext is ProfilesSectionViewModel viewModel)
        {
            _ = viewModel.RefreshProviderModelsAsync();
        }
    }

    private void OnProcessNameKeyDown(object? sender, KeyEventArgs e)
    {
        // Commit the typed process name as a chip when the user presses Enter,
        // matching the UX convention of chip-style tag inputs.
        if (e.Key != Key.Enter || DataContext is not ProfilesSectionViewModel viewModel)
        {
            return;
        }

        if (viewModel.AddProcessNameChipCommand.CanExecute(null))
        {
            viewModel.AddProcessNameChipCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void OnUrlPatternKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not ProfilesSectionViewModel viewModel)
        {
            return;
        }

        if (viewModel.AddUrlPatternChipCommand.CanExecute(null))
        {
            viewModel.AddUrlPatternChipCommand.Execute(null);
        }

        e.Handled = true;
    }

    // ReSharper disable once AsyncVoidEventHandlerMethod -- Avalonia UI event handler; void return is mandated by the RoutedEventHandler/EventHandler delegate signature.
    private async void OnDeleteProfile(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is not ProfilesSectionViewModel viewModel
            || !viewModel.DeleteSelectedProfileCommand.CanExecute(null)
        )
        {
            return;
        }

        await UiOperations.RunAsync(
            "confirm and delete profile",
            Loc.Instance["Common.Delete"],
            UiFailureKind.Window,
            async () =>
            {
                var dialog = new MessageDialogWindow();
                var confirmed = await dialog.ShowConfirmationAsync(
                    Loc.Instance["Profiles.DeleteTitle"],
                    Loc.Instance["Profiles.DeleteMessage"],
                    Loc.Instance["Common.Delete"]
                );

                if (confirmed)
                {
                    viewModel.DeleteSelectedProfileCommand.Execute(null);
                }
            }
        );
    }

    private static UiOperationGuard UiOperations =>
        Program.Services.GetRequiredService<UiOperationGuard>();
}
