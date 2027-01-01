using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class DictationCancellationTrackerTests
{
    [Fact]
    public async Task CancelAndCommitRacing_ExactlyOneWins()
    {
        var tracker = new DictationCancellationTracker(_ => { });
        for (var i = 0; i < 2000; i++)
        {
            var dictation = tracker.Begin();
            using var start = new Barrier(2);
            // ReSharper disable AccessToDisposedClosure -- both tasks are awaited before the barrier is disposed.
            var cancel = Task.Run(() =>
            {
                start.SignalAndWait();
                return tracker.TryCancelNewest(out _) is not null;
            });
            var commit = Task.Run(() =>
            {
                start.SignalAndWait();
                return tracker.TryCommit(dictation);
            });
            // ReSharper restore AccessToDisposedClosure

            Assert.NotEqual(await cancel, await commit);
            Assert.Equal(await cancel, dictation.Token.IsCancellationRequested);
            tracker.End(dictation);
        }
    }

    [Fact]
    public void Cancel_HitsTheNewestDictationNotYetDelivering()
    {
        var tracker = new DictationCancellationTracker(_ => { });
        var oldest = tracker.Begin();
        var middle = tracker.Begin();
        var newest = tracker.Begin();
        Assert.True(tracker.TryCommit(newest));

        Assert.Same(middle, tracker.TryCancelNewest(out _));
        Assert.Same(oldest, tracker.TryCancelNewest(out _));
        Assert.Null(tracker.TryCancelNewest(out _));
        Assert.False(newest.Token.IsCancellationRequested);
        Assert.Same(newest, tracker.NewestRunning());
    }

    [Fact]
    public void Cancel_ReachesADeliveringDictationOnlyWhileItsActionRuns()
    {
        var changes = new List<bool>();
        var tracker = new DictationCancellationTracker(changes.Add);
        var acting = tracker.Begin();
        tracker.TryCommit(acting);
        Assert.Null(tracker.TryCancelNewest(out _));

        var action = tracker.BeginAction(acting);
        var waiting = tracker.Begin();
        Assert.Same(waiting, tracker.TryCancelNewest(out _));
        Assert.False(action.IsCancellationRequested);
        Assert.Same(acting, tracker.TryCancelNewest(out _));
        Assert.True(action.IsCancellationRequested);
        Assert.False(acting.Token.IsCancellationRequested);
        Assert.Null(tracker.NewestRunning());
        Assert.True(tracker.EndAction(acting));

        tracker.BeginAction(acting);
        Assert.False(tracker.EndAction(acting));
        Assert.Null(tracker.TryCancelNewest(out _));
        Assert.Equal([true, false, true, false, true, false], changes);
    }

    [Fact]
    public void DeliveredDictation_NeitherRunsNorCanBeCancelled_EvenIfItNeverCommitted()
    {
        var changes = new List<bool>();
        var tracker = new DictationCancellationTracker(changes.Add);
        var failed = tracker.Begin();
        failed.SessionId = 1;
        Assert.True(tracker.IsAnyProcessing);

        tracker.MarkDelivered(failed);

        Assert.False(tracker.IsAnyProcessing);
        Assert.Null(tracker.NewestRunning());
        Assert.Null(tracker.TryCancelNewest(out _));
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public void Shortcut_IsOnlyArmedWhileSomethingCanBeCancelled()
    {
        var changes = new List<bool>();
        var tracker = new DictationCancellationTracker(changes.Add);

        var delivered = tracker.Begin();
        var canceled = tracker.Begin();
        tracker.TryCommit(delivered);
        Assert.Equal([true], changes);
        _ = tracker.TryCancel(canceled);
        Assert.Equal([true, false], changes);

        // A dictation that ends while a History retry runs must not disarm the retry's Escape.
        tracker.SetRetryRunning(true);
        tracker.End(delivered);
        Assert.Equal([true, false, true], changes);
        tracker.SetRetryRunning(false);
        Assert.Equal([true, false, true, false], changes);
    }

    [Fact]
    public void Cancel_HitsTheLiveRecordingBeforeANewerJob()
    {
        var tracker = new DictationCancellationTracker(_ => { });
        var older = tracker.BeginJob();
        var recording = tracker.Begin();
        recording.SessionId = 1;
        // Still starting, so it has no microphone yet.
        var newer = tracker.BeginJob(isRecording: true);

        Assert.Same(recording, tracker.TryCancelNewest(out _));
        Assert.Same(newer, tracker.TryCancelNewest(out _));
        Assert.Same(older, tracker.TryCancelNewest(out _));

        var stopped = tracker.Begin();
        tracker.EndRecording(stopped);
        var last = tracker.BeginJob();
        Assert.Same(last, tracker.TryCancelNewest(out _));
    }

    [Fact]
    public void SecondPressOfADoublePress_HitsNothingOlder()
    {
        var tracker = new DictationCancellationTracker(_ => { });
        var older = tracker.BeginJob();
        tracker.BeginJob();
        Assert.NotNull(tracker.TryCancelNewest(out _, onlyNewer: true));

        Assert.Null(tracker.TryCancelNewest(out _, onlyNewer: true));
        Assert.False(older.Token.IsCancellationRequested);

        var startedSince = tracker.BeginJob();
        Assert.Same(startedSince, tracker.TryCancelNewest(out _, onlyNewer: true));

        tracker.SetRetryRunning(true);
        tracker.MarkRetryCanceled();
        tracker.SetRetryRunning(false);
        Assert.Null(tracker.TryCancelNewest(out _, onlyNewer: true));
        Assert.Same(older, tracker.TryCancelNewest(out _));
    }

    [Fact]
    public void HistoryRetry_ComesAfterALiveRecordingAndNewerJobs()
    {
        var tracker = new DictationCancellationTracker(_ => { });
        var older = tracker.BeginJob();
        tracker.SetRetryRunning(true);
        Assert.False(tracker.IsAnythingBeforeRetry);

        var newer = tracker.BeginJob();
        Assert.True(tracker.IsAnythingBeforeRetry);
        tracker.End(newer);
        Assert.False(tracker.IsAnythingBeforeRetry);

        older.IsRecording = true;
        older.IsMicrophoneOpen = true;
        Assert.True(tracker.IsAnythingBeforeRetry);
    }

    [Fact]
    public void HistoryRetry_IsNewerOnlyWhenStartedAfterTheLastCanceledJob()
    {
        var tracker = new DictationCancellationTracker(_ => { });
        tracker.SetRetryRunning(true);
        tracker.BeginJob();
        tracker.TryCancelNewest(out _);
        Assert.False(tracker.IsRetryNewerThanLastCanceled);

        tracker.SetRetryRunning(false);
        tracker.SetRetryRunning(true);
        Assert.True(tracker.IsRetryNewerThanLastCanceled);

        tracker.MarkRetryCanceled();
        Assert.False(tracker.IsRetryNewerThanLastCanceled);
    }

    [Fact]
    public async Task OtherRecording_IsStoppedWithoutTouchingDictations()
    {
        var stopped = 0;
        var tracker = new DictationCancellationTracker(_ => { });
        var dictation = tracker.Begin();
        var processing = tracker.BeginJob();
        var recording = tracker.BeginJob(isRecording: true, () =>
        {
            stopped++;
            return Task.CompletedTask;
        });

        await tracker.TryCancelOtherRecording();
        await tracker.TryCancelOtherRecording();

        Assert.Equal(1, stopped);
        Assert.True(recording.Token.IsCancellationRequested);
        Assert.False(dictation.Token.IsCancellationRequested);
        Assert.False(processing.Token.IsCancellationRequested);
        Assert.Same(dictation, tracker.NewestRunning());
    }

    [Fact]
    public void Shortcut_StaysArmedUntilTheLastOwnerIsDone()
    {
        var changes = new List<bool>();
        var tracker = new DictationCancellationTracker(changes.Add);
        var dictation = tracker.Begin();
        var transform = tracker.BeginJob();
        tracker.End(dictation);
        Assert.Equal([true], changes);
        Assert.True(tracker.TryCommit(transform));
        Assert.Equal([true, false], changes);
    }
}
