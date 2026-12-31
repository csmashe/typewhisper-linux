using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Platform;
using Avalonia.Interactivity;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Views;

public partial class MessageDialogWindow : Window
{
    private bool _result;

    public MessageDialogWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    ///     The main window while it is on screen. Avalonia refuses a hidden owner, and a dialog of a
    ///     minimised one stays invisible.
    /// </summary>
    /// <remarks>
    ///     In the tray the window is off the taskbar at once; X11 reports the minimised state later.
    /// </remarks>
    internal static Window? AvailableOwner =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
        {
            MainWindow: { IsVisible: true, ShowInTaskbar: true, WindowState: not WindowState.Minimized } owner,
        }
            ? owner
            : null;

    public Task ShowMessageAsync(string title, string message)
    {
        ConfigureButtons(false);
        Title = title;
        TitleTextBlock.Text = title;
        MessageTextBlock.Text = message;

        return OpenAsync();
    }

    /// <summary>
    ///     Shows a confirm/cancel dialog and returns whether the user confirmed.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="message">The question to confirm.</param>
    /// <param name="confirmText">The confirm button's text; OK when null.</param>
    /// <param name="cancelText">The cancel button's text; Cancel when null.</param>
    /// <param name="acknowledgement">
    ///     When set, a checkbox with this text that must be checked before the confirm button is
    ///     enabled; Cancel then has the focus.
    /// </param>
    public Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        string? confirmText = null,
        string? cancelText = null,
        string? acknowledgement = null
    )
    {
        confirmText ??= Loc.Instance["Common.OK"];
        cancelText ??= Loc.Instance["Common.Cancel"];
        ConfigureButtons(true, confirmText, cancelText);
        if (acknowledgement is not null)
        {
            AcknowledgementCheckBox.Content = acknowledgement;
            AcknowledgementCheckBox.IsChecked = false;
            AcknowledgementCheckBox.IsVisible = true;
            OkButton.IsEnabled = false;
            Opened += (_, _) => CancelButton.Focus();
        }

        _result = false;
        Title = title;
        TitleTextBlock.Text = title;
        MessageTextBlock.Text = message;

        return OpenAsync();
    }

    /// <summary>
    ///     Avalonia hides a dialog with its owner and ends it with the default answer. Stay open instead.
    /// </summary>
    public override void Hide()
    {
        if (Owner is null)
        {
            base.Hide();
            return;
        }

        Owner = null;
        StandAlone();
    }

    private Task<bool> OpenAsync()
    {
        if (AvailableOwner is { } owner)
        {
            return ShowDialog<bool>(owner);
        }

        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        StandAlone();
        var closed = new TaskCompletionSource<bool>();
        Closed += (_, _) => closed.TrySetResult(_result);
        Show();
        return closed.Task;
    }

    private void StandAlone()
    {
        Topmost = true;
        ShowInTaskbar = true;
        // Tiling compositors float dialogs; without an owner only this hint marks it as one.
        X11Properties.SetNetWmWindowType(this, X11NetWmWindowType.Dialog);
    }

    private void OkButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _result = true;
        Close(_result);
    }

    private void AcknowledgementCheckBox_OnIsCheckedChanged(object? sender, RoutedEventArgs e) =>
        OkButton.IsEnabled = AcknowledgementCheckBox.IsChecked == true;

    private void CancelButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _result = false;
        Close(_result);
    }

    private void ConfigureButtons(
        bool isConfirmation,
        string? confirmText = null,
        string? cancelText = null
    )
    {
        OkButton.Content = confirmText ?? Loc.Instance["Common.OK"];
        CancelButton.Content = cancelText ?? Loc.Instance["Common.Cancel"];
        CancelButton.IsVisible = isConfirmation;
    }
}