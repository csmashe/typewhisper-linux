using System.Diagnostics;
using System.Runtime.CompilerServices;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services;

public sealed partial class DictationOrchestrator
{
    // The overlay a cancelled dictation gave back to an older one, valid until the next start.
    // Guarded by _recordingSessionLock.
    private (int SessionId, int Generation, OverlayPresentationToken? Token)? _returnedOverlay;

    /// <summary>False when the dictation was cancelled first; otherwise it can't be cancelled any more.</summary>
    private bool TryCommitOutcome(RecordingContext context) =>
        // ReSharper disable once InconsistentlySynchronizedField -- the tracker is readonly and has its own lock.
        context.Dictation is not { } dictation || _cancellation.TryCommit(dictation);

    private void CommitOutcome(RecordingContext context)
    {
        if (!TryCommitOutcome(context))
            throw new OperationCanceledException(context.CancelToken);
    }

    /// <summary>Nothing will be inserted, so the next dictation need not wait for the messages and History.</summary>
    private void CommitWithoutInsertion(RecordingContext context)
    {
        CommitOutcome(context);
        FinishInsertion(context);
    }

    /// <summary>The text is delivered or never will be: the next dictation can go ahead.</summary>
    private void FinishInsertion(RecordingContext context)
    {
        if (context.Dictation is { } dictation)
        {
            _cancellation.MarkDelivered(dictation);
        }

        _insertionOrder.Release(context.SessionId);
    }

    private static void RecordUsage(List<Action> usageOnDelivery)
    {
        foreach (var record in usageOnDelivery)
        {
            try
            {
                record();
            }
            catch (Exception ex)
            {
                // A usage count that can't be saved must not cost the user the text.
                Trace.WriteLine($"[Dictation] Could not record usage: {ex.GetType().Name}");
            }
        }
    }

    private void ReportCanceled(RecordingContext context)
    {
        var message = Loc.Instance["Overlay.Canceled"];
        if (TryReturnOverlayToOlderDictation(context))
        {
            StatusMessage?.Invoke(this, message);
            RestoreRunningStatus();
            return;
        }

        ReportStatus(context, message);
        ShowFeedback(context, message, false, true);
    }

    // A wait or an action can last minutes, and the dictation reports nothing more until it is over.
    private void RestoreRunningStatus()
    {
        // Under the lock for the same reason as the waiting message itself.
        lock (_recordingSessionLock)
        {
            var running = _cancellation.NewestRunning();
            if (running is ({ IsActionRunning: true } or { IsWaitingForTurn: true, IsCommitted: false })
                && IsSessionStillOwningOverlayLocked(running.SessionId))
                StatusMessage?.Invoke(this, Loc.Instance[RunningStatusKey(running)]);
        }
    }

    private static string RunningStatusKey(CancellableDictation dictation) =>
        dictation.IsActionRunning ? "Overlay.ProcessingPromptAction"
        : dictation.IsCommitted ? "Overlay.Inserting"
        : dictation.IsWaitingForTurn ? "Overlay.WaitingForPreviousDictation"
        : "Overlay.Processing";

    /// <summary>
    ///     Shows the older dictation that is still running, if any, in place of the cancelled one, so
    ///     the overlay, tray and <c>typewhisper status</c> don't claim the app is idle.
    /// </summary>
    private bool TryReturnOverlayToOlderDictation(RecordingContext canceled)
    {
        // Held across the write so EndCancellation of the older dictation comes before or after it.
        lock (_overlayStateLock)
        {
            OverlayPresentationToken? token;
            CancellableDictation? older;
            lock (_recordingSessionLock)
            {
                older = _cancellation.NewestRunning();
                if (older is null || older.SessionId >= canceled.SessionId
                    || !IsSessionStillOwningOverlayLocked(canceled.SessionId))
                {
                    return false;
                }

                token = OverlayTokenLocked(canceled);
                _returnedOverlay = (older.SessionId, _recordingSession, token);
            }

            SetOverlayState(token, state => state with
            {
                IsOverlayVisible = true,
                ShowFeedback = false,
                FeedbackText = null,
                FeedbackIsError = false,
                ActionResultUrl = null,
                NotificationIconName = null,
                FeedbackDurationMilliseconds = null,
                IsRecording = false,
                StatusText = Loc.Instance[RunningStatusKey(older)],
                Phase = older is { IsCommitted: true, IsActionRunning: false } ? DictationOverlayPhase.Injecting : DictationOverlayPhase.Transcribing,
                PartialText = null,
                LlmResponseText = null,
                SessionStartedAtUtc = null,
            });
            return true;
        }
    }

    /// <summary>
    ///     Gives the overlay back to an older dictation that still runs, once the result of the newer one
    ///     has been on screen for its time. A cancelled one has done so already.
    /// </summary>
    private async Task ReturnOverlayAfterFeedbackAsync(RecordingContext ended)
    {
        if (ended.CancelToken.IsCancellationRequested || _cancellation.NewestRunning() is null)
            return;

        await Task.Delay(AppSettings.NormalizePreviewBubbleAutoHideMilliseconds(
            _settings.Current.PreviewBubbleAutoHideMilliseconds)).ConfigureAwait(false);
        if (TryReturnOverlayToOlderDictation(ended))
            RestoreRunningStatus();
    }

