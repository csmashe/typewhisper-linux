using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginSDK.Processes;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>
///     Focused AT-SPI walker that pulls the active URL from a browser's address bar.
///     1. Resolve the focused browser descriptor (AT-SPI walks cost 50–200 ms each).
///     2. Polling caches by <c>(descriptor ID, PID, window ID, title)</c>, so one instance's URL never
///        serves another window; dictation always walks, because two tabs can share a title.
///     3. Narrow to the matching AT-SPI app and walk only its tree, skipping other instances of the
///        focused program when its PID is known.
///     4. Score showing/visible entries for likely URL candidates; return the best match.
///     Total walk budget: 2.5 s (the orchestrator's deferred-URL timeout is 4 s).
/// </summary>
public sealed partial class AtSpiUrlExtractor
{
    private const string AtSpiRegistryBusName = "org.a11y.atspi.Registry";
    private const string AtSpiRootPath = "/org/a11y/atspi/accessible/root";
    private const string DbusProxyProcessName = "xdg-dbus-proxy";
    private const int AtSpiStateActive = 1;
    private const int AtSpiStateShowing = 25;
    private const int AtSpiStateVisible = 30;
    private const int AtSpiRoleComboBox = 11;
    private const int AtSpiRoleFrame = 23;

    private const int AtSpiRoleWindow = 69;
    private const int AtSpiRoleEditBar = 77;
    private const int AtSpiRoleEntry = 79;
    private const int AtSpiRoleDocumentWeb = 95;
    private const string AtSpiMatchAll = "1";
    private const string AtSpiMatchAny = "2";

    // AT-SPI Collection rules take state and role sets as bitmaps of 32-bit words.
    private static readonly string s_showingVisibleStateWord =
        ((1u << AtSpiStateShowing) | (1u << AtSpiStateVisible)).ToString();

    private static readonly string[] s_urlFieldRoleWords =
    [
        (1 << AtSpiRoleComboBox).ToString(),
        "0",
        ((1 << (AtSpiRoleEditBar - 64)) | (1 << (AtSpiRoleEntry - 64))).ToString(),
        "0",
    ];

    // Bit 31 makes this word negative; RunBusctlCall passes "--" so busctl reads it as a value.
    private static readonly string[] s_documentWebRoleWords =
        ["0", "0", (1 << (AtSpiRoleDocumentWeb - 64)).ToString(), "0"];

    // Focused-context harvest (Feature 03). Independent of the URL walk: targets the
    // single focused element (+ nearby labels) so Medium/High cleanup can match the
    // spelling of names/identifiers the user is looking at. Every bound is deliberate —
    // the harvest must never add user-perceived latency.
    private const string AtSpiCollectionInterface = "org.a11y.atspi.Collection";

    // AtspiStateType: FOCUSED is 12 (11 is FOCUSABLE — every control is focusable, so matching
    // 11 would harvest the first focusable node, not the one actually in focus).
    private const int AtSpiStateFocused = 12;

    // ATSPI_ROLE_PASSWORD_TEXT — never read (or descend into) a password field.
    private const int AtSpiRolePasswordText = 40;
    private const int HarvestNodeVisitCap = 40;
    private const int HarvestBfsMaxDepth = 12;
    private const int HarvestMaxNearbyLabels = 8;
    private const int HarvestMaxOutputChars = 2500;
    private const int HarvestWindowAncestorCap = 12;

    // Separate, tighter budget than the 2.5 s URL walk: the harvest runs in the
    // background snapshot task and must finish well inside the 4 s stop ceiling.
    private static readonly TimeSpan s_harvestBudget = TimeSpan.FromMilliseconds(1000);

    // Each busctl invocation is a separate process + D-Bus round-trip (50–200 ms each on
    // a busy system). Firefox's URL bar also sits under invisible structural containers, so
    // the walker descends into unseen subtrees — 2.5 s gives headroom while remaining
    // strictly inside the orchestrator's 4 s deferred-URL timeout.
    private static readonly TimeSpan s_walkBudget = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan s_cacheTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_missBackoff = TimeSpan.FromSeconds(10);

    // Diagnostic logging is off by default — flip to true to emit one line per unique
    // walk outcome to the Error Log. Kept as `static readonly` (not `const`) so the
    // compiler doesn't eliminate the LogOnce body as dead code.
    // ReSharper disable once ConvertToConstant.Local — intentionally not const (see above).
    private static readonly bool s_diagnosticLoggingEnabled = false;

    private readonly Lock _cacheLock = new();
    private readonly IErrorLogService? _errorLog;
    private readonly bool _isBusctlAvailable;
    private readonly bool _isGdbusAvailable;
    private readonly IProcessRunner _processRunner;
    private readonly AsyncLocal<CancellationToken> _harvestCallCancellation = new();
    private string? _cachedDescriptorId;
    private int? _cachedProcessId;
    private string? _cachedTitle;
    private string? _cachedUrl;
    private DateTime _cachedUrlAt;
    private string? _cachedWindowId;
    private string? _lastDiagnosticKey;
    private DateTime _missAt;
    private string? _missDescriptorId;
    private int? _missProcessId;
    private bool _missUnverifiedWindow;
    private string? _missTitle;
    private string? _missWindowId;

    // Test seam standing in for the AT-SPI tree walk, so the cache/miss-backoff state machine
    // can be exercised without busctl, gdbus, or a live a11y bus. Always null in production.
    private readonly Func<string, string?>? _walkOverride;

    public AtSpiUrlExtractor()
        : this(new ProcessRunner())
    {
    }

    public AtSpiUrlExtractor(IErrorLogService? errorLog)
        : this(new ProcessRunner(), errorLog)
    {
    }

    public AtSpiUrlExtractor(
        IProcessRunner processRunner,
        IErrorLogService? errorLog = null
    )
    {
        _processRunner = processRunner;
        _errorLog = errorLog;
        _isBusctlAvailable = CheckCommandAvailable("busctl", ["--version"]);
        // gdbus has no --version flag (exits 1 with "Unknown command"). Probe
        // with `help`, which exits 0 and proves the binary is runnable.
        _isGdbusAvailable = CheckCommandAvailable("gdbus", ["help"]);
    }

    internal AtSpiUrlExtractor(
        IProcessRunner processRunner,
        IErrorLogService? errorLog,
        Func<string, string?>? walkOverride
    )
        : this(processRunner, errorLog)
    {
        _walkOverride = walkOverride;
    }

    public string? TryGetBrowserUrl(
        string? focusedProcessName,
        string? focusedTitle,
        bool isPolling = false
    )
    {
        return TryGetBrowserUrl(
            focusedProcessName,
            null,
            focusedTitle,
            isPolling
        );
    }

    /// <summary>
    ///     Drops the cached URL if it is the one a rejected dictation read stored for this
    ///     tab, so polling can't reuse a URL read after a tab switch.
    /// </summary>
    internal void ForgetCachedUrl(
        string? focusedProcessName,
        string? focusedAppId,
        string? focusedTitle,
        int? focusedProcessId,
        string? focusedWindowId,
        string url
    )
    {
        var browser = ResolveBrowserDescriptor(focusedProcessName, focusedAppId, focusedTitle);
        if (browser is null)
        {
            return;
        }

        lock (_cacheLock)
        {
            if (
                !string.Equals(_cachedDescriptorId, browser.Id, StringComparison.OrdinalIgnoreCase)
                || _cachedProcessId != focusedProcessId
                || !string.Equals(_cachedWindowId, focusedWindowId, StringComparison.Ordinal)
                || !string.Equals(_cachedTitle, focusedTitle, StringComparison.Ordinal)
                || !string.Equals(_cachedUrl, url, StringComparison.Ordinal)
            )
            {
                return;
            }

            _cachedDescriptorId = null;
            _cachedProcessId = null;
            _cachedWindowId = null;
            _cachedTitle = null;
            _cachedUrl = null;
            _cachedUrlAt = default;
        }
    }

