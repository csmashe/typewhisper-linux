using System.Text.Json;
using TypeWhisper.PluginSDK;

// File-linked into several plugins, so the namespace matches none of the link locations.
// ReSharper disable once CheckNamespace
namespace TypeWhisper.Plugins.Shared.Net;

/// <summary>
///     Reads the status and result of one submitted job. These requests create nothing at the
///     provider, so a passing failure is repeated; submitting the job again would bill it twice.
/// </summary>
internal sealed class ProviderJobPolling : IDisposable
{
    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_maxRetryAfter = TimeSpan.FromSeconds(60);

    // One wait per repeat: the sixth failure in a row is reported.
    private static readonly TimeSpan[] s_retryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(15),
    ];

    private readonly string _provider;
    private readonly string _timeoutMessage;
    private readonly TimeProvider _clock;
    private readonly CancellationToken _ct;
    private readonly CancellationTokenSource _limit;
    private readonly CancellationTokenSource _ended;

    /// <summary>Starts the job's time limit, which includes every wait and repeat.</summary>
    public ProviderJobPolling(
        string provider, TimeSpan limit, string timeoutMessage, TimeProvider clock, CancellationToken ct)
    {
        _provider = provider;
        _timeoutMessage = timeoutMessage;
        _clock = clock;
        _ct = ct;
        _limit = new CancellationTokenSource(limit, clock);
        _ended = CancellationTokenSource.CreateLinkedTokenSource(ct, _limit.Token);
    }

    /// <summary>Returns a response body that is a JSON object, repeating passing failures.</summary>
    /// <param name="send">Sends a new request and returns its body, with failures classified by the SDK.</param>
    public async Task<string> GetJsonAsync(Func<CancellationToken, Task<string>> send)
    {
        for (var failures = 0; ; failures++)
        {
            TimeSpan delay;
            try
            {
                return await SendOnceAsync(send);
            }
            catch (PluginRequestException ex) when (ex.IsTransient && failures < s_retryDelays.Length)
            {
                // Six checks without a wait would give up within a second, so a zero is not used.
                delay = ex.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Min(retryAfter.Ticks, s_maxRetryAfter.Ticks))
                    : s_retryDelays[failures];
            }

            await DelayAsync(delay);
        }
    }

    public async Task DelayAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _clock, _ended.Token);
        }
        catch (OperationCanceledException)
        {
            ThrowIfEnded();
            throw;
        }
    }

    private async Task<string> SendOnceAsync(Func<CancellationToken, Task<string>> send)
    {
        ThrowIfEnded();
        using var timeout = new CancellationTokenSource(s_requestTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_ended.Token, timeout.Token);
        try
        {
            var json = await send(linked.Token);
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? json : throw Unreadable();
        }
        // The second is how HttpContent reports a charset it does not know.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException { InnerException: ArgumentException })
        {
            throw Unreadable();
        }
        catch (OperationCanceledException ex)
        {
            ThrowIfEnded();
            throw new PluginRequestException(
                "API request timed out.", PluginRequestFailureKind.Timeout, innerException: ex);
        }
    }

    private void ThrowIfEnded()
    {
        _ct.ThrowIfCancellationRequested();
        if (_limit.IsCancellationRequested)
            throw new TimeoutException(_timeoutMessage);
    }

    private PluginRequestException Unreadable() =>
        new(
            $"{_provider} returned an invalid or incomplete response.",
            PluginRequestFailureKind.OutputIncomplete,
            isTransient: true);

    public void Dispose()
    {
        _ended.Dispose();
        _limit.Dispose();
    }
}
