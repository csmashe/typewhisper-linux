using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace TypeWhisper.PluginSDK.Helpers;

/// <summary>A single dispatched server-sent event.</summary>
public readonly record struct SseEvent(
    string Data,
    string EventType,
    string LastEventId);

/// <summary>The result of applying a provider's stream policy to an SSE event.</summary>
public readonly record struct SsePolicyDecision<TDelta>(
    bool HasDelta = false,
    TDelta? Delta = default,
    bool AcceptTerminal = false,
    bool EndStream = false,
    Exception? Error = null);

/// <summary>Provider-specific interpretation of framed SSE events.</summary>
public interface ISseEventPolicy<TDelta>
{
    string StreamName { get; }
    string ExpectedTerminal { get; }

    SsePolicyDecision<TDelta> Evaluate(SseEvent sseEvent);
}

/// <summary>Raised when an SSE stream ends without its provider's accepted terminal.</summary>
public sealed class IncompleteSseStreamException : InvalidOperationException
{
    public IncompleteSseStreamException(string streamName, string expectedTerminal)
        : base($"Incomplete {streamName}: expected {expectedTerminal} before the stream ended.")
    {
        StreamName = streamName;
        ExpectedTerminal = expectedTerminal;
    }

    public string StreamName { get; }
    public string ExpectedTerminal { get; }
}

/// <summary>WHATWG-compatible SSE framing plus provider-policy validation.</summary>
public static class SseEventDecoder
{
    public static IAsyncEnumerable<SseEvent> DecodeAsync(
        TextReader reader,
        CancellationToken cancellationToken = default) => DecodeAsync(reader, null, cancellationToken);

    private static async IAsyncEnumerable<SseEvent> DecodeAsync(
        TextReader reader,
        SseSilenceTimer? silence,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var data = new StringBuilder();
        var eventType = "";
        var lastEventId = "";

        while (true)
        {
            // Awaited directly rather than through ReadBodyWithErrorHandlingAsync: this runs once
            // per SSE line, and the callback form would allocate a closure and a Task per line.
            string? line;
            try
            {
                line = silence is null
                    ? await reader.ReadLineAsync(cancellationToken)
                    : await silence.ReadLineAsync(reader);
            }
            catch (Exception ex) when (silence is { Expired: true }
                && ex is OperationCanceledException or IOException or HttpRequestException or SocketException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!silence.AnswerComplete)
                {
                    // Not transient: another request could stay silent as long and be billed again.
                    throw new PluginRequestException(
                        OpenAiApiHelper.BodyTimeoutMessage, PluginRequestFailureKind.Timeout,
                        isTransient: false, innerException: ex);
                }

                // Only the connection stayed open: treat it as the end of the stream.
                line = null;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException)
            {
                throw OpenAiApiHelper.MapBodyReadFailure(ex, cancellationToken);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw OpenAiApiHelper.MapBodyReadFailure(ex, cancellationToken);
            }

            // The read may have succeeded while the caller cancelled.
            if (silence is not null)
                cancellationToken.ThrowIfCancellationRequested();

            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (data.Length == 0)
                {
                    // Per WHATWG dispatch, a blank line always resets the pending event
                    // type - an event-only block must not label the next event.
                    eventType = "";
                    continue;
                }

                data.Length--;
                yield return new SseEvent(
                    data.ToString(),
                    eventType.Length == 0 ? "message" : eventType,
                    lastEventId);
                data.Clear();
                eventType = "";
                continue;
            }

            if (line[0] == ':')
                continue;

            var colonIndex = line.IndexOf(':');
            var field = colonIndex < 0 ? line : line[..colonIndex];
            var value = colonIndex < 0 ? "" : line[(colonIndex + 1)..];
            if (value.StartsWith(' '))
                value = value[1..];

            switch (field)
            {
                case "data":
                    data.Append(value);
                    data.Append('\n');
                    break;
                case "event":
                    eventType = value;
                    break;
                case "id" when !value.Contains('\0'):
                    lastEventId = value;
                    break;
            }
        }
    }

    /// <summary>Reads a provider's stream, failing with a timeout once the service goes silent.</summary>
    public static IAsyncEnumerable<TDelta> ReadValidatedAsync<TDelta>(
        TextReader reader,
        ISseEventPolicy<TDelta> policy,
        CancellationToken cancellationToken = default) =>
        ReadValidatedAsync(reader, policy, true, null, cancellationToken);

    // limitSilence is false when the caller limits the whole request itself. sawText tells whether
    // visible text arrived; without it, any delta counts.
    internal static async IAsyncEnumerable<TDelta> ReadValidatedAsync<TDelta>(
        TextReader reader,
        ISseEventPolicy<TDelta> policy,
        bool limitSilence,
        Func<bool>? sawText,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var acceptedTerminal = false;
        var sawDelta = false;
        var limits = SseSilenceLimits.Current;
        using var silence = limitSilence
            ? new SseSilenceTimer(limits.Clock, limits.BeforeFirstText, cancellationToken)
            : null;

        await foreach (var sseEvent in DecodeAsync(reader, silence, cancellationToken))
        {
            // A policy may reject a keep-alive's payload.
            if (silence is not null && sseEvent.EventType == "ping")
                continue;

            var decision = policy.Evaluate(sseEvent);
            if (decision.Error is not null)
                throw decision.Error;

            acceptedTerminal |= decision.AcceptTerminal;
            sawDelta |= decision.HasDelta;

            if (decision.HasDelta)
                yield return decision.Delta!;

            silence?.AnswerComplete = acceptedTerminal;
            silence?.Restart(acceptedTerminal ? limits.AfterFinalEvent
                : sawText?.Invoke() ?? sawDelta ? limits.BetweenEvents : limits.BeforeFirstText);

            if (!decision.EndStream)
                continue;

            if (!acceptedTerminal)
            {
                throw new IncompleteSseStreamException(
                    policy.StreamName,
                    policy.ExpectedTerminal);
            }

            yield break;
        }

        if (!acceptedTerminal)
        {
            throw new IncompleteSseStreamException(
                policy.StreamName,
                policy.ExpectedTerminal);
        }
    }
}
