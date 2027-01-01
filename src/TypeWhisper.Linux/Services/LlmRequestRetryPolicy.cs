using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.Services;

internal static class LlmRequestRetryPolicy
{
    internal static async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> attempt,
        CancellationToken ct,
        Action<PluginRequestException, int, TimeSpan>? onRetry = null,
        LlmRequestRetryBudget? budget = null
    )
    {
        budget ??= new LlmRequestRetryBudget();
        // Even after streaming exhausts the allowance, permit one batch compatibility attempt.
        var maxAttempts = Math.Max(1, budget.RemainingAttempts);
        for (var retry = 1; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                budget.RecordAttempt();
                return await attempt(ct);
            }
            catch (PluginRequestException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (PluginRequestException ex) when (ex.IsTransient && IsClientTimeout(ex))
            {
                throw NotTransient(ex);
            }
            catch (PluginRequestException ex) when (retry < maxAttempts && ex.IsTransient && IsTransient(ex)
                && !ct.IsCancellationRequested && GetDelay(ex, retry) is { } delay)
            {
                Trace.WriteLine($"[LlmRequestRetryPolicy] Retry {retry}: {ex.FailureKind}, delay {delay.TotalMilliseconds} ms");
                onRetry?.Invoke(ex, retry, delay);
                await Task.Delay(delay, ct);
            }
        }
    }

    internal static async IAsyncEnumerable<T> ExecuteStreamingAsync<T>(
        Func<CancellationToken, IAsyncEnumerable<T>> attempt,
        [EnumeratorCancellation] CancellationToken ct,
        LlmRequestRetryBudget? budget = null
    )
    {
        IAsyncEnumerator<T>? enumerator = null;
        try
        {
            var hasFirst = await ExecuteAsync(async token =>
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync();
                    // ReSharper disable once RedundantAssignment -- clearing it keeps the finally below from disposing the stale enumerator a second time should the next line throw.
                    enumerator = null;
                }
                enumerator = attempt(token).GetAsyncEnumerator(token);
                return await enumerator.MoveNextAsync();
            }, ct, budget: budget);

            if (!hasFirst)
                yield break;

            do
            {
                ct.ThrowIfCancellationRequested();
                yield return enumerator!.Current;
            } while (await MoveNextOrThrowCanceledAsync(enumerator, ct));
        }
        finally
        {
            if (enumerator is not null)
                await enumerator.DisposeAsync();
        }
    }

    private static async ValueTask<bool> MoveNextOrThrowCanceledAsync<T>(
        IAsyncEnumerator<T> enumerator, CancellationToken ct)
    {
        try
        {
            return await enumerator.MoveNextAsync();
        }
        catch (PluginRequestException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (PluginRequestException ex) when (ex.IsTransient && IsClientTimeout(ex))
        {
            throw NotTransient(ex);
        }
    }

    /// <summary>
    ///     Whether the app gave up waiting. The service may still finish the answer and bill it, so
    ///     the request is never repeated. A 408 comes from the server and doesn't count.
    /// </summary>
    internal static bool IsClientTimeout([NotNullWhen(true)] Exception? failure) => failure is TimeoutException
        or PluginRequestException { FailureKind: PluginRequestFailureKind.Timeout, HttpStatusCode: null };

    private static PluginRequestException NotTransient(PluginRequestException failure) =>
        new(failure.Message, failure.FailureKind, failure.HttpStatusCode, failure.RetryAfter,
            isTransient: false, innerException: failure);

    /// <summary>The wait before the next attempt, or null when the provider asked for too long a wait.</summary>
    internal static TimeSpan? GetDelay(PluginRequestException failure, int retry) =>
        failure.RetryAfter is { } retryAfter
            ? ProviderRetryAfter.Honour(retryAfter)
            : TimeSpan.FromMilliseconds(250 * retry);

    private static bool IsTransient(PluginRequestException failure) => failure.FailureKind is
        PluginRequestFailureKind.Network or PluginRequestFailureKind.Timeout
        or PluginRequestFailureKind.RateLimit or PluginRequestFailureKind.ServerError;
}
