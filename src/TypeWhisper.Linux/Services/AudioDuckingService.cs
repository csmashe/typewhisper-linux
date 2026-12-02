using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Lowers the volume of all active PulseAudio/PipeWire sink inputs during
///     dictation so that playback doesn't bleed into the microphone capture.
///     Uses <c>pactl</c> — available on PipeWire via pipewire-pulse as well as
///     on native PulseAudio. Silently no-ops when pactl is absent.
///     <para>
///         The sound server remembers each app's last stream volume (WirePlumber's
///         stream-properties, PulseAudio's module-stream-restore), so a stream that ends
///         while ducked, or a crash mid-recording, would bring that app back quiet for
///         good. Every lowered volume is journaled to disk before it is lowered, and a
///         stream that comes back at the ducked level gets its original volume back.
///     </para>
/// </summary>
public sealed partial class AudioDuckingService : IAudioDuckingService, IDisposable
{
    internal const string JournalFileName = "audio-ducking.json";
    private const double MaximumRawVolume = 98_304d;
    private const int MaxRestoreAttempts = 3;
    private const int MaxPlanChecks = 3;
    private const int MaxRepairRetries = 3;
    // The server stores volumes as floats, so a remembered raw volume can come back a unit or two off.
    private const ulong RawVolumeTolerance = 64;
    private static readonly TimeSpan s_pactlTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan s_newStreamDebounce = TimeSpan.FromMilliseconds(100);
    // Steady stream churn would otherwise keep pushing the pass past the end of a short recording.
    private static readonly TimeSpan s_newStreamMaxDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan s_restoreRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_planCheckRetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly IReadOnlyDictionary<string, string> s_pactlEnvironment =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["LC_ALL"] = "C" };
    // pactl 16+ looks the sink input up before setting its volume, so a vanished
    // stream fails that lookup instead of the older "Failure:" wording.
    private static readonly HashSet<string> s_vanishedSinkInputErrors = new(StringComparer.Ordinal)
    {
        "Failure: No such entity",
        "Failed to get sink input information: No such entity",
    };
    private static readonly JsonSerializerOptions s_journalJsonOptions = new() { WriteIndented = true };

    // "Sink Input #593" — block header in `pactl list sink-inputs` output.
    [GeneratedRegex(@"^Sink Input #(\d+)")]
    private static partial Regex SinkInputIdRegex();

    // Raw pa_volume_t followed by its percentage representation.
    [GeneratedRegex(@"(?<![-0-9.])([0-9]+)\s*/\s*[0-9]+%")]
    private static partial Regex RawVolumeRegex();

    // `key = "value"` lines in a sink input's Properties section.
    [GeneratedRegex("""^([A-Za-z0-9_.-]+) = "(.*)"$""")]
    private static partial Regex PropertyRegex();

    // "Cookie: 3922:700c" in `pactl info`. PulseAudio and pipewire-pulse pick a new
    // cookie on every server start, which makes it the server-instance token.
    [GeneratedRegex(@"^Cookie:\s*(\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex ServerCookieRegex();

    private readonly IProcessRunner _processRunner;
    private readonly IErrorLogService _errorLog;
    private readonly string? _journalPath;
    private readonly IDefaultDeviceChangeWatcher? _newStreamWatcher;
    private readonly string _ownProcessId;
    private readonly Func<string, string?> _parentProcessId;
    // Taken before _volumesGate, never inside it, so journal writes land in snapshot order.
    private readonly Lock _journalGate = new();
    // Guarded by _volumesGate, mirroring MediaPauseService's _playersGate:
    // RestoreAudio is reachable from async continuations and Dispose, so two
    // threads can otherwise enumerate/mutate the dictionary concurrently.
    // pactl round trips stay OUTSIDE the gate; only a duck's set-volume is LAUNCHED inside it.
    private readonly Dictionary<string, SavedVolumeState> _savedVolumes =
        new(StringComparer.Ordinal);
    // Streams lowered by an earlier recording or run that were gone before their restore.
    // The server hands their remembered (ducked) volume to the app's next stream.
    private readonly List<JournalEntry> _pendingRestores = [];
    // Journaled by the running pass just before its set-volume launches.
    private readonly List<JournalEntry> _plannedDucks = [];
    // A later duck gets a higher number, across runs.
    private long _nextDuckSequence = 1;
    private readonly Lock _volumesGate = new();
    // _isDucked stays false until a duck COMPLETES: RestoreAudio must not run while a
    // duck is mid-flight, or a restore could put an original volume back and remove
    // the entry just before the duck's queued set-volume lands — leaving the stream
    // ducked with nothing tracking it. _duckInProgress separately blocks duck
    // re-entry so the two guards can't be satisfied by the same half-open state.
    private bool _duckInProgress;
    // Between DuckAudio and RestoreAudio: streams that start in between are lowered too.
    private bool _sessionActive;
    private float _sessionFactor;
    // Bumped by each recording, so a pass never launches an earlier recording's plans in a later one.
    private long _sessionGeneration;
    // Streams at a level the user set mid-duck or before a crash: lowered from their own level, never given a sibling's.
    // Cleared when a recording starts with no duck tracked; a recording that inherits ducks keeps them.
    private readonly HashSet<StreamRef> _ownLevelStreams = [];
    // Retries scheduled since a pass last read the server.
    private int _repairRetries;
    // Numbers each scheduled repair retry, so an earlier one is never published over a later one.
    private long _repairRetrySequence;
    private long _publishedRepairRetry;
    // A recording started over a failed restore without ducking; its stop restores, so the idle retry waits.
    private bool _recordingOverFailedRestore;
    // Another pass was asked for while one ran; the running pass runs it next.
    private bool _passRequested;
    // A restore that arrived mid-duck is deferred, not dropped: the duck's finally runs
    // it once the last set-volume has landed. Dropping it would leave every stream the
    // duck just lowered quiet forever when shutdown or session loss races the duck.
    private bool _restorePending;
    private bool _isDucked;
    // Set by RestoreAudioForShutdown under the gate; no duck set-volume starts after it.
    private bool _shutDown;
    // The running duck set-volume, registered in the critical section that launched it.
    private InFlightDuck? _inFlightDuck;

    public AudioDuckingService(
        IProcessRunner processRunner,
        IErrorLogService errorLog,
        SystemCommandAvailabilityService commands
    )
        : this(
            processRunner,
            errorLog,
            Path.Join(TypeWhisperEnvironment.DataPath, JournalFileName),
            new PactlDefaultDeviceWatcher(
                commands,
                processRunner,
                IsNewSinkInputEvent,
                s_newStreamDebounce,
                s_newStreamMaxDelay
            ),
            restoreRetryWait: () => Task.Delay(s_restoreRetryDelay)
        )
    {
    }

    // A null journal path turns journaling off; only tests do that.
    internal AudioDuckingService(
        IProcessRunner processRunner,
        IErrorLogService errorLog,
        string? journalPath = null,
        IDefaultDeviceChangeWatcher? newStreamWatcher = null,
        int? ownProcessId = null,
        Func<string, string?>? parentProcessId = null,
        Func<Task>? restoreRetryWait = null
    )
    {
        _processRunner = processRunner;
        _errorLog = errorLog;
        _journalPath = journalPath;
        _newStreamWatcher = newStreamWatcher;
        _ownProcessId = (ownProcessId ?? Environment.ProcessId).ToString(CultureInfo.InvariantCulture);
        _parentProcessId = parentProcessId ?? ReadParentProcessId;
        // Set before the startup pass, which can need it.
        RestoreRetryWait = restoreRetryWait;

        if (!LoadJournal())
        {
            return;
        }

        EnsureWatchingNewStreams();
        StartupRepair = Task.Run(RequestPass);
    }

    // Repairs what an interrupted earlier run left lowered.
    internal Task StartupRepair { get; } = Task.CompletedTask;

    // Test seam: runs just before RestoreAudioForShutdown waits for an in-flight set-volume.
    internal Action? ShutdownWaitStarting { get; init; }

    // Test seam: runs under the gate, after the shutdown check and before the set-volume launches.
    internal Action? DuckCommandLaunching { get; init; }

    // Test seam: runs after a set-volume exits, before the duck settles it.
    internal Action? DuckCommandExited { get; init; }

    // Test seam: runs after the pass settles a set-volume, before it journals what the settle dropped.
    internal Action? DuckSettled { get; init; }

    // Test seam: runs after the pass journals a planned duck, before it launches.
    internal Action? DuckPlansJournaled { get; init; }

    // Test seam: runs after a stream's inherited restore is journaled, before the stream is tracked.
    internal Action? InheritedRestoreJournaled { get; init; }

    // A failed restore, or a pass that could not read the server, is retried once this task completes; null never retries.
    internal Func<Task>? RestoreRetryWait { get; init; }

    // The latest scheduled retry, for tests to wait on.
    internal Task RestoreRetry { get; private set; } = Task.CompletedTask;

    // The latest scheduled retry of a pass that could not read the server, for tests to wait on.
    internal Task RepairRetry { get; private set; } = Task.CompletedTask;

    internal static bool IsNewSinkInputEvent(string? line)
    {
        return line?.StartsWith("Event 'new' on sink-input #", StringComparison.Ordinal) == true;
    }

    public void DuckAudio(float factor)
    {
        lock (_volumesGate)
        {
            if (_shutDown || _sessionActive)
            {
                return;
            }

            if (_duckInProgress)
            {
                // A repair or a previous recording's pass is running; it ducks for this
                // recording once it ends. Its deferred restore is dropped: the streams it
                // would restore stay lowered for this recording and are restored with it. Its
                // own-level streams are kept too, so none takes a carried duck's original.
                _sessionActive = true;
                _sessionFactor = factor;
                _sessionGeneration++;
                _restorePending = false;
                _passRequested = true;
                return;
            }

            // A failed restore still holds original volumes; ducking over it would save
            // already-lowered ones.
            if (_isDucked)
            {
                _recordingOverFailedRestore = true;
                return;
            }

            _sessionActive = true;
            _sessionFactor = factor;
            _sessionGeneration++;
            _ownLevelStreams.Clear();
            _duckInProgress = true;
        }

        EnsureWatchingNewStreams();
        RunPasses();
    }

    public void RestoreAudioForShutdown(TimeSpan settleTimeout)
    {
        InFlightDuck? inFlightDuck;
        bool plansDropped;
        lock (_volumesGate)
        {
            _shutDown = true;
            _sessionActive = false;
            inFlightDuck = _inFlightDuck;
            // None of these launches now; the in-flight set's stream is already in _savedVolumes.
            plansDropped = _plannedDucks.Count > 0;
            _plannedDucks.Clear();
        }

        if (plansDropped)
        {
            WriteJournal();
        }

        if (inFlightDuck is not null)
        {
            SettleForShutdown(inFlightDuck, settleTimeout);
        }

        // Never deferred: shutdown exits right after this returns.
        RestoreSavedVolumes();
    }

    // The runner kills pactl at its timeout, so the set-volume normally exits within the wait.
    private void SettleForShutdown(InFlightDuck inFlightDuck, TimeSpan settleTimeout)
    {
        ShutdownWaitStarting?.Invoke();
        WaitForExit(inFlightDuck.Command, settleTimeout);

        bool stillRunning;
        var landedAfterShutdownRestore = false;
        var restoreDropped = false;
        lock (_volumesGate)
        {
            stillRunning = inFlightDuck is { Settled: false, Command.IsCompleted: false };
            if (stillRunning)
            {
                // Restored without it; the duck undoes this set itself once it exits. The app may
                // exit first, so the journal keeps the stream for the next run to check.
                inFlightDuck.LandsAfterShutdownRestore = true;
                AddPendingRestoreLocked(
                    new JournalEntry(
                        inFlightDuck.Identity,
                        inFlightDuck.InputId,
                        inFlightDuck.ServerCookie,
                        inFlightDuck.OriginalVolumes,
                        inFlightDuck.DuckedVolumes,
                        DuckSequence: inFlightDuck.DuckSequence
                    )
                );
            }
            else
            {
                // An earlier shutdown call may have restored without it; whoever settles it owes the undo.
                landedAfterShutdownRestore = SettleDuck(inFlightDuck, out restoreDropped);
            }
        }

        if (restoreDropped)
        {
            WriteJournal();
        }

        if (landedAfterShutdownRestore)
        {
            UndoLateDuck(inFlightDuck);
        }

        if (stillRunning)
        {
            WriteDiagnostic(
                $"[AudioDuckingService] Set-volume still running after {settleTimeout.TotalMilliseconds:0} ms at shutdown; restoring without it."
            );
        }
    }

    public void RestoreAudio()
    {
        lock (_volumesGate)
        {
            _sessionActive = false;
            _recordingOverFailedRestore = false;
            if (_duckInProgress)
            {
                _restorePending = true;
                return;
            }

            if (!_isDucked)
            {
                return;
            }
        }

        RestoreSavedVolumes();
    }

    // Start is a no-op while the watcher runs, and relaunches one that gave up reconnecting.
    private void EnsureWatchingNewStreams()
    {
        try
        {
            _newStreamWatcher?.Start(RequestPass);
        }
        catch (Exception ex)
        {
            WriteDiagnostic($"[AudioDuckingService] Watching for new streams failed: {ex.Message}");
        }
    }

    // New stream or startup: lowers new streams while recording, repairs ones back at a ducked level.
    private void RequestPass()
    {
        lock (_volumesGate)
        {
            if (_shutDown || (!_sessionActive && _pendingRestores.Count == 0))
            {
                return;
            }

            if (_duckInProgress)
            {
                _passRequested = true;
                return;
            }

            _duckInProgress = true;
        }

        RunPasses();
    }

    // Caller set _duckInProgress. Runs passes until none is requested, then the deferred restore.
    private void RunPasses()
    {
        while (true)
        {
            var serverUnread = false;
            try
            {
                serverUnread = !RunPass();
            }
            catch (Exception ex)
            {
                // Entries saved before the failure are kept: they hold the only copy of the
                // original volumes for streams already ducked, and RestoreAudio needs them.
                Debug.WriteLine($"[AudioDuckingService] Duck failed: {ex.Message}");
            }

            bool plansDropped;
            bool runAgain;
            var restoreDeferred = false;
            long retryRepair = 0;
            lock (_volumesGate)
            {
                // Plans still here never launched.
                plansDropped = _plannedDucks.Count > 0;
                _plannedDucks.Clear();
                _isDucked = _savedVolumes.Count > 0;
                if (!serverUnread)
                {
                    _repairRetries = 0;
                }

                runAgain = !_shutDown && _passRequested;
                _passRequested = false;
                if (!runAgain)
                {
                    _duckInProgress = false;
                    // Shutdown restores everything itself and never defers to the duck.
                    restoreDeferred = !_shutDown && _restorePending && _isDucked;
                    _restorePending = false;
                    // No new-stream event may come for a stream that is still playing, so the repair is retried.
                    if (serverUnread && !_shutDown && _pendingRestores.Count > 0 && _repairRetries < MaxRepairRetries)
                    {
                        _repairRetries++;
                        retryRepair = ++_repairRetrySequence;
                    }
                }
            }

            // A later run would otherwise raise these untouched streams if they sit at the planned level.
            if (plansDropped)
            {
                WriteJournal();
            }

            if (runAgain)
            {
                continue;
            }

            if (retryRepair > 0 && RestoreRetryWait is not null)
            {
                var retry = RestoreRetryWait().ContinueWith(_ => RequestPass(), TaskScheduler.Default);
                // The retry may already have run and published its successor.
                lock (_volumesGate)
                {
                    if (retryRepair > _publishedRepairRetry)
                    {
                        _publishedRepairRetry = retryRepair;
                        RepairRetry = retry;
                    }
                }
            }

            // Outside the gate: the restore retakes it and runs pactl round trips.
            if (restoreDeferred)
            {
                RestoreSavedVolumes();
            }

            return;
        }
    }

    // Returns false when the server could not be read or a repair failed in a way worth retrying.
    private bool RunPass()
    {
        // The cookie must read the same on both sides of the listing: a restart in
        // between would pair one server's volumes with another server's ids.
        var serverCookie = ReadServerCookie();
        if (serverCookie is null)
        {
            return false;
        }

        if (IsShutDown())
        {
            return true;
        }

        var sinkInputs = ListSinkInputs();
        if (sinkInputs is null)
        {
            return false;
        }

        if (sinkInputs.Count == 0 || IsShutDown())
        {
            return true;
        }

        if (!string.Equals(ReadServerCookie(), serverCookie, StringComparison.Ordinal))
        {
            return false;
        }

        // Left at an earlier duck's level by a repair that could not finish; ducking it again would save that level.
        HashSet<string> unrepaired = new(StringComparer.Ordinal);
        var repairListed = RepairRememberedVolumes(sinkInputs, serverCookie, unrepaired);
        DuckUntrackedStreams(sinkInputs, serverCookie, unrepaired);
        return repairListed;
    }

    // Returns false when a listing just before a repair failed, or a repair's set failed on a stream that is still there.
    private bool RepairRememberedVolumes(List<SinkInput> sinkInputs, string serverCookie, HashSet<string> unrepaired)
    {
        List<JournalEntry> pending;
        lock (_volumesGate)
        {
            // Oldest duck first, so the server ends up remembering a later duck's original.
            pending = [.. _pendingRestores.OrderBy(entry => entry.DuckSequence)];
        }

        // A live stream with its own entry is never claimed by another stream's entry.
        var ownedIds = pending
            .Where(entry => entry.ServerCookie == serverCookie && !entry.OwnStreamTakenOver)
            .Select(entry => entry.InputId)
            .ToHashSet(StringComparer.Ordinal);
        // A repaired stream is never repaired again by another entry: its restored volume can
        // equal that entry's ducked level, and the server now remembers the restored one.
        // That includes a repair an interrupted run journaled but never finished.
        var repairedIds = pending
            .SelectMany(entry => entry.Repairs ?? [])
            .Where(repair => repair.ServerCookie == serverCookie)
            .Select(repair => repair.InputId)
            .ToHashSet(StringComparer.Ordinal);

        // Removed together at the end, so a mid-pass claim write never journals one entry's removal (and its claims) early.
        // Positions into pending, which an inheritance updates for every entry it excludes the stream from.
        List<(int Position, bool StreamAlive, List<string>? Awaited)> settled = [];
        var listed = true;
        for (var position = 0; position < pending.Count; position++)
        {
            var entry = pending[position];
            var allRepaired = true;
            var anyMatched = false;
            // Streams left to another entry's repair; the entry stays pending if one of them fails.
            List<string>? awaited = null;
            var streamAlive = entry.IsOwnStream(entry.InputId, serverCookie)
                && sinkInputs.Exists(input => input.Id == entry.InputId);
            // Nothing to restore; settling it keeps its live stream from becoming another entry's replacement.
            if (entry.NeverStarted)
            {
                // Another layout can't be compared, so the stream stays out of this pass's ducks, as for any entry.
                if (streamAlive && sinkInputs.Find(input => input.Id == entry.InputId)?.Volumes.Length != entry.Ducked.Length)
                {
                    unrepaired.Add(entry.InputId);
                    continue;
                }

                settled.Add((position, streamAlive, null));
                continue;
            }

            for (var index = 0; index < sinkInputs.Count; index++)
            {
                var input = sinkInputs[index];
                var ownStream = streamAlive && input.Id == entry.InputId;
                var repairing = entry.IsRepairing(input.Id, serverCookie);
                // The stream itself, or another stream of the same app that has no entry of its
                // own (a sibling that inherited the ducked level is covered by this entry).
                var candidate = ownStream
                    || repairing
                    || (!ownedIds.Contains(input.Id) && entry.Matches(input, serverCookie));
                if (!candidate)
                {
                    continue;
                }

                if (repairedIds.Contains(input.Id) && !repairing && !ownStream)
                {
                    // Another layout says nothing about this entry's replacement, so a later stream may still need it.
                    if (input.Volumes.Length == entry.Ducked.Length)
                    {
                        anyMatched = true;
                        (awaited ??= []).Add(input.Id);
                    }
                    else
                    {
                        allRepaired = false;
                    }

                    continue;
                }

                bool track;
                SavedVolumeState? laterDuck = null;
                lock (_volumesGate)
                {
                    if (_shutDown)
                    {
                        return true;
                    }

                    // Tracked by this recording, which restores it; its app's remembered level is ours again.
                    anyMatched = true;
                    if (_savedVolumes.ContainsKey(input.Id))
                    {
                        continue;
                    }

                    // At any other level the volume was set after the duck, so it is not ours to change.
                    if (!VolumesMatch(input.Volumes, entry.Ducked))
                    {
                        // Another layout can't be compared: the stream may still be ducked, and a later stream may need the entry.
                        if (input.Volumes.Length != entry.Ducked.Length)
                        {
                            unrepaired.Add(input.Id);
                            allRepaired = false;
                        }
                        else if (ownStream)
                        {
                            // The user's level, which can be a sibling's ducked one; a recording lowers it from there.
                            _ownLevelStreams.Add(new StreamRef(input.Id, serverCookie));
                        }

                        continue;
                    }

                    // A later duck's entry that also matches restores it instead: the user set its original last.
                    if (!ownStream && !repairing && pending.Exists(other =>
                            other.DuckSequence > entry.DuckSequence
                            && other.Matches(input, serverCookie)
                            && VolumesMatch(input.Volumes, other.Ducked)
                        ))
                    {
                        (awaited ??= []).Add(input.Id);
                        continue;
                    }

                    // During a recording the stream is already where the duck wants it.
                    track = _sessionActive;
                    // Likewise for a later duck of this recording, which holds the original the user set last.
                    if (track && !ownStream && !repairing)
                    {
                        laterDuck = LatestSiblingDuckLocked(input, serverCookie);
                    }

                    if (track && ownStream)
                    {
                        _savedVolumes.Add(
                            input.Id,
                            new SavedVolumeState(entry.Original, input.Volumes, input.Identity, serverCookie, 0, entry.DuckSequence)
                        );
                    }
                }

                if (laterDuck is not null && laterDuck.DuckSequence > entry.DuckSequence)
                {
                    pending[position] = entry;
                    var inherited = InheritLaterDuck(pending, position, input, serverCookie, laterDuck);
                    entry = pending[position];
                    if (!inherited)
                    {
                        unrepaired.Add(input.Id);
                        allRepaired = false;
                    }

                    continue;
                }

                if (track)
                {
                    // Kept as this entry's repair, so once restored the stream is never another entry's replacement.
                    if (!ownStream)
                    {
                        repairedIds.Add(input.Id);
                        if (!AdoptRepair(ref entry, input, serverCookie))
                        {
                            unrepaired.Add(input.Id);
                            allRepaired = false;
                        }
                    }

                    continue;
                }

                // Claimed in the journal first, so after a crash the next run finishes this repair
                // instead of another entry raising the stream again.
                if (!ownStream)
                {
                    repairedIds.Add(input.Id);
                    if (!ClaimRepair(ref entry, input.Id, serverCookie))
                    {
                        unrepaired.Add(input.Id);
                        allRepaired = false;
                        continue;
                    }
                }

                // Listed again just before the set, so a change made during an earlier repair is seen.
                var relisted = ListSinkInputs();
                listed &= relisted is not null;
                var current = relisted?.Find(stream => stream.Id == input.Id);
                if (current is null || current.Identity != input.Identity)
                {
                    unrepaired.Add(input.Id);
                    allRepaired = false;
                    continue;
                }

                if (!VolumesMatch(current.Volumes, entry.Ducked))
                {
                    sinkInputs[index] = current;
                    if (current.Volumes.Length != entry.Ducked.Length)
                    {
                        unrepaired.Add(input.Id);
                        allRepaired = false;
                    }
                    else
                    {
                        // The user's level, set on this stream since the pass listed it; a recording may have started during the listing.
                        lock (_volumesGate)
                        {
                            _ownLevelStreams.Add(new StreamRef(input.Id, serverCookie));
                        }
                    }

                    continue;
                }

                var result = SetSinkInputVolume(input.Id, entry.Original);
                if (result.Succeeded)
                {
                    repairedIds.Add(input.Id);
                    sinkInputs[index] = input with { Volumes = entry.Original };
                    WriteDiagnostic(
                        $"[AudioDuckingService] Restored sink input {input.Id} from a level an earlier duck left behind."
                    );
                }
                else
                {
                    unrepaired.Add(input.Id);
                    allRepaired = false;
                    // Retried like a failed listing: no new-stream event may come for a stream that is still playing.
                    listed &= s_vanishedSinkInputErrors.Contains(result.StandardError.Trim());
                }
            }

            pending[position] = entry;
            // An entry whose id is gone and that has no identity can never match again.
            var unreachable = !anyMatched && !streamAlive && entry.Identity is null;
            if (!(anyMatched && allRepaired) && !unreachable)
            {
                continue;
            }

            settled.Add((position, streamAlive, awaited));
        }

        List<JournalEntry> handled = [];
        List<StreamRef> handledLiveStreams = [];
        lock (_volumesGate)
        {
            foreach (var (position, streamAlive, awaited) in settled)
            {
                if (awaited?.Exists(unrepaired.Contains) == true)
                {
                    continue;
                }

                var entry = pending[position];
                // While a duck is tracked, the entry keeps its untracked live stream from taking that duck's original.
                if (entry.NeverStarted
                    && entry.ServerCookie == serverCookie
                    && sinkInputs.Exists(input => input.Id == entry.InputId)
                    && !_savedVolumes.ContainsKey(entry.InputId)
                    && (_sessionActive || _savedVolumes.Count > 0))
                {
                    continue;
                }

                handled.Add(entry);
                if (streamAlive)
                {
                    handledLiveStreams.Add(new StreamRef(entry.InputId, serverCookie));
                }
            }

            if (handled.Count == 0)
            {
                return listed;
            }

            foreach (var entry in handled)
            {
                _pendingRestores.Remove(entry);
            }

            // A stream a dropped entry repaired, or that entry's own stream, is still never another entry's replacement.
            StreamRef[] resolved = [.. handled.SelectMany(entry => entry.Repairs ?? []), .. handledLiveStreams];
            if (resolved.Length > 0)
            {
                for (var index = 0; index < _pendingRestores.Count; index++)
                {
                    var remaining = _pendingRestores[index];
                    _pendingRestores[index] = remaining with { Unrelated = [.. remaining.Unrelated ?? [], .. resolved] };
                }
            }
        }

        WriteJournal();
        return listed;
    }

    // Returns false when the repair can't be journaled first.
    private bool ClaimRepair(ref JournalEntry entry, string inputId, string serverCookie)
    {
        lock (_volumesGate)
        {
            if (_shutDown || !AddRepairLocked(ref entry, inputId, serverCookie))
            {
                return false;
            }
        }

        return WriteJournal();
    }

    // The claim is journaled before the stream is tracked, so a shutdown restore never runs ahead of it.
    private bool AdoptRepair(ref JournalEntry entry, SinkInput input, string serverCookie)
    {
        if (!ClaimRepair(ref entry, input.Id, serverCookie))
        {
            return false;
        }

        lock (_volumesGate)
        {
            if (_shutDown)
            {
                return false;
            }

            _savedVolumes.TryAdd(
                input.Id,
                new SavedVolumeState(entry.Original, input.Volumes, input.Identity, serverCookie, 0, entry.DuckSequence)
            );
        }

        return true;
    }

    // Restored to the later duck's original, which can sit within any older entry's ducked level, so every entry
    // that could claim the stream excludes it in the journal write that keeps its restore. Updates pending to match.
    private bool InheritLaterDuck(List<JournalEntry> pending, int position, SinkInput input, string serverCookie, SavedVolumeState laterDuck)
    {
        JournalEntry restore;
        List<(JournalEntry Unexcluded, JournalEntry Excluded)> excluded;
        lock (_volumesGate)
        {
            if (_shutDown || !_pendingRestores.Contains(pending[position]))
            {
                return false;
            }

            excluded = ExcludeFromEntriesLocked(input, serverCookie);
            restore = InheritedRestore(input, serverCookie, laterDuck);
            // A pending entry of its own until it is tracked, so a shutdown in between leaves it to the next run.
            _pendingRestores.Add(restore);
        }

        if (!WriteJournal())
        {
            // Untracked, so the entries must still be able to repair it.
            lock (_volumesGate)
            {
                _pendingRestores.Remove(restore);
                foreach (var (unexcluded, excludedEntry) in excluded)
                {
                    var index = _pendingRestores.IndexOf(excludedEntry);
                    if (index >= 0)
                    {
                        _pendingRestores[index] = unexcluded;
                    }
                }
            }

            return false;
        }

        foreach (var (unexcluded, excludedEntry) in excluded)
        {
            var index = pending.IndexOf(unexcluded);
            if (index >= 0)
            {
                pending[index] = excludedEntry;
            }
        }

        InheritedRestoreJournaled?.Invoke();
        lock (_volumesGate)
        {
            return TrackInheritedLocked(restore, input, serverCookie, laterDuck);
        }
    }

    private static JournalEntry InheritedRestore(SinkInput input, string serverCookie, SavedVolumeState laterDuck)
    {
        return new JournalEntry(input.Identity, input.Id, serverCookie, laterDuck.Volumes, input.Volumes, DuckSequence: laterDuck.DuckSequence);
    }

    // Caller holds _volumesGate. Excludes the stream from every entry that could claim it; returns each entry before and after.
    private List<(JournalEntry Unexcluded, JournalEntry Excluded)> ExcludeFromEntriesLocked(SinkInput input, string serverCookie)
    {
        var stream = new StreamRef(input.Id, serverCookie);
        List<(JournalEntry Unexcluded, JournalEntry Excluded)> excluded = [];
        for (var index = 0; index < _pendingRestores.Count; index++)
        {
            var other = _pendingRestores[index];
            if (!other.Matches(input, serverCookie))
            {
                continue;
            }

            _pendingRestores[index] = other with { Unrelated = [.. other.Unrelated ?? [], stream] };
            excluded.Add((other, _pendingRestores[index]));
        }

        return excluded;
    }

    // Caller holds _volumesGate and has journaled the restore.
    private bool TrackInheritedLocked(JournalEntry restore, SinkInput input, string serverCookie, SavedVolumeState laterDuck)
    {
        if (_shutDown || !_pendingRestores.Remove(restore))
        {
            return false;
        }

        _savedVolumes.TryAdd(
            input.Id,
            new SavedVolumeState(laterDuck.Volumes, input.Volumes, input.Identity, serverCookie, 0, laterDuck.DuckSequence)
        );
        return true;
    }

    // Caller holds _volumesGate. Returns false when the entry is no longer pending.
    private bool AddRepairLocked(ref JournalEntry entry, string inputId, string serverCookie)
    {
        var index = _pendingRestores.IndexOf(entry);
        if (index < 0)
        {
            return false;
        }

        if (entry.IsRepairing(inputId, serverCookie))
        {
            return true;
        }

        entry = entry with { Repairs = [.. entry.Repairs ?? [], new StreamRef(inputId, serverCookie)] };
        _pendingRestores[index] = entry;
        return true;
    }

    private void DuckUntrackedStreams(List<SinkInput> sinkInputs, string serverCookie, HashSet<string> unrepaired)
    {
        List<JournalEntry> planned = [];
        List<(SinkInput Input, SavedVolumeState Sibling)> inheriting = [];
        List<(JournalEntry Restore, SinkInput Input, SavedVolumeState Sibling)> inherited = [];
        long generation;
        lock (_volumesGate)
        {
            if (_shutDown || !_sessionActive)
            {
                return;
            }

            var factor = _sessionFactor;
            generation = _sessionGeneration;
            // ReSharper disable once ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator -- the body adds to _savedVolumes, which the filter reads.
            foreach (var input in sinkInputs)
            {
                if (_savedVolumes.ContainsKey(input.Id) || unrepaired.Contains(input.Id))
                {
                    continue;
                }

                // This recording owns the stream now, so an earlier entry's claim must not raise it after a crash.
                ReleaseClaimsLocked(input.Id, serverCookie);

                // A ducked app's new stream starts at the level the server remembered from
                // the duck; lowering it again would save that level as its original. The server
                // remembers the level set last, so the latest matching duck holds the original.
                var sibling = LatestSiblingDuckLocked(input, serverCookie);
                if (sibling is not null)
                {
                    inheriting.Add((input, sibling));
                    continue;
                }

                planned.Add(
                    new JournalEntry(
                        input.Identity,
                        input.Id,
                        serverCookie,
                        input.Volumes,
                        [.. input.Volumes.Select(volume => ScaleVolume(volume, factor))],
                        // In launch order: the server remembers the last set.
                        DuckSequence: _nextDuckSequence++
                    )
                );
            }

            // All exclusions first, so no stream's exclusion rewrites another's restore.
            foreach (var (input, _) in inheriting)
            {
                ExcludeFromEntriesLocked(input, serverCookie);
            }

            foreach (var (input, sibling) in inheriting)
            {
                var restore = InheritedRestore(input, serverCookie, sibling);
                _pendingRestores.Add(restore);
                inherited.Add((restore, input, sibling));
            }
        }

        if (inherited.Count > 0)
        {
            WriteJournal();
            // Tracked even if the write failed: only this recording's stop puts them back.
            lock (_volumesGate)
            {
                foreach (var (restore, input, sibling) in inherited)
                {
                    TrackInheritedLocked(restore, input, serverCookie, sibling);
                }
            }
        }

        for (var index = 0; index < planned.Count; index++)
        {
            var plan = planned[index];
            // Journaled just before its own launch: after a crash, a plan that never launched could claim a replacement.
            // Nothing is lowered unless the journal holds its original volume first.
            if (!JournalPlan(plan, generation))
            {
                return;
            }

            // An earlier set took time; a volume the user changed meanwhile is theirs, so the plan is dropped.
            if (index > 0 && MayLaunch(generation) && !IsPlanCurrent(plan, generation))
            {
                lock (_volumesGate)
                {
                    _plannedDucks.Remove(plan);
                    // At the user's level, which can be a sibling's or an older entry's ducked one.
                    if (_sessionGeneration == generation)
                    {
                        _ownLevelStreams.Add(new StreamRef(plan.InputId, serverCookie));
                        ExcludeFromEntriesLocked(new SinkInput(plan.InputId, plan.Original, null, plan.Identity), serverCookie);
                    }
                }

                WriteJournal();
                continue;
            }

            InFlightDuck duck;
            lock (_volumesGate)
            {
                // The check, the save and the launch share one critical section, so a
                // shutdown either refuses this set or finds it registered and waits for it.
                // Plans left over from an earlier recording are dropped; the next pass plans for this one.
                if (!MayLaunchLocked(generation))
                {
                    return;
                }

                // Never overwrite: an entry that survived a failed restore still
                // holds the ORIGINAL volume — replacing it here would capture the
                // already-ducked value and lower that stream permanently.
                if (!_savedVolumes.TryGetValue(plan.InputId, out var savedState))
                {
                    savedState = new SavedVolumeState(plan.Original, plan.Ducked, plan.Identity, serverCookie, 0, plan.DuckSequence);
                    _savedVolumes.Add(plan.InputId, savedState);
                }

                _plannedDucks.Remove(plan);
                DuckCommandLaunching?.Invoke();
                // RunAsync returns once pactl has started, so only the launch holds the gate.
                duck = _inFlightDuck = new InFlightDuck(
                    plan.InputId,
                    savedState.Identity,
                    savedState.Volumes,
                    plan.Ducked,
                    savedState.ServerCookie,
                    savedState.DuckSequence,
                    StartSetSinkInputVolume(plan.InputId, plan.Ducked)
                );
            }

            try
            {
                _ = duck.Command.GetAwaiter().GetResult();
            }
            finally
            {
                DuckCommandExited?.Invoke();
                bool landedAfterShutdownRestore;
                bool restoreDropped;
                lock (_volumesGate)
                {
                    landedAfterShutdownRestore = SettleDuck(duck, out restoreDropped);
                }

                DuckSettled?.Invoke();
                if (restoreDropped)
                {
                    WriteJournal();
                }

                if (landedAfterShutdownRestore)
                {
                    UndoLateDuck(duck);
                }
            }
        }
    }

    // Returns false when the plan may not launch or can't be journaled.
    private bool JournalPlan(JournalEntry plan, long generation)
    {
        lock (_volumesGate)
        {
            if (!MayLaunchLocked(generation))
            {
                return false;
            }

            _plannedDucks.Add(plan);
        }

        if (WriteJournal())
        {
            DuckPlansJournaled?.Invoke();
            return true;
        }

        // Never journaled, so there is nothing to drop from the journal.
        lock (_volumesGate)
        {
            _plannedDucks.Remove(plan);
        }

        return false;
    }

    // Caller holds _volumesGate. A tracked duck of the same app whose level the stream starts at.
    // A stream with a pending entry whose set never started is at its own level, even after a later duck took it over.
    private SavedVolumeState? LatestSiblingDuckLocked(SinkInput input, string serverCookie)
    {
        return input.Identity is null
            || _ownLevelStreams.Contains(new StreamRef(input.Id, serverCookie))
            || _pendingRestores.Exists(entry => entry.NeverStarted && entry.InputId == input.Id && entry.ServerCookie == serverCookie)
            ? null
            : _savedVolumes.Values
                .Where(state =>
                    !state.SetNeverStarted
                    && state.Identity == input.Identity
                    && state.ServerCookie == serverCookie
                    && VolumesMatch(input.Volumes, state.Ducked)
                )
                .MaxBy(state => state.DuckSequence);
    }

    // Caller holds _volumesGate. Drops every pending entry's repair or ownership of the stream and keeps the stream out of their matches.
    private void ReleaseClaimsLocked(string inputId, string serverCookie)
    {
        if (!_pendingRestores.Exists(pending =>
                pending.IsRepairing(inputId, serverCookie) || pending.IsOwnStream(inputId, serverCookie)
            ))
        {
            return;
        }

        var stream = new StreamRef(inputId, serverCookie);
        for (var index = 0; index < _pendingRestores.Count; index++)
        {
            var pending = _pendingRestores[index];
            StreamRef[] repairs = [.. (pending.Repairs ?? []).Where(repair => repair != stream)];
            _pendingRestores[index] = pending with
            {
                Repairs = repairs.Length > 0 ? repairs : null,
                Unrelated = pending.Unrelated?.Contains(stream) == true ? pending.Unrelated : [.. pending.Unrelated ?? [], stream],
                OwnStreamTakenOver = pending.OwnStreamTakenOver || pending.IsOwnStream(inputId, serverCookie),
            };
        }
    }

    private bool MayLaunch(long generation)
    {
        lock (_volumesGate)
        {
            return MayLaunchLocked(generation);
        }
    }

    private bool MayLaunchLocked(long generation)
    {
        return !_shutDown && _sessionActive && _sessionGeneration == generation;
    }

    // A failed listing is retried; only a listing that shows a change drops the plan.
    private bool IsPlanCurrent(JournalEntry plan, long generation)
    {
        for (var attempt = 1; MayLaunch(generation); attempt++)
        {
            var listed = ListSinkInputs();
            if (listed is not null)
            {
                var current = listed.Find(input => input.Id == plan.InputId);
                return current is not null && current.Identity == plan.Identity && VolumesMatch(current.Volumes, plan.Original);
            }

            if (attempt == MaxPlanChecks)
            {
                break;
            }

            Thread.Sleep(s_planCheckRetryDelay);
        }

        return false;
    }

    private bool IsShutDown()
    {
        lock (_volumesGate)
        {
            return _shutDown;
        }
    }

    // Caller holds _volumesGate and the set has finished. Returns true when it may have lowered
    // the stream after shutdown's restore started, so the caller must undo it. restoreDropped: the
    // caller must journal that the stream owes no restore.
    private bool SettleDuck(InFlightDuck duck, out bool restoreDropped)
    {
        restoreDropped = false;
        if (duck.Settled)
        {
            return false;
        }

        duck.Settled = true;
        if (ReferenceEquals(_inFlightDuck, duck))
        {
            _inFlightDuck = null;
        }

        // Nothing was lowered: no restore, even after a crash, and no stream starts at its level. Kept tracked so a
        // later pass never gives it a sibling's original. A timeout may still have landed.
        // ReSharper disable once InvertIf -- inverting would duplicate the shutdown-undo return below.
        if (duck.Command is { IsCompletedSuccessfully: true, Result.Started: false }
            && _savedVolumes.TryGetValue(duck.InputId, out var state)
            && state.DuckSequence == duck.DuckSequence)
        {
            _savedVolumes[duck.InputId] = state with { SetNeverStarted = true };
            restoreDropped = true;
        }

        // A timed-out set may still have landed: the server can apply it before pactl reads the reply.
        return duck is
        {
            LandsAfterShutdownRestore: true,
            Command:
            {
                IsCompletedSuccessfully: true,
                Result: { Succeeded: true } or { Started: true, TimedOut: true },
            },
        };
    }

    // Shutdown already restored and dropped this stream's entry, so the late set is undone
    // straight from the duck's own copy of the original volume.
    private void UndoLateDuck(InFlightDuck duck)
    {
        try
        {
            // The same cookie check as RestoreSavedVolumes: after a restart the id may be reused.
            var currentCookie = ReadServerCookie();
            if (currentCookie is null)
            {
                ReportRestoreFailure(
                    $"Failed to restore sink input {duck.InputId} after a late duck: could not read the audio server cookie"
                );
                return;
            }

            if (!string.Equals(currentCookie, duck.ServerCookie, StringComparison.Ordinal))
            {
                WriteDiagnostic(
                    $"[AudioDuckingService] Audio server restarted since sink input {duck.InputId} was ducked; not restoring onto a possibly reused id."
                );
                return;
            }

            var result = SetSinkInputVolume(duck.InputId, duck.OriginalVolumes);
            if (!result.Succeeded)
            {
                ReportRestoreFailure(
                    $"Failed to restore sink input {duck.InputId} after a late duck: {DescribeFailure(result)}"
                );
            }
        }
        catch (Exception ex)
        {
            ReportRestoreFailure(
                $"Failed to restore sink input {duck.InputId} after a late duck: exception: {ex.Message}"
            );
        }
    }

    private static void WaitForExit(Task command, TimeSpan timeout)
    {
        try
        {
            command.Wait(timeout);
        }
        catch (AggregateException)
        {
            // A failed command has still finished.
        }
    }

    // An idle retry stops before any set once a recording or shutdown has taken over the restore.
    private void RestoreSavedVolumes(bool idleRetry = false)
    {
        KeyValuePair<string, SavedVolumeState>[] entries;
        StreamRef[] ownLevel;
        lock (_volumesGate)
        {
            if (_savedVolumes.Count == 0)
            {
                return;
            }

            entries = [.. _savedVolumes];
            ownLevel = [.. _ownLevelStreams];
        }

        // Ids are only unique within one server run; after a restart an unrelated stream
        // can reuse a saved id, so entries from an earlier server are retired, not applied.
        // pactl has no atomic check-and-set: a restart between this read and the set-volume
        // below is not covered.
        var currentCookie = ReadServerCookie();
        // Streams tracked on this server (or any, without a cookie) were already playing, so none is an ended stream's replacement.
        // Neither is a stream whose plan was dropped at the user's level.
        StreamRef[] tracked =
        [
            .. entries
                .Select(saved => new StreamRef(saved.Key, saved.Value.ServerCookie))
                .Concat(ownLevel)
                .Where(stream => currentCookie is null || stream.ServerCookie == currentCookie)
                .Distinct(),
        ];
        var retired = false;
        var retry = false;
        List<(string InputId, SavedVolumeState State)> neverStarted = [];

        foreach (var (inputId, state) in entries)
        {
            try
            {
                if (currentCookie is null)
                {
                    retry |= RecordRestoreFailure(inputId, state, "could not read the audio server cookie", tracked, ref retired);
                    continue;
                }

                if (!string.Equals(currentCookie, state.ServerCookie, StringComparison.Ordinal))
                {
                    WriteDiagnostic(
                        $"[AudioDuckingService] Audio server restarted since sink input {inputId} was ducked; not restoring onto a possibly reused id."
                    );
                    retired |= RetireUntilStreamReturns(inputId, state, tracked);
                    continue;
                }

                // Listed again for each stream, so a change made during an earlier set is seen.
                var current = ListSinkInputs();
                if (current is null)
                {
                    retry |= RecordRestoreFailure(inputId, state, "could not list the sink inputs", tracked, ref retired);
                    continue;
                }

                var input = current.Find(candidate => candidate.Id == inputId);
                if (input is null)
                {
                    retired |= RetireUntilStreamReturns(inputId, state, tracked);
                    continue;
                }

                // Another layout can't be compared: the stream may still be ducked, so the journal keeps it.
                if (input.Volumes.Length != state.Ducked.Length)
                {
                    lock (_volumesGate)
                    {
                        if (OwnsLocked(inputId, state) && _savedVolumes.Remove(inputId))
                        {
                            AddPendingRestoreLocked(ToJournalEntry(inputId, state) with { Unrelated = tracked.Length > 0 ? tracked : null });
                        }
                    }

                    continue;
                }

                // Never lowered, so there is nothing to set.
                if (state.SetNeverStarted)
                {
                    neverStarted.Add((inputId, state));
                    continue;
                }

                if (!VolumesMatch(input.Volumes, state.Ducked) && !VolumesMatch(input.Volumes, state.Volumes))
                {
                    WriteDiagnostic(
                        $"[AudioDuckingService] Sink input {inputId} volume changed while ducked; leaving it."
                    );
                    RemoveSavedVolume(inputId, state);
                    continue;
                }

                if (idleRetry && !IdleRetryMayRun())
                {
                    retry = false;
                    break;
                }

                var result = SetSinkInputVolume(inputId, state.Volumes);
                if (result.Succeeded)
                {
                    RemoveSavedVolume(inputId, state);
                    continue;
                }

                // pactl reports a vanished sink-input on stderr with a trailing newline;
                // trim before the exact match or the classifier never fires in production.
                if (s_vanishedSinkInputErrors.Contains(result.StandardError.Trim()))
                {
                    retired |= RetireUntilStreamReturns(inputId, state, tracked);
                    continue;
                }

                retry |= RecordRestoreFailure(inputId, state, DescribeFailure(result), tracked, ref retired);
            }
            catch (Exception ex)
            {
                retry |= RecordRestoreFailure(inputId, state, $"exception: {ex.Message}", tracked, ref retired);
            }
        }

        lock (_volumesGate)
        {
            // Kept while another restore can still fail, so the entry that restore leaves never claims them.
            if (_savedVolumes.Values.All(saved => saved.SetNeverStarted))
            {
                foreach (var (inputId, _) in neverStarted.Where(stream => OwnsLocked(stream.InputId, stream.State)))
                {
                    _savedVolumes.Remove(inputId);
                }
            }

            _isDucked = _savedVolumes.Count > 0;
            retry &= !_shutDown;
        }

        WriteJournal();
        if (retry)
        {
            ScheduleRestoreRetry();
        }

        // The app's next stream may already be playing, and its new-stream event came
        // before its entry was pending.
        if (retired)
        {
            RequestPass();
        }
    }

    private void RemoveSavedVolume(string inputId, SavedVolumeState state)
    {
        lock (_volumesGate)
        {
            if (OwnsLocked(inputId, state))
            {
                _savedVolumes.Remove(inputId);
            }
        }
    }

    // Caller holds _volumesGate. False once the stream is tracked again, so a stale snapshot leaves its entry alone.
    private bool OwnsLocked(string inputId, SavedVolumeState state)
    {
        return _savedVolumes.TryGetValue(inputId, out var current) && ReferenceEquals(current.Tracking, state.Tracking);
    }

    // The stream is gone, but the server hands its ducked volume to the app's next stream.
    // Returns true when an entry now waits for that stream.
    private bool RetireUntilStreamReturns(string inputId, SavedVolumeState state, StreamRef[] unrelated)
    {
        WriteDiagnostic(
            $"[AudioDuckingService] Sink input {inputId} vanished; restoring its app's next stream instead."
        );
        lock (_volumesGate)
        {
            if (!OwnsLocked(inputId, state) || !_savedVolumes.Remove(inputId) || state.Identity is null)
            {
                return false;
            }

            AddPendingRestoreLocked(ToJournalEntry(inputId, state) with { Unrelated = unrelated.Length > 0 ? unrelated : null });
        }

        EnsureWatchingNewStreams();
        return true;
    }

    // Caller holds _volumesGate. An entry whose stream a later duck took over is kept for its app's other streams.
    private void AddPendingRestoreLocked(JournalEntry entry)
    {
        _pendingRestores.RemoveAll(pending =>
            pending.IsOwnStream(entry.InputId, entry.ServerCookie) && !entry.OwnStreamTakenOver
        );
        _pendingRestores.Add(entry);
    }

    public void Dispose()
    {
        RestoreAudio();
        _newStreamWatcher?.Dispose();
    }

    // Returns true when the entry is still tracked, so a later restore can retry it; sets retired once it gives up.
    private bool RecordRestoreFailure(string inputId, SavedVolumeState state, string failure, StreamRef[] unrelated, ref bool retired)
    {
        bool gaveUp;
        lock (_volumesGate)
        {
            // Never write back an entry that is no longer tracked, or is tracked again — a concurrent pass may
            // have completed it, and resurrecting it would retry a restore that already
            // happened (or worse, re-apply stale volumes to a recycled sink-input id).
            // The attempt count comes from the LIVE entry, not the caller's snapshot,
            // so concurrent passes cannot undercount failures.
            if (!_savedVolumes.TryGetValue(inputId, out var current) || !ReferenceEquals(current.Tracking, state.Tracking))
            {
                return false;
            }

            var attempts = current.FailedRestoreAttempts + 1;
            gaveUp = attempts >= MaxRestoreAttempts;
            if (gaveUp)
            {
                // The stream may still be lowered; the journal keeps it for a later check.
                _savedVolumes.Remove(inputId);
                AddPendingRestoreLocked(ToJournalEntry(inputId, current) with { Unrelated = unrelated.Length > 0 ? unrelated : null });
            }
            else
            {
                _savedVolumes[inputId] = current with { FailedRestoreAttempts = attempts };
            }
        }

        retired |= gaveUp;
        ReportRestoreFailure(
            gaveUp
                ? $"Failed to restore sink input {inputId}: {failure}. Giving up after {MaxRestoreAttempts} attempts."
                : $"Failed to restore sink input {inputId}: {failure}"
        );
        return !gaveUp;
    }

    // pactl can fail for a moment; waiting for the next recording's stop would leave the stream quiet until then.
    private void ScheduleRestoreRetry()
    {
        if (RestoreRetryWait is not null)
        {
            RestoreRetry = RestoreRetryWait().ContinueWith(_ => RetryRestore(), TaskScheduler.Default);
        }
    }

    private void RetryRestore()
    {
        lock (_volumesGate)
        {
            if (!IdleRetryMayRunLocked() || !_isDucked)
            {
                return;
            }

            if (_duckInProgress)
            {
                _restorePending = true;
                return;
            }
        }

        RestoreSavedVolumes(idleRetry: true);
    }

    private bool IdleRetryMayRun()
    {
        lock (_volumesGate)
        {
            return IdleRetryMayRunLocked();
        }
    }

    // A recording's own stop restores these, and shutdown restores them itself.
    private bool IdleRetryMayRunLocked()
    {
        return !_shutDown && !_sessionActive && !_recordingOverFailedRestore;
    }

    private static JournalEntry ToJournalEntry(string inputId, SavedVolumeState state)
    {
        return new JournalEntry(
            state.Identity,
            inputId,
            state.ServerCookie,
            state.Volumes,
            state.Ducked,
            DuckSequence: state.DuckSequence,
            NeverStarted: state.SetNeverStarted
        );
    }

    // Returns false when there was nothing to repair.
    private bool LoadJournal()
    {
        if (_journalPath is null || !File.Exists(_journalPath))
        {
            return false;
        }

        try
        {
            var entries = JsonSerializer.Deserialize<List<JournalEntry>>(
                File.ReadAllText(_journalPath),
                s_journalJsonOptions
            );
            lock (_volumesGate)
            {
                foreach (var entry in entries ?? [])
                {
                    // A hand-edited or damaged journal deserializes nulls into these non-nullable members.
                    // ReSharper disable RedundantAlwaysMatchSubpattern
                    if (entry is not { InputId: not null, ServerCookie: not null, Original.Length: > 0, Ducked.Length: > 0 })
                    // ReSharper restore RedundantAlwaysMatchSubpattern
                    {
                        continue;
                    }

                    _nextDuckSequence = Math.Max(_nextDuckSequence, entry.DuckSequence + 1);
                    AddPendingRestoreLocked(entry);
                }

                return _pendingRestores.Count > 0;
            }
        }
        catch (Exception ex)
        {
            ReportRestoreFailure($"Could not read the audio ducking journal: {ex.Message}");
            return false;
        }
    }

    private bool WriteJournal()
    {
        if (_journalPath is null)
        {
            return true;
        }

        lock (_journalGate)
        {
            List<JournalEntry> entries;
            lock (_volumesGate)
            {
                entries =
                [
                    // After a crash an ended stream's entry must still leave a stream at the user's level alone.
                    .. _savedVolumes.Select(saved => ToJournalEntry(saved.Key, saved.Value) with { Unrelated = OwnLevelStreamsLocked(saved.Key, saved.Value) }),
                    .. _plannedDucks,
                    .. _pendingRestores,
                ];
            }

            try
            {
                if (entries.Count == 0)
                {
                    File.Delete(_journalPath);
                    return true;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
                AtomicFileWrite.WriteAllText(_journalPath, JsonSerializer.Serialize(entries, s_journalJsonOptions));
                return true;
            }
            catch (Exception ex)
            {
                ReportRestoreFailure($"Could not write the audio ducking journal: {ex.Message}");
                return false;
            }
        }
    }

    // Caller holds _volumesGate.
    private StreamRef[]? OwnLevelStreamsLocked(string inputId, SavedVolumeState state)
    {
        StreamRef[] streams = [.. _ownLevelStreams.Where(stream => stream.ServerCookie == state.ServerCookie && stream.InputId != inputId)];
        return streams.Length > 0 ? streams : null;
    }

    // Null when pactl fails, so callers can tell "no streams" from "could not look".
    private List<SinkInput>? ListSinkInputs()
    {
        // pactl has no "get-sink-input-volume" subcommand, so read current
        // volumes by parsing the long `list sink-inputs` output instead.
        var result = RunPactl(["list", "sink-inputs"]);
        if (!result.Succeeded)
        {
            return null;
        }

        return [.. ParseSinkInputs(result.StandardOutput).Where(input => !IsOwnPlayback(input))];
    }

    // TypeWhisper plays in-process and through helpers it launches (paplay/pw-play for Read Aloud).
    private bool IsOwnPlayback(SinkInput input)
    {
        return input.ProcessId is { } processId
            && (processId == _ownProcessId || _parentProcessId(processId) == _ownProcessId);
    }

    private static string? ReadParentProcessId(string processId)
    {
        try
        {
            // "pid (comm) state ppid ...": comm may contain spaces, so read after the last ')'.
            var stat = File.ReadAllText($"/proc/{processId}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 1 ? fields[1] : null;
        }
        catch (Exception)
        {
            // Gone, another user's process, or no /proc: not ours to skip.
            return null;
        }
    }

    /// <summary>
    ///     Walks the <c>pactl list sink-inputs</c> output, reading each "Sink Input #N" block's
    ///     raw channel volumes from its first "Volume:" line, plus the properties that identify it.
    /// </summary>
    private static IEnumerable<SinkInput> ParseSinkInputs(string listing)
    {
        string? currentId = null;
        string[]? volumes = null;
        string? processId = null;
        string? identity = null;

        foreach (var line in listing.Split('\n').Select(raw => raw.Trim()))
        {
            var idMatch = SinkInputIdRegex().Match(line);
            if (idMatch.Success)
            {
                if (currentId is not null && volumes is not null)
                {
                    yield return new SinkInput(currentId, volumes, processId, identity);
                }

                currentId = idMatch.Groups[1].Value;
                volumes = null;
                processId = null;
                identity = null;
                continue;
            }

            if (currentId is null)
            {
                continue;
            }

            if (volumes is null && line.StartsWith("Volume:", StringComparison.Ordinal))
            {
                var parsed = RawVolumeRegex()
                    .Matches(line)
                    .Select(match => match.Groups[1].Value)
                    .ToArray();
                if (parsed.Length > 0)
                {
                    volumes = parsed;
                }

                continue;
            }

            var property = PropertyRegex().Match(line);
            if (!property.Success)
            {
                continue;
            }

            switch (property.Groups[1].Value)
            {
                case "application.process.id":
                    processId = property.Groups[2].Value;
                    break;
                // The key the server remembers this stream's volume under.
                case "module-stream-restore.id":
                    identity = property.Groups[2].Value;
                    break;
            }
        }

        if (currentId is not null && volumes is not null)
        {
            yield return new SinkInput(currentId, volumes, processId, identity);
        }
    }

    private static bool VolumesMatch(string[] current, string[] expected)
    {
        if (current.Length != expected.Length)
        {
            return false;
        }

        for (var index = 0; index < current.Length; index++)
        {
            if (
                !ulong.TryParse(current[index], NumberStyles.None, CultureInfo.InvariantCulture, out var actual)
                || !ulong.TryParse(expected[index], NumberStyles.None, CultureInfo.InvariantCulture, out var wanted)
                || (actual > wanted ? actual - wanted : wanted - actual) > RawVolumeTolerance
            )
            {
                return false;
            }
        }

        return true;
    }

    private string? ReadServerCookie()
    {
        try
        {
            var result = RunPactl(["info"]);
            if (!result.Succeeded)
            {
                return null;
            }

            var match = ServerCookieRegex().Match(result.StandardOutput);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (Exception ex)
        {
            WriteDiagnostic($"[AudioDuckingService] Reading the server cookie failed: {ex.Message}");
            return null;
        }
    }

    private ProcessRunResult SetSinkInputVolume(string inputId, string[] volumes)
    {
        return StartSetSinkInputVolume(inputId, volumes).GetAwaiter().GetResult();
    }

    private Task<ProcessRunResult> StartSetSinkInputVolume(string inputId, string[] volumes)
    {
        var arguments = new List<string>(2 + volumes.Length)
        {
            "set-sink-input-volume",
            inputId,
        };
        arguments.AddRange(volumes);
        return StartPactl(arguments);
    }

    private ProcessRunResult RunPactl(IReadOnlyList<string> arguments)
    {
        return StartPactl(arguments).GetAwaiter().GetResult();
    }

    private Task<ProcessRunResult> StartPactl(IReadOnlyList<string> arguments)
    {
        return _processRunner.RunAsync(
            "pactl",
            arguments,
            environment: s_pactlEnvironment,
            timeout: s_pactlTimeout
        );
    }

    private void ReportRestoreFailure(string message)
    {
        WriteDiagnostic($"[AudioDuckingService] {message}");
        try
        {
            _errorLog.AddEntry(message);
        }
        catch (Exception ex)
        {
            WriteDiagnostic($"[AudioDuckingService] Error reporting failed: {ex.Message}");
        }
    }

    private static string DescribeFailure(ProcessRunResult result)
    {
        var outcome = !result.Started
            ? "process did not start (Started=false)"
            : result.TimedOut
                ? "process timed out (TimedOut=true)"
                : $"process exited with ExitCode={result.ExitCode}";
        var error = result.StandardError.Trim();
        return string.IsNullOrWhiteSpace(error) ? outcome : $"{outcome}; error: {error}";
    }

    private static void WriteDiagnostic(string message)
    {
        try
        {
            Debug.WriteLine(message);
        }
        catch
        {
            // Restoration and retries must not depend on diagnostic output.
        }
    }

    private static string ScaleVolume(string rawVolume, float factor)
    {
        if (
            !ulong.TryParse(
                rawVolume,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var numericVolume
            )
        )
        {
            return rawVolume;
        }

        var scaled = Math.Clamp(numericVolume * (double)factor, 0d, MaximumRawVolume);
        var rounded = Math.Round(scaled, MidpointRounding.AwayFromZero);
        return rounded.ToString("0", CultureInfo.InvariantCulture);
    }

    private sealed record SinkInput(string Id, string[] Volumes, string? ProcessId, string? Identity);

    // Volumes holds the ORIGINAL volume; Ducked is what the duck set.
    private sealed record SavedVolumeState(
        string[] Volumes,
        string[] Ducked,
        string? Identity,
        string ServerCookie,
        int FailedRestoreAttempts,
        long DuckSequence,
        bool SetNeverStarted = false
    )
    {
        // New each time a stream is tracked; `with` copies keep it.
        public object Tracking { get; } = new();
    }

    private sealed record StreamRef(string InputId, string ServerCookie);

    // Identity is the server's stream-restore key, which outlives the sink input id and the server run.
    // Repairs: other streams this entry sets back to Original. Unrelated: streams that are never its replacement.
    // OwnStreamTakenOver: a later duck owns InputId's stream, so the entry only covers its app's other streams.
    // DuckSequence: higher for a later duck. NeverStarted: its set never started, so it only keeps its own stream unclaimed.
    private sealed record JournalEntry(
        string? Identity,
        string InputId,
        string ServerCookie,
        string[] Original,
        string[] Ducked,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StreamRef[]? Repairs = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StreamRef[]? Unrelated = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OwnStreamTakenOver = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long DuckSequence = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NeverStarted = false
    )
    {
        public bool Matches(SinkInput input, string serverCookie)
        {
            return !NeverStarted
                && (IsOwnStream(input.Id, serverCookie)
                || (Identity is not null
                    && Identity == input.Identity
                    && Unrelated?.Contains(new StreamRef(input.Id, serverCookie)) != true));
        }

        public bool IsOwnStream(string inputId, string serverCookie)
        {
            return !OwnStreamTakenOver && ServerCookie == serverCookie && InputId == inputId;
        }

        public bool IsRepairing(string inputId, string serverCookie)
        {
            return Repairs?.Contains(new StreamRef(inputId, serverCookie)) == true;
        }
    }

    // Settled and LandsAfterShutdownRestore are guarded by _volumesGate.
    private sealed class InFlightDuck(
        string inputId,
        string? identity,
        string[] originalVolumes,
        string[] duckedVolumes,
        string serverCookie,
        long duckSequence,
        Task<ProcessRunResult> command
    )
    {
        public string InputId { get; } = inputId;
        public string? Identity { get; } = identity;
        public string[] OriginalVolumes { get; } = originalVolumes;
        public string[] DuckedVolumes { get; } = duckedVolumes;
        public string ServerCookie { get; } = serverCookie;
        public long DuckSequence { get; } = duckSequence;
        public Task<ProcessRunResult> Command { get; } = command;
        public bool Settled { get; set; }
        public bool LandsAfterShutdownRestore { get; set; }
    }
}
