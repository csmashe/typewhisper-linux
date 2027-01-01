using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.ActiveWindow;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     A batch of corrections learned from a single target-app edit, plus the on-screen box of
///     the element they came from (when it could be read). <see cref="SourceExtents" /> lets a
///     feedback surface place its toast beside the corrected element instead of at a fixed spot;
///     it is <c>null</c> when the element doesn't expose global extents (native-Wayland apps).
///     <see cref="TargetWindowFrame" /> is the corrected window's frame, when it could be located, for
///     when the extents are missing or unusable.
/// </summary>
public sealed record LearnedCorrectionsBatch(
    IReadOnlyList<LearnedDictionaryCorrection> Corrections,
    AtSpiScreenRect? SourceExtents
)
{
    public CompositorWindowFrame? TargetWindowFrame { get; init; }
}

/// <summary>
///     Wispr-Flow-style silent correction learning from the target app. After a
///     dictation inserts text, <see cref="ArmAsync" /> anchors a baseline read of the
///     focused field and opens a bounded tracking window. If the user then types over a
///     word to fix it and moves on (focus leaves the field, or a short idle after edits),
///     the edit is confined to the dictated span, diffed through
///     <see cref="CorrectionSuggestionService" />, and any high-confidence result is
///     silently persisted via <see cref="IDictionaryService.LearnCorrections" /> — no toast,
///     no prompt. Learned entries are reviewable/removable in Settings → Dictionary.
///     <para>
///         The AT-SPI plumbing lives behind <see cref="IAtSpiEventClient" />, so the
///         arm/commit orchestration is unit-testable with a fake.
///     </para>
/// </summary>
public sealed class TargetAppCorrectionLearningService : IDisposable
{
    // Longest insertion we will arm on. Longer than a normal edit is likely a document
    // dump the user won't hand-correct word-by-word, so tracking it wastes a read.
    private const int MaxInsertionLength = 2048;

    // Baseline/final reads are clamped to this; larger than the insertion gate because the
    // field can hold pre-existing surrounding text around the dictated span.
    private const int MaxTrackedTextLength = 8192;

    // How many recently focused same-app elements ArmAsync probes when the newest focused
    // element can't be anchored. Two covers LibreOffice Writer's paragraph/root-pane flap;
    // a couple more absorb apps that flap across additional structural nodes.
    private const int MaxArmCandidates = 4;

    // Defaults for the timing seams below. Kept as instance fields (not static readonly) so
    // unit tests can shrink them via the internal constructor without waiting real seconds.

    // How long we keep tracking a field after insertion before giving up (matches Wispr
    // Flow's "during a dictation session" scoping and bounds resource/privacy exposure).
    private static readonly TimeSpan s_defaultTrackingWindow = TimeSpan.FromSeconds(30);

    // Commit this long after the last edit when focus hasn't left — covers the "fix a word
    // and keep the cursor there" case without waiting for the full tracking window.
    private static readonly TimeSpan s_defaultIdleCommitDelay = TimeSpan.FromSeconds(3);

    // Backoff between baseline read retries while the injected text is still draining into
    // the field (Wayland can return from the injection tool before the app has applied it).
    private static readonly TimeSpan s_defaultBaselineRetryDelay = TimeSpan.FromMilliseconds(150);

    // How soon after a text change the field is read again. Not reset by further changes, so
    // typing reads at most this often. A chat field that Enter empties no longer holds the
    // correction; this read keeps it.
    private static readonly TimeSpan s_defaultTextSnapshotDelay = TimeSpan.FromMilliseconds(200);

    // An insertion this soon after the whole field was deleted replaced the text (typing over a
    // selection, an app rewriting its field) or was cleared by hand (rich text fields then add a
    // line break); after a send, the next keystroke comes later.
    private static readonly TimeSpan s_replacementGap = TimeSpan.FromMilliseconds(5);

    // Limit the wait for the first-contact poke when focus is missing or stale.
    // A hung accessibility bridge in another application must not stall recovery.
    private static readonly TimeSpan s_coldStartPokeWait = TimeSpan.FromSeconds(2);

