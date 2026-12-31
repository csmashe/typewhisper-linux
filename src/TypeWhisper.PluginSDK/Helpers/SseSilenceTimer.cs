namespace TypeWhisper.PluginSDK.Helpers;

/// <summary>How long a stream may stay silent before the request counts as dead.</summary>
/// <remarks>Any line ends a silence, but <paramref name="WithoutRealEvent"/> also runs through pings and comments.</remarks>
internal sealed record SseSilenceLimits(
    TimeSpan BeforeFirstText,
    TimeSpan BetweenEvents,
    TimeSpan WithoutRealEvent,
    TimeSpan AfterFinalEvent,
    TimeProvider Clock)
{
    // No provider documents a maximum pause. Models can think for a long time before they write.
    internal static readonly SseSilenceLimits s_default = new(
        TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(2),
        TimeProvider.System);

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
internal sealed class SseSilenceTimer(SseSilenceLimits limits, CancellationToken callerToken) : IDisposable
{
    private TimeSpan _limit = limits.BeforeFirstText;
    private TimeSpan _leftWithoutRealEvent = limits.WithoutRealEvent;
    private CancellationTokenSource _silence = CancellationTokenSource.CreateLinkedTokenSource(callerToken);

    /// <summary>Whether the final event arrived, so that silence no longer means failure.</summary>
    public bool AnswerComplete { get; set; }

    public bool Expired => _silence.IsCancellationRequested && !callerToken.IsCancellationRequested;

    public void Dispose() => _silence.Dispose();

    /// <summary>Starts a new silence period after a real event.</summary>
    public void Restart(TimeSpan limit)
    {
        _limit = limit;
        // Pings must not keep a finished answer waiting.
        _leftWithoutRealEvent = AnswerComplete ? limit : limits.WithoutRealEvent;
    }

    public async ValueTask<string?> ReadLineAsync(TextReader reader)
    {
        var read = reader.ReadLineAsync(_silence.Token);
        if (read.IsCompleted)
            return await read;

        var startedAt = limits.Clock.GetTimestamp();
        var remaining = _limit < _leftWithoutRealEvent ? _limit : _leftWithoutRealEvent;
        await using var timer = limits.Clock.CreateTimer(
            Expire, _silence, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        var line = await read;
        _leftWithoutRealEvent -= limits.Clock.GetElapsedTime(startedAt);

        // An expired limit may have closed the connection although this read got its line.
        _silence.Token.ThrowIfCancellationRequested();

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
