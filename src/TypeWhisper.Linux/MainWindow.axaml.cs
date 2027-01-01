using Avalonia;
using Avalonia.Controls;
using TypeWhisper.Linux.ViewModels;

namespace TypeWhisper.Linux;

public partial class MainWindow : Window
{
    // Parameterless ctor for the Avalonia previewer / runtime XAML loader.
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainWindowViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // The window manager can restore the window from the tray without the app's own show path.
        if (change.Property == WindowStateProperty && change.GetOldValue<WindowState>() == WindowState.Minimized)
        {
            ShowInTaskbar = true;
        }
    }
}