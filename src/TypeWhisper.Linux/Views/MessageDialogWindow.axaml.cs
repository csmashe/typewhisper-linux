using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Platform;
using Avalonia.Interactivity;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Views;

public partial class MessageDialogWindow : Window
{
    private readonly TaskCompletionSource<bool> _closed = new();
    private bool _result;

    public MessageDialogWindow()
    {
        InitializeComponent();
        Closed += (_, _) => _closed.TrySetResult(_result);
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
        // Repeated failures while the main window is away must not pile up.
        if (AvailableOwner is null && X11OpenWindows.Visible.OfType<MessageDialogWindow>().FirstOrDefault(open =>
                open is { Owner: null, CancelButton.IsVisible: false }
                && open.Title == title && open.MessageTextBlock.Text == message) is { } same)
        {
            Close();
            return same._closed.Task;
        }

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
        if (Owner is not Window owner)
        {
            base.Hide();
            return;
        }

        Owner = null;
        StandAlone();
        owner.Opened += OnOwnerReturned;
        Closed += (_, _) => owner.Opened -= OnOwnerReturned;
    }

    // Blocks the window again, so that what was asked about cannot change before the answer.
    private void OnOwnerReturned(object? sender, EventArgs e)
    {
        var owner = (Window)sender!;
        owner.Opened -= OnOwnerReturned;
        if (IsVisible)
        {
            Owner = owner;
        }
    }

    private Task<bool> OpenAsync()
    {
        if (AvailableOwner is { } owner)
        {
            return ShowDialog<bool>(owner);
        }

        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        StandAlone();
        Show();
        return _closed.Task;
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