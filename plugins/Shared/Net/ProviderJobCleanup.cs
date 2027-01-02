using System.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

// File-linked into several plugins, so the namespace matches none of the link locations.
// ReSharper disable once CheckNamespace
namespace TypeWhisper.Plugins.Shared.Net;

/// <summary>A job the plugin created, with the address and key it was created with.</summary>
/// <param name="url">The address that deletes the job.</param>
/// <param name="authorization">The value of the header that carries the key.</param>
internal sealed class ProviderJob(string url, string authorization)
{
    public string Url => url;
    public string Authorization => authorization;
    public string HeaderName { get; init; } = "Authorization";

    /// <summary>
    ///     The status with which the provider refuses to delete a job that still runs. The deletion is then repeated,
    ///     but not once the job was seen to end: the same status can also mean a key without access.
    /// </summary>
    public int? RunningStatus { get; init; }

    /// <summary>
    ///     Tells from the answer to a GET of <see cref="Url" /> whether the job finished or failed. Set it when the
    ///     provider may still store the result of a job deleted while it runs: the deletion then waits for its end.
    /// </summary>
    public Func<string, bool>? HasEnded { get; init; }

    /// <summary>The job was seen finished or failed.</summary>
    public bool Ended { get; set; }

    /// <summary>
    ///     A job id for use in a URL, or null when it is missing or a dot segment: dots are not escaped, and would
    ///     lead out of the job's own path.
    /// </summary>
    public static string? PathSegment(string? id) =>
        string.IsNullOrWhiteSpace(id) || id is "." or ".." ? null : Uri.EscapeDataString(id);
}

/// <summary>
///     Deletes finished and abandoned jobs in the background, so the provider does not keep the recording.
///     Best effort: it never delays or fails a transcription, and nothing resumes after a restart.
/// </summary>
internal sealed class ProviderJobCleanup(string provider, HttpClient httpClient, TimeProvider clock)
{
    // Below the 5 s the host gives plugins to deactivate at quit.
    private static readonly TimeSpan s_tryLimit = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan s_firstDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_maxDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_window = TimeSpan.FromMinutes(30);
    // How long a creation may go on after a cancel.
    private static readonly TimeSpan s_cancelledCreationLimit = TimeSpan.FromSeconds(10);
    // About 8 minutes; a job that still runs then is deleted anyway.
    private const int MaxEndChecks = 20;

    // Live preview can leave a job every few seconds, so few requests run at once.
    private readonly SemaphoreSlim _slots = new(2, 2);
    private readonly Lock _lock = new();
    private readonly List<Task> _firstTries = [];
    private readonly CancellationTokenSource _stop = new();
    private volatile CancellationTokenSource _hurry = new();
    private Task _pause = Task.CompletedTask;

    /// <summary>Completes once every job so far was tried to be deleted. Retries can still follow.</summary>
    public Task FirstTries
    {
        get
        {
            lock (_lock)
            {
                _firstTries.RemoveAll(static task => task.IsCompleted);
                return Task.WhenAll(_firstTries);
            }
        }
    }

