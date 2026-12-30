using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.PluginSDK.Processes;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Iterates the <see cref="IActiveWindowProvider" /> chain (xdotool,
///     Hyprland, Sway, KWin, GNOME Shell) and returns the first non-null
///     snapshot. AT-SPI URL extraction is delegated to
///     <see cref="AtSpiUrlExtractor" />; xclip clipboard capture is the
///     last-resort X11 fallback for browser URLs.
/// </summary>
public sealed class ActiveWindowService : IActiveWindowService
{
    private const int AtSpiStateFocused = 11;
    private const int AtSpiStateEditable = 18;
    private const int AtSpiRoleEditBar = 77;
    private const int AtSpiRoleEntry = 79;

    // Our own AT-SPI app Name, so the focused-context harvest never reads TypeWhisper's
    // own window (the overlay/settings) instead of the app the user is dictating into.
    private const string SelfAtSpiAppName = "TypeWhisper";
    private static readonly TimeSpan s_providerSyncBudget = TimeSpan.FromMilliseconds(150);

    private readonly AtSpiUrlExtractor _atSpiUrlExtractor;
    private readonly BrowserExtensionContextStore? _browserContext;
    private readonly bool _isXclipAvailable;
    private readonly bool _isXdotoolAvailable;
    private readonly IProcessRunner _processRunner;

    private readonly IReadOnlyList<IActiveWindowProvider> _providers;
    private readonly Func<bool> _isWaylandSession;

    public ActiveWindowService(
        IEnumerable<IActiveWindowProvider> providers,
        AtSpiUrlExtractor atSpiUrlExtractor,
        IProcessRunner? processRunner = null,
        BrowserExtensionContextStore? browserContext = null,
        Func<bool>? isWaylandSession = null
    )
    {
        _providers = providers.ToList();
        _isWaylandSession = isWaylandSession ?? WaylandSessionDetector.IsWaylandSession;
        _atSpiUrlExtractor = atSpiUrlExtractor;
        _browserContext = browserContext;
        _processRunner = processRunner ?? new ProcessRunner();
        _isXdotoolAvailable = CheckXdotoolAvailable();
        _isXclipAvailable = CheckCommandAvailable("xclip", ["-version"]);
    }

    public string? GetActiveWindowProcessName()
    {
        var snapshot = GetActiveWindowSnapshotSync();
        if (snapshot?.ProcessName is not { Length: > 0 } name)
        {
            return BrowserDescriptorCatalog
                .ResolveSnapshot(snapshot, BrowserCapabilities.ActiveWindowDetection)
                ?.CanonicalProcessName;
        }

        if (
            BrowserDescriptorCatalog.ResolveProcessAlias(
                name,
                BrowserCapabilities.ActiveWindowDetection
            ) is not null
        )
        {
            return name;
        }

        // Only an exact app ID may canonicalize an observed process name (Flatpak wrappers
        // report their own). Never a title: overwriting a real identity would let a
        // non-browser window impersonate a browser to plugins and focus-change checks.
        var browserFromAppId = BrowserDescriptorCatalog.ResolveWindowIdentity(
            snapshot.AppId,
            BrowserCapabilities.ActiveWindowDetection
        );
        return browserFromAppId?.CanonicalProcessName ?? name;
    }

    public string? GetActiveWindowTitle()
    {
        return GetActiveWindowSnapshotSync()?.Title;
    }

    public string? GetBrowserUrl(bool allowInteractiveCapture = true)
    {
        var snapshot = GetActiveWindowSnapshotSync();
        var nonInteractiveUrl = GetBrowserUrlForSnapshot(snapshot);
        if (nonInteractiveUrl is not null || GetBrowserExtensionReport(snapshot) is not null)
        {
            return nonInteractiveUrl;
        }

        if (
            !allowInteractiveCapture
            || !_isXclipAvailable
            || !_isXdotoolAvailable
            || !IsSupportedBrowserWindow(snapshot)
        )
        {
            return null;
        }

        // Only use the snapshot's WindowId when it came from xdotool —
        // Wayland provider ids are compositor-specific and xdotool can't address them.
        var windowId = snapshot?.Source == "xdotool" ? snapshot.WindowId : null;
        if (string.IsNullOrWhiteSpace(windowId))
        {
            windowId = RunXdotool(["getactivewindow"]);
        }

        return string.IsNullOrWhiteSpace(windowId) ? null : TryCaptureBrowserUrl(windowId);
    }

    public string? GetBrowserUrlForSnapshot(
        ActiveWindowSnapshot? snapshot,
        bool isPolling = false
    )
    {
        // A browser extension's report decides alone, also for browsers the address-bar walk doesn't
        // know; a report without a URL means the tab shows no website.
        return GetBrowserExtensionReport(snapshot) is { } report
            ? report.Url
            : ReadAddressBarUrl(snapshot, isPolling).Url;
    }

    /// <summary>The address-bar read behind <see cref="GetBrowserUrlForSnapshot" />, ignoring extension reports.</summary>
    internal (string? Url, bool Inferred) ReadAddressBarUrl(ActiveWindowSnapshot? snapshot, bool isPolling = false)
    {
        // Without the owner's PID the AT-SPI walk could only match by name and title, which can
        // read another instance's address bar. Unresolved ownership or ambiguous
        // same-title windows must also rule out guessing a URL from the title.
        if (snapshot is { ProcessIdUnresolved: true })
        {
            return default;
        }

        var atSpiUrl = _atSpiUrlExtractor.TryGetBrowserUrl(
            snapshot?.ProcessName,
            snapshot?.AppId,
            snapshot?.Title,
            isPolling,
            snapshot?.ProcessId,
            snapshot?.WindowId,
            out var unverifiedWindow
        );
        return atSpiUrl is not null || unverifiedWindow
            ? (atSpiUrl, false)
            : (TryInferBrowserUrlFromTitle(snapshot?.Title), true);
    }

    public string? GetFocusedScreenContext(
        string? processName,
        string? title,
        int? processId = null,
        bool processIdUnresolved = false
    )
    {
        return processIdUnresolved
            ? null
            : _atSpiUrlExtractor.TryHarvestFocusedContext(
                processName,
                title,
                SelfAtSpiAppName,
                processId
            );
    }

    /// <summary>
    ///     The current browser extension report for <paramref name="snapshot" />, whose URL (or "no website")
    ///     replaces the address-bar read; null when none covers that window.
    /// </summary>
    public BrowserExtensionReport? GetBrowserExtensionReport(ActiveWindowSnapshot? snapshot)
    {
        return _browserContext?.Current(snapshot);
    }

    /// <summary>
    ///     Forgets <paramref name="url" /> if a dictation read cached it for <paramref name="snapshot" />
    ///     and the caller then rejected it, so polling can't reuse it.
    /// </summary>
    public void ForgetBrowserUrl(ActiveWindowSnapshot snapshot, string url)
    {
        _atSpiUrlExtractor.ForgetCachedUrl(
            snapshot.ProcessName,
            snapshot.AppId,
            snapshot.Title,
            snapshot.ProcessId,
            snapshot.WindowId,
            url
        );
    }

    public IReadOnlyList<string> GetRunningAppProcessNames()
    {
        try
        {
            var ownId = Environment.ProcessId;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.Id != ownId && !string.IsNullOrWhiteSpace(process.MainWindowTitle))
                    {
                        names.Add(process.ProcessName);
                    }
                }
                catch
                {
                    /* best effort */
                }
                finally
                {
                    process.Dispose();
                }
            }

            return names.Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch
        {
            return [];
        }
    }

    public async Task<ActiveWindowSnapshot?> GetActiveWindowSnapshotAsync(CancellationToken ct)
    {
        foreach (var provider in _providers)
        {
            if (!provider.IsApplicable())
            {
                continue;
            }

            try
            {
                // Each provider gets its own per-provider budget so a slow
                // earlier provider can't starve later fallbacks. The caller
                // token is linked so external cancellation (e.g. shutdown) propagates.
                using var perProviderCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perProviderCts.CancelAfter(s_providerSyncBudget);
                var snapshot = await provider
                    .TryGetActiveWindowAsync(perProviderCts.Token)
                    .ConfigureAwait(false);
                if (snapshot is not null)
                {
                    return snapshot;
                }
            }
            catch
            {
                /* provider misbehaved — skip to next */
            }
        }

        return null;
    }

    /// <summary>
    ///     Re-activates the window in <paramref name="snapshot" /> through the provider that
    ///     captured it. False when that provider can't activate windows (only KWin can today).
    /// </summary>
    public async Task<bool> TryActivateSnapshotWindowAsync(
        ActiveWindowSnapshot snapshot,
        CancellationToken ct
    )
    {
        if (string.IsNullOrWhiteSpace(snapshot.WindowId))
        {
            return false;
        }

        var activator = _providers
            .OfType<IActiveWindowActivator>()
            .FirstOrDefault(candidate =>
                candidate is IActiveWindowProvider provider
                && string.Equals(provider.Name, snapshot.Source, StringComparison.OrdinalIgnoreCase)
                && provider.IsApplicable()
            );
        if (activator is null)
        {
            return false;
        }

        try
        {
            return await activator
                .TryActivateWindowAsync(snapshot.WindowId, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Whether the session can activate windows (KWin today). Such a session can also read the active window,
    ///     which GNOME without its extension can't, so a missing snapshot there means no known window.
    /// </summary>
    internal bool CanActivateWindows()
    {
        return _providers
            .OfType<IActiveWindowActivator>()
            .Any(candidate => candidate is IActiveWindowProvider provider && provider.IsApplicable());
    }

    /// <summary>
    ///     The provider that can find and bring forward another app's window in this session, or null where none can
    ///     (GNOME on Wayland). On Wayland xdotool only sees XWayland windows, so only the compositor's own tool counts.
    /// </summary>
    internal TargetAppBackend? GetTargetAppBackend()
    {
        var wayland = _isWaylandSession();
        foreach (var provider in _providers)
        {
            if (provider is IAppWindowLocator locator
                && !(wayland && provider is XdotoolActiveWindowProvider)
                && provider.IsApplicable())
            {
                return new TargetAppBackend(provider, locator);
            }
        }

        return null;
    }

    // kept instance: injected as a DI/test seam by callers
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "kept instance: injected as a DI/test seam")]
    // ReSharper disable once MemberCanBeMadeStatic.Global
    public string? GetActiveWindowId()
    {
        if (!_isXdotoolAvailable)
        {
            return null;
        }

        var windowId = RunXdotool(["getactivewindow"]);
        return string.IsNullOrWhiteSpace(windowId) ? null : windowId;
    }

    // ReSharper disable once UnusedMember.Global  public API surface (window-activation helper paired with GetActiveWindowId); not currently called in-tree
    public bool TryActivateWindow(string? windowId)
    {
        if (string.IsNullOrWhiteSpace(windowId) || !_isXdotoolAvailable)
        {
            return false;
        }

        var exitCode = RunProcess(
            "xdotool",
            ["windowactivate", "--sync", windowId],
            out _
        );
        return exitCode == 0;
    }

    internal static bool IsSupportedBrowserProcess(string? processName)
    {
        return BrowserDescriptorCatalog.ResolveProcessAlias(
            processName,
            BrowserCapabilities.ActiveWindowDetection
        ) is not null;
    }

    internal static BrowserDescriptor? ResolveBrowserDescriptor(
        ActiveWindowSnapshot? snapshot
    )
    {
        return BrowserDescriptorCatalog.ResolveSnapshot(
            snapshot,
            BrowserCapabilities.ActiveWindowDetection
        );
    }

    internal static bool IsSupportedBrowserWindow(string? processName, string? title)
    {
        return BrowserDescriptorCatalog.Resolve(
            processName,
            null,
            title,
            BrowserCapabilities.InteractiveX11Capture
        ) is not null;
    }

    internal static bool IsSupportedBrowserWindow(ActiveWindowSnapshot? snapshot)
    {
        return BrowserDescriptorCatalog.ResolveSnapshot(
            snapshot,
            BrowserCapabilities.InteractiveX11Capture
        ) is not null;
    }

    internal static string? TryInferBrowserProcessNameFromTitle(string? title)
    {
        return BrowserDescriptorCatalog.ResolveTitle(
            title,
            BrowserCapabilities.ActiveWindowDetection
        )?.CanonicalProcessName;
    }

    internal static string? TryInferBrowserUrlFromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        // Zen/Firefox Flatpak builds often report no process name (XWayland surface
        // runs under a sandboxed PID). Title-matching avoids needing to focus the
        // address bar, which would be visible and disruptive.
        var browser = BrowserDescriptorCatalog.ResolveTitle(
            title,
            BrowserCapabilities.ActiveWindowDetection
        );
        if (
            browser?.Id == BrowserDescriptorCatalog.ZenId
            && title.Contains(" Mail", StringComparison.OrdinalIgnoreCase)
        )
        {
            return "https://mail.google.com";
        }

        return null;
    }

    internal static bool IsSupportedBrowserIdentity(string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity))
        {
            return false;
        }

        return BrowserDescriptorCatalog.ResolveProcessAlias(
                   identity,
                   BrowserCapabilities.ActiveWindowDetection
               ) is not null
               || BrowserDescriptorCatalog.ResolveWindowIdentity(
                   identity,
                   BrowserCapabilities.ActiveWindowDetection
               ) is not null
               || BrowserDescriptorCatalog.ResolveTitle(
                   identity,
                   BrowserCapabilities.ActiveWindowDetection
               ) is not null;
    }

    internal static string? SanitizeCapturedBrowserUrl(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || !IsLikelyUrl(trimmed))
        {
            return null;
        }

        return NormalizeUrl(trimmed);
    }

    private static bool IsLikelyUrl(string value)
    {
        if (value.Length is < 3 or > 2048)
        {
            return false;
        }

        if (
            value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        if (value.Contains(' '))
        {
            return false;
        }

        var host = value.Split('/')[0];
        // Address bars show a local server as "localhost:8080/…", with no scheme and no dot.
        return host.Contains('.')
               || host.Split(':')[0].Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || IsSingleLabelHostAddress(value, host);
    }

    // Intranet hosts ("wiki/page", "build-server:8080/…") also have no dot. A port or path is
    // required so a bare word typed into the address bar isn't taken for a URL.
    private static bool IsSingleLabelHostAddress(string value, string host)
    {
        var colon = host.IndexOf(':');
        var name = colon < 0 ? host : host[..colon];
        if (
            name.Length == 0
            || name.All(char.IsAsciiDigit)
            || Uri.CheckHostName(name) != UriHostNameType.Dns
        )
        {
            return false;
        }

        if (colon < 0)
        {
            return value.Length > host.Length;
        }

        var port = host[(colon + 1)..];
        return port.Length is >= 1 and <= 5 && port.All(char.IsAsciiDigit);
    }

    private static string NormalizeUrl(string value)
    {
        if (
            value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
        )
        {
            return value;
        }

        return "https://" + value;
    }

    internal static bool HasState(IReadOnlyList<uint> stateWords, int state)
    {
        var wordIndex = state / 32;
        var bitOffset = state % 32;
        return wordIndex < stateWords.Count && (stateWords[wordIndex] & (1u << bitOffset)) != 0;
    }

    /// <summary>
    ///     Scores an AT-SPI node as a browser URL candidate. Returns
    ///     <see cref="int.MinValue" /> when the text is not a URL. Weights:
    ///     role (EditBar &gt; Entry), focused, editable, Text interface, HTTP
    ///     scheme, path depth, "address" in accessible name.
    /// </summary>
    internal static int ScoreBrowserUrlCandidate(
        int role,
        IReadOnlyList<uint> states,
        string? name,
        string? candidateText,
        IReadOnlyList<string> interfaces
    )
    {
        var sanitized = SanitizeCapturedBrowserUrl(candidateText);
        if (sanitized is null)
        {
            return int.MinValue;
        }

        var score = 100;
        switch (role)
        {
            case AtSpiRoleEditBar:
                score += 120;
                break;
            case AtSpiRoleEntry:
                score += 80;
                break;
        }

        if (HasState(states, AtSpiStateFocused))
        {
            score += 50;
        }

        if (HasState(states, AtSpiStateEditable))
        {
            score += 15;
        }

        if (interfaces.Contains("org.a11y.atspi.Text", StringComparer.Ordinal))
        {
            score += 10;
        }

        if (sanitized.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            score += 10;
        }

        if (sanitized.Contains('/', StringComparison.Ordinal))
        {
            score += 5;
        }

        if (
            !string.IsNullOrWhiteSpace(name)
            && name.Contains("address", StringComparison.OrdinalIgnoreCase)
        )
        {
            score += 40;
        }

        return score;
    }

    private ActiveWindowSnapshot? GetActiveWindowSnapshotSync()
    {
        foreach (var provider in _providers)
        {
            if (!provider.IsApplicable())
            {
                continue;
            }

            using var cts = new CancellationTokenSource(s_providerSyncBudget);
            try
            {
                var snapshot = provider.TryGetActiveWindowAsync(cts.Token).GetAwaiter().GetResult();
                if (snapshot is not null)
                {
                    return snapshot;
                }
            }
            catch
            {
                /* provider misbehaved — skip to next */
            }
        }

        return null;
    }

    private string? TryCaptureBrowserUrl(string windowId)
    {
        string? previousClipboard = null;

        try
        {
            previousClipboard = TryReadClipboardText();

            // Clear first so a failed copy does not return stale clipboard contents.
            if (!TryWriteClipboardText(string.Empty))
            {
                return null;
            }

            if (!SendBrowserAddressBarCaptureKeys(windowId))
            {
                return null;
            }

            var copied = TryReadClipboardText();
            return SanitizeCapturedBrowserUrl(copied);
        }
        finally
        {
            if (previousClipboard is not null)
            {
                TryWriteClipboardText(previousClipboard);
            }
        }
    }

    private bool SendBrowserAddressBarCaptureKeys(string windowId)
    {
        // X11 last-resort: synthesize Ctrl+L (focus address bar) + Ctrl+C,
        // read the clipboard, then Escape to restore caret position.
        if (!RunXdotoolKey(windowId, ["key", "--clearmodifiers", "ctrl+l"]))
        {
            return false;
        }

        Thread.Sleep(60);

        if (!RunXdotoolKey(windowId, ["key", "--clearmodifiers", "ctrl+c"]))
        {
            return false;
        }

        Thread.Sleep(80);

        RunXdotoolKey(windowId, ["key", "Escape"]);
        return true;
    }

    private bool RunXdotoolKey(
        string windowId,
        IReadOnlyList<string> arguments
    )
    {
        List<string> args = ["windowactivate", "--sync", windowId, .. arguments];
        var exitCode = RunProcess("xdotool", args, out _);
        return exitCode == 0;
    }

    private string? TryReadClipboardText()
    {
        var exitCode = RunProcess(
            "xclip",
            ["-selection", "clipboard", "-o"],
            out var output
        );
        return exitCode == 0 ? output : null;
    }

    private bool TryWriteClipboardText(string text)
    {
        var exitCode = RunProcessWithInput(
            "xclip",
            ["-selection", "clipboard"],
            text
        );
        return exitCode == 0;
    }

    private bool CheckXdotoolAvailable()
    {
        return CheckCommandAvailable("xdotool", ["--version"]);
    }

    private bool CheckCommandAvailable(
        string command,
        IReadOnlyList<string> args
    )
    {
        try
        {
            var result = _processRunner.RunProbe(
                new ProcessCommand(command, args),
                new ProcessOneShotOptions(
                    Timeout: TimeSpan.FromSeconds(1),
                    StandardOutput: ProcessCaptureMode.Discard,
                    StandardError: ProcessCaptureMode.Discard
                )
            );
            return result.Succeeded;
        }
        catch
        {
            return false;
        }
    }

    private string? RunXdotool(IReadOnlyList<string> args)
    {
        var exitCode = RunProcess("xdotool", args, out var output);
        return exitCode == 0 ? output?.Trim() : null;
    }

    private int RunProcess(
        string fileName,
        IReadOnlyList<string> args,
        out string? output
    )
    {
        output = null;

        try
        {
            var result = _processRunner.RunProbe(
                new ProcessCommand(fileName, args),
                new ProcessOneShotOptions(
                    Timeout: TimeSpan.FromSeconds(1),
                    StandardError: ProcessCaptureMode.Discard
                )
            );
            output = result.Status == ProcessRunStatus.Exited
                ? result.StandardOutputText
                : null;
            return result.Status == ProcessRunStatus.Exited
                ? result.ExitCode ?? -1
                : -1;
        }
        catch
        {
            return -1;
        }
    }

    private int RunProcessWithInput(
        string fileName,
        IReadOnlyList<string> args,
        string input
    )
    {
        try
        {
            var result = _processRunner.RunProbe(
                new ProcessCommand(fileName, args),
                new ProcessOneShotOptions(
                    Timeout: TimeSpan.FromSeconds(1),
                    StandardInput: new Utf8ProcessInput(input),
                    StandardOutput: ProcessCaptureMode.Discard,
                    StandardError: ProcessCaptureMode.Discard,
                    // xclip leaves a selection-serving daemon holding our pipes; waiting for EOF
                    // would burn the whole timeout and report every clipboard write as failed.
                    PostExitPipePolicy: ProcessPostExitPipePolicy.AbandonAfterGrace
                )
            );
            return result.Status == ProcessRunStatus.Exited
                ? result.ExitCode ?? -1
                : -1;
        }
        catch
        {
            return -1;
        }
    }
}
