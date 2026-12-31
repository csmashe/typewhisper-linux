using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using TypeWhisper.Linux.ViewModels.Sections;

namespace TypeWhisper.Linux.Views.Sections;

public partial class PluginsSection : UserControl
{
    private PluginsSectionViewModel? _viewModel;

    public PluginsSection()
    {
        InitializeComponent();
        // A reveal that switched to this section fired before the view existed.
        Loaded += (_, _) => ScrollToRevealedPlugin();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PluginRevealed -= ScrollToRevealedPlugin;
        }

        _viewModel = DataContext as PluginsSectionViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PluginRevealed += ScrollToRevealedPlugin;
        }
    }

    // The tab switch and expansion re-template the list first, so wait for layout.
    private void ScrollToRevealedPlugin()
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!IsLoaded || _viewModel?.TakeRevealedPlugin() is not { } row)
                {
                    return;
                }

                this.GetVisualDescendants()
                    .OfType<Border>()
                    .FirstOrDefault(border =>
                        border is { DataContext: PluginRow candidate, IsEffectivelyVisible: true }
                        && candidate.Id == row.Id
                    )
                    ?.BringIntoView();
            },
            DispatcherPriority.Loaded
        );
    }

    // Refresh and Validate save first, so each of the three buttons can be refused.
    private void OnSettingsButtonClick(object? sender, RoutedEventArgs e)
    {
        // The command starts after this event.
        if (sender is Button { DataContext: PluginRow row, Command: IAsyncRelayCommand command } button)
            Dispatcher.UIThread.Post(() => _ = ShowSaveRefusalAsync(button, row.Id, command));
    }

    private async Task ShowSaveRefusalAsync(Button clicked, string pluginId, IAsyncRelayCommand command)
    {
        await (command.ExecutionTask ?? Task.CompletedTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // Wait for the layout with the message.
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // A list refresh during the save replaces the button, and a plugin with two categories is listed twice.
            this.GetVisualDescendants()
                .OfType<Button>()
                .Where(button =>
                    button is { DataContext: PluginRow { IsSaveRefused: true } row, IsEffectivelyVisible: true }
                    && row.Id == pluginId
                    && ReferenceEquals(button.Command, command)
                )
                .OrderByDescending(button => ReferenceEquals(button, clicked))
                .FirstOrDefault()
                ?.FindAncestorOfType<Grid>()
                ?.BringIntoView();
        }, DispatcherPriority.Background);
    }

    // Re-poll providers for current models when a *model* setting dropdown opens
    // (e.g. the OpenAI-compatible plugin's model field), so newly added models
    // appear without clicking "Validate". Other setting dropdowns (enums,
    // toggles) are skipped so they don't trigger needless network calls.
    private void OnSettingDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is ComboBox { DataContext: PluginSettingFieldRow field }
            && field.Key.Contains("model", StringComparison.OrdinalIgnoreCase)
            && DataContext is PluginsSectionViewModel viewModel)
        {
            _ = viewModel.RefreshProviderModelsAsync();
        }
    }
}
