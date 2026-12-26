using System.Diagnostics;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class PortAudioLifetimeTests : IDisposable
{
    private readonly ManualResetEventSlim _stuck = new();
    private readonly SemaphoreSlim _recovered = new(0);
    private int _initialized;
    private int _terminated;

    public void Dispose()
    {
        _stuck.Set();
    }

    [Fact]
    public async Task EveryCallReturnsWhileOneIsStuck()
    {
        var sut = CreateStuck();

        await Task.Run(() =>
        {
            Assert.Throws<SoundServiceNotRespondingException>(() => sut.InitializeForCapture());
            Assert.True(sut.IsNotResponding);
            Assert.Throws<SoundServiceNotRespondingException>(() => sut.InitializeForCapture());
            Assert.Throws<SoundServiceNotRespondingException>(sut.RefreshForCapture);
            Assert.Throws<SoundServiceNotRespondingException>(sut.AcquirePlayback);
            sut.ReleaseCapture();
            sut.ReleasePlayback();
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, _initialized);
        Assert.Equal(0, _terminated);
    }

    [Fact]
    public async Task WaitingForAnotherCallCountsTowardsTheLimit()
    {
        var limit = TimeSpan.FromSeconds(1);
        using var firstStarted = new ManualResetEventSlim();
        var sut = new PortAudioLifetime(
            () =>
            {
                if (Interlocked.Increment(ref _initialized) == 1)
                {
                    // ReSharper disable once AccessToDisposedClosure -- the test waits for this before it ends.
                    firstStarted.Set();
                    Thread.Sleep(limit * 0.7);
                    throw new InvalidOperationException();
                }

                _stuck.Wait();
            },
            static () => { },
            limit
        );
        var first = Task.Run(sut.InitializeForCapture);
        Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(10)));

        var started = Stopwatch.GetTimestamp();
        Assert.Throws<SoundServiceNotRespondingException>(() => sut.InitializeForCapture());

        Assert.Equal(2, _initialized);
        Assert.InRange(Stopwatch.GetElapsedTime(started), limit * 0.9, limit * 1.5);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
    }

    [Fact]
    public async Task LateInitializationIsKeptForCapture()
    {
        var sut = CreateStuck();
        Assert.Throws<SoundServiceNotRespondingException>(() => sut.InitializeForCapture());

        _stuck.Set();
        Assert.True(await _recovered.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.False(sut.IsNotResponding);
        sut.InitializeForCapture();
        Assert.Equal((1, 0), (_initialized, _terminated));
        sut.ReleaseCapture();
        Assert.Equal((1, 1), (_initialized, _terminated));
    }

    // The microphone lists are only refilled by Recovered, so a failure in between must not swallow it.
    [Fact]
    public async Task RecoveryIsRaisedByTheRetryWhenTheLateCallFails()
    {
        var calls = 0;
        var finished = new TaskCompletionSource();
        var sut = new PortAudioLifetime(
            () =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                {
                    return;
                }

                _stuck.Wait();
                finished.SetResult();
                throw new InvalidOperationException();
            },
            static () => { },
            TimeSpan.FromMilliseconds(500)
        );
        sut.Recovered += () => _recovered.Release();
        Assert.Throws<SoundServiceNotRespondingException>(() => sut.InitializeForCapture());

        _stuck.Set();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(SpinWait.SpinUntil(() => !sut.IsNotResponding, TimeSpan.FromSeconds(10)));
        Assert.Equal(0, _recovered.CurrentCount);

        sut.InitializeForCapture();
        Assert.True(await _recovered.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task FailedLateRefreshIsNotARecovery()
    {
        var calls = 0;
        var retryThread = 0;
        var recoveredOn = new TaskCompletionSource<int>();
        var sut = new PortAudioLifetime(
            () =>
            {
                // The refresh is calls 2 and 3: both fail, the first one late.
                switch (Interlocked.Increment(ref calls))
                {
                    case 2:
                        _stuck.Wait();
                        throw new InvalidOperationException();
                    case 3:
                        throw new InvalidOperationException();
                    case 4:
                        retryThread = Environment.CurrentManagedThreadId;
                        break;
                }
            },
            static () => { },
            TimeSpan.FromMilliseconds(500)
        );
        sut.Recovered += () => recoveredOn.TrySetResult(Environment.CurrentManagedThreadId);
        sut.InitializeForCapture();
        Assert.Throws<SoundServiceNotRespondingException>(sut.RefreshForCapture);

        _stuck.Set();
        Assert.True(SpinWait.SpinUntil(() => !sut.IsNotResponding, TimeSpan.FromSeconds(10)));
        Assert.Equal(3, calls);

        Assert.True(sut.InitializeForCapture());
        Assert.Equal(retryThread, await recoveredOn.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // Playback that gave up never releases its reference, and a leaked one stops PortAudio from
    // rescanning its device table.
    [Fact]
    public async Task LateInitializationIsUndoneForPlayback()
    {
        var sut = CreateStuck();
        Assert.Throws<SoundServiceNotRespondingException>(sut.AcquirePlayback);

        _stuck.Set();
        Assert.True(await _recovered.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal((1, 1), (_initialized, _terminated));
        sut.AcquirePlayback();
        sut.ReleasePlayback();
        Assert.Equal((2, 2), (_initialized, _terminated));
    }

    [Fact]
    public async Task StuckRefreshFailsTheRecordingStartInsteadOfHanging()
    {
        _stuck.Set();
        var sut = CreateStuck();
        using var audio = new AudioRecordingService(
            static () => [new AudioInputDevice(0, "Mic", 1, true, "Mic|1")],
            static _ => { },
            static () => 0,
            static () => { },
            postToUiThread: static _ => { },
            portAudio: sut
        );
        audio.FollowSystemDefault = true;
        await audio.StopRecordingAsync(audio.TryStartRecording(false)!);
        Assert.Equal((1, 0), (_initialized, _terminated)); // the table was just read, so no refresh

        _stuck.Reset();
        await Task.Run(() =>
        {
            // ReSharper disable AccessToDisposedClosure -- awaited before the using disposes audio.
            Assert.Throws<SoundServiceNotRespondingException>(() => audio.TryStartRecording(false));
            audio.CheckForDefaultDeviceChange();
            // ReSharper restore AccessToDisposedClosure
        }).WaitAsync(TimeSpan.FromSeconds(10));

        _stuck.Set();
        Assert.True(await _recovered.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.NotNull(audio.TryStartRecording(false));
    }

    [Fact]
    public void NativeFailureReachesTheCallerAndIsRetried()
    {
        var missing = true;
        var sut = new PortAudioLifetime(
            // ReSharper disable once AccessToModifiedClosure -- the test clears the flag to let the retry succeed.
            () => _ = missing ? throw new DllNotFoundException("libportaudio") : 0,
            static () => { },
            TimeSpan.FromSeconds(10)
        );

        Assert.Throws<DllNotFoundException>(() => sut.InitializeForCapture());
        Assert.False(sut.IsNotResponding);
        missing = false;
        sut.InitializeForCapture();
    }

    private PortAudioLifetime CreateStuck()
    {
        var sut = new PortAudioLifetime(
            () =>
            {
                Interlocked.Increment(ref _initialized);
                _stuck.Wait();
            },
            () => Interlocked.Increment(ref _terminated),
            TimeSpan.FromMilliseconds(200)
        );
        sut.Recovered += () => _recovered.Release();
        return sut;
    }
}
