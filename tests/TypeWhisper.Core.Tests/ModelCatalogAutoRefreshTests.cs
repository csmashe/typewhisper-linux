using TypeWhisper.Plugins.Shared.Catalog;

namespace TypeWhisper.Core.Tests;

/// <summary>
///     The daily model-list refresh shared by the cloud plugins. The type is file-linked into this
///     project (see the .csproj).
/// </summary>
public sealed class ModelCatalogAutoRefreshTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IsStale_WithoutADate_DayOldOrFuture()
    {
        using var refresh = new ModelCatalogAutoRefresh(enabled: true, new ManualClock(s_now));

        Assert.True(refresh.IsStale(null));
        Assert.False(refresh.IsStale(s_now));
        Assert.False(refresh.IsStale(s_now - TimeSpan.FromHours(23)));
        Assert.True(refresh.IsStale(s_now - TimeSpan.FromHours(24)));
        Assert.True(refresh.IsStale(s_now + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Start_WhenDisabled_RunsNothing()
    {
        var ran = false;
        var clock = new ManualClock(s_now);
        using var refresh = new ModelCatalogAutoRefresh(enabled: false, clock);

        Assert.False(refresh.Start(_ => { ran = true; return Task.CompletedTask; }, _ => { }));
        refresh.StartRechecks(() => ran = true);
        await refresh.Current;

        Assert.False(ran);
        Assert.Equal(0, clock.TimerCount);
    }

    [Fact]
    public async Task Start_CancelsTheRunningRefresh()
    {
        using var refresh = new ModelCatalogAutoRefresh(enabled: true);
        var firstStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        refresh.Start(async ct =>
        {
            firstStarted.TrySetResult(ct);
            await Task.Delay(Timeout.Infinite, ct);
        }, _ => { });
        // ReSharper disable once MethodSupportsCancellation -- fixed hang-guard; the test has no token of its own to pass.
        var firstToken = await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var first = refresh.Current;

        refresh.Start(_ => Task.CompletedTask, _ => { });
        // ReSharper disable once MethodSupportsCancellation -- fixed hang-guard; the test has no token of its own to pass.
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await refresh.Current;

        Assert.True(firstToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Failure_IsReportedButCancellationIsNot()
    {
        List<Exception> failures = [];
        using var refresh = new ModelCatalogAutoRefresh(enabled: true);

        refresh.Start(_ => throw new HttpRequestException("offline"), failures.Add);
        await refresh.Current;
        Assert.IsType<HttpRequestException>(Assert.Single(failures));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        refresh.Start(async ct =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, failures.Add);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        refresh.Cancel();
        await refresh.Current.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(failures);
    }

    [Fact]
    public async Task Rechecks_RunHourlyUntilStopped_AndSkipWhileARefreshRuns()
    {
        var clock = new ManualClock(s_now);
        var checks = 0;
        using var refresh = new ModelCatalogAutoRefresh(enabled: true, clock);
        refresh.StartRechecks(() => checks++);

        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, checks);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, checks);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        refresh.Start(_ => release.Task, _ => { });
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, checks);
        release.TrySetResult();
        await refresh.Current;

        refresh.StopRechecks();
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, checks);
        Assert.Equal(0, clock.TimerCount);
    }

    [Fact]
    public void Recheck_ThatThrows_KeepsTheTimerAlive()
    {
        var clock = new ManualClock(s_now);
        var checks = 0;
        using var refresh = new ModelCatalogAutoRefresh(enabled: true, clock);
        refresh.StartRechecks(() =>
        {
            checks++;
            throw new InvalidOperationException("boom");
        });

        clock.Advance(TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(2, checks);
    }

    // Timers fire synchronously on the thread that advances the clock.
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = now;

        public int TimerCount
        {
            get
            {
                lock (_gate)
                    return _timers.Count;
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public void Advance(TimeSpan by)
        {
            ManualTimer[] due;
            lock (_gate)
            {
                _now += by;
                due = _timers.Where(timer => timer.DueAt <= _now).ToArray();
                foreach (var timer in due)
                    timer.DueAt += timer.Period;
            }

            foreach (var timer in due)
                timer.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                var timer = new ManualTimer(this, callback, state, _now + dueTime, period);
                _timers.Add(timer);
                return timer;
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_gate)
                _timers.Remove(timer);
        }

        private sealed class ManualTimer(
            ManualClock owner, TimerCallback callback, object? state, DateTimeOffset dueAt, TimeSpan period) : ITimer
        {
            public DateTimeOffset DueAt { get; set; } = dueAt;
            public TimeSpan Period { get; } = period;

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => owner.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
