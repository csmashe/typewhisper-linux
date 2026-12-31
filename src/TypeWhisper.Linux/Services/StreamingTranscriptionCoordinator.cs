using System.Diagnostics;
using System.Threading.Channels;
using TypeWhisper.Core.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Owns the lifetime of a single <see cref="IStreamingSession" />: connects via
///     <see cref="ITranscriptionEngineRole.StartStreamingAsync" />, accepts live PCM
///     audio frames from the audio tap, drives the session's sender on a single reader
///     task, and exposes the joined final-segment text on <see cref="FinalizeAsync" />.
///     Mirrors upstream Windows <c>StreamingHandler.cs</c>'s A9/A10 concurrency
///     contract: <c>TryWrite</c> only from the audio thread, strictly sequential
///     <c>SendAudioAsync</c> from the reader task. Unlike upstream it never drops queued
///     audio, because the final text would silently miss it: a full queue is a fault.
///     On any socket fault the coordinator transitions to <see cref="Faulted" /> and
///     fires the <c>onFault</c> callback — it does NOT itself fall back to batch.
/// </summary>
internal sealed class StreamingTranscriptionCoordinator : IAsyncDisposable
{
    // About 32 s of speech, for a slow connect or network.
    private const int MaxQueuedBytes = 1024 * 1024;
    private const int FinalizeSenderTimeoutMs = 2000;
    private const int FinalizeSessionTimeoutMs = 2000;

    // Cap for IStreamingSessionFinalizeTimeout requests.
    private static readonly TimeSpan s_maxSessionFinalizeTimeout = TimeSpan.FromSeconds(30);

    private const int FinalizeGraceWindowMs = 500;

    // Debounce: after a late final arrives in the grace window, wait this long
    // for additional finals before returning. Providers can flush multiple final
    // segments at EOF; the first one shouldn't short-circuit the rest.
    private const int FinalizeGraceQuietMs = 150;

    // Poll cadence for the grace-window debounce loop.
    private const int FinalizeGracePollMs = 25;

    private string _finalText = "";
    private readonly HashSet<string> _finalLanguages = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _finalizeSenderTimeout;
    private readonly TimeSpan _finalizeSessionTimeout;
    private readonly LanguageSelection _languageSelection;
    private readonly IReadOnlyList<string> _languageHints;
    private readonly string? _prompt;

    // Holds the frames from before the connect too, so they are sent first and in order.
    private readonly Channel<byte[]> _channel =
        Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

    private readonly Lock _lock = new();
    private readonly Func<bool>? _mayStream;
    private readonly Action<Exception> _onFault;
    private readonly Action<int, string> _onPartial;

    private readonly ITranscriptionEngineRole _plugin;
    private readonly StreamingSampleRateConverter _sampleRateConverter = new(16000);
    private readonly int _sessionVersion;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    private bool _finalizing;
    private bool _finalSegmentWithoutLanguage;

    // Each segment of an engine that labels speakers is one or more whole turns, which stay on their own lines.
    private bool _segmentsAreSpeakerTurns;

    // Once a finalize deadline expires, DisposeAsync must not issue another
    // session FinalizeAsync: a sender that ignored cancellation may still be
    // inside SendAudioAsync, and concurrent send/finalize violates the
    // streaming-session contract.
    private bool _skipSessionFinalize;

    // TickCount64 of the last late final received; 0 if none yet. Used by the
    // FinalizeAsync grace-window debounce so multi-final EOF flushes are caught.
    private long _lastFinalTickMs;
    private int _queuedBytes;
    private Task? _senderTask;
    private volatile bool _withdrawn;

    private IStreamingSession? _session;
    private Action<StreamingTranscriptEvent>? _transcriptHandler;

    public StreamingTranscriptionCoordinator(
        ITranscriptionEngineRole plugin,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints,
        int sessionVersion,
        Action<int, string> onPartial,
        Action<Exception> onFault,
        TimeSpan? finalizeSenderTimeout = null,
        TimeSpan? finalizeSessionTimeout = null,
        string? prompt = null,
        bool isPreviewOnly = false,
        Func<bool>? mayStream = null)
    {
        _plugin = plugin;
        _mayStream = mayStream;
        IsPreviewOnly = isPreviewOnly;
        _languageSelection = languageSelection;
        _languageHints = languageHints;
        _prompt = prompt;
        _sessionVersion = sessionVersion;
        _onPartial = onPartial;
        _onFault = onFault;
        _finalizeSenderTimeout = finalizeSenderTimeout
                                 ?? TimeSpan.FromMilliseconds(FinalizeSenderTimeoutMs);
        _finalizeSessionTimeout = finalizeSessionTimeout
                                  ?? TimeSpan.FromMilliseconds(FinalizeSessionTimeoutMs);
    }

