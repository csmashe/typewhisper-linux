// ReSharper disable UnusedMember.Global
// Linked into TypeWhisper.UiTests, where only GatedCueProcessRunner calls it.
using System.Collections.Concurrent;
using System.Diagnostics;

namespace TypeWhisper.Integration.Tests;

internal static class BoundedTest
{
    internal static readonly TimeSpan s_innerTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromSeconds(15);

    // WaitAsync abandons work rather than canceling it, and the orchestrator and socket
    // APIs under test take no CancellationToken, so a timed-out operation keeps running
    // and keeps owning sockets and XDG state. Recording what was abandoned lets the next
    // test fail with the real cause instead of cascading through ResetApplicationState.
    private static readonly ConcurrentBag<Task> s_abandoned = [];
    private static bool s_gaveUp;

    internal static async Task RunAsync(Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        await WaitForEarlierWorkAsync().ConfigureAwait(false);

        // Task.Run also places synchronous construction/teardown work inside the
        // whole-test deadline, before the async body reaches its first await.
        var run = Task.Run(body);
        try
        {
            await run.WaitAsync(s_testTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Abandon(run);
            throw;
        }
    }

    internal static async Task<T> WaitAsync<T>(Task<T> task)
    {
        try
        {
            return await task.WaitAsync(s_innerTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Abandon(task);
            throw;
        }
    }

    internal static async Task WaitAsync(Task task)
    {
        try
        {
            await task.WaitAsync(s_innerTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Abandon(task);
            throw;
        }
    }

    /// <summary>Makes the next test wait for <paramref name="task" />, which this test leaves running.</summary>
    // ReSharper disable once MemberCanBePrivate.Global -- the fixture calls it; the UI tests link this file without it.
    internal static void Abandon(Task task)
    {
        // A signal that never came is no work and may never complete, so it must not count as running.
        // The fixture reports the dictation behind it, if that still runs.
        // Only a TaskCompletionSource's task is a plain Task or Task<T> that waits for its activation.
        var type = task.GetType();
        if (task.Status == TaskStatus.WaitingForActivation
            && (type == typeof(Task) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))))
        {
            return;
        }

        // Recording an already-finished task costs nothing, because the guard counts only
        // work that is still live. That is what keeps an inner timeout surfacing through
        // an outer wait — where the body has already unwound — from poisoning the run.
        s_abandoned.Add(task);
        _ = task.ContinueWith(
            static abandoned => _ = abandoned.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted
                | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private static async Task WaitForEarlierWorkAsync()
    {
        var waited = Stopwatch.StartNew();
        int live;
        while (true)
        {
            var known = s_abandoned.ToArray();
            live = known.Count(static task => !task.IsCompleted);
            // An abandoned test can still report its dictation just before it ends itself.
            if (live == 0 && s_abandoned.Count > known.Length)
                continue;
            if (live == 0 || s_gaveUp || waited.Elapsed >= s_testTimeout)
                break;

            await Task.Delay(20).ConfigureAwait(false);
        }

        // Waited for only once, so work that never ends doesn't cost every later test the whole limit.
        s_gaveUp = live > 0;
        if (live == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"{live} operation(s) abandoned at an earlier integration-test deadline are "
            + "still running and still own sockets and XDG state in this process. Failures "
            + "from here are cascades — diagnose the first timeout."
        );
    }
}
