namespace TypeWhisper.PluginSDK.Helpers;

/// <summary>How long a stream may go without a real event before the request counts as dead.</summary>
internal sealed record SseSilenceLimits(
    TimeSpan BeforeFirstText,
    TimeSpan BetweenEvents,
    TimeSpan AfterFinalEvent,
    TimeProvider Clock)
{
    // No provider documents a maximum pause. Models can think for a long time before they write.
    internal static readonly SseSilenceLimits s_default = new(
        TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(2), TimeProvider.System);

    private static readonly AsyncLocal<SseSilenceLimits?> s_testOverride = new();

    /// <summary>Settable per async flow, for tests.</summary>
    internal static SseSilenceLimits Current
    {
        get => s_testOverride.Value ?? s_default;
        set => s_testOverride.Value = value;
    }
}

/// <summary>Reads lines and cancels a read once the service has been silent for too long.</summary>
/// <remarks>Only time spent waiting for the service counts, not time the caller spends on an event.</remarks>
internal sealed class SseSilenceTimer(TimeProvider clock, TimeSpan limit, CancellationToken callerToken) : IDisposable
{
    private TimeSpan _limit = limit;
    private CancellationTokenSource _silence = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
    private TimeSpan _waited;

    /// <summary>Whether the final event arrived, so that silence no longer means failure.</summary>
    public bool AnswerComplete { get; set; }

    public bool Expired => _silence.IsCancellationRequested && !callerToken.IsCancellationRequested;

    public void Dispose() => _silence.Dispose();

    /// <summary>Starts a new silence period after a real event.</summary>
    public void Restart(TimeSpan limit)
    {
        _limit = limit;
        _waited = TimeSpan.Zero;
    }

    public async ValueTask<string?> ReadLineAsync(TextReader reader)
    {
        var read = reader.ReadLineAsync(_silence.Token);
        if (read.IsCompleted)
            return await read;

        var startedAt = clock.GetTimestamp();
        var remaining = _limit - _waited;
        await using var timer = clock.CreateTimer(
            Expire, _silence, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        var line = await read;
        _waited += clock.GetElapsedTime(startedAt);

        // The timer may still fire late, so the next read gets a token it cannot reach.
        _silence.Dispose();
        _silence = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        return line;
    }

    private static void Expire(object? silence)
    {
        try
        {
            ((CancellationTokenSource)silence!).Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The read finished while the timer fired.
        }
    }
}
