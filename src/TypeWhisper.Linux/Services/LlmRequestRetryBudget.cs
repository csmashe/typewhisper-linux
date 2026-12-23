namespace TypeWhisper.Linux.Services;

/// <summary>Shares the retry allowance between a streaming request and its batch fallback.</summary>
public sealed class LlmRequestRetryBudget
{
    internal int RemainingAttempts { get; private set; } = 3;

    /// <summary>False when the provider answered in one piece, so a batch fallback would repeat the same request.</summary>
    internal bool RequestStreamed { get; set; } = true;

    internal void RecordAttempt() => RemainingAttempts = Math.Max(0, RemainingAttempts - 1);
}