    /// <summary>
    ///     Creates a job. A cancel returns at once, but the creation goes on briefly and the job is then deleted:
    ///     without the provider's answer, its id is unknown.
    /// </summary>
    /// <param name="create">Sends the request. It can outlive this call, so it must own what it disposes.</param>
    /// <param name="host">Gets the log entries.</param>
    /// <param name="ct">The caller's token.</param>
    /// <param name="audioSent">
    ///     For a request that carries the recording: whether all of it was sent. Until then, a cancel stops the request.
    /// </param>
    public async Task<ProviderJob> CreateAsync(
        Func<CancellationToken, Task<ProviderJob>> create,
        IPluginHostServices? host,
        CancellationToken ct,
        Func<bool>? audioSent = null)
    {
        ct.ThrowIfCancellationRequested();
        var abort = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handedOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Registered before the request starts, and decides at the moment of the cancel.
        await using var registered = ct.Register(() =>
        {
            if (audioSent?.Invoke() == false)
                abort.Cancel();
            // A quit right after the cancel then already waits for the job.
            lock (_lock)
                _firstTries.Add(handedOver.Task);
            cancelled.TrySetResult();
        });
        try
        {
            var creation = create(abort.Token);
            await Task.WhenAny(creation, cancelled.Task);
            if (!ct.IsCancellationRequested)
                return await creation;

            // Even a job that was just created: a quit could be over before the caller starts the deletion.
            Start(FinishAsync(creation), host);
            throw new OperationCanceledException(ct);
        }
        finally
        {
            handedOver.TrySetResult();
        }

        async Task<ProviderJob> FinishAsync(Task<ProviderJob> creation)
        {
            using var limit = new CancellationTokenSource(s_cancelledCreationLimit, clock);
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, _stop.Token);
            await using var registration = ended.Token.Register(abort.Cancel);
            return await creation;
        }
    }

    public void Start(ProviderJob job, IPluginHostServices? host) => Start(Task.FromResult(job), host);

    // If the creation fails, there is nothing to delete.
    private void Start(Task<ProviderJob> creation, IPluginHostServices? host)
    {
        var firstTry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _firstTries.RemoveAll(static task => task.IsCompleted);
            _firstTries.Add(firstTry.Task);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ((Task)creation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (creation.IsCompletedSuccessfully)
                    await DeleteAsync(creation.Result, host, firstTry);
            }
            finally
            {
                firstTry.TrySetResult();
            }
        });
    }

    /// <summary>Waits briefly for the first tries before the plugin goes away; jobs that still run are deleted now.</summary>
    public async Task DrainAsync()
    {
        using var limit = new CancellationTokenSource(s_tryLimit, clock);
        await _hurry.CancelAsync();
        try
        {
            // A transcription that ends meanwhile adds its job.
            while (FirstTries is { IsCompleted: false } pending)
                await pending.WaitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            // The retries go on until the plugin is disposed.
        }
        finally
        {
            _hurry = new CancellationTokenSource();
        }
    }

    // Not disposed: running deletions still hold the token.
    public void Stop() => _stop.Cancel();

    private async Task DeleteAsync(ProviderJob job, IPluginHostServices? host, TaskCompletionSource firstTry)
    {
        using var window = new CancellationTokenSource(s_window, clock);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(window.Token, _stop.Token);
        var delay = s_firstDelay;
        var endChecks = 0;
        var logged = false;

        try
        {
            while (true)
            {
                var hurry = _hurry.Token;
                using var untilHurry = CancellationTokenSource.CreateLinkedTokenSource(ended.Token, hurry);
                Reply? reply = null;
                if (job is { HasEnded: { } hasEnded, Ended: false }
                    && endChecks++ < MaxEndChecks
                    && !hurry.IsCancellationRequested)
                    reply = await CheckEndAsync(job, hasEnded, delay, untilHurry.Token, ended.Token);

                if (reply is null)
                {
                    reply = await SendAsync(HttpMethod.Delete, job, delay, ended.Token);
                    firstTry.TrySetResult();
                    if (reply.Status is >= 200 and < 300 or 404 or 410)
                        return;

                    var isRunning = !job.Ended && reply.Status is { } status && status == job.RunningStatus;
                    if (!reply.IsPassing && !isRunning)
                    {
                        host?.Log(PluginLogLevel.Warning, $"{provider} cleanup could not delete a job: {reply.Reason}.");
                        return;
                    }
                }

                if (!logged && reply.Reason is { } reason)
                {
                    host?.Log(PluginLogLevel.Warning, $"{provider} cleanup could not delete a job yet, retrying: {reason}.");
                    logged = true;
                }

                // After a 429, the next request waits for the pause instead.
                if (reply.Status != 429)
                    await DelayAsync(reply.Wait, firstTry.Task.IsCompleted ? ended.Token : untilHurry.Token, ended.Token);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, s_maxDelay.Ticks));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            host?.Log(PluginLogLevel.Info, $"{provider} cleanup stopped with the plugin before deleting a job.");
        }
        catch (OperationCanceledException)
        {
            host?.Log(
                PluginLogLevel.Warning,
                $"{provider} cleanup gave up on deleting a job after {s_window.TotalMinutes:0} minutes.");
        }
    }

    // Null when the job can be deleted now: it ended, its status is refused, or the plugin goes away.
    private async Task<Reply?> CheckEndAsync(
        ProviderJob job, Func<string, bool> hasEnded, TimeSpan delay, CancellationToken untilHurry, CancellationToken ended)
    {
        Reply reply;
        try
        {
            reply = await SendAsync(HttpMethod.Get, job, delay, untilHurry);
        }
        catch (OperationCanceledException) when (!ended.IsCancellationRequested)
        {
            return null;
        }

        if (reply.IsPassing)
            return reply;
        if (reply.Body is not { } body)
            return null;

        job.Ended = hasEnded(body);
        return job.Ended ? null : reply with { Reason = null };
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken ct, CancellationToken ended)
    {
        try
        {
            await Task.Delay(delay, clock, ct);
        }
        catch (OperationCanceledException) when (!ended.IsCancellationRequested)
        {
            // The plugin goes away, so the job is deleted now.
        }
    }

    // The limit is shared with the transcriptions, so one 429 holds back every deletion.
    private void PauseAll(TimeSpan delay)
    {
        lock (_lock)
            _pause = Task.WhenAll(_pause, Task.Delay(delay, clock, _stop.Token));
    }

    private Task Pause
    {
        get
        {
            lock (_lock)
                return _pause;
        }
    }

    // Reports only status codes and error kinds: a message could echo the key or transcript text.
    private async Task<Reply> SendAsync(HttpMethod method, ProviderJob job, TimeSpan delay, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try
        {
            while (Pause is { IsCompleted: false } pause)
                await pause.WaitAsync(ct);

            using var limit = new CancellationTokenSource(s_tryLimit, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, ct);
            using var request = new HttpRequestMessage(method, job.Url);
            request.Headers.Add(job.HeaderName, job.Authorization);
            // The status of a deletion is enough; a stalled body must not turn it into a retry.
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var status = (int)response.StatusCode;
            var wait = Wait(response, delay);
            // Before the slot is free, so that no waiting request slips through.
            if (status == 429)
                PauseAll(wait);
            var body = method == HttpMethod.Get && response.IsSuccessStatusCode
                ? await response.Content.ReadAsStringAsync(linked.Token)
                : null;
            return new Reply(status is 408 or 423 or 429 or >= 500, $"HTTP {status}", wait, status, body);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Disposal also closes the HttpClient, which can surface as another exception type.
            throw new OperationCanceledException(ct);
        }
        catch (HttpRequestException ex)
        {
            return new Reply(IsPassing: true, $"network error ({ex.HttpRequestError})", delay);
        }
        catch (OperationCanceledException)
        {
            return new Reply(IsPassing: true, "the request timed out", delay);
        }
        catch (Exception ex)
        {
            return new Reply(IsPassing: false, ex.GetType().Name, delay);
        }
        finally
        {
            _slots.Release();
        }
    }

    // Retry-After within the overall limit, but never less than the usual delay.
    private TimeSpan Wait(HttpResponseMessage response, TimeSpan delay)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? header?.Date - clock.GetUtcNow() ?? delay;
        return wait < delay ? delay : wait > s_window ? s_window : wait;
    }

    /// <param name="IsPassing">Worth another try.</param>
    /// <param name="Reason">For the log; null when there is nothing to report.</param>
    /// <param name="Wait">The time until the next try.</param>
    private sealed record Reply(bool IsPassing, string? Reason, TimeSpan Wait, int? Status = null, string? Body = null);
}
