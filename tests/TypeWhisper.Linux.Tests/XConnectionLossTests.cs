// ReSharper disable AccessToDisposedClosure -- the clean-up threads end or are released before the test disposes its events.
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class XConnectionLossTests
{
    private static readonly TimeSpan s_long = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_short = TimeSpan.FromMilliseconds(50);

    // The real exit never returns; here it is counted, and the losing thread also reaches it at the limit.
    private int _exits;
    private int _state;

    private void Exit() => Interlocked.Increment(ref _exits);

    [Fact]
    public void Loss_CleansUpOnAnotherThread_ThenExits()
    {
        var exited = new ManualResetEventSlim();
        var cleanUpThread = 0;
        var exitsBeforeCleanUp = -1;

        // On its own thread: with a limit long enough for a loaded machine, it blocks past the test.
        var losingThread = new Thread(() => XConnectionLoss.Handle(
            ref _state,
            () =>
            {
                exitsBeforeCleanUp = Volatile.Read(ref _exits);
                cleanUpThread = Environment.CurrentManagedThreadId;
            },
            TimeSpan.FromMinutes(1),
            () =>
            {
                Exit();
                exited.Set();
            })) { IsBackground = true };
        losingThread.Start();

        Assert.True(exited.Wait(s_long));
        Assert.Equal(0, exitsBeforeCleanUp);
        Assert.NotEqual(losingThread.ManagedThreadId, cleanUpThread);
    }

    [Fact]
    public void CleanUpThatHangs_StillExits()
    {
        using var release = new ManualResetEventSlim();

        XConnectionLoss.Handle(ref _state, () => release.Wait(s_long), s_short, Exit);

        Assert.Equal(1, Volatile.Read(ref _exits));
        release.Set();
    }

    [Fact]
    public void CleanUpThatFails_StillExits()
    {
        using var exited = new CountdownEvent(2);

        XConnectionLoss.Handle(
            ref _state,
            () => throw new InvalidOperationException("disk gone"),
            s_short,
            () => exited.Signal());

        Assert.True(exited.Wait(s_long));
    }

    [Fact]
    public void SecondLoss_DoesNotCleanUpAgain_AndStillExits()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cleanUps = 0;

        XConnectionLoss.Handle(
            ref _state,
            () =>
            {
                // ReSharper disable once AccessToModifiedClosure -- the test counts across both calls.
                Interlocked.Increment(ref cleanUps);
                started.Set();
                release.Wait(s_long);
            },
            s_short,
            Exit);
        Assert.True(started.Wait(s_long));
        XConnectionLoss.Handle(ref _state, () => Interlocked.Increment(ref cleanUps), s_short, Exit);

        Assert.Equal(1, Volatile.Read(ref cleanUps));
        Assert.Equal(2, Volatile.Read(ref _exits));
        release.Set();
    }

    [Fact]
    public void LossAfterTheUiEnded_ExitsAtOnce_WithoutCleanUp()
    {
        _state = XConnectionLoss.Ended;
        var cleanUps = 0;

        XConnectionLoss.Handle(ref _state, () => Interlocked.Increment(ref cleanUps), TimeSpan.FromMinutes(1), Exit);

        Assert.Equal(1, _exits);
        Assert.Equal(0, cleanUps);
    }

    [Fact]
    public void LossBeforeStartupSetACleanUp_Exits()
    {
        XConnectionLoss.Handle(ref _state, null, s_short, Exit);

        Assert.True(Volatile.Read(ref _exits) >= 1);
    }
}