    // The first try can still reach the dying service. Every try can make the desktop start it again,
    // so tries are also limited per minute; a service that keeps crashing must not be revived forever.
    private static readonly TimeSpan[] s_reconnectDelays =
    [
        TimeSpan.Zero,
        TimeSpan.FromMilliseconds(50),
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3),
    ];

    private static readonly TimeSpan s_reconnectLimitPeriod = TimeSpan.FromMinutes(1);

    private readonly IAtSpiEventClient _client;
    private readonly IDictionaryService _dictionary;
    private readonly IErrorLogService _errorLog;
    private readonly Lock _gate = new();

    // Serializes AT-SPI start/stop so a rapid enable→disable can't interleave. Not disposed:
    // reconciles run fire-and-forget and could be mid-wait at shutdown; SemaphoreSlim needs no
    // disposal unless its AvailableWaitHandle is used (it isn't).
    // ReSharper disable once InconsistentNaming
    private readonly SemaphoreSlim _listenGate = new(1, 1);
    private readonly ISettingsService _settings;
    private readonly TimeProvider _timeProvider;
    private readonly IWindowFrameLocator? _windowFrames;

    private readonly TimeSpan _trackingWindow;
    private readonly TimeSpan _idleCommitDelay;
    private readonly TimeSpan _baselineRetryDelay;
    private readonly TimeSpan _textSnapshotDelay;

    private ArmedState? _armed;

    /// <summary>The inserted text whose corrections are being watched for, for tests.</summary>
    internal string? WatchedText
    {
        get
        {
            lock (_gate)
            {
                return _armed?.InsertedText;
            }
        }
    }

    // The state a final commit took from _armed; its text changes count until that commit ends.
    // Guarded by _gate.
    private ArmedState? _finalizing;

    // Incremented per arm. Timer callbacks capture the generation live at creation and are
    // ignored if they fire after a re-arm/disarm (a disposed timer's callback can still be
    // queued), so a stale idle/timeout can never commit or disarm a newer armed session.
    private int _armGeneration;

    // Incremented at every ArmAsync ENTRY (successful or not) — see the ordering comment in
    // ArmAsync. Distinct from _armGeneration, which only advances on successful installs.
    private int _armEntrySequence;
    private bool _disposed;
    private Timer? _idleTimer;
    private Timer? _snapshotTimer;
    private bool _snapshotPending;
    private bool _initialized;

    // Skip reasons already surfaced to the error log — once per distinct reason, so the
    // cold-start "no focused element" message isn't swallowed by an earlier "AT-SPI
    // unavailable" entry (or vice versa). Guarded by _gate.
    private readonly HashSet<string> _loggedSkips = new(StringComparer.Ordinal);
    private bool _subscribed;

    // Tries since _reconnectPeriodStart. Guarded by _gate.
    private int _reconnects;
    private long _reconnectPeriodStart;
    private Timer? _timeoutTimer;

    // Test seam: the most recently scheduled background commit, so unit tests can await
    // completion deterministically instead of polling. Null until the first commit runs.
    // Commits are chained onto this task (see CommitInBackground) so awaiting it covers every
    // scheduled commit, not just the last-started one.
    internal Task? LastCommitTask { get; private set; }

    // Tail of the chain that serializes every commit and text snapshot, so no two of them read
    // the field or touch an ArmedState at once. Guarded by _gate.
    private Task _readChain = Task.CompletedTask;

    // Test seam: the most recently scheduled text snapshot (see OnSnapshotDue).
    internal Task? LastSnapshotTask { get; private set; }

    // Test seam: the most recently scheduled start/stop reconcile. Reconciles serialize on
    // _listenGate, so awaiting the last-assigned task guarantees all prior ones have finished.
    // ReSharper disable once UnusedAutoPropertyAccessor.Global -- getter is read by
    // TargetAppCorrectionLearningServiceTests (cross-project usage the single-project scan can't see).
    internal Task? LastListenTask { get; private set; }

    public TargetAppCorrectionLearningService(
        IAtSpiEventClient client,
        IDictionaryService dictionary,
        ISettingsService settings,
        IErrorLogService errorLog,
        IWindowFrameLocator? windowFrames = null
    )
        : this(
            client,
            dictionary,
            settings,
            errorLog,
            s_defaultTrackingWindow,
            s_defaultIdleCommitDelay,
            s_defaultBaselineRetryDelay,
            s_defaultTextSnapshotDelay,
            windowFrames
        )
    {
    }

    // Test-only overload: lets unit tests shrink the tracking/idle/retry timers to
    // milliseconds so the arm → commit loop can be exercised deterministically.
    internal TargetAppCorrectionLearningService(
        IAtSpiEventClient client,
        IDictionaryService dictionary,
        ISettingsService settings,
        IErrorLogService errorLog,
        TimeSpan trackingWindow,
        TimeSpan idleCommitDelay,
        TimeSpan baselineRetryDelay,
        TimeSpan textSnapshotDelay,
        IWindowFrameLocator? windowFrames = null,
        TimeProvider? timeProvider = null
    )
    {
        _client = client;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _windowFrames = windowFrames;
        _dictionary = dictionary;
        _settings = settings;
        _errorLog = errorLog;
        _trackingWindow = trackingWindow;
        _idleCommitDelay = idleCommitDelay;
        _baselineRetryDelay = baselineRetryDelay;
        _textSnapshotDelay = textSnapshotDelay;
    }

    /// <summary>
    ///     Raised after a commit that added or updated at least one dictionary entry, carrying
    ///     exactly the list the dictionary returned plus the source element's on-screen box (when
    ///     readable). Fired outside any lock and isolated per handler. A follow-up UI task
    ///     subscribes to surface what was silently learned beside the corrected element.
    /// </summary>
    public event Action<LearnedCorrectionsBatch>? CorrectionsLearned;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _settings.SettingsChanged -= OnSettingsChanged;
        _client.RunningChanged -= OnRunningChanged;
        if (_subscribed)
        {
            _client.FocusChanged -= OnFocusChanged;
            _client.TextChanged -= OnTextChanged;
        }

        lock (_gate)
        {
            StopTimers();
            DropArmed();
            ReleaseFinalizing();
        }
    }

    /// <summary>
    ///     Wires up settings-change handling and, when the feature is already enabled,
    ///     starts the AT-SPI listener early so it captures the focus of whatever field
    ///     the user dictates into (focus is usually gained before dictation starts).
    ///     Safe to call once from the orchestrator's initialization.
    /// </summary>
    public void Initialize()
    {
        if (_initialized || _disposed)
        {
            return;
        }

        _initialized = true;
        _settings.SettingsChanged += OnSettingsChanged;
        _client.RunningChanged += OnRunningChanged;
        ReconcileListeningInBackground();
    }

    /// <summary>
    ///     Starts the AT-SPI listener again if it was lost, for a dictation that needs it now. Does nothing
    ///     without the correction-learning opt-in or while a start is already under way.
    /// </summary>
    public void RetryListening()
    {
        if (_initialized && !IsOptedOut() && LastListenTask is not { IsCompleted: false })
        {
            ReconcileListeningInBackground();
        }
    }

    /// <summary>
    ///     Called (fire-and-forget) right after a qualifying dictation insertion. Reads the
    ///     current field text as a baseline and opens the tracking window. No-ops silently
    ///     when the feature is disabled, AT-SPI is unavailable, the focused element is a
    ///     password field, or its text can't be read.
    /// </summary>
    public Task ArmAsync(string insertedText, DictionaryCorrectionTrace? trace = null)
    {
        if (IsOptedOut() || string.IsNullOrWhiteSpace(insertedText))
        {
            return Task.CompletedTask;
        }

        // Arms are fire-and-forget and can complete out of order: a slow arm from an older
        // dictation (retry delays, slow role/text reads) must neither install its stale
        // state over a newer dictation's nor disarm the newer session on its failure paths.
        // Only the most recently entered arm may touch the armed state.
        // The caller sets that order, so everything after this runs off its thread.
        var armSequence = Interlocked.Increment(ref _armEntrySequence);
        return Task.Run(() => ArmCoreAsync(insertedText, trace, armSequence));
    }

    /// <summary>Ends the watch, and any start still under way, after an insertion that isn't watched itself.</summary>
    public Task StopWatchingAsync()
    {
        var armSequence = Interlocked.Increment(ref _armEntrySequence);
        return Task.Run(() => DisarmIfCurrent(armSequence));
    }

    private async Task ArmCoreAsync(string insertedText, DictionaryCorrectionTrace? trace, int armSequence)
    {
        if (!await _client.EnsureStartedAsync().ConfigureAwait(false))
        {
            LogSkipOnce("AT-SPI unavailable; target-app correction learning inactive.");
            DisarmIfCurrent(armSequence);
            return;
        }

        EnsureSubscribed();

        // Re-check opt-out after EnsureStartedAsync: the user could have disabled the feature
        // while it was connecting. Disable runs StopAsync on a separate gate and does not
        // serialize with this fire-and-forget arm, so we must not do further accessibility
        // work after opt-out. (Re-checked again immediately before the text read below.)
        if (IsOptedOut())
        {
            DisarmIfCurrent(armSequence);
            // The start above can have reconnected after the opt-out's stop.
            await ReconcileListeningAsync().ConfigureAwait(false);
            return;
        }

        // Start the window lookup before poking new applications. Only recovery
        // needs the result now. A warm arm uses it later for toast placement.
        var targetWindowTask = FocusedWindowAsync();
        var focused = _client.CurrentFocusedElement;
        var recover = focused is not { IsValid: true } cached
            || await _client.IsElementFocusedAsync(cached).ConfigureAwait(false) != true;
        var recoveryWindow = recover ? await targetWindowTask.ConfigureAwait(false) : null;
        if (!IsCurrentArm())
        {
            DisarmIfCurrent(armSequence);
            return;
        }

        // Unlock new Chromium/Electron accessibility trees on every dictation.
        var pokeSweep = _client.PokeAccessibilityTreesAsync();
        if (recover)
        {
            if (focused is { } stale)
                _client.DiscardStaleFocus(stale);

            await Task.WhenAny(pokeSweep, Task.Delay(s_coldStartPokeWait)).ConfigureAwait(false);
            if (!IsCurrentArm())
            {
                DisarmIfCurrent(armSequence);
                return;
            }

            focused = await _client.TryBootstrapFocusAsync().ConfigureAwait(false);
        }

        if (!IsCurrentArm())
        {
            DisarmIfCurrent(armSequence);
            return;
        }

        if (focused is not { IsValid: true } element)
        {
            // Surfaced to the error log (once per reason): the user-visible symptom is just
            // "nothing was learned", indistinguishable from every other silent skip without it.
            LogSkipOnce(
                "No focused element found on the accessibility bus; correction learning skipped this dictation."
            );
            // Like every other abort below: this arm supersedes the previous one, so drop its
            // state (and its text-changed lease) instead of leaving it tracking a stale field.
            DisarmIfCurrent(armSequence);
            return;
        }

        // Some toolkits report focus on both a structural pane and the text
        // widget. History supplies candidates, never permission to read them.
        var candidates = new List<AtSpiElementRef> { element };
        foreach (var recent in _client.GetRecentFocusedElements())
        {
            if (candidates.Count == MaxArmCandidates)
            {
                break;
            }

            if (
                recent.IsValid
                && string.Equals(recent.BusName, element.BusName, StringComparison.Ordinal)
                && !candidates.Contains(recent)
            )
            {
                candidates.Add(recent);
            }
        }

        // Confirm the field actually contains the text we just inserted before anchoring on
        // it. On Wayland the app may still be draining injected keystrokes when the injection
        // tool returns, so an immediate read can be truncated ("Hello wor" vs the final
        // "Hello world") — anchoring on that would learn garbage like `wor -> world`. Compare
        // with whitespace runs collapsed to single spaces and case-insensitively (tolerates
        // autocapitalize). Retry a couple of times to let the field settle. This also guards
        // against arming on the wrong field when focus moved mid-dictation; and a field longer
        // than the MaxTrackedTextLength read clamp will honestly skip here (the edit past the
        // clamp would be invisible to us anyway).
        string? baseline = null;
        AtSpiElementRef? anchored = null;
        for (var attempt = 0; attempt < 3 && anchored is null; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(_baselineRetryDelay).ConfigureAwait(false);
            }

            foreach (var candidate in candidates)
            {
                if (!StillTargeted())
                {
                    DisarmIfCurrent(armSequence);
                    return;
                }

                // The primary field comes first. If it might be a password,
                // never inspect siblings that could mirror the same secret.
                var verified = await VerifyAsync(candidate).ConfigureAwait(false);
                if (!StillTargeted() || (!verified && candidate == element))
                {
                    DisarmIfCurrent(armSequence);
                    return;
                }

                if (!verified)
                    continue;

                var read = await _client.TryReadTextAsync(candidate, MaxTrackedTextLength,
                    async () => verified = await VerifyAsync(candidate).ConfigureAwait(false)).ConfigureAwait(false);
                if (!verified || !StillTargeted())
                {
                    DisarmIfCurrent(armSequence);
                    return;
                }

                if (read is null || !ContainsCollapsed(read, insertedText))
                {
                    continue;
                }

                baseline = read;
                anchored = candidate;
                break;
            }
        }

        if (!StillTargeted() || anchored is not { } anchoredElement || baseline is null)
        {
            Trace.WriteLine(
                "[TargetAppLearning] No focused element could be anchored to the inserted text; skipping."
            );
            DisarmIfCurrent(armSequence);
            return;
        }

        lock (_gate)
        {
            if (!IsCurrentArm())
            {
                // Disposal, opt-out or a newer arm may have won while waiting for the gate.
                return;
            }

            StopTimers();
            // Drop any state a previous arm left behind, disposing its text-events lease before we
            // acquire a fresh one — a re-arm replacing an older armed session must not leak it.
            DropArmed();
            var generation = unchecked(++_armGeneration);
            // Acquire the text-changed lease now that we are committed to installing this state:
            // ArmedState owns it and releases it on every drop path (DropArmed). This is what keeps
            // AT-SPI text events registered only while a window is actually being tracked.
            trace?.ConfirmInsertion(insertedText);
            _armed = new ArmedState(
                anchoredElement,
                baseline,
                insertedText,
                generation,
                _client.AcquireTextChangedEvents()
            )
            {
                CorrectionTrace = trace,
                TargetWindowHandle = targetWindowTask,
                AnchoredOnFocusedElement = anchoredElement.Equals(element),
            };
            _timeoutTimer = new Timer(
                static state =>
                {
                    var token = (TimerToken)state!;
                    token.Owner.OnTimeout(token.Generation);
                },
                new TimerToken(this, generation),
                _trackingWindow,
                Timeout.InfiniteTimeSpan
            );
        }

        return;

        bool IsCurrentArm() => !IsOptedOut() && _client.IsRunning
            && Volatile.Read(ref _armEntrySequence) == armSequence;

        bool StillTargeted() => IsCurrentArm() && _client.CurrentFocusedElement == element;

        async Task<bool> VerifyAsync(AtSpiElementRef candidate)
        {
            // A new foreground window can legitimately report a focused editor
            // while we wait for the poke. It did not receive this dictation.
            if (!StillTargeted() || (recoveryWindow is not null
                    && await FocusedWindowAsync().ConfigureAwait(false) != recoveryWindow))
                return false;

            return StillTargeted()
                && await _client.IsPasswordFieldAsync(candidate).ConfigureAwait(false) == false
                && StillTargeted()
                && await _client.IsElementFocusedAsync(candidate).ConfigureAwait(false) == true
                && StillTargeted();
        }
    }

    private async Task<string?> FocusedWindowAsync()
    {
        try
        {
            return _windowFrames is null ? null
                : await _windowFrames.TryGetFocusedWindowHandleAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The compositor may not expose window handles. The accessibility
            // focus and role checks remain mandatory on every platform.
            return null;
        }
    }

    // Whitespace-insensitive, case-insensitive containment: splits both strings on any
    // whitespace and rejoins with single spaces so a baseline whose spacing differs from the
    // injected text (tabs, doubled spaces, wrapped newlines) still anchors.
    private static bool ContainsCollapsed(string haystack, string needle)
    {
        return CollapseWhitespace(haystack)
            .Contains(CollapseWhitespace(needle), StringComparison.OrdinalIgnoreCase);
    }

    private static string CollapseWhitespace(string text)
    {
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    // Counts occurrences of needle in haystack under the same case/whitespace-insensitive matching
    // ArmAsync anchors with (collapse runs of whitespace, ignore case), stepping by one so
    // overlapping copies still count. Used to reject an ambiguous baseline before span extraction.
    private static int CountNormalizedOccurrences(string haystack, string needle)
    {
        var collapsedHaystack = CollapseWhitespace(haystack);
        var collapsedNeedle = CollapseWhitespace(needle);
        if (collapsedNeedle.Length == 0)
        {
            return 0;
        }

        var count = 0;
        var index = collapsedHaystack.IndexOf(collapsedNeedle, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            count++;
            index = collapsedHaystack.IndexOf(
                collapsedNeedle,
                index + 1,
                StringComparison.OrdinalIgnoreCase
            );
        }

        return count;
    }

    // A learned pair must share at least this fraction of characters (1 - normalized edit
    // distance) to count as a recognition/spelling fix rather than a change of intent.
    private const double MinCorrectionSimilarity = 0.5;

    // True when <paramref name="next" /> is <paramref name="previous" /> plus one or more
    // appended words (the previous value followed by a word boundary). Distinguishes "the user
    // kept typing new content" (widening — reject) from "the user refined the corrected word
    // itself" (e.g. "Kubernete" -> "Kubernetes" — allowed, no whitespace at the seam).
    private static bool IsWidening(string previous, string next)
    {
        return next.Length > previous.Length
            && next.StartsWith(previous, StringComparison.Ordinal)
            && char.IsWhiteSpace(next[previous.Length]);
    }

    private static bool IsLikelyRecognitionFix(string original, string replacement)
    {
        var a = CollapseWhitespace(original).ToLowerInvariant();
        var b = CollapseWhitespace(replacement).ToLowerInvariant();
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        var similarity = 1.0 - (double)LevenshteinDistance(a, b) / Math.Max(a.Length, b.Length);
        return similarity >= MinCorrectionSimilarity;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost
                );
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    // Separates an edit already learned earlier in this armed session from a genuinely new one. A
    // frozen baseline makes a later commit re-diff the ORIGINAL insertion, so once
    // "kharrington -> Carrington" is known, fixing an adjacent word comes back fused as
    // "Chris kharrington -> Curris Carrington"; this drops the settled part and keeps only the new
    // edit. Absent any settled word the suggestion is returned intact, so a genuine phrase or
    // merge/split fix (e.g. "type whisper" -> "TypeWhisper") is never speculatively broken up.
    private static List<(string Original, string Replacement)> SplitAtLearnedWords(
        CorrectionSuggestion suggestion,
        Dictionary<string, LearnedDictionaryCorrection> learned
    )
    {
        var originals = suggestion.Original.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var replacements = suggestion.Replacement.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Drop settled words from the START/END of the span. Done for ANY token counts (front pairs
        // with front, back with back), so a settled prior edit next to an otherwise unalignable
        // merge/split fix is removed instead of fusing into it.
        var startO = 0;
        var startR = 0;
        var endO = originals.Length - 1;
        var endR = replacements.Length - 1;
        while (startO <= endO && startR <= endR && IsSettled(originals[startO], replacements[startR]))
        {
            startO++;
            startR++;
        }

        while (endO >= startO && endR >= startR && IsSettled(originals[endO], replacements[endR]))
        {
            endO--;
            endR--;
        }

        var remOriginals = originals[startO..(endO + 1)];
        var remReplacements = replacements[startR..(endR + 1)];

        // Only an equal-length multi-word remainder can be aligned position-by-position; a word
        // merge/split (unequal counts) or a single word is returned whole.
        if (remOriginals.Length < 2 || remOriginals.Length != remReplacements.Length)
        {
            var original = string.Join(' ', remOriginals);
            var replacement = string.Join(' ', remReplacements);
            return original.Length > 0 && replacement.Length > 0 ? [(original, replacement)] : [];
        }

        // Split the remainder into segments at any interior already-learned word. Each segment is
        // emitted as ONE atomic correction: its words all changed next to each other. With no
        // learned word inside, the remainder is a single segment.
        var result = new List<(string, string)>();
        var i = 0;
        while (i < remOriginals.Length)
        {
            if (IsSettled(remOriginals[i], remReplacements[i]))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < remOriginals.Length && !IsSettled(remOriginals[i], remReplacements[i]))
            {
                i++;
            }

            result.Add(
                (string.Join(' ', remOriginals[start..i]), string.Join(' ', remReplacements[start..i]))
            );
        }

        return result;

        bool IsSettled(string original, string replacement) =>
            learned.TryGetValue(original, out var known)
            && string.Equals(known.Replacement, replacement, StringComparison.Ordinal);
    }

    // Whether the suggestion repeats a one-word correction this session already learned, which
    // SplitAtLearnedWords drops as settled.
    private static bool RepeatsLearnedWord(
        CorrectionSuggestion suggestion,
        Dictionary<string, LearnedDictionaryCorrection> learned
    )
    {
        var replacements = suggestion.Replacement.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return suggestion.Original.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(original =>
                learned.TryGetValue(original, out var known)
                && replacements.Contains(known.Replacement, StringComparer.Ordinal)
            );
    }

    /// <summary>
    ///     Pure gate for whether a dictation insertion should arm target-app learning:
    ///     the feature is on, the text went into the field directly (typed or pasted — not
    ///     a clipboard fallback), it was plain dictation (no action plugin), and it is short
    ///     enough to be a normal edit. Kept static and side-effect-free for unit testing.
    /// </summary>
    public static bool ShouldArm(
        bool featureEnabled,
        InsertionResult insertion,
        bool hasActionPlugin,
        int insertionLength
    )
    {
        if (!featureEnabled || hasActionPlugin)
        {
            return false;
        }

        if (insertion is not (InsertionResult.Typed or InsertionResult.Pasted))
        {
            return false;
        }

        return insertionLength is > 0 and <= MaxInsertionLength;
    }

    // True when the feature has been turned off (or the service torn down). Used as the guard
    // after every await in ArmAsync/CommitAsync so a mid-flight operation never reads target
    // text after opt-out — disable runs on a separate gate and doesn't serialize with them.
    private bool IsOptedOut()
    {
        return _disposed || !_settings.Current.TargetAppCorrectionLearningEnabled;
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        if (!settings.TargetAppCorrectionLearningEnabled)
        {
            // The async reconcile can observe a subsequent enable. A withdrawal
            // must still invalidate arms that started before it.
            Interlocked.Increment(ref _armEntrySequence);
            Disarm();
        }
        ReconcileListeningInBackground();
    }

    private void OnRunningChanged()
    {
        // Opting out stops the client too; only a lost connection is restored.
        if (!_client.IsRunning && !IsOptedOut())
        {
            _ = Task.Run(ReconnectAsync);
        }
    }

    private async Task ReconnectAsync()
    {
        foreach (var delay in s_reconnectDelays)
        {
            await Task.Delay(delay, _timeProvider).ConfigureAwait(false);
            if (_client.IsRunning || IsOptedOut() || !TryCountReconnect())
            {
                return;
            }

            await ReconcileListeningAsync().ConfigureAwait(false);
        }
    }

    private bool TryCountReconnect()
    {
        lock (_gate)
        {
            // ReSharper disable once InvertIf -- inverting would duplicate the count below.
            if (_reconnects == 0 || _timeProvider.GetElapsedTime(_reconnectPeriodStart) > s_reconnectLimitPeriod)
            {
                _reconnects = 0;
                _reconnectPeriodStart = _timeProvider.GetTimestamp();
            }

            return ++_reconnects <= s_reconnectDelays.Length;
        }
    }

    private void ReconcileListeningInBackground()
    {
        LastListenTask = Task.Run(ReconcileListeningAsync);
    }

    // Drives the AT-SPI listener to match the current setting. Serialized on _listenGate and
    // re-reading _settings.Current each time, so a rapid enable→disable can never leave a
    // queued start reconnecting after the stop: whichever reconcile runs last observes the
    // final setting and wins. On opt-out it disarms any tracking window and tears down the
    // a11y-bus connection so the process stops receiving accessibility event traffic.
    private async Task ReconcileListeningAsync()
    {
        await _listenGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed && _settings.Current.TargetAppCorrectionLearningEnabled)
            {
                if (await _client.EnsureStartedAsync().ConfigureAwait(false))
                {
                    EnsureSubscribed();

                    // Unlock already-running Chromium/Electron apps now that the feature is on
                    // (their tree stays a stub until poked — see PokeAccessibilityTreesAsync).
                    // Re-check consent after the connect await: a disable during EnsureStartedAsync
                    // is queued behind _listenGate and runs its teardown next, so we must not
                    // launch the cross-app sweep once the setting has flipped off. Later arms
                    // re-poke any app that joined the bus after this.
                    if (!_disposed && _settings.Current.TargetAppCorrectionLearningEnabled)
                    {
                        _ = _client.PokeAccessibilityTreesAsync();
                    }
                }
                else
                {
                    LogSkipOnce("AT-SPI unavailable; target-app correction learning inactive.");
                }
            }
            else
            {
                Disarm();
                await _client.StopAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TargetAppLearning] Listener reconcile failed: {ex.Message}");
        }
        finally
        {
            _listenGate.Release();
        }
    }

    private void EnsureSubscribed()
    {
        lock (_gate)
        {
            if (_subscribed)
            {
                return;
            }

            _client.FocusChanged += OnFocusChanged;
            _client.TextChanged += OnTextChanged;
            _subscribed = true;
        }
    }

    private void OnTextChanged(AtSpiElementRef element, AtSpiTextEdit? edit)
    {
        lock (_gate)
        {
            if (_finalizing is { } finalizing && finalizing.Element.Equals(element))
            {
                finalizing.TextChanges++;
                TrackClearedText(finalizing, edit);
            }

            if (_armed is null || !_armed.Element.Equals(element))
            {
                return;
            }

            _armed.Edited = true;
            _armed.TextChanges++;
            TrackClearedText(_armed, edit);
            _idleTimer ??= new Timer(
                static state =>
                {
                    var token = (TimerToken)state!;
                    token.Owner.OnIdle(token.Generation);
                },
                new TimerToken(this, _armed.Generation),
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );
            _idleTimer.Change(_idleCommitDelay, Timeout.InfiniteTimeSpan);

            if (_snapshotPending)
            {
                return;
            }

            _snapshotPending = true;
            _snapshotTimer ??= new Timer(
                static state =>
                {
                    var token = (TimerToken)state!;
                    token.Owner.OnSnapshotDue(token.Generation);
                },
                new TimerToken(this, _armed.Generation),
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );
            _snapshotTimer.Change(_textSnapshotDelay, Timeout.InfiniteTimeSpan);
        }
    }

    // Remembers the text a deletion from the field's start removed: when Enter sends a message, that
    // is exactly what was sent, however soon Enter or the next message follows. Later edits are
    // replayed from an empty field, so TakeSentText can check that nothing else was left in it.
    // Caller must hold _gate.
    private void TrackClearedText(ArmedState state, AtSpiTextEdit? edit)
    {
        var erasedBefore = state.ErasedInARow;
        // Code points, so one Backspace over an emoji counts as one.
        var erased = edit is { IsInsertion: false } deletion ? deletion.Text.EnumerateRunes().Count() : 0;
        state.ErasedInARow = edit is { IsInsertion: false } ? erasedBefore + erased : 0;
        if (edit is not { } change)
        {
            state.Cleared = null;
            return;
        }

        if (state.Cleared is { } cleared)
        {
            var replaced =
                change.IsInsertion
                && cleared.TextSince.Length == 0
                && _timeProvider.GetElapsedTime(cleared.Timestamp) < s_replacementGap;
            state.Cleared = !replaced && ApplyEdit(cleared.TextSince, change) is { } textSince
                ? cleared with { TextSince = textSince }
                : null;
            if (state.Cleared is not null)
            {
                return;
            }
        }

        // After a longer run of deletions the user is erasing the text; a single Backspace can still
        // be the end of the fix.
        if (change.Offset == 0 && erased > 1 && erasedBefore <= 1)
        {
            state.Cleared = new ClearedText(change.Text, "", _timeProvider.GetTimestamp());
        }
    }

    // The text after the edit, or null when the edit doesn't fit it.
    private static string? ApplyEdit(string text, AtSpiTextEdit edit)
    {
        // AT-SPI offsets count code points, so an emoji is one there but two chars here.
        var index = 0;
        for (var i = 0; i < edit.Offset; i++)
        {
            if (index >= text.Length)
            {
                return null;
            }

            index += char.IsSurrogatePair(text, index) ? 2 : 1;
        }

        if (edit.IsInsertion)
        {
            return text.Insert(index, edit.Text);
        }

        return text.AsSpan(index).StartsWith(edit.Text, StringComparison.Ordinal)
            ? text.Remove(index, edit.Text.Length)
            : null;
    }

    // The text the field held when it was sent, if the text it holds now is exactly what was entered
    // since. Taken once: a sent text without a correction must not hide what the user types next.
    private string? TakeSentText(ArmedState state, string currentText)
    {
        lock (_gate)
        {
            if (
                state.Cleared is not { } cleared
                || !string.Equals(cleared.TextSince, currentText, StringComparison.Ordinal)
            )
            {
                return null;
            }

            state.Cleared = null;

            // Text that starts like the removed one is the dictation retyped, not a next message.
            return currentText.Length > 0
                && char.ToUpperInvariant(currentText[0]) == char.ToUpperInvariant(cleared.Text[0])
                    ? null
                    : cleared.Text;
        }
    }

    private void OnSnapshotDue(int generation)
    {
        lock (_gate)
        {
            var state = _armed;
            if (state is null || state.Generation != generation)
            {
                return;
            }

            _readChain = _readChain
                .ContinueWith(_ => SnapshotTextAsync(state), TaskScheduler.Default)
                .Unwrap();
            LastSnapshotTask = _readChain;
        }
    }

    // Remembers the field's latest text. An emptied field most likely means Enter sent it, so the
    // text it held is learned from at once, before a next draft can replace it. Tracking ends if
    // that text holds a learned correction; otherwise the user may be clearing to retype.
    private async Task SnapshotTextAsync(ArmedState state)
    {
        try
        {
            int changesAtRead;
            lock (_gate)
            {
                if (!ReferenceEquals(_armed, state))
                {
                    return;
                }

                changesAtRead = state.TextChanges;

                // Pending until now, so a slow read can't pile snapshots up behind it; changes
                // from here on schedule the next one, so the read after the last edit still runs.
                _snapshotPending = false;
            }

            if (IsOptedOut())
            {
                return;
            }

            // Fail closed like the commit read: the element may have become a password field.
            if (await _client.IsPasswordFieldAsync(state.Element).ConfigureAwait(false) != false)
            {
                return;
            }

            if (!IsArmed(state) || IsOptedOut())
            {
                return;
            }

            var text = await _client.TryReadTextAsync(state.Element, MaxTrackedTextLength)
                .ConfigureAwait(false);
            if (text is null)
            {
                return;
            }

            // Already inside the serialized chain, so commit inline.
            if (TakeSentText(state, text) is { } clearedText)
            {
                await CommitAndFinishAsync(state, clearedText).ConfigureAwait(false);
            }

            if (!IsEmptied(text))
            {
                state.LastText = text;
                state.LastTextChanges = changesAtRead;
                return;
            }

            if (TextBeforeEmptied(state) is not { } sentText)
            {
                return;
            }

            await CommitAndFinishAsync(state, sentText).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TargetAppLearning] Text snapshot failed: {ex.Message}");
        }
    }

    private bool IsArmed(ArmedState state)
    {
        lock (_gate)
        {
            return ReferenceEquals(_armed, state);
        }
    }

    // The last snapshot's text, if only the emptying change came after that read started; edits in
    // between (finishing a word, undoing the fix) are unknown, so a stale snapshot is dropped.
    // Changes are counted until the final commit ends; once released, the count proves nothing.
    private string? TextBeforeEmptied(ArmedState state)
    {
        lock (_gate)
        {
            return (ReferenceEquals(_armed, state) || ReferenceEquals(_finalizing, state))
                   && state.TextChanges - state.LastTextChanges <= 1
                ? state.LastText
                : null;
        }
    }

    // A chat field that Enter sent reads as blank afterwards.
    private static bool IsEmptied(string text)
    {
        return string.IsNullOrWhiteSpace(text);
    }

    private void OnFocusChanged(AtSpiElementRef element)
    {
        lock (_gate)
        {
            if (
                _armed is null
                || string.Equals(
                    element.BusName,
                    _armed.Element.BusName,
                    StringComparison.Ordinal
                )
            )
            {
                // Not tracking, or focus stayed inside the same application. Same-app focus
                // changes never end tracking because some apps (LibreOffice Writer) re-assert
                // focus on structural panes between keystrokes while the user is still editing
                // the armed field; a genuine move to another field of the same app is covered
                // by the idle and timeout commits (text-changed matching stays element-exact).
                return;
            }
        }

        // Focus left the application that owns the armed element: a FINAL commit — it learns
        // the edit if there was one and otherwise cleanly disarms.
        CommitInBackground(final: true);
    }

    private void OnIdle(int generation)
    {
        // Idle commits are NON-FINAL: we persist the current diff but stay armed on the same
        // baseline so a later focus-out/timeout can re-diff and overwrite a partial edit the
        // user was still typing when the idle timer fired (LearnCorrection overwrites the
        // Replacement for an Original it already knows — the self-heal mechanism).
        CommitInBackground(final: false, generation);
    }

    private void OnTimeout(int generation)
    {
        // Timeout is a FINAL commit: learn any pending edit that never triggered a focus-out
        // or idle commit and drop the state.
        CommitInBackground(final: true, generation);
    }

    // generation is set for timer-driven commits (idle/timeout) and null for event-driven ones
    // (focus-out). A timer callback can be queued just before StopTimers disposes its timer, so
    // reject it when it belongs to a superseded armed session.
    private void CommitInBackground(bool final, int? generation = null)
    {
        lock (_gate)
        {
            var state = _armed;
            if (generation is not null && state?.Generation != generation)
            {
                return;
            }

            if (state is null)
            {
                return;
            }

            // Idle (non-final) commits only run once a text-changed event actually flagged an edit;
            // without one there is nothing new to read. A FINAL commit (focus-out/timeout) always
            // reads the field even when no event arrived — event registration is best-effort and can
            // lag the arm, so this read is the fallback that still catches an edit no event
            // reported. CommitAsync diffs against the baseline, so a field that truly didn't change
            // simply learns nothing.
            if (!state.Edited && !final)
            {
                return;
            }

            if (final)
            {
                // Final commits disarm and stop timers up front; the ArmedState snapshot is then
                // touched only inside the serialized commit chain below. The state keeps its
                // text-events lease and change count until the commit ends (CommitFinalAsync), so
                // a field emptied just before the switch still matches its last snapshot.
                ReleaseFinalizing();
                _finalizing = state;
                _armed = null;
                StopTimers();
            }

            // Serialize commits: a non-final idle commit can race a final focus-out commit,
            // and both read the field and call LearnCorrection. Chaining onto _readChain
            // guarantees the previous commit or snapshot finishes first, so awaiting
            // LastCommitTask covers every scheduled commit.
            _readChain = _readChain
                .ContinueWith(
                    _ => final ? CommitFinalAsync(state) : CommitAndFinishAsync(state),
                    TaskScheduler.Default
                )
                .Unwrap();
            LastCommitTask = _readChain;
        }
    }

    private async Task CommitFinalAsync(ArmedState state)
    {
        try
        {
            await CommitAndFinishAsync(state).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_finalizing, state))
                {
                    ReleaseFinalizing();
                }
            }
        }
    }

    // Ends tracking when the commit found the field sent holding a correction this session learned
    // (now, or by an earlier idle commit). Commits already queued for this state must not read the
    // next draft.
    private async Task CommitAndFinishAsync(ArmedState state, string? sentText = null)
    {
        if (!await CommitAsync(state, sentText).ConfigureAwait(false))
        {
            return;
        }

        state.SentWithCorrection = true;
        lock (_gate)
        {
            if (ReferenceEquals(_armed, state))
            {
                DropArmed();
                StopTimers();
            }
        }
    }

    // sentText: the text an emptied field held before it was sent, instead of reading the field.
    // Returns whether the field was sent holding a correction this session has learned.
    private async Task<bool> CommitAsync(ArmedState state, string? sentText = null)
    {
        try
        {
            // A commit may have been queued before the user opted out; never read the field
            // or learn once the feature is disabled (or the service is being torn down).
            if (IsOptedOut() || state.SentWithCorrection)
            {
                return false;
            }

            var (finalText, sent) = sentText is not null
                ? (sentText, true)
                : await ReadFinalTextAsync(state).ConfigureAwait(false);
            if (finalText is null || IsOptedOut())
                return false;

            // Confine the diff to the dictated span: find the inserted text inside the baseline
            // and read back only the segment the user edited in place. Diffing the whole field
            // (baseline vs finalText) would learn an unrelated edit elsewhere in the document as
            // a "correction" of the dictation. The extraction is EXACT (Ordinal), while ArmAsync
            // anchors with a whitespace/case-tolerant match — so if the app transformed the
            // inserted text (e.g. autocapitalize) the span won't be found and nothing is learned.
            // That is the safe direction; do not weaken the matching to close that gap. The one
            // exception is our own trailing pad space, which may not have landed by the baseline read.
            var editedSpan = ExtractEditedInsertedText(
                state.InsertedText,
                state.Baseline,
                finalText,
                allowMissingPad: state.AnchoredOnFocusedElement
            );
            if (editedSpan is null)
                return false;

            var reverted = finalText == state.Baseline || editedSpan == state.InsertedText
                || state.InsertedText.EndsWith(' ') && editedSpan == state.InsertedText[..^1];
            if (state.LearnedByOriginal.Count > 0 && !IsOptedOut())
            {
                // Another word may still be edited after the original spelling is back.
                var words = state.LearnedByOriginal.Keys;
                var restored = reverted ? words.ToArray()
                    : CorrectionSuggestionService.RestoredWords(state.InsertedText, editedSpan, words).ToArray();
                if (restored.Length > 0)
                {
                    _dictionary.UndoLearnedCorrections(restored.Select(word => state.LearnedByOriginal[word]).ToArray());
                    foreach (var word in restored)
                        state.LearnedByOriginal.Remove(word);
                }
            }

            if (reverted)
                return false;

            var suggestions = CorrectionSuggestionService.GenerateSeparateSuggestions(
                state.InsertedText,
                editedSpan
            );

            var batch = new List<CorrectionSuggestion>();
            var holdsLearnedCorrection = false;
            foreach (var suggestion in suggestions)
            {
                holdsLearnedCorrection |= RepeatsLearnedWord(suggestion, state.LearnedByOriginal);
                // De-fuse any edit already learned this session from the genuinely new one (see
                // SplitAtLearnedWords) before applying the gates below.
                foreach (var (original, replacement) in SplitAtLearnedWords(
                             suggestion,
                             state.LearnedByOriginal
                         ))
                {
                    // Silent auto-learn holds a higher bar than the review-first history flow: only
                    // persist when the replacement is a plausible recognition/spelling fix of the
                    // original. CorrectionSuggestionService only rejects majority rewrites once the
                    // total token count exceeds 3, so without this a short "call mom" -> "email dad"
                    // change of intent would be silently learned as a correction.
                    if (!IsLikelyRecognitionFix(original, replacement))
                    {
                        // Redact the raw strings: they can contain sensitive target-app text.
                        Trace.WriteLine(
                            "[TargetAppLearning] Rejected low-similarity edit (likely a change of intent)."
                        );
                        continue;
                    }

                    if (ChangeOfIntentWords.IsChangeOfIntent(original, replacement))
                    {
                        Trace.WriteLine(
                            "[TargetAppLearning] Rejected an edit of a number, date or everyday word."
                        );
                        continue;
                    }

                    if (state.LearnedByOriginal.TryGetValue(original, out var previous))
                    {
                        // Identical to what we already learned this session — skip so a non-final
                        // idle commit followed by an identical final commit doesn't inflate
                        // TimesCorrected.
                        if (string.Equals(previous.Replacement, replacement, StringComparison.Ordinal))
                        {
                            holdsLearnedCorrection = true;
                            continue;
                        }

                        // The user kept typing words after the correction was already complete, so
                        // the diff now appends them to the replacement (e.g. "Kubernetes" then
                        // "Kubernetes now"). Keep the earlier, correct value rather than widen it.
                        if (IsWidening(previous.Replacement, replacement))
                        {
                            Trace.WriteLine(
                                "[TargetAppLearning] Ignoring widened replacement (kept earlier value)."
                            );
                            continue;
                        }
                    }

                    batch.Add(new CorrectionSuggestion(original, replacement));
                }
            }

            if (batch.Count == 0)
            {
                return sent && holdsLearnedCorrection;
            }

            // Final consent gate before persisting: the text read awaited too, so an opt-out that
            // landed while it was pending must stop the write. No await follows, so this closes the
            // window down to nothing.
            if (IsOptedOut())
            {
                return false;
            }

            var learned = _dictionary.LearnObservedCorrections(batch, state.CorrectionTrace, state.LearnedByOriginal);
            if (learned.Count == 0)
            {
                // The dictionary rejected every pair (unsafe token, existing non-session entry):
                // record nothing as learned so a later commit doesn't treat it as settled.
                return sent && holdsLearnedCorrection;
            }

            foreach (var entry in learned)
            {
                state.LearnedByOriginal[entry.Original] = entry;
            }

            // Reverting a previous rule removes it, rather than learning its inverse.
            var additions = learned.Where(entry => !entry.Removed).ToArray();
            if (additions.Length == 0)
                return sent;

            Trace.WriteLine("[TargetAppLearning] Learned corrections from a target-app edit.");

            // Best-effort: fetch the corrected element's on-screen box so the feedback surface can
            // place its toast beside it. A null result (no Component interface, native-Wayland junk,
            // read failure) just falls back to a fixed spot downstream — never blocks the event.
            var extents = await _client.TryGetScreenExtentsAsync(state.Element).ConfigureAwait(false);
            // Also fetch the window frame: only the toast knows the screens, so it decides whether
            // the extents are usable or the frame is needed (LearnedToastPlacement.ChooseAnchor).
            // Optional, like the extents: a failed lookup leaves the frame null and still raises.
            CompositorWindowFrame? windowFrame = null;
            try
            {
                if (
                    _windowFrames is not null
                    && state.TargetWindowHandle is { } handleTask
                    && await handleTask.ConfigureAwait(false) is { } window
                )
                {
                    windowFrame = await _windowFrames
                        .TryGetWindowFrameAsync(window, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[TargetAppLearning] Window frame lookup failed: {ex.Message}");
            }

            RaiseCorrectionsLearned(
                new LearnedCorrectionsBatch(additions, extents) { TargetWindowFrame = windowFrame }
            );
            return sent;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TargetAppLearning] Commit failed: {ex.Message}");
            return false;
        }
    }

    // The field's text at commit, or null when it can't or mustn't be read; Sent when the field
    // read as emptied and the text is what it held before.
    private async Task<(string? Text, bool Sent)> ReadFinalTextAsync(ArmedState state)
    {
        // Re-check the role right before the final read: up to the whole tracking window
        // has passed since arming, and the element can have become a password field in
        // that time (role flip, or the toolkit recycling the object path for a new
        // widget). Fail closed on indeterminate, mirroring the arm-time guard.
        if (await _client.IsPasswordFieldAsync(state.Element).ConfigureAwait(false) != false)
        {
            Trace.WriteLine(
                "[TargetAppLearning] Element is no longer positively non-password at commit; dropping."
            );
            return (null, false);
        }

        // The role read above awaited: a disable during it isn't serialized with this commit,
        // so re-check before reading the field text — never read a target field after opt-out.
        if (IsOptedOut())
        {
            return (null, false);
        }

        var finalText = await _client.TryReadTextAsync(state.Element, MaxTrackedTextLength)
            .ConfigureAwait(false);

        if (finalText is not null
            && TakeSentText(state, finalText) is { } clearedText
            // The dictation sent unchanged only matters when it undoes a correction learned earlier.
            && (state.LearnedByOriginal.Count > 0
                || !string.Equals(clearedText, state.Baseline, StringComparison.Ordinal)))
        {
            return (clearedText, true);
        }

        // Enter sent and emptied a chat field, so only the last text read before that can hold
        // the user's correction. Without one, there is nothing to learn.
        return finalText is not null && IsEmptied(finalText)
            ? (TextBeforeEmptied(state), true)
            : (finalText, false);
    }

    // Confines the diff to the dictated span: locate the inserted text within the baseline and
    // read back only the segment that changed in place. Requires exactly one occurrence of
    // insertedText in the baseline under the SAME case/whitespace-insensitive matching ArmAsync
    // anchored with (a second copy is ambiguous — we can't tell which was the dictation — so
    // nothing is learned). For that sole occurrence the baseline's prefix must still start the
    // final text and its suffix must still end it; the edited middle is returned.
    private static string? ExtractEditedInsertedText(
        string insertedText,
        string baseline,
        string finalText,
        bool allowMissingPad
    )
    {
        if (insertedText.Length == 0)
        {
            return null;
        }

        // Reject a baseline holding the inserted text more than once under ArmAsync's own
        // case/whitespace-insensitive matching — else a pre-existing copy differing only in
        // case/spacing slips past an Ordinal check (baseline "form Form": editing the first copy to
        // "from" would mis-learn "form" -> "from"). Bailing is the safe direction.
        if (CountNormalizedOccurrences(baseline, insertedText) != 1)
        {
            return null;
        }

        var anchor = insertedText;
        var start = baseline.IndexOf(anchor, StringComparison.Ordinal);
        if (start < 0 && allowMissingPad && char.IsWhiteSpace(insertedText[^1]))
        {
            // The trailing pad space (DictationInsertionTextFormatter) is typed last, so the baseline
            // can be read before it lands and ArmAsync's whitespace-collapsed anchor still accepts it.
            // The pad isn't dictated content: frame the span without it. Only for the focused
            // element: a recent sibling holding the unpadded text isn't proven to be the target.
            anchor = insertedText.TrimEnd();
            start = baseline.IndexOf(anchor, StringComparison.Ordinal);
        }

        if (start < 0)
        {
            // The sole normalized occurrence was transformed (e.g. autocapitalized), so there is no
            // exact span to read back — learn nothing rather than guess.
            return null;
        }

        var prefix = baseline[..start];
        var suffix = baseline[(start + anchor.Length)..];
        if (finalText.StartsWith(prefix, StringComparison.Ordinal)
            && finalText.EndsWith(suffix, StringComparison.Ordinal)
            && finalText.Length >= prefix.Length + suffix.Length)
        {
            return suffix.Length == 0
                ? finalText[prefix.Length..]
                : finalText[prefix.Length..^suffix.Length];
        }

        return null;
    }

    // Test seam: fires CorrectionsLearned exactly as a commit would (no source extents, as a
    // native-Wayland app would report), so feedback-surface tests can drive the event without
    // staging a full arm→commit flow.
    internal void RaiseCorrectionsLearnedForTest(IReadOnlyList<LearnedDictionaryCorrection> learned)
    {
        RaiseCorrectionsLearned(new LearnedCorrectionsBatch(learned, SourceExtents: null));
    }

    // Test seam: runs the idle commit now, as its timer would, so a test can hold its read.
    internal void RunIdleCommitForTest()
    {
        CommitInBackground(final: false);
    }

    // Test seam: runs the text snapshot now, as its timer would, so a test controls its order.
    internal void RunSnapshotForTest()
    {
        lock (_gate)
        {
            if (_armed is not null)
            {
                OnSnapshotDue(_armed.Generation);
            }
        }
    }

    // Isolates each handler so one throwing subscriber can't break the others or the commit.
    private void RaiseCorrectionsLearned(LearnedCorrectionsBatch batch)
    {
        if (CorrectionsLearned is not { } handler)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList().Cast<Action<LearnedCorrectionsBatch>>())
        {
            try
            {
                subscriber(batch);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[TargetAppLearning] CorrectionsLearned handler threw: {ex.Message}");
            }
        }
    }

    private void Disarm()
    {
        lock (_gate)
        {
            DropArmed();
            ReleaseFinalizing();
            StopTimers();
        }
    }

    // Failure-path disarm for ArmAsync: only the most recently entered arm may clear the
    // armed state — a stale arm's cleanup must not tear down a newer session it lost to. The
    // sequence check must run under _gate: a newer arm increments the sequence and installs its
    // state under the same lock, so checking outside it lets a preempted stale cleanup pass the
    // check and then dispose the newer arm (and its text-changed lease) once it acquires the gate.
    private void DisarmIfCurrent(int armSequence)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _armEntrySequence) != armSequence)
            {
                return;
            }

            DropArmed();
            StopTimers();
        }
    }

    // Clears _armed and disposes the state it held (releasing its text-changed lease so the
    // AT-SPI registration drops once nothing is armed). The single choke point for discarding an
    // armed state: every path that drops _armed routes through here (a final commit instead hands
    // it to _finalizing, released by ReleaseFinalizing) so the lease can never leak and silently
    // reinstate the permanent text-event flood. Caller must hold _gate.
    private void DropArmed()
    {
        _armed?.Dispose();
        _armed = null;
    }

    // Same as DropArmed, for the state a final commit holds. Caller must hold _gate.
    private void ReleaseFinalizing()
    {
        _finalizing?.Dispose();
        _finalizing = null;
    }

    // Caller must hold _gate.
    private void StopTimers()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;
        _timeoutTimer?.Dispose();
        _timeoutTimer = null;
        _snapshotTimer?.Dispose();
        _snapshotTimer = null;
        _snapshotPending = false;
    }

    private void LogSkipOnce(string message)
    {
        Trace.WriteLine($"[TargetAppLearning] {message}");
        lock (_gate)
        {
            if (!_loggedSkips.Add(message))
            {
                return;
            }
        }

        _errorLog.AddEntry(message, ErrorCategory.Detection);
    }

    // Ties a timer callback to the owner and the arm generation it was created for.
    private readonly record struct TimerToken(
        TargetAppCorrectionLearningService Owner,
        int Generation
    );

    private sealed class ArmedState(
        AtSpiElementRef element,
        string baseline,
        string insertedText,
        int generation,
        IDisposable textEventsLease
    ) : IDisposable
    {
        // Lease keeping AT-SPI text-changed events registered while this window is armed. It is
        // released (deregistering the event with the registry when this was the last holder) when
        // the armed state is dropped — see DropArmed and ReleaseFinalizing.
        // ReSharper disable once ReplaceWithPrimaryConstructorParameter -- keep an explicit named
        // field: it documents the held lease and matches how this record projects its other ctor
        // params into named members (Element/Baseline/... below).
        private readonly IDisposable _textEventsLease = textEventsLease;

        public AtSpiElementRef Element { get; } = element;
        public string Baseline { get; } = baseline;

        // The text this dictation inserted, exactly as anchored. Commit confines the diff to
        // this span within the field so an unrelated edit elsewhere in the document is not
        // learned as a correction of the dictation.
        public string InsertedText { get; } = insertedText;
        public DictionaryCorrectionTrace? CorrectionTrace { get; init; }
        public int Generation { get; } = generation;
        public bool Edited { get; set; }

        // Text-changed events seen while armed. Guarded by _gate.
        public int TextChanges { get; set; }

        // The text last deleted from the field's start, while it may still prove to have been the
        // whole field. Guarded by _gate.
        public ClearedText? Cleared { get; set; }

        // Code points deleted since the last insertion. Guarded by _gate.
        public int ErasedInARow { get; set; }

        // The field's latest non-empty text, from the snapshots taken after text changes, and the
        // TextChanges count when that read started. Touched only inside the serialized read chain,
        // so they need no synchronization.
        public string? LastText { get; set; }
        public int LastTextChanges { get; set; }

        // Set when the field was sent holding a correction learned this session; tracking ends
        // then. Touched only inside the serialized read chain.
        public bool SentWithCorrection { get; set; }

        // Frame-locator handle of the window the dictation landed in, for anchoring feedback when
        // the element has no global extents. Also checked during stale-focus recovery.
        public Task<string?>? TargetWindowHandle { get; init; }

        // False when ArmAsync fell back to a recently focused sibling of the focused element.
        public bool AnchoredOnFocusedElement { get; init; }

        // Keyed by the word in the inserted text, which can itself be the output
        // of a previous dictation's correction. Each receipt retains its own rule.
        // Touched only inside the serialized commit chain, so it needs no synchronization.
        public Dictionary<string, LearnedDictionaryCorrection> LearnedByOriginal { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public void Dispose()
        {
            _textEventsLease.Dispose();
        }
    }

    // TextSince is what the edits after the deletion put into an empty field.
    private sealed record ClearedText(string Text, string TextSince, long Timestamp);
}