    // The token the dictation was handed, if any; its own one died with the next start.
    private OverlayPresentationToken? OverlayTokenLocked(RecordingContext context) =>
        _returnedOverlay is { } returned && returned.SessionId == context.SessionId
            ? returned.Token
            : context.OverlayToken;

    private void EndCancellation(CancellableDictation dictation)
    {
        lock (_overlayStateLock)
        {
            OverlayPresentationToken? token;
            lock (_recordingSessionLock)
            {
                _cancellation.End(dictation);
                if (_returnedOverlay is not { } returned || returned.SessionId != dictation.SessionId
                    || returned.Generation != _recordingSession)
                {
                    return;
                }

                token = returned.Token;
            }

            // Its result may have come just before it got the overlay back, and nothing else would
            // take the progress status down.
            if (_overlayState is { IsOverlayVisible: true, ShowFeedback: false })
            {
                SetOverlayState(token, state => state with
                {
                    IsOverlayVisible = false,
                    StatusText = Loc.Instance["Overlay.Ready"],
                    Phase = DictationOverlayPhase.Idle,
                });
            }
        }
    }

    /// <summary>
    ///     Stops waiting for a provider on a cancel, even when it ignores its token. A result that
    ///     still comes goes to <paramref name="dropLate" />.
    /// </summary>
    /// <remarks>
    ///     The provider gets a token of its own, cancelled after the wait has ended: a cancel callback
    ///     that blocks in the provider would otherwise hold up everything else on the shared token.
    /// </remarks>
    internal static async Task<T> WaitUnlessCanceledAsync<T>(
        Func<CancellationToken, Task<T>> start, CancellationToken token, Func<T, ValueTask>? dropLate = null)
    {
        token.ThrowIfCancellationRequested();
        // Never disposed: an abandoned provider can still hold the token.
        var provider = new CancellationTokenSource();
        var work = start(provider.Token);
        try
        {
            return await work.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = CancelProviderAsync(provider);
            _ = DropAsync();
            throw;
        }

        async Task DropAsync()
        {
            try
            {
                var late = await work.ConfigureAwait(false);
                if (dropLate is not null)
                    await dropLate(late).ConfigureAwait(false);
            }
            catch
            {
                // The dictation is gone, so its late failure is nobody's concern.
            }
        }
    }

    private static async Task<(string? FinalText, bool Faulted, string? DetectedLanguage)>
        FinalizeStreamingUnlessCanceledAsync(
            StreamingTranscriptionCoordinator coordinator, CancellationTokenSource? startupCts, CancellationToken token)
    {
        var started = false;
        try
        {
            return await WaitUnlessCanceledAsync(ct =>
            {
                started = true;
                return TeardownStreamingSessionAsync(coordinator, startupCts, true, ct);
            }, token).ConfigureAwait(false);
        }
        finally
        {
            // Cancelled before the wait began, so nothing else would close the provider's session.
            if (!started)
                _ = TeardownStreamingSessionAsync(coordinator, startupCts, false, CancellationToken.None);
        }
    }

    internal static async Task CancelProviderAsync(CancellationTokenSource provider)
    {
        try
        {
            await provider.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // A failing cancel callback of an abandoned provider is nobody's concern.
        }
    }

    /// <inheritdoc cref="WaitUnlessCanceledAsync{T}" />
    internal static async IAsyncEnumerable<string> ReadUnlessCanceledAsync(
        Func<CancellationToken, IAsyncEnumerable<string>> start, [EnumeratorCancellation] CancellationToken token)
    {
        var provider = new CancellationTokenSource();
        var enumerator = start(provider.Token).GetAsyncEnumerator(provider.Token);
        Task<bool>? next = null;
        try
        {
            while (true)
            {
                // Off this thread, because a provider can also block before its first await.
                next = Task.Run(() => enumerator.MoveNextAsync().AsTask(), CancellationToken.None);
                if (!await next.WaitAsync(token).ConfigureAwait(false))
                    yield break;

                token.ThrowIfCancellationRequested();
                yield return enumerator.Current;
            }
        }
        finally
        {
            try
            {
                await Task.Run(DisposeAsync, CancellationToken.None).WaitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                if (token.IsCancellationRequested)
                    _ = CancelProviderAsync(provider);
            }
        }

        async Task DisposeAsync()
        {
            try
            {
                // An enumerator can't be disposed while it is still producing the next value.
                if (next is not null)
                    await Task.WhenAny(next).ConfigureAwait(false);
                _ = next?.Exception;
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            catch when (token.IsCancellationRequested)
            {
                // The dictation is gone, so its late failure is nobody's concern.
            }
        }
    }

    /// <summary>
    ///     Releases the engine after transcription. An engine that ignores the cancel is still using
    ///     its model, so it keeps the lease until it returns.
    /// </summary>
    internal sealed class TranscriptionLeaseScope(ModelManagerService.TranscriptionLease lease) : IAsyncDisposable
    {
        internal Task? Transcription { get; set; }

        public ValueTask DisposeAsync()
        {
            if (Transcription is not { IsCompleted: false } running)
                return lease.DisposeAsync();

            _ = running.ContinueWith(_ => lease.DisposeAsync().AsTask(), TaskScheduler.Default);
            return ValueTask.CompletedTask;
        }
    }
}