    internal string? TryGetBrowserUrl(
        string? focusedProcessName,
        string? focusedAppId,
        string? focusedTitle,
        bool isPolling = false,
        int? focusedProcessId = null,
        string? focusedWindowId = null
    )
    {
        return TryGetBrowserUrl(
            focusedProcessName,
            focusedAppId,
            focusedTitle,
            isPolling,
            focusedProcessId,
            focusedWindowId,
            out _
        );
    }

    /// <summary>
    ///     Reads the address bar and sets <paramref name="unverifiedWindow"/> when
    ///     ownership or focus could not be established and a title guess would be unsafe.
    /// </summary>
    internal string? TryGetBrowserUrl(
        string? focusedProcessName,
        string? focusedAppId,
        string? focusedTitle,
        bool isPolling,
        int? focusedProcessId,
        string? focusedWindowId,
        out bool unverifiedWindow
    )
    {
        unverifiedWindow = false;
        var browser = ResolveBrowserDescriptor(
            focusedProcessName,
            focusedAppId,
            focusedTitle
        );

        if (browser is null)
        {
            return null;
        }

        // Same-title tabs share a cache key, so only polling uses the cache and miss backoff.
        // Dictation records the URL in history and profile matching, so it always walks.
        // Chromium windows in the same process can have identical titles even
        // across normal and private browsing. A PID alone cannot key those polls.
        var canCache = browser.EngineFamily != BrowserEngineFamily.Chromium
            || !string.IsNullOrWhiteSpace(focusedWindowId);
        if (isPolling && canCache)
        {
            lock (_cacheLock)
            {
                var now = DateTime.UtcNow;

                if (
                    _cachedUrl is not null
                    && string.Equals(
                        _cachedDescriptorId,
                        browser.Id,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && _cachedProcessId == focusedProcessId
                    && string.Equals(_cachedWindowId, focusedWindowId, StringComparison.Ordinal)
                    && string.Equals(_cachedTitle, focusedTitle, StringComparison.Ordinal)
                    && now - _cachedUrlAt < s_cacheTtl
                )
                {
                    return _cachedUrl;
                }

                if (
                    string.Equals(_missDescriptorId, browser.Id, StringComparison.OrdinalIgnoreCase)
                    && _missProcessId == focusedProcessId
                    && string.Equals(_missWindowId, focusedWindowId, StringComparison.Ordinal)
                    && string.Equals(_missTitle, focusedTitle, StringComparison.Ordinal)
                    && now - _missAt < s_missBackoff
                )
                {
                    unverifiedWindow = _missUnverifiedWindow;
                    return null;
                }
            }
        }

        string? url;
        var stats = new WalkStats();
        var budgetExhausted = false;

        if (_walkOverride is not null)
        {
            url = _walkOverride(browser.CanonicalProcessName);
        }
        else
        {
            if (!_isBusctlAvailable || !_isGdbusAvailable)
            {
                LogOnce("AT-SPI URL walk skipped: busctl/gdbus not on PATH.");
                return null;
            }

            var address = GetAtSpiBusAddress();
            if (string.IsNullOrWhiteSpace(address))
            {
                LogOnce("AT-SPI URL walk skipped: a11y bus address not resolvable via gdbus.");
                return null;
            }

            using var cts = new CancellationTokenSource(s_walkBudget);
            url = WalkForUrl(
                address,
                browser,
                focusedProcessName,
                focusedProcessId,
                focusedTitle,
                stats,
                cts.Token
            );
            budgetExhausted = cts.IsCancellationRequested;
        }

        unverifiedWindow = stats.UnverifiedWindow;
        if (!canCache)
            return url;

        lock (_cacheLock)
        {
            // Only cache successes — caching null here would re-key a still-valid previous
            // URL. Misses are tracked separately so a title change retries immediately.
            if (!string.IsNullOrWhiteSpace(url))
            {
                _cachedDescriptorId = browser.Id;
                _cachedProcessId = focusedProcessId;
                _cachedWindowId = focusedWindowId;
                _cachedTitle = focusedTitle;
                _cachedUrl = url;
                _cachedUrlAt = DateTime.UtcNow;
                _missDescriptorId = null;
                _missProcessId = null;
                _missWindowId = null;
                _missTitle = null;
                _missAt = default;
                _missUnverifiedWindow = false;
            }
            else if (isPolling)
            {
                // Dictation misses must not throttle the next poll on this (descriptor, title).
                _missDescriptorId = browser.Id;
                _missProcessId = focusedProcessId;
                _missWindowId = focusedWindowId;
                _missTitle = focusedTitle;
                _missAt = DateTime.UtcNow;
                _missUnverifiedWindow = stats.UnverifiedWindow;
            }
            else if (stats.UnverifiedWindow
                && _missDescriptorId == browser.Id && _missProcessId == focusedProcessId
                && _missWindowId == focusedWindowId && _missTitle == focusedTitle)
            {
                // A prior polling miss may still allow a title guess. Do not
                // resurrect it after a live walk found an ambiguous window.
                _missUnverifiedWindow = true;
            }

            // A walk that could no longer tie the bus app to this window outranks a URL it
            // cached earlier, so polling must not keep serving that URL.
            if (
                string.IsNullOrWhiteSpace(url)
                && stats.UnverifiedWindow
                && string.Equals(_cachedDescriptorId, browser.Id, StringComparison.OrdinalIgnoreCase)
                && _cachedProcessId == focusedProcessId
                && string.Equals(_cachedWindowId, focusedWindowId, StringComparison.Ordinal)
                && string.Equals(_cachedTitle, focusedTitle, StringComparison.Ordinal)
            )
            {
                _cachedUrl = null;
                _cachedUrlAt = default;
            }
        }

        // Guarded here too, not just inside LogOnce: building the line is StringBuilder and
        // LINQ work on every walk, and this runs in the dictation path.
        if (s_diagnosticLoggingEnabled)
        {
            LogOnce(
                BuildDiagnosticLine(
                    browser.CanonicalProcessName,
                    focusedTitle,
                    stats,
                    url,
                    budgetExhausted
                )
            );
        }

        return url;
    }

    /// <summary>
    ///     Harvests a bounded snippet of the focused element's text (+ nearby labels) so the
    ///     cleanup LLM can match the spelling of proper nouns / identifiers on screen. Opt-in
    ///     and gated by the caller; this method assumes the toggle is already effective.
    ///     Returns null instantly when busctl/gdbus is unavailable or the app exposes no a11y
    ///     tree. Password fields are never read. Hard caps: ~1 s wall-clock, ~40 node visits,
    ///     ~2500-char output.
    /// </summary>
    public string? TryHarvestFocusedContext(
        string? processName,
        string? title,
        string? selfAppName,
        int? processId = null
    )
    {
        if (!_isBusctlAvailable || !_isGdbusAvailable
            || string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        using var cts = new CancellationTokenSource(s_harvestBudget);
        var previousCancellation = _harvestCallCancellation.Value;
        _harvestCallCancellation.Value = cts.Token;
        try
        {
            // Resolve through the current injected runner. A lock/unlock or accessibility-bus
            // restart must not leave a cached missing/stale address attached to future captures.
            var address = GetAtSpiBusAddress();
            cts.Token.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(address)
                ? null
                : HarvestFocusedContext(address, processName, processId, title, selfAppName, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AtSpiUrlExtractor] Focused-context harvest failed: {ex.Message}");
            return null;
        }
        finally
        {
            _harvestCallCancellation.Value = previousCancellation;
        }
    }

    private string? HarvestFocusedContext(
        string address,
        string? processName,
        int? processId,
        string? title,
        string? selfAppName,
        CancellationToken ct
    )
    {
        var remainingVisits = HarvestNodeVisitCap;

        // Process and window title are both required before any text can be harvested.
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator -- body has early-return, ref-counter mutation, and per-app subprocess calls; a LINQ rewrite would obscure the bounded walk
        foreach (
            var app in GetAccessibleChildren(
                address,
                new AccessibleRef(AtSpiRegistryBusName, AtSpiRootPath)
            )
        )
        {
            if (ct.IsCancellationRequested || remainingVisits <= 0)
            {
                break;
            }

            var appName = GetAccessibleName(address, app);
            if (IsSelfApp(appName, selfAppName))
            {
                continue;
            }

            if (
                !IsFocusTargetApp(appName, processName, title)
                || IsAppOwnedByAnotherInstance(address, app, processName, processId)
            )
            {
                continue;
            }

            var focused = FindFocusedElement(address, app, ref remainingVisits, ct);
            if (focused is null)
            {
                continue;
            }

            // An app node hosts every window of the process (all Firefox windows share one app
            // node), so the focused element could belong to a different window of the same app
            // if focus moved. When we know the recorded window's title, require the focused
            // node's top-level frame title to relate to it before reading — otherwise a focus
            // switch to another same-app window could feed unrelated on-screen text into cleanup.
            if (!FocusedNodeBelongsToWindow(address, app, focused.Value, title, ref remainingVisits, ct))
            {
                continue;
            }

            var context = ReadFocusedContext(address, focused.Value, ref remainingVisits, ct);
            if (!string.IsNullOrWhiteSpace(context))
            {
                return context;
            }
        }

        return null;
    }

    private static bool IsSelfApp(string? appName, string? selfAppName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            return false;
        }

        if (
            !string.IsNullOrWhiteSpace(selfAppName)
            && appName.Contains(selfAppName, StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        return appName.Contains("typewhisper", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFocusTargetApp(string? appName, string? processHint, string? title)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            return false;
        }

        // Exact app-identity match only — deliberately NOT IsMatchingApp: its browser-family
        // aliasing (Edge ↔ Chrome ↔ Brave all "chromium") could harvest a *different* browser's
        // focused window, and screen text is privacy-sensitive. Family bridging is fine for the
        // URL walk (one app on the bus) but wrong when scoping a capture to the recorded window.
        if (
            !string.IsNullOrWhiteSpace(processHint)
            && string.Equals(appName, processHint, StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        // The AT-SPI app Name often differs from the process name but appears in the window
        // title (process "code" ↔ Name "Visual Studio Code" ↔ title "file — Visual Studio Code").
        // Require the Name to be a *trailing* segment of the title — window titles conventionally
        // end with the app name — rather than any substring, so an app merely *mentioned*
        // mid-title (a document/tab named after another app) can't be mistaken for the window.
        return !string.IsNullOrWhiteSpace(title)
               && appName.Length >= 3
               && title.TrimEnd().EndsWith(appName, StringComparison.OrdinalIgnoreCase);
    }

    private AccessibleRef? FindFocusedElement(
        string address,
        AccessibleRef app,
        ref int remainingVisits,
        CancellationToken ct
    )
    {
        // Fast path: a single Collection.GetMatches round trip returns the focused node
        // directly (traverse=true searches the whole app subtree). Validate the returned
        // node actually reports STATE_FOCUSED so a malformed/garbage result can't leak.
        // ThrowIfCancellationRequested before each subprocess call keeps a hung a11y app from
        // accumulating multiple ~1 s busctl waits past the harvest budget (caught at the top).
        ct.ThrowIfCancellationRequested();
        var interfaces = GetAccessibleInterfaces(address, app);
        var match = interfaces.Contains(AtSpiCollectionInterface, StringComparer.Ordinal)
            ? TryGetCollectionFocusedMatch(address, app)
            : null;
        if (
            match is not null
            && !ct.IsCancellationRequested
            && ActiveWindowService.HasState(
                GetAccessibleState(address, match.Value),
                AtSpiStateFocused
            )
        )
        {
            return match;
        }

        // Fallback: tightly-bounded BFS for the first STATE_FOCUSED node.
        ct.ThrowIfCancellationRequested();
        return FindFocusedNodeBfs(address, app, ref remainingVisits, ct);
    }

    private AccessibleRef? TryGetCollectionFocusedMatch(string address, AccessibleRef app)
    {
        // Empty attribute/role/interface sets need MatchAll and sorting needs CANONICAL (1):
        // at-spi2-atk rejects INVALID (0) for either and returns no matches.
        var output = RunBusctlCall(
            address,
            app.BusName,
            app.ObjectPath,
            AtSpiCollectionInterface,
            "GetMatches",
            "(aiia{ss}iaiiasib)uib",
            // states: FOCUSED, match any
            "2", (1 << AtSpiStateFocused).ToString(), "0", AtSpiMatchAny,
            // attributes, roles, interfaces: none, match all; invert: false
            "0", AtSpiMatchAll, "0", AtSpiMatchAll, "0", AtSpiMatchAll, "false",
            // Sort canonical, first match only, traverse.
            "1", "1", "true"
        );
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var values = ParseQuotedStrings(output);
        return values.Count >= 2 ? new AccessibleRef(values[0], values[1]) : null;
    }

    private AccessibleRef? FindFocusedNodeBfs(
        string address,
        AccessibleRef app,
        ref int remainingVisits,
        CancellationToken ct
    )
    {
        var queue = new Queue<(AccessibleRef Node, int Depth)>();
        queue.Enqueue((app, 0));

        while (queue.Count > 0 && remainingVisits > 0)
        {
            if (ct.IsCancellationRequested)
            {
                return null;
            }

            var (node, depth) = queue.Dequeue();
            remainingVisits--;

            var states = GetAccessibleState(address, node);
            if (ActiveWindowService.HasState(states, AtSpiStateFocused))
            {
                return node;
            }

            if (depth >= HarvestBfsMaxDepth || ct.IsCancellationRequested)
            {
                continue;
            }

            foreach (var child in GetAccessibleChildren(address, node))
            {
                queue.Enqueue((child, depth + 1));
            }
        }

        return null;
    }

    private string? ReadFocusedContext(
        string address,
        AccessibleRef focused,
        ref int remainingVisits,
        CancellationToken ct
    )
    {
        // Cancellation checks before each subprocess call keep the harvest inside its budget
        // even if this app's a11y calls block (each check throws to the top-level catch).
        ct.ThrowIfCancellationRequested();
        var interfaces = GetAccessibleInterfaces(address, focused);
        ct.ThrowIfCancellationRequested();
        var role = GetAccessibleRole(address, focused);
        if (IsPasswordTextRole(role))
        {
            // Never read a password field, and never descend to its labels.
            return null;
        }

        var raw = new List<string?>
        {
            TryGetAccessibleText(address, focused, interfaces, HarvestMaxOutputChars)
            ?? GetAccessibleName(address, focused),
        };

        // Nearby labels: the focused node's parent's showing+visible, text-bearing children.
        ct.ThrowIfCancellationRequested();
        var parent = GetAccessibleParent(address, focused);
        // ReSharper disable once InvertIf -- inverting to a guard would duplicate the trailing CombineFocusedSnippets return; the single-return form is clearer
        if (parent is not null)
        {
            var labels = 0;
            foreach (var sibling in GetAccessibleChildren(address, parent.Value))
            {
                if (
                    ct.IsCancellationRequested
                    || labels >= HarvestMaxNearbyLabels
                    || remainingVisits <= 0
                )
                {
                    break;
                }

                if (sibling.Equals(focused))
                {
                    continue;
                }

                remainingVisits--;
                var states = GetAccessibleState(address, sibling);
                if (
                    !ActiveWindowService.HasState(states, AtSpiStateShowing)
                    || !ActiveWindowService.HasState(states, AtSpiStateVisible)
                )
                {
                    continue;
                }

                // Never read a password field's text/name, even as a "nearby label": a
                // password input sitting next to the focused control would otherwise be
                // captured and forwarded to LLM cleanup. Same guard as the focused node.
                ct.ThrowIfCancellationRequested();
                if (IsPasswordTextRole(GetAccessibleRole(address, sibling)))
                {
                    continue;
                }

                var siblingInterfaces = GetAccessibleInterfaces(address, sibling);
                var siblingText =
                    TryGetAccessibleText(address, sibling, siblingInterfaces, HarvestMaxOutputChars)
                    ?? GetAccessibleName(address, sibling);
                if (string.IsNullOrWhiteSpace(siblingText))
                {
                    continue;
                }

                raw.Add(siblingText);
                labels++;
            }
        }

        return CombineFocusedSnippets(raw, HarvestMaxOutputChars);
    }

    /// <summary>
    ///     Confirms the focused node lives under the recorded window: walk up to the nearest
    ///     frame/window ancestor and require its title to relate to <paramref name="recordedTitle" />.
    ///     Missing titles or an unconfirmed frame reject capture before any element text is read.
    ///     A title is not a window identity, so another top-level window of
    ///     <paramref name="app" /> with a related title also rejects: either could be the focused one.
    /// </summary>
    private bool FocusedNodeBelongsToWindow(
        string address,
        AccessibleRef app,
        AccessibleRef focused,
        string? recordedTitle,
        ref int remainingVisits,
        CancellationToken ct
    )
    {
        if (string.IsNullOrWhiteSpace(recordedTitle))
        {
            return false;
        }

        var node = focused;
        for (var i = 0; i < HarvestWindowAncestorCap && remainingVisits > 0; i++)
        {
            ct.ThrowIfCancellationRequested();
            remainingVisits--;
            var role = GetAccessibleRole(address, node);
            if (IsPasswordTextRole(role))
            {
                return false;
            }

            if (role is AtSpiRoleFrame or AtSpiRoleWindow)
            {
                var frameTitle = GetAccessibleName(address, node);
                return !string.IsNullOrWhiteSpace(frameTitle)
                       && TitlesRelate(frameTitle, recordedTitle)
                       && !HasOtherWindowWithRelatedTitle(address, app, node, recordedTitle, ref remainingVisits, ct);
            }

            ct.ThrowIfCancellationRequested();
            var parent = GetAccessibleParent(address, node);
            if (parent is null)
            {
                break;
            }

            node = parent.Value;
        }

        return false;
    }

    /// <summary>
    ///     True when another top-level window of <paramref name="app" /> has a title relating to
    ///     <paramref name="recordedTitle" />, or when the visit budget runs out before that is ruled out.
    /// </summary>
    private bool HasOtherWindowWithRelatedTitle(
        string address,
        AccessibleRef app,
        AccessibleRef frame,
        string recordedTitle,
        ref int remainingVisits,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        var windows = TryGetAccessibleChildren(address, app);
        // The frame is itself one of the app's windows, so an empty list means the lookup failed.
        if (windows is null || windows.Count == 0)
        {
            return true;
        }

        // ReSharper disable once ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator -- the body spends the shared visit budget per window; LINQ would hide that.
        foreach (var window in windows)
        {
            if (window == frame)
            {
                continue;
            }

            if (remainingVisits-- <= 0)
            {
                return true;
            }

            ct.ThrowIfCancellationRequested();
            // A failed read is null, while an untitled window is "": the unread one could share the title.
            var title = GetAccessibleName(address, window);
            if (title is null || TitlesRelate(title, recordedTitle) || HasPrivateWindowDecoration(title, recordedTitle))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     True when the AT-SPI frame Name is the recorded window title. Toolkits expose the title
    ///     verbatim, so a containing title (“Report private”) is a different same-app window; only
    ///     KWin's duplicate-caption suffix (“Report &lt;2&gt;”) on the recorded title is tolerated.
    /// </summary>
    internal static bool TitlesRelate(string? frameTitle, string? recordedTitle)
    {
        var frame = frameTitle?.Trim();
        var recorded = recordedTitle?.Trim();
        if (string.IsNullOrEmpty(frame) || string.IsNullOrEmpty(recorded))
        {
            return false;
        }

        if (string.Equals(frame, recorded, StringComparison.Ordinal))
        {
            return true;
        }

        var duplicateSuffix = KWinDuplicateCaptionSuffixRegex().Match(recorded);
        return duplicateSuffix.Success
               && string.Equals(frame, recorded[..duplicateSuffix.Index], StringComparison.Ordinal);
    }

    /// <summary>
    ///     Collapses whitespace, drops adjacent duplicate snippets, and hard-caps the joined
    ///     length. Pure so the harvest's text-shaping is unit-testable without a live bus.
    /// </summary>
    internal static string? CombineFocusedSnippets(IReadOnlyList<string?> rawSnippets, int maxChars)
    {
        var collected = new List<string>();
        var total = 0;
        foreach (var raw in rawSnippets)
        {
            if (total >= maxChars)
            {
                break;
            }

            var snippet = CollapseWhitespace(raw);
            if (snippet.Length == 0)
            {
                continue;
            }

            // Drop adjacent repeats (a labelled field often exposes its label twice).
            if (collected.Count > 0 && string.Equals(collected[^1], snippet, StringComparison.Ordinal))
            {
                continue;
            }

            var separatorLength = collected.Count > 0 ? 1 : 0;
            var budget = maxChars - total - separatorLength;
            if (budget <= 0)
            {
                break;
            }

            if (snippet.Length > budget)
            {
                snippet = snippet[..budget];
            }

            collected.Add(snippet);
            total += snippet.Length + separatorLength;
        }

        return collected.Count == 0 ? null : string.Join('\n', collected);
    }

    internal static string CollapseWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    internal static bool IsPasswordTextRole(int role)
    {
        return role == AtSpiRolePasswordText;
    }

    private AccessibleRef? GetAccessibleParent(string address, AccessibleRef node)
    {
        var output = RunBusctlGetProperty(
            address,
            node.BusName,
            node.ObjectPath,
            "org.a11y.atspi.Accessible",
            "Parent"
        );
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var values = ParseQuotedStrings(output);
        if (values.Count < 2)
        {
            return null;
        }

        var busName = values[0];
        var path = values[1];
        // A null parent is reported as an empty bus name / the "…/null" sentinel path.
        if (string.IsNullOrEmpty(busName) || path.EndsWith("/null", StringComparison.Ordinal))
        {
            return null;
        }

        return new AccessibleRef(busName, path);
    }

    private void LogOnce(string message)
    {
        if (!s_diagnosticLoggingEnabled)
        {
            return;
        }

        if (_errorLog is null)
        {
            return;
        }

        // Dedup by full message content — same window walking to the
        // same outcome should only log once, but a state change (apps-seen
        // count, walker scoring, URL appearing) is interesting and must
        // not be suppressed.
        lock (_cacheLock)
        {
            if (_lastDiagnosticKey == message)
            {
                return;
            }

            _lastDiagnosticKey = message;
        }

        _errorLog.AddEntry(message, ErrorCategory.Detection);
    }

    private static string BuildDiagnosticLine(
        string processHint,
        string? title,
        WalkStats stats,
        string? url,
        bool walkCancelled
    )
    {
        var sb = new StringBuilder();
        sb.Append("AT-SPI URL walk: process=").Append(processHint);
        if (!string.IsNullOrWhiteSpace(title))
        {
            sb.Append(" title='");
            sb.Append(title.Length > 60 ? title[..60] + "…" : title);
            sb.Append('\'');
        }

        sb.Append(" apps-seen=").Append(stats.AppsSeen.Count);
        if (stats.MatchedApp is null)
        {
            sb.Append(" matched-app=none seen=[");
            sb.Append(string.Join(",", stats.AppsSeen.Take(8)));
            if (stats.AppsSeen.Count > 8)
            {
                sb.Append(",…");
            }

            sb.Append(']');
        }
        else
        {
            sb.Append(" matched-app='").Append(stats.MatchedApp).Append('\'');
            sb.Append(" active-window=").Append(stats.WindowFound ? "yes" : "no");
            sb.Append(" nodes-walked=").Append(stats.NodesWalked);
            sb.Append(" best-score=")
                .Append(stats.BestScore == int.MinValue ? "n/a" : stats.BestScore.ToString());
            if (!string.IsNullOrWhiteSpace(stats.BestCandidate))
            {
                sb.Append(" best-candidate='");
                var snippet =
                    stats.BestCandidate.Length > 80
                        ? stats.BestCandidate[..80] + "…"
                        : stats.BestCandidate;
                sb.Append(snippet);
                sb.Append('\'');
            }
        }

        sb.Append(" walk-cancelled=").Append(walkCancelled);
        sb.Append(" result=");
        sb.Append(string.IsNullOrEmpty(url) ? "null" : url);
        return sb.ToString();
    }

    private string? WalkForUrl(
        string address,
        BrowserDescriptor focusedBrowser,
        string? focusedProcessName,
        int? focusedProcessId,
        string? focusedTitle,
        WalkStats stats,
        CancellationToken ct
    )
    {
        // Establish identity across all eligible app roots before reading any
        // address bar. An incomplete walk cannot establish uniqueness.
        var apps = TryGetAccessibleChildren(address, new AccessibleRef(AtSpiRegistryBusName, AtSpiRootPath));
        if (apps is null)
            return Unverified();

        var frames = new List<(AccessibleRef Node, string Title)>();
        foreach (var app in apps)
        {
            if (ct.IsCancellationRequested || GetAccessibleName(address, app) is not { } appName)
                return Unverified();

            stats.AppsSeen.Add(appName);
            if (!IsMatchingApp(appName, focusedBrowser))
                continue;

            if (IsAppOwnedByAnotherInstance(address, app, focusedProcessName, focusedProcessId))
            {
                stats.UnverifiedWindow = true;
                continue;
            }

            stats.MatchedApp = appName;
            if (!CollectBrowserWindows(address, app, frames, ct))
                return Unverified();
        }

        if (frames.Count == 0)
            return stats.MatchedApp is null ? null : Unverified();

        // Chrome can leave ACTIVE set on an unrelated window. A matching
        // title takes priority, but it must compete with its private twin.
        var chromium = focusedBrowser.EngineFamily == BrowserEngineFamily.Chromium;
        var matches = frames.Where(frame => BrowserTitlesRelate(frame.Title, focusedTitle, chromium)).ToList();
        // Chromium localizes the Incognito suffix. An unknown decoration
        // might be another matching window, but cannot prove a match itself.
        if (chromium && frames.Except(matches).Any(frame => HasPrivateWindowDecoration(frame.Title, focusedTitle)))
            return Unverified();

        var candidates = matches.Count > 0 ? matches : frames;
        var window = matches.Count == 1 ? matches[0].Node : SingleActiveWindow(address, candidates, ct);
        if (window is null || ct.IsCancellationRequested)
            return Unverified();

        stats.WindowFound = true;
        var url = FindUrlInVisibleEntries(address, window.Value, stats, ct)
            ?? FindLikelyBrowserUrlInSubtree(address, window.Value, stats, ct);

        // The compositor snapshot cannot always distinguish a same-title switch.
        if (ct.IsCancellationRequested || (candidates.Count > 1
            && SingleActiveWindow(address, candidates, ct) != window))
            return Unverified();

        return url;

        string? Unverified()
        {
            stats.UnverifiedWindow = true;
            return null;
        }
    }

    // Two instances of a browser can share a name and window title while only one is on the a11y
    // bus; without this, focusing the other would read that one's URL and context.
    private bool IsAppOwnedByAnotherInstance(
        string address,
        AccessibleRef app,
        string? focusedProcessName,
        int? focusedProcessId
    )
    {
        // A snapshot without a PID (the provider couldn't report one) keeps the name-and-title match.
        if (focusedProcessId is not > 0)
        {
            return false;
        }

        var appProcessId = ParseLastInt(
            RunBusctlCall(
                address,
                "org.freedesktop.DBus",
                "/org/freedesktop/DBus",
                "org.freedesktop.DBus",
                "GetConnectionUnixProcessID",
                "s",
                app.BusName
            )
        );
        return IsAnotherInstance(
            focusedProcessId.Value,
            focusedProcessName,
            appProcessId > 0
                ? TryReadProcessIdentity(appProcessId) ?? new ProcessIdentity(appProcessId, null, null)
                : null,
            ScanProcesses
        );
    }

    /// <summary>
    ///     A process as <c>/proc/&lt;pid&gt;/status</c> describes it. <see cref="NamespacePid" /> is
    ///     its PID in the innermost PID namespace, set only when that namespace isn't the host's.
    /// </summary>
    internal readonly record struct ProcessIdentity(int ProcessId, int? NamespacePid, string? Name);

    /// <summary>
    ///     The processes a <c>/proc</c> scan read. <see cref="IsComplete" /> is false when the scan
    ///     failed or skipped a live process it couldn't read, so a process may be missing.
    /// </summary>
    internal sealed record ProcessScan(IReadOnlyList<ProcessIdentity> Processes, bool IsComplete);

    /// <summary>
    ///     True unless the a11y app's process can be tied to the focused window, so a URL or
    ///     context is never borrowed from another instance of the focused program.
    ///     <para>
    ///         <c>_NET_WM_PID</c> may be a host PID or, for a sandboxed app, a namespace-local one,
    ///         and the scan can't say which. Every process with that number at host or innermost
    ///         namespace level is a possible owner of the focused window.
    ///     </para>
    ///     <para>
    ///         An app whose process has the focused PID matches only when a complete scan saw it
    ///         and no other possible owner is the same program or has no readable name.
    ///         Any other app is rejected when it's the same program as a possible owner, when an
    ///         owner's name is unknown, or when the scan is incomplete or found no owner (the
    ///         snapshot's name alone doesn't count). So is an app whose bus connection has no known
    ///         process (<paramref name="app" /> is null). A process that can't be attributed to any
    ///         program, Flatpak's <c>xdg-dbus-proxy</c> or one with no readable name, is kept as before.
    ///     </para>
    /// </summary>
    internal static bool IsAnotherInstance(
        int focusedProcessId,
        string? focusedProcessName,
        ProcessIdentity? app,
        Func<ProcessScan> scanProcesses
    )
    {
        if (app is not { } appProcess)
        {
            return true;
        }

        if (HasProcessId(appProcess, focusedProcessId))
        {
            if (string.IsNullOrWhiteSpace(appProcess.Name))
            {
                return true;
            }

            // An unnamed process with the PID could be another instance of this program.
            var scan = scanProcesses();
            return !scan.IsComplete
                   || scan.Processes.All(p => p.ProcessId != appProcess.ProcessId)
                   || scan.Processes.Any(p =>
                       p.ProcessId != appProcess.ProcessId
                       && HasProcessId(p, focusedProcessId)
                       && (string.IsNullOrWhiteSpace(p.Name) || IsSameProgram(p.Name, appProcess.Name))
                   );
        }

        if (string.IsNullOrWhiteSpace(appProcess.Name)
            || string.Equals(appProcess.Name, DbusProxyProcessName, StringComparison.Ordinal))
        {
            return false;
        }

        var processes = scanProcesses();
        if (!processes.IsComplete)
        {
            return true;
        }

        var ownerNames = processes.Processes
            .Where(p => HasProcessId(p, focusedProcessId))
            .Select(p => p.Name)
            .ToList();
        // The snapshot's name may be stale, so it can't stand in for an owner the scan didn't find.
        if (ownerNames.Count == 0)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(focusedProcessName))
        {
            ownerNames.Add(focusedProcessName);
        }

        return ownerNames.Any(name => string.IsNullOrWhiteSpace(name) || IsSameProgram(appProcess.Name, name));
    }

    private static bool HasProcessId(ProcessIdentity process, int processId)
    {
        return process.ProcessId == processId || process.NamespacePid == processId;
    }

    private static bool IsSameProgram(string? processName, string? otherProcessName)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(otherProcessName))
        {
            return false;
        }

        if (string.Equals(processName, otherProcessName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var browser = BrowserDescriptorCatalog.ResolveProcessAlias(
            processName,
            BrowserCapabilities.AtSpiExtraction
        );
        return browser is not null
               && browser.Id
               == BrowserDescriptorCatalog.ResolveProcessAlias(
                   otherProcessName,
                   BrowserCapabilities.AtSpiExtraction
               )?.Id;
    }

    private static ProcessScan ScanProcesses()
    {
        List<string> entries;
        try
        {
            entries = Directory.EnumerateDirectories("/proc").ToList();
        }
        catch
        {
            return new ProcessScan([], false);
        }

        var processes = new List<ProcessIdentity>(entries.Count);
        var isComplete = true;
        foreach (var entry in entries)
        {
            if (!int.TryParse(Path.GetFileName(entry), out var pid))
            {
                continue;
            }

            if (TryReadProcessIdentity(pid) is { } identity)
            {
                processes.Add(identity);
            }
            // A process that exited mid-scan owns no window; one still there might be the other instance.
            else if (Directory.Exists(entry))
            {
                isComplete = false;
            }
        }

        return new ProcessScan(processes, isComplete);
    }

    // "Name:" is the comm; "NSpid:" lists the PID in each nested namespace, innermost last.
    private static ProcessIdentity? TryReadProcessIdentity(int pid)
    {
        try
        {
            string? name = null;
            int? namespacePid = null;
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
            {
                if (line.StartsWith("Name:", StringComparison.Ordinal))
                {
                    name = line["Name:".Length..].Trim();
                }
                else if (line.StartsWith("NSpid:", StringComparison.Ordinal))
                {
                    var levels = line["NSpid:".Length..]
                        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (levels.Length > 1 && int.TryParse(levels[^1], out var innermost))
                    {
                        namespacePid = innermost;
                    }

                    break;
                }
            }

            return new ProcessIdentity(pid, namespacePid, string.IsNullOrEmpty(name) ? null : name);
        }
        catch
        {
            return null;
        }
    }

    internal static BrowserDescriptor? ResolveBrowserDescriptor(
        string? focusedProcessName,
        string? focusedAppId,
        string? focusedTitle
    )
    {
        return BrowserDescriptorCatalog.Resolve(
            focusedProcessName,
            focusedAppId,
            focusedTitle,
            BrowserCapabilities.AtSpiExtraction
        );
    }

    internal static bool IsMatchingApp(string? identity, BrowserDescriptor focusedBrowser)
    {
        var applicationBrowser = BrowserDescriptorCatalog.ResolveWindowIdentity(
            identity,
            BrowserCapabilities.AtSpiExtraction
        );
        return applicationBrowser?.Id == focusedBrowser.Id;
    }

    private static bool HasPrivateWindowDecoration(string title, string? focusedTitle)
    {
        var frame = title.TrimEnd();
        var suffix = frame.LastIndexOfAny(['(', '（']);
        return suffix > 0 && frame[^1] is ')' or '）' && TitlesRelate(frame[..suffix], focusedTitle);
    }

    private static bool BrowserTitlesRelate(string title, string? focusedTitle, bool includeIncognito)
    {
        const string suffix = " (Incognito)";
        return TitlesRelate(title, focusedTitle)
            || (includeIncognito && title.EndsWith(suffix, StringComparison.Ordinal)
                && TitlesRelate(title[..^suffix.Length], focusedTitle));
    }

    private bool CollectBrowserWindows(string address, AccessibleRef root,
        List<(AccessibleRef Node, string Title)> frames, CancellationToken ct, int depth = 0)
    {
        if (ct.IsCancellationRequested || TryGetAccessibleChildren(address, root) is not { } children)
            return false;
        if (depth >= 3)
            return children.Count == 0;

        foreach (var child in children)
        {
            if (ct.IsCancellationRequested)
                return false;

            switch (GetAccessibleRole(address, child))
            {
                case 0:
                    return false;
                case AtSpiRoleFrame or AtSpiRoleWindow:
                    if (GetAccessibleName(address, child) is not { } title)
                        return false;
                    frames.Add((child, title));
                    break;
                default:
                    if (!CollectBrowserWindows(address, child, frames, ct, depth + 1))
                        return false;
                    break;
            }
        }

        return true;
    }

    private AccessibleRef? SingleActiveWindow(string address,
        List<(AccessibleRef Node, string Title)> candidates, CancellationToken ct)
    {
        AccessibleRef? active = null;
        foreach (var (node, _) in candidates)
        {
            if (ct.IsCancellationRequested)
                return null;
            var states = GetAccessibleState(address, node);
            if (states.Length == 0)
                return null;
            if (!ActiveWindowService.HasState(states, AtSpiStateActive))
                continue;
            if (active is not null)
                return null;
            active = node;
        }

        return ct.IsCancellationRequested ? null : active;
    }

    private string? FindLikelyBrowserUrlInSubtree(
        string address,
        AccessibleRef root,
        WalkStats stats,
        CancellationToken ct
    )
    {
        var queue = new Queue<(AccessibleRef Node, int Depth)>();
        queue.Enqueue((root, 0));

        var seen = 0;
        string? bestUrl = null;
        var bestScore = int.MinValue;
        string? bestRawCandidate = null;

        while (queue.Count > 0 && seen < 500)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var (node, depth) = queue.Dequeue();
            seen++;
            if (depth > 8)
            {
                continue;
            }

            // Firefox has invisible structural containers above the URL bar (toolbar frames
            // whose own SHOWING/VISIBLE flags aren't set). Score only visible nodes but
            // ALWAYS descend so the URL bar is reachable through those invisible parents.
            var states = GetAccessibleState(address, node);
            var isShowingVisible =
                ActiveWindowService.HasState(states, AtSpiStateShowing)
                && ActiveWindowService.HasState(states, AtSpiStateVisible);

            if (isShowingVisible)
            {
                // A page's document holds its form fields, never the address bar; skipping
                // the whole subtree keeps URL-like page fields out and saves walk budget.
                // An unreadable role (0) can't be ruled out as a document, so skip it too.
                var role = GetAccessibleRole(address, node);
                if (role is AtSpiRoleDocumentWeb or 0)
                {
                    continue;
                }

                var (score, candidate) = ScoreUrlCandidate(address, node, role, states);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestUrl = ActiveWindowService.SanitizeCapturedBrowserUrl(candidate);
                    bestRawCandidate = candidate;
                }
            }

            foreach (var child in GetAccessibleChildren(address, node))
            {
                queue.Enqueue((child, depth + 1));
            }
        }

        stats.NodesWalked = seen;
        stats.BestScore = bestScore;
        stats.BestCandidate = bestRawCandidate;
        return bestUrl;
    }

    // One Collection.GetMatches call for the window's showing, visible entries, edit bars and
    // combo boxes (Firefox's URL bar). Chromium's omnibox sits ~120 nodes into a breadth-first
    // walk, and at several busctl spawns per node the 2.5 s budget often ran out first. Fields
    // inside a web page's document are dropped so a form field holding a URL can't pose as the
    // address bar. Null when the browser has no Collection support, a page-field query fails,
    // or no URL-like entry remains, so the caller falls back to the full walk.
    private string? FindUrlInVisibleEntries(
        string address,
        AccessibleRef window,
        WalkStats stats,
        CancellationToken ct
    )
    {
        var output = GetVisibleMatches(address, window, s_urlFieldRoleWords);
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var pageFields = FindWebPageFields(address, window);
        if (pageFields is null)
        {
            return null;
        }

        string? bestUrl = null;
        var bestScore = int.MinValue;
        var values = ParseQuotedStrings(output);
        for (var i = 0; i + 1 < values.Count && !ct.IsCancellationRequested; i += 2)
        {
            var node = new AccessibleRef(values[i], values[i + 1]);
            if (pageFields.Contains(node))
            {
                continue;
            }

            var (score, candidate) = ScoreUrlCandidate(
                address,
                node,
                GetAccessibleRole(address, node),
                GetAccessibleState(address, node)
            );
            if (score > bestScore)
            {
                bestScore = score;
                bestUrl = ActiveWindowService.SanitizeCapturedBrowserUrl(candidate);
                stats.BestScore = score;
                stats.BestCandidate = candidate;
            }

            // 250 requires more than an ordinary unfocused entry: e.g. focus,
            // an address label, or the browser-specific edit-bar role.
            if (bestUrl is not null && bestScore >= 250)
            {
                break;
            }
        }

        return bestUrl;
    }

    // URL-like fields inside the window's visible web documents. Every browser exposes its
    // address bar outside the page document, while Firefox's HTML-built toolbar carries the
    // same "tag" attribute as page fields, so document membership is the reliable split.
    // Null when a query fails: unchecked candidates must not be trusted as the address bar.
    private HashSet<AccessibleRef>? FindWebPageFields(string address, AccessibleRef window)
    {
        var documents = GetVisibleMatches(address, window, s_documentWebRoleWords);
        if (documents is null)
        {
            return null;
        }

        var pageFields = new HashSet<AccessibleRef>();
        var documentRefs = ParseQuotedStrings(documents);
        for (var i = 0; i + 1 < documentRefs.Count; i += 2)
        {
            var fields = GetVisibleMatches(
                address,
                new AccessibleRef(documentRefs[i], documentRefs[i + 1]),
                s_urlFieldRoleWords
            );
            if (string.IsNullOrWhiteSpace(fields))
            {
                return null;
            }

            var fieldRefs = ParseQuotedStrings(fields);
            for (var j = 0; j + 1 < fieldRefs.Count; j += 2)
            {
                pageFields.Add(new AccessibleRef(fieldRefs[j], fieldRefs[j + 1]));
            }
        }

        return pageFields;
    }

    // Collection.GetMatches for showing, visible descendants with any of the given roles.
    private string? GetVisibleMatches(string address, AccessibleRef root, string[] roleWords)
    {
        return RunBusctlCall(
            address,
            root.BusName,
            root.ObjectPath,
            "org.a11y.atspi.Collection",
            "GetMatches",
            [
                "(aiia{ss}iaiiasib)uib",
                // states: SHOWING and VISIBLE, match all
                "2", s_showingVisibleStateWord, "0", AtSpiMatchAll,
                // attributes: none, match all
                "0", AtSpiMatchAll,
                // roles: any of the four role words
                "4", .. roleWords, AtSpiMatchAny,
                // interfaces: none, match all; invert: false
                "0", AtSpiMatchAll, "false",
                // Sort canonical, no cap: page fields must not hide a later address bar. Traverse.
                "1", "0", "true",
            ]
        );
    }

    private (int Score, string? Candidate) ScoreUrlCandidate(
        string address,
        AccessibleRef node,
        int role,
        IReadOnlyList<uint> states
    )
    {
        var name = GetAccessibleName(address, node);
        var interfaces = GetAccessibleInterfaces(address, node);
        var candidate = TryGetAccessibleText(address, node, interfaces) ?? name;
        var score = ActiveWindowService.ScoreBrowserUrlCandidate(
            role,
            states,
            name,
            candidate,
            interfaces
        );
        return (score, candidate);
    }

    private string? GetAtSpiBusAddress()
    {
        var exitCode = RunProcess(
            "gdbus",
            [
                "call",
                "--session",
                "--dest",
                "org.a11y.Bus",
                "--object-path",
                "/org/a11y/bus",
                "--method",
                "org.a11y.Bus.GetAddress",
            ],
            out var output
        );

        if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var match = TupleValueRegex().Match(output);
        return match.Success ? match.Groups["value"].Value : null;
    }

    private string? TryGetAccessibleText(
        string address,
        AccessibleRef node,
        IReadOnlyList<string> interfaces,
        int maxChars = int.MaxValue
    )
    {
        if (interfaces.Contains("org.a11y.atspi.Value", StringComparer.Ordinal))
        {
            var valueText = GetBusctlStringProperty(
                address,
                node.BusName,
                node.ObjectPath,
                "org.a11y.atspi.Value",
                "Text"
            );
            if (!string.IsNullOrWhiteSpace(valueText))
            {
                return maxChars < valueText.Length ? valueText[..maxChars] : valueText;
            }
        }

        if (!interfaces.Contains("org.a11y.atspi.Text", StringComparer.Ordinal))
        {
            return null;
        }

        var characterCount = GetBusctlUInt32Property(
            address,
            node.BusName,
            node.ObjectPath,
            "org.a11y.atspi.Text",
            "CharacterCount"
        );
        if (characterCount <= 0)
        {
            return null;
        }

        // Only request up to maxChars so a focused editor / large text area doesn't stream its
        // whole buffer over busctl just to be truncated afterwards (latency + memory + the
        // bounded-snippet privacy guarantee). The URL walker uses the default (unbounded).
        var end = maxChars < characterCount ? maxChars : characterCount;
        var output = RunBusctlCall(
            address,
            node.BusName,
            node.ObjectPath,
            "org.a11y.atspi.Text",
            "GetText",
            "ii",
            "0",
            end.ToString()
        );

        return ParseFirstQuotedString(output);
    }

    private List<AccessibleRef> GetAccessibleChildren(string address, AccessibleRef node) =>
        TryGetAccessibleChildren(address, node) ?? [];

    // busctl prefixes a(so) with its element count. Do not turn a failed call
    // or a truncated list into evidence that the first window is the only one.
    private List<AccessibleRef>? TryGetAccessibleChildren(string address, AccessibleRef node)
    {
        var output = RunBusctlCall(
            address,
            node.BusName,
            node.ObjectPath,
            "org.a11y.atspi.Accessible",
            "GetChildren"
        );
        var parts = output?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not ["a(so)", var countText, ..] || !int.TryParse(countText, out var count)
            || count < 0 || parts.Length != 2L + count * 2L)
            return null;

        var children = new List<AccessibleRef>(count);
        for (var i = 2; i < parts.Length; i += 2)
        {
            // D-Bus names and object paths cannot contain spaces.
            if (parts[i] is not ['"', _, .., '"'] || parts[i + 1] is not ['"', '/', .., '"'])
                return null;
            children.Add(new AccessibleRef(parts[i][1..^1], parts[i + 1][1..^1]));
        }

        return children;
    }

    private List<string> GetAccessibleInterfaces(string address, AccessibleRef node)
    {
        var output = RunBusctlCall(
            address,
            node.BusName,
            node.ObjectPath,
            "org.a11y.atspi.Accessible",
            "GetInterfaces"
        );
        return string.IsNullOrWhiteSpace(output) ? [] : ParseQuotedStrings(output);
    }

    private string? GetAccessibleName(string address, AccessibleRef node)
    {
        return GetBusctlStringProperty(
            address,
            node.BusName,
            node.ObjectPath,
            "org.a11y.atspi.Accessible",
            "Name"
        );
    }

    private int GetAccessibleRole(string address, AccessibleRef node)
    {
        var output = RunBusctlCall(
            address,
            node.BusName,
            node.ObjectPath,
            "org.a11y.atspi.Accessible",
            "GetRole"
        );
        return ParseLastInt(output);
    }

    private uint[] GetAccessibleState(string address, AccessibleRef node)
    {
        var output = RunBusctlCall(
            address,
            node.BusName,
            node.ObjectPath,
            "org.a11y.atspi.Accessible",
            "GetState"
        );
        var parts = output?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not ["au", var countText, ..] || !int.TryParse(countText, out var count)
            || count < 1 || count != parts.Length - 2)
            return [];

        var states = new uint[count];
        for (var i = 0; i < states.Length; i++)
        {
            if (!uint.TryParse(parts[i + 2], out states[i]))
                return [];
        }

        return states;
    }

    private string? GetBusctlStringProperty(
        string address,
        string destination,
        string path,
        string @interface,
        string property
    )
    {
        var output = RunBusctlGetProperty(address, destination, path, @interface, property);
        return ParseFirstQuotedString(output);
    }

    private int GetBusctlUInt32Property(
        string address,
        string destination,
        string path,
        string @interface,
        string property
    )
    {
        var output = RunBusctlGetProperty(address, destination, path, @interface, property);
        return ParseLastInt(output);
    }

    private string? RunBusctlCall(
        string address,
        string destination,
        string path,
        string @interface,
        string method,
        params string[] signatureAndArgs
    )
    {
        List<string> args =
        [
            $"--address={address}",
            "--",
            "call",
            destination,
            path,
            @interface,
            method,
            .. signatureAndArgs,
        ];

        var exitCode = RunProcess("busctl", args, out var output);
        return exitCode == 0 ? output?.Trim() : null;
    }

    private string? RunBusctlGetProperty(
        string address,
        string destination,
        string path,
        string @interface,
        string property
    )
    {
        var exitCode = RunProcess(
            "busctl",
            [$"--address={address}", "get-property", destination, path, @interface, property],
            out var output
        );
        return exitCode == 0 ? output?.Trim() : null;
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
                ),
                _harvestCallCancellation.Value
            );
            if (result.Status != ProcessRunStatus.Exited || result.OutputStatus != ProcessOutputStatus.Complete)
                return -1;

            output = result.StandardOutputText;
            return result.ExitCode ?? -1;
        }
        catch
        {
            return -1;
        }
    }

    internal static List<string> ParseQuotedStrings(string value)
    {
        return QuotedStringRegex()
            .Matches(value)
            .Select(match => UnescapeBusctlString(match.Groups[1].Value))
            .ToList();
    }

    // busctl C-escapes strings byte by byte: non-ASCII UTF-8 arrives as octal escapes
    // ("b\303\274cher" for "bücher"). Regex.Unescape would map each escaped byte to its own
    // Latin-1 char ("bÃ¼cher"), so collect the raw bytes and decode them as UTF-8.
    internal static string UnescapeBusctlString(string escaped)
    {
        if (!escaped.Contains('\\', StringComparison.Ordinal))
        {
            return escaped;
        }

        var bytes = new List<byte>(escaped.Length);
        var literalStart = 0;
        var i = 0;
        while (i < escaped.Length)
        {
            if (escaped[i] != '\\' || i + 1 == escaped.Length)
            {
                i++;
                continue;
            }

            bytes.AddRange(Encoding.UTF8.GetBytes(escaped[literalStart..i]));
            var next = escaped[i + 1];
            i += 2;
            switch (next)
            {
                case 'a': bytes.Add(0x07); break;
                case 'b': bytes.Add(0x08); break;
                case 'f': bytes.Add(0x0C); break;
                case 'n': bytes.Add(0x0A); break;
                case 'r': bytes.Add(0x0D); break;
                case 't': bytes.Add(0x09); break;
                case 'v': bytes.Add(0x0B); break;
                case >= '0' and <= '7':
                    var octal = next - '0';
                    for (
                        var digits = 1;
                        digits < 3 && i < escaped.Length && escaped[i] is >= '0' and <= '7';
                        digits++
                    )
                    {
                        octal = octal * 8 + (escaped[i++] - '0');
                    }

                    bytes.Add((byte)octal);
                    break;
                default:
                    // \\, \", \' and anything unrecognised decode to the escaped char itself.
                    literalStart = i - 1;
                    continue;
            }

            literalStart = i;
        }

        bytes.AddRange(Encoding.UTF8.GetBytes(escaped[literalStart..]));
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static string? ParseFirstQuotedString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var values = ParseQuotedStrings(value);
        return values.Count > 0 ? values[0] : null;
    }

    private static int ParseLastInt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        var match = DigitRunRegex().Matches(value).LastOrDefault();
        return match is not null && int.TryParse(match.Value, out var result) ? result : 0;
    }

    // Single-value gdbus tuple: ('value',).
    [GeneratedRegex(@"\('(?<value>.+)'\s*,?\)")]
    private static partial Regex TupleValueRegex();

    // Runs of digits (used to pull integer tokens out of gdbus/atspi output).
    [GeneratedRegex(@"\b\d+\b")]
    private static partial Regex DigitRunRegex();

    // Double-quoted string with backslash escapes; group 1 is the (still-escaped) body.
    [GeneratedRegex("\"((?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex QuotedStringRegex();

    // KWin's " <N>" suffix on duplicate window captions.
    [GeneratedRegex(@" <\d+>$")]
    private static partial Regex KWinDuplicateCaptionSuffixRegex();

    private sealed class WalkStats
    {
        public List<string> AppsSeen { get; } = [];
        public string? MatchedApp { get; set; }
        public bool UnverifiedWindow { get; set; }
        public bool WindowFound { get; set; }
        public int NodesWalked { get; set; }
        public int BestScore { get; set; } = int.MinValue;
        public string? BestCandidate { get; set; }
    }

    internal readonly record struct AccessibleRef(string BusName, string ObjectPath);
}