    public bool Faulted { get; private set; }

    /// <summary>A preview only shows live text, so its session closes without asking the provider for finals.</summary>
    public bool IsPreviewOnly { get; }

    // A final segment that reported no language may itself have been multilingual — Deepgram
    // collapses `languages: ["de","en"]` to none — so one unlabelled segment leaves the whole
    // transcript ambiguous and the language must not be claimed.
    public string? DetectedLanguage
    {
        get
        {
            lock (_lock)
            {
                return !_finalSegmentWithoutLanguage && _finalLanguages.Count == 1
                    ? _finalLanguages.Single()
                    : null;
            }
        }
    }

    // ReSharper disable once UnusedMember.Global  public API surface (final-text availability flag); not currently called in-tree
    public bool HasFinalText
    {
        get
        {
            lock (_lock)
            {
                return _finalText.Length > 0;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (_cts is not null)
            {
                await _cts.CancelAsync();
            }
        }
        catch
        {
            /* ignore */
        }

        IStreamingSession? session;
        Action<StreamingTranscriptEvent>? handler;
        Task? senderTask;
        lock (_lock)
        {
            session = _session;
            handler = _transcriptHandler;
            senderTask = _senderTask;
            _session = null;
            _transcriptHandler = null;
            _senderTask = null;
            _sampleRateConverter.Reset();
        }

        _channel.Writer.TryComplete();
        if (session is not null && handler is not null)
        {
            session.TranscriptReceived -= handler;
        }

        // Drain the sender before graceful cleanup; if it will not drain, skip
        // session FinalizeAsync and dispose directly. When FinalizeAsync already
        // timed out this sender, re-waiting would burn another full deadline
        // before the batch fallback — short-circuit.
        var skipSessionFinalize = Volatile.Read(ref _skipSessionFinalize);
        var senderDrained = senderTask is null;
        if (senderTask is not null && !skipSessionFinalize)
        {
            try
            {
                await senderTask.WaitAsync(_finalizeSenderTimeout);
                senderDrained = true;
            }
            catch
            {
                senderDrained = senderTask.IsCompleted;
            }
        }

        if (session is not null)
        {
            if (skipSessionFinalize || !senderDrained)
            {
                await DisposeSessionAsync(session, _finalizeSessionTimeout);
            }
            else
            {
                await CloseSessionAsync(session);
            }
        }

        try { _cts?.Dispose(); }
        catch
        {
            /* ignore */
        }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            ThrowIfWithdrawn();
            // Only engines with speaker labels on stream but refuse splitting. Read once: a later settings
            // change does not reach the session.
            _segmentsAreSpeakerTurns = !_plugin.SupportsHostSplitting;
            // Only dictations stream.
            IStreamingSession session;
            using (TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation))
            {
                session = await _plugin.StartStreamingAsync(
                    _languageSelection,
                    _languageHints,
                    _prompt,
                    _cts.Token
                );
            }

            var handler = OnTranscriptReceived;

            // Publish session and sender task atomically so FinalizeAsync never sees one
            // without the other. Re-check _disposed/_finalizing/Faulted: if those happened during
            // the connect await, we must not publish — those callers won't come back to
            // clean up the session. Tear it down locally instead.
            var published = false;
            lock (_lock)
            {
                if (!_disposed && !_finalizing && !Faulted)
                {
                    session.TranscriptReceived += handler;
                    _session = session;
                    _transcriptHandler = handler;
                    // Off this thread: sending the queued audio must not hold _lock, which the
                    // audio thread needs.
                    var senderToken = _cts.Token;
                    _senderTask = Task.Run(
                        () => RunSenderAsync(session, _channel.Reader, senderToken),
                        CancellationToken.None
                    );
                    published = true;
                }
            }

            if (!published)
            {
                await CloseSessionAsync(session);
            }
        }
        catch (OperationCanceledException) when (_disposed || _finalizing || ct.IsCancellationRequested)
        {
            // Normal teardown (Dispose, Finalize, or caller cancel) — not a fault.
        }
        catch (Exception ex)
        {
            HandleFault(ex);
        }
    }

    private void ThrowIfWithdrawn()
    {
        if (IsWithdrawn())
        {
            throw Withdrawn();
        }
    }

    private static StreamAbandonedException Withdrawn() =>
        new("The dictation is no longer transcribed by this model.");

    // Final once true: the text heard so far belongs to a model that lost the dictation.
    private bool IsWithdrawn()
    {
        if (_mayStream?.Invoke() == false)
        {
            _withdrawn = true;
        }

        return _withdrawn;
    }

    public void AcceptAudioFrame(float[] samples, int sampleRate)
    {
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract -- public entry point fed by external capture callers; keep the defensive null guard despite the non-nullable annotation
        if (_disposed || Faulted || samples is null || samples.Length == 0)
        {
            return;
        }

        // Also cancels a connect or send already under way.
        if (IsWithdrawn())
        {
            HandleFault(Withdrawn());
            return;
        }

        lock (_lock)
        {
            if (_disposed || _finalizing || Faulted)
            {
                return;
            }

            if (sampleRate is 16000 or <= 0)
            {
                EnqueueSamplesUnderLock(_sampleRateConverter.Complete());
                EnqueueSamplesUnderLock(samples);
            }
            else
            {
                EnqueueSamplesUnderLock(_sampleRateConverter.Append(samples, sampleRate));
            }
        }

        if (Volatile.Read(ref _queuedBytes) > MaxQueuedBytes)
        {
            HandleFault(new StreamAbandonedException("The live stream fell too far behind the recording."));
        }
    }

    public async Task<string> FinalizeAsync(CancellationToken ct)
    {
        if (Faulted)
        {
            return SnapshotFinalSegments();
        }

        IStreamingSession? session;
        Task? senderTask;
        lock (_lock)
        {
            // Set _finalizing under lock so StartAsync's publish guard sees it atomically.
            // Any session that connects after this will be torn down by StartAsync, not published.
            _finalizing = true;
            EnqueueSamplesUnderLock(_sampleRateConverter.Complete());
            session = _session;
            senderTask = _senderTask;
        }

        // Pre-publish path: cancel _cts so a well-behaved plugin exits its connect.
        if (session is null)
        {
            try
            {
                if (_cts is not null)
                {
                    await _cts.CancelAsync();
                }
            }
            catch
            {
                /* ignore */
            }
        }

        _channel.Writer.TryComplete();

        // ct is the soft "give up sooner" signal; timeouts are hard upper bounds for misbehaving plugins.
        var senderDrainTimedOut = false;
        if (senderTask is not null)
        {
            try
            {
                await senderTask.WaitAsync(_finalizeSenderTimeout, ct);
            }
            catch (TimeoutException)
            {
                senderDrainTimedOut = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller abandoned the dictation — keep the non-fault result
                // contract, but do not finalize while the sender may be in flight.
                return SnapshotFinalSegments();
            }
        }

        if (IsWithdrawn())
        {
            HandleFault(Withdrawn());
        }

        // If the sender faulted, HandleFault already owns session teardown — bail before
        // our own FinalizeAsync to avoid concurrent finalize/dispose on the same instance.
        if (Faulted)
        {
            return SnapshotFinalSegments();
        }

        // ReSharper disable once ConvertIfStatementToSwitchStatement
        // These are independent short-circuit guards over different variables
        // (Faulted, drain-timeout+cancel, drain-timeout), not one switchable expression.
        if (senderDrainTimedOut && ct.IsCancellationRequested)
        {
            return SnapshotFinalSegments();
        }

        if (senderDrainTimedOut)
        {
            Volatile.Write(ref _skipSessionFinalize, true);
            Trace.WriteLine(
                $"[StreamingCoordinator] Sender-drain deadline exhausted after "
                + $"{_finalizeSenderTimeout.TotalMilliseconds:0} ms; streaming result is ineligible."
            );
            throw new TimeoutException(
                $"Streaming sender-drain deadline exhausted after "
                + $"{_finalizeSenderTimeout.TotalMilliseconds:0} ms."
            );
        }

        Exception? sessionFinalizeFault = null;
        TimeoutException? sessionFinalizeTimeout = null;
        var sessionFinalizeBudget = ResolveSessionFinalizeBudget(session);

        // ReSharper disable once MoveLocalFunctionAfterJumpStatement
        // Kept beside the sessionFinalizeFault/sessionFinalizeTimeout state it mutates,
        // ahead of the finalize block that calls it; moving it would split the group.
        void RecordSessionFinalizeTimeout(Exception? innerException = null)
        {
            Volatile.Write(ref _skipSessionFinalize, true);
            sessionFinalizeTimeout = new TimeoutException(
                $"Streaming session-finalize deadline exhausted after "
                + $"{sessionFinalizeBudget.TotalMilliseconds:0} ms.",
                innerException
            );
            Trace.WriteLine(
                $"[StreamingCoordinator] Session-finalize deadline exhausted after "
                + $"{sessionFinalizeBudget.TotalMilliseconds:0} ms; "
                + "streaming result is ineligible."
            );
        }

        if (session is not null)
        {
            var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? sessionFinalizeTask = null;
            try
            {
                // Call inside the try so a plugin that throws synchronously from
                // FinalizeAsync is still captured as a provider fault below.
                sessionFinalizeTask = session.FinalizeAsync(sessionCts.Token);

                // Hard deadline: even a plugin that ignores cancellation cannot
                // block teardown. deadlineTask is the SOLE deadline source and
                // drives sessionCts — a separate CancelAfter timer could cancel
                // (and complete) a cancellation-honoring plugin an instant before
                // deadlineTask elapses, making it win the race indistinguishably
                // from on-time success. With one source the WhenAny winner is
                // authoritative.
                var deadlineTask = Task.Delay(sessionFinalizeBudget, CancellationToken.None);
                var completedTask = await Task.WhenAny(sessionFinalizeTask, deadlineTask)
                    .WaitAsync(ct);

                if (completedTask == deadlineTask)
                {
                    try { await sessionCts.CancelAsync(); }
                    catch
                    {
                        /* best effort */
                    }

                    ObserveLateFault(sessionFinalizeTask);

                    if (ct.IsCancellationRequested)
                    {
                        // Caller abandonment stays non-fault, but the abandoned
                        // finalize means disposal must not issue a second
                        // FinalizeAsync on this session.
                        Volatile.Write(ref _skipSessionFinalize, true);
                        Trace.WriteLine(
                            "[StreamingCoordinator] FinalizeAsync session canceled by caller."
                        );
                    }
                    else
                    {
                        RecordSessionFinalizeTimeout();
                    }
                }
                else
                {
                    // Finalize won the race — await it so a provider-thrown fault
                    // stays classified as a provider fault.
                    await sessionFinalizeTask;
                }
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                // Caller abandonment via .WaitAsync(ct) while the plugin ignores its
                // token: the finalize task is still running, so mark it abandoned
                // and observe any late fault.
                Volatile.Write(ref _skipSessionFinalize, true);
                ObserveLateFault(sessionFinalizeTask);
                Trace.WriteLine(
                    $"[StreamingCoordinator] FinalizeAsync session canceled: {ex.Message}"
                );
            }
            catch (OperationCanceledException ex)
            {
                // Deadline cancellation is handled on the deadline-win branch; an
                // OCE here is the provider surfacing its own cancellation — a
                // provider fault.
                Trace.WriteLine(
                    $"[StreamingCoordinator] FinalizeAsync session fault: {ex.Message}"
                );
                sessionFinalizeFault = ex;
            }
            catch (Exception ex)
            {
                // Capture and rethrow after the grace window so late finals still land, but
                // surface to the caller so DictationOrchestrator's finalizeThrew triggers
                // batch fallback. Without this, a partial transcript is silently treated as success.
                Trace.WriteLine($"[StreamingCoordinator] FinalizeAsync session fault: {ex.Message}");
                sessionFinalizeFault = ex;
            }
            finally
            {
                // Both abandonment paths (deadline win, caller cancel) leave the finalize task
                // running with this token. Disposing now would turn its next Register /
                // Task.Delay(token) into an ObjectDisposedException instead of the cancellation we
                // just requested, so defer until it settles.
                if (sessionFinalizeTask is null || sessionFinalizeTask.IsCompleted)
                {
                    sessionCts.Dispose();
                }
                else
                {
                    _ = sessionFinalizeTask.ContinueWith(
                        static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                        sessionCts,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }
            }
        }

        // Grace window: wait for FinalizeGraceQuietMs of silence after the latest final so
        // providers that flush multiple segments at EOF all land before we return. Hard cap at
        // FinalizeGraceWindowMs; exits immediately on caller cancel.
        var graceDeadline = Environment.TickCount64 + FinalizeGraceWindowMs;
        while (Environment.TickCount64 < graceDeadline)
        {
            var lastFinal = Volatile.Read(ref _lastFinalTickMs);
            if (lastFinal > 0 && Environment.TickCount64 - lastFinal >= FinalizeGraceQuietMs)
            {
                break;
            }

            try { await Task.Delay(FinalizeGracePollMs, ct); }
            catch (OperationCanceledException) { break; }
        }

        if (sessionFinalizeTimeout is not null)
        {
            throw sessionFinalizeTimeout;
        }

        if (session is IStreamingSessionHealth health)
            sessionFinalizeFault ??= health.Fault;

        if (sessionFinalizeFault is not null)
        {
            throw new InvalidOperationException(
                $"Streaming session faulted during finalize: {sessionFinalizeFault.Message}",
                sessionFinalizeFault);
        }

        return SnapshotFinalSegments();
    }

    private string SnapshotFinalSegments()
    {
        lock (_lock)
        {
            return _finalText;
        }
    }

    private async Task RunSenderAsync(
        IStreamingSession session,
        ChannelReader<byte[]> reader,
        CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in reader.ReadAllAsync(ct))
            {
                ThrowIfWithdrawn();
                await session.SendAudioAsync(chunk, ct);
                Interlocked.Add(ref _queuedBytes, -chunk.Length);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal teardown — Finalize or Dispose closed the writer.
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Teardown/caller cancellation wins a race with a dependency fault.
        }
        catch (Exception ex)
        {
            // Plugin SendAudioAsync is external and can throw arbitrary types,
            // including an OCE while the sender token is still live; route every
            // dependency fault through HandleFault so batch fallback fires.
            HandleFault(ex);
        }
    }

    private void OnTranscriptReceived(StreamingTranscriptEvent evt)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _onPartial(_sessionVersion, evt.Text);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[StreamingCoordinator] onPartial callback threw: {ex.Message}");
        }

        if (!evt.IsFinal || string.IsNullOrWhiteSpace(evt.Text))
        {
            return;
        }

        lock (_lock)
        {
            var segment = evt.Text.Trim();
            _finalText = _segmentsAreSpeakerTurns && _finalText.Length > 0
                ? $"{_finalText}\n{segment}"
                : TranscriptSegmentJoiner.Append(_finalText, segment);
            if (string.IsNullOrWhiteSpace(evt.DetectedLanguage))
            {
                _finalSegmentWithoutLanguage = true;
            }
            else
            {
                _finalLanguages.Add(evt.DetectedLanguage.Trim());
            }
        }

        Volatile.Write(ref _lastFinalTickMs, Environment.TickCount64);
    }

    private void HandleFault(Exception ex)
    {
        // DELIBERATE FORK DIVERGENCE from upstream CleanupStreamingSessionAfterFailure
        // (StreamingHandler.cs:290): upstream leaves the user with the partial transcript.
        // The Linux fork's DictationOrchestrator reads `Faulted` and falls back to batch
        // TranscribeAsync(wav) — lossless because the audio tap is non-destructive.
        // Do NOT add batch-fallback logic here; the coordinator must not know about the WAV.
        // Keep the divergence in the caller so a future upstream StreamingHandler sync
        // doesn't need to re-argue this decision.
        IStreamingSession? session;
        Action<StreamingTranscriptEvent>? handler;
        lock (_lock)
        {
            if (Faulted)
            {
                return;
            }

            Faulted = true;
            session = _session;
            handler = _transcriptHandler;
            _session = null;
            _transcriptHandler = null;
            _sampleRateConverter.Reset();
        }

        Trace.WriteLine($"[StreamingCoordinator] Fault: {ex.GetType().Name}: {ex.Message}");

        _channel.Writer.TryComplete();
        if (session is not null && handler is not null)
        {
            session.TranscriptReceived -= handler;
        }

        try { _onFault(ex); }
        catch (Exception cbEx)
        {
            Trace.WriteLine($"[StreamingCoordinator] onFault callback threw: {cbEx.Message}");
        }

        if (ex is StreamAbandonedException)
        {
            _withdrawn = true;
            _ = Task.Run(() => AbandonAsync(session));
        }
        else if (session is not null)
        {
            _ = CloseSessionAsync(session);
        }
    }

    // Stops the connect or the send in flight. No session FinalizeAsync: it could flush more audio,
    // and must not run beside a send.
    private async Task AbandonAsync(IStreamingSession? session)
    {
        try
        {
            if (_cts is not null)
            {
                await _cts.CancelAsync();
            }
        }
        catch
        {
            /* already disposed */
        }

        if (session is not null)
        {
            await DisposeSessionAsync(session, _finalizeSessionTimeout);
        }
    }

    private Task CloseSessionAsync(IStreamingSession session) =>
        IsPreviewOnly || IsWithdrawn()
            ? DisposeSessionAsync(session, _finalizeSessionTimeout)
            : CleanupSessionAsync(session, _finalizeSessionTimeout);

    private static async Task CleanupSessionAsync(
        IStreamingSession session,
        TimeSpan finalizeTimeout)
    {
        using var cts = new CancellationTokenSource(finalizeTimeout);
        try { await session.FinalizeAsync(cts.Token); }
        catch
        {
            /* best effort */
        }

        await DisposeSessionAsync(session, finalizeTimeout);
    }

    private TimeSpan ResolveSessionFinalizeBudget(IStreamingSession? session)
    {
        if (session is not IStreamingSessionFinalizeTimeout requested)
            return _finalizeSessionTimeout;

        TimeSpan timeout;
        try
        {
            timeout = requested.FinalizeTimeout;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[StreamingCoordinator] Finalize timeout unavailable: {ex.Message}");
            return _finalizeSessionTimeout;
        }

        return timeout <= _finalizeSessionTimeout
            ? _finalizeSessionTimeout
            : timeout < s_maxSessionFinalizeTimeout ? timeout : s_maxSessionFinalizeTimeout;
    }

    // Fault-only continuation for an abandoned task so a late exception cannot
    // surface as an unobserved task exception.
    private static void ObserveLateFault(Task? task) =>
        _ = task?.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

    private static async Task DisposeSessionAsync(
        IStreamingSession session,
        TimeSpan disposeTimeout)
    {
        Task disposeTask;
        try
        {
            disposeTask = session.DisposeAsync().AsTask();
        }
        catch
        {
            /* synchronous throw from DisposeAsync — nothing left to await */
            return;
        }

        try
        {
            // Bound disposal too: a provider blocked in DisposeAsync (or still
            // ignoring cancellation in SendAudioAsync) must not stall the
            // complete-WAV batch fallback the caller runs next.
            await disposeTask.WaitAsync(disposeTimeout);
        }
        catch (TimeoutException)
        {
            Trace.WriteLine(
                $"[StreamingCoordinator] Session DisposeAsync exceeded "
                + $"{disposeTimeout.TotalMilliseconds:0} ms; detaching from teardown."
            );
            ObserveLateFault(disposeTask);
        }
        catch
        {
            /* best effort */
        }
    }

    private void EnqueueSamplesUnderLock(float[] samples)
    {
        if (samples.Length == 0)
        {
            return;
        }

        var pcm16 = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = AudioRecordingService.ToPcm16(samples[i]);
            pcm16[i * 2] = (byte)(sample & 0xFF);
            pcm16[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }

        if (_channel.Writer.TryWrite(pcm16))
        {
            Interlocked.Add(ref _queuedBytes, pcm16.Length);
        }
    }

    /// <summary>The host gives the stream up; the recording is transcribed after the stop instead.</summary>
    private sealed class StreamAbandonedException(string message) : Exception(message);
}
