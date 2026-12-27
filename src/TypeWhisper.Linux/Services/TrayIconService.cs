using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using System.Diagnostics;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Linux tray icon via Avalonia's built-in TrayIcon (StatusNotifierItem on
///     desktops with libappindicator support — GNOME needs the AppIndicator
///     extension; KDE/XFCE/Budgie/Cinnamon/Unity all support SNI natively).
///     Headless / non-SNI desktops will silently skip — the tray is optional.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly IProcessRunner _runner;
    private NativeMenuItem? _copyLastMenuItem;
    private NativeMenuItem? _dictationMenuItem;
    private bool _disposed;
    private NativeMenuItem? _exitMenuItem;
    private NativeMenuItem? _pasteLastMenuItem;
    private NativeMenuItem? _settingsMenuItem;
    private bool _iconsRegistered;
    private WindowIcon? _appIcon;
    private WindowIcon? _recordingIcon;
    private TrayIcon? _trayIcon;
    private TrayIcons? _trayIcons;

    public TrayIconService(IProcessRunner runner)
    {
        _runner = runner;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>
    ///     Whether the last probe confirmed a usable system tray. Hiding the window
    ///     without a tray strands the user (#18).
    /// </summary>
    public bool IsTrayAvailable { get; private set; }

    /// <summary>
    ///     Re-probes for a tray host that registered after <see cref="Initialize" />.
    ///     Blocks on D-Bus; call off the UI thread.
    /// </summary>
    public bool TryConfirmLateHost()
    {
        return IsTrayAvailable || RecheckAvailability();
    }

    /// <summary>
    ///     Re-probes the tray host, picking up one that appeared or went away.
    ///     Blocks on D-Bus; call off the UI thread.
    /// </summary>
    public bool RecheckAvailability()
    {
        if (!_iconsRegistered || _disposed)
        {
            return IsTrayAvailable;
        }

        var available = ProbeTrayAvailable();
        if (available == IsTrayAvailable)
        {
            return available;
        }

        IsTrayAvailable = available;
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        return available;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (Application.Current is { } app)
        {
            TrayIcon.SetIcons(app, null);
        }

        _trayIcons?.Clear();
        _trayIcon?.Dispose();
        _dictationMenuItem = null;
        _settingsMenuItem = null;
        _exitMenuItem = null;
        _trayIcon = null;
    }

    public void Initialize()
    {
        // IsTrayAvailable is set true only after SetIcons succeeds and the host
        // probe passes — a probe alone isn't sufficient, since TrayIcon.SetIcons
        // can silently fail. Any failure leaves it false (#18).
        var hostPresent = ProbeTrayAvailable();

        try
        {
            _appIcon = LoadIcon("typewhisper-32.png", "typewhisper.ico");
            _trayIcon = new TrayIcon
            {
                ToolTipText = "TypeWhisper", IsVisible = true, Menu = BuildMenu(),
                Icon = TrayIconImage(),
            };
            _trayIcon.Clicked += (_, _) => ShowSettingsRequested?.Invoke(this, EventArgs.Empty);

            // ReSharper disable once InvertIf — pattern variable `app` is used in the block;
            // inverting would put it out of scope.
            if (Application.Current is { } app)
            {
                _trayIcons = [_trayIcon];
                TrayIcon.SetIcons(app, _trayIcons);
                _iconsRegistered = true;
                IsTrayAvailable = hostPresent;
            }
        }
        catch (Exception ex)
        {
            IsTrayAvailable = false;
            Debug.WriteLine($"[TrayIconService] Tray init failed: {ex.Message}");
        }
    }

    /// <summary>Whether the tray shows the Recorder's record button in place of the app icon.</summary>
    internal bool IsRecorderMarkShown { get; private set; }

    /// <summary>
    ///     Shows a red record button while the Recorder captures audio. The tooltip stays fixed:
    ///     Avalonia publishes it as the SNI Id, which hosts key per-item visibility on. UI thread only.
    /// </summary>
    public void SetRecorderRecording(bool recording)
    {
        if (_disposed || recording == IsRecorderMarkShown)
        {
            return;
        }

        IsRecorderMarkShown = recording;
        _trayIcon?.Icon = TrayIconImage();
    }

    private WindowIcon? TrayIconImage()
    {
        return IsRecorderMarkShown
            ? _recordingIcon ??= LoadIcon("typewhisper-recording-64.png", null) ?? _appIcon
            : _appIcon;
    }

    /// <summary>
    ///     True when a StatusNotifier host is present on the session bus.
    ///     Avalonia's TrayIcon silently no-ops when no host exists, so a
    ///     successful Initialize proves nothing. We read
    ///     <c>IsStatusNotifierHostRegistered</c> from the watcher — true only
    ///     when a host (KDE panel, GNOME AppIndicator, waybar…) has registered.
    ///     Checking mere name ownership would mis-report a stale watcher with no
    ///     host. Any probe error counts as "no tray" (fails safe, #18).
    /// </summary>
    internal bool ProbeTrayAvailable()
    {
        // gdbus (glib2, always present) prints "(<true>,)" / "(<false>,)";
        // non-zero exit (no watcher, gdbus missing) is treated as no tray.
        var result = _runner
            .RunAsync(
                "gdbus",
                [
                    "call",
                    "--session",
                    "--dest",
                    "org.kde.StatusNotifierWatcher",
                    "--object-path",
                    "/StatusNotifierWatcher",
                    "--method",
                    "org.freedesktop.DBus.Properties.Get",
                    "org.kde.StatusNotifierWatcher",
                    "IsStatusNotifierHostRegistered",
                ],
                timeout: TimeSpan.FromSeconds(2)
            )
            .GetAwaiter()
            .GetResult();

        return result.Succeeded && result.StandardOutput.Contains("true", StringComparison.Ordinal);
    }

    /// <summary>Raised on a background thread when a re-probe changes <see cref="IsTrayAvailable" />.</summary>
    public event EventHandler? AvailabilityChanged;

    public event EventHandler? ShowSettingsRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? DictationToggleRequested;
    public event EventHandler? PasteLastTranscriptionRequested;
    public event EventHandler? CopyLastTranscriptionRequested;

    internal bool IsMenuBuilt =>
        _dictationMenuItem is not null
        && _settingsMenuItem is not null
        && _exitMenuItem is not null;

    internal IReadOnlyList<string> MenuLabels =>
        IsMenuBuilt
            ?
            [
                _dictationMenuItem!.Header ?? string.Empty,
                _settingsMenuItem!.Header ?? string.Empty,
                _exitMenuItem!.Header ?? string.Empty,
            ]
            : [];

    private static WindowIcon? LoadIcon(string pngName, string? icoName)
    {
        // Most SNI hosts downscale cleanly from the PNG. Fall back to the .ico if the PNG is missing.
        var baseDir = AppContext.BaseDirectory;
        var png = Path.Join(baseDir, "Resources", pngName);

        try
        {
            if (File.Exists(png))
            {
                return new WindowIcon(png);
            }

            var ico = icoName is null ? null : Path.Join(baseDir, "Resources", icoName);
            if (File.Exists(ico))
            {
                return new WindowIcon(ico);
            }

            // Last resort: embedded Avalonia asset (single-file publish path).
            return new WindowIcon(
                AssetLoader.Open(new Uri("avares://typewhisper/Resources/" + pngName))
            );
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TrayIconService] Icon load failed: {ex.Message}");
            return null;
        }
    }

    private NativeMenu BuildMenu()
    {
        var menu = new NativeMenu();

        _dictationMenuItem = new NativeMenuItem(Loc.Instance["Tray.ToggleDictation"]);
        _dictationMenuItem.Click += (_, _) =>
            DictationToggleRequested?.Invoke(this, EventArgs.Empty);

        _pasteLastMenuItem = new NativeMenuItem(Loc.Instance["Tray.PasteLastTranscription"]);
        _pasteLastMenuItem.Click += (_, _) =>
            PasteLastTranscriptionRequested?.Invoke(this, EventArgs.Empty);

        _copyLastMenuItem = new NativeMenuItem(Loc.Instance["Tray.CopyLastTranscription"]);
        _copyLastMenuItem.Click += (_, _) =>
            CopyLastTranscriptionRequested?.Invoke(this, EventArgs.Empty);

        _settingsMenuItem = new NativeMenuItem(Loc.Instance["Tray.Settings"]);
        _settingsMenuItem.Click += (_, _) =>
            ShowSettingsRequested?.Invoke(this, EventArgs.Empty);

        _exitMenuItem = new NativeMenuItem(Loc.Instance["Tray.Exit"]);
        _exitMenuItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        menu.Add(_dictationMenuItem);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(_pasteLastMenuItem);
        menu.Add(_copyLastMenuItem);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(_settingsMenuItem);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(_exitMenuItem);

        return menu;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (!IsMenuBuilt)
        {
            return;
        }

        _dictationMenuItem!.Header = Loc.Instance["Tray.ToggleDictation"];
        _pasteLastMenuItem!.Header = Loc.Instance["Tray.PasteLastTranscription"];
        _copyLastMenuItem!.Header = Loc.Instance["Tray.CopyLastTranscription"];
        _settingsMenuItem!.Header = Loc.Instance["Tray.Settings"];
        _exitMenuItem!.Header = Loc.Instance["Tray.Exit"];
    }
}
