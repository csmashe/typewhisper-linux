using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Integration.Tests.TestDoubles;

// Streams a scripted spoken-command response delta by delta so the orchestrator's
// streamed-insertion path runs for real. BatchCalls counts the non-streaming fallback,
// which a streamed command must not reach.
internal sealed class ScriptedLlmProvider : ILlmProviderRole
{
    private const string Id = "integration.scripted-llm";
    private const string ModelId = "scripted-llm-model";

    private readonly ConcurrentQueue<string[]> _streams = new();
    private int _batchCalls;
    private int _streamCalls;

    public string PluginId => Id;
    public string ProviderName => "Scripted integration LLM";
    public bool IsAvailable
    {
        get
        {
            OnAvailabilityRead?.Invoke();
            return field;
        }
        set;
    } = true;
    internal Action? OnAvailabilityRead { get; set; }
    public IReadOnlyList<PluginModelInfo> SupportedModels { get; } =
        [new(ModelId, "Scripted LLM model")];

    internal Action? BeforeBatchResponse { get; set; }

    internal Func<CancellationToken, Task>? BeforeDelta { get; set; }
    internal Func<Task>? BeforeBatchResult { get; set; }
    internal Func<Task>? OnStreamDisposed { get; set; }

    internal int StreamCalls => Volatile.Read(ref _streamCalls);
    internal int BatchCalls => Volatile.Read(ref _batchCalls);
    internal Exception? Failure { get; set; }
    /// <summary>When set, answers every streamed request instead of the scripted deltas.</summary>
    internal Func<CancellationToken, IAsyncEnumerable<string>>? StreamSource { get; set; }
    internal Exception? FailureAfterDeltas { get; set; }
    internal ConcurrentQueue<(string System, string User)> Prompts { get; } = new();

    internal void EnqueueStream(params string[] deltas)
    {
        _streams.Enqueue(deltas);
    }

    public async Task<string> ProcessAsync(
        string systemPrompt,
        string userText,
        string model,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        Prompts.Enqueue((systemPrompt, userText));
        Interlocked.Increment(ref _batchCalls);
        BeforeBatchResponse?.Invoke();
        if (Failure is { } failure)
            throw failure;
        if (BeforeBatchResult is { } beforeBatchResult)
            await beforeBatchResult();
        return _streams.TryDequeue(out var deltas) ? string.Concat(deltas) : string.Empty;
    }

    public async IAsyncEnumerable<string> ProcessStreamingAsync(
        string systemPrompt,
        string userText,
        string model,
        [EnumeratorCancellation]
        CancellationToken ct
    )
    {
        Prompts.Enqueue((systemPrompt, userText));
        Interlocked.Increment(ref _streamCalls);
        if (Failure is { } failure)
            throw failure;
        if (StreamSource is { } streamSource)
        {
            await foreach (var delta in streamSource(ct))
                yield return delta;
            yield break;
        }

        if (!_streams.TryDequeue(out var deltas))
        {
            throw new InvalidOperationException("No scripted LLM stream remains.");
        }

        try
        {
            foreach (var delta in deltas)
            {
                ct.ThrowIfCancellationRequested();
                // Yield so the consumer really resumes between deltas rather than draining a
                // synchronous iterator in one pass.
                await Task.Yield();
                if (BeforeDelta is { } beforeDelta)
                    await beforeDelta(ct);
                yield return delta;
            }
        }
        finally
        {
            if (OnStreamDisposed is { } onStreamDisposed)
                await onStreamDisposed();
        }
        if (FailureAfterDeltas is { } interrupted)
            throw interrupted;
    }
}

// Last resort in the provider chain is a real compositor probe that cannot resolve headlessly,
// so a test that needs a known focused app (insertion strategy, profile match) supplies it here.
internal sealed class ScriptedActiveWindowProvider : IActiveWindowProvider
{
    private volatile ActiveWindowSnapshot _snapshot;

    internal ScriptedActiveWindowProvider(string processName, string? title, string? windowId = null)
    {
        _snapshot = new ActiveWindowSnapshot(processName, title, windowId, null, Name);
    }

    internal void Focus(string processName, string? title, string? windowId)
    {
        _snapshot = new ActiveWindowSnapshot(processName, title, windowId, null, Name);
    }

    internal Action? OnQuery { get; set; }

    public string Name => "integration-scripted";

    public bool IsApplicable()
    {
        return true;
    }

    /// <summary>When set, the window is reported only once this completes.</summary>
    internal Task? Gate { get; set; }

    /// <summary>Keeps waiting for <see cref="Gate" /> after the app's time limit for one provider.</summary>
    internal bool GateOutlastsLimit { get; set; }

    public async Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        OnQuery?.Invoke();
        if (Gate is { } gate)
        {
            await gate.WaitAsync(GateOutlastsLimit ? CancellationToken.None : ct).ConfigureAwait(false);
        }

        return _snapshot;
    }
}
