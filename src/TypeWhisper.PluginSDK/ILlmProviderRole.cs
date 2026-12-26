// Public plugin-SDK surface. The per-item `disable once` directives below mark members
// ReSharper/Qodana cannot see used from this project (they are consumed by external plugins/
// the host). Per-item, not file-level, so a genuinely-unused member added later still surfaces.
using System.Runtime.CompilerServices;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSDK;

/// <summary>
///     Non-owning role that provides LLM chat-completion capabilities (e.g. for
///     translation and course correction). The owner is responsible for this role's
///     lifetime; hosts consume only the capability surface exposed here.
/// </summary>
/// <remarks>
///     Async members use the SDK cancellation-origin contract: success uses the existing
///     return/stream terminal; caller cancellation throws <see cref="OperationCanceledException" />
///     only when the supplied token is requested; private deadlines throw <see cref="TimeoutException" />
///     (or a provider-specific subclass); every other exception, including an OCE while the
///     supplied token is live, is a dependency fault. At catch time caller cancellation wins
///     over a private timeout, which wins over a dependency fault; if both tokens are requested,
///     caller cancellation wins.
/// </remarks>
// ReSharper disable once UnusedType.Global
public interface ILlmProviderRole
{
    /// <summary>
    ///     Identifier of the owning plugin. Additional roles use their selection identity
    ///     to distinguish selectable providers while retaining the owner's plugin ID.
    /// </summary>
    string PluginId { get; }

    /// <summary>Provider name shown in the UI (e.g. "OpenAI", "Groq").</summary>
    string ProviderName { get; }

    /// <summary>Whether the provider is ready to accept requests (API key configured, etc.).</summary>
    bool IsAvailable { get; }

    /// <summary>Models supported by this provider.</summary>
    IReadOnlyList<PluginModelInfo> SupportedModels { get; }

    /// <summary>
    ///     The <see cref="SupportedModels" /> entry that a saved model ID now names, for a provider
    ///     whose list replaced aliases or retired models; null when nothing listed matches.
    /// </summary>
    // ReSharper disable once UnusedMemberInSuper.Global
    string? ResolveSavedModelId(string modelId) => null;

    /// <summary>
    ///     The model ID to send while <see cref="SupportedModels" /> lacks the saved one: the saved ID
    ///     itself when the provider accepts models it does not list, or a substitute. Unlike
    ///     <see cref="ResolveSavedModelId" />, the host keeps the saved selection, so it applies again
    ///     once the list offers it. Null reports the model as missing.
    /// </summary>
    // ReSharper disable once UnusedMemberInSuper.Global
    string? ModelForUnlistedSelection(string modelId) => null;

    /// <summary>Sends a chat completion request and returns the response text.</summary>
    Task<string> ProcessAsync(
        string systemPrompt,
        string userText,
        string model,
        CancellationToken ct
    );

    /// <summary>
    ///     Streams the response token-by-token. The default implementation wraps
    ///     <see cref="ProcessAsync" /> and yields a single chunk, so non-streaming
    ///     providers remain correct without overriding this method.
    /// </summary>
    async IAsyncEnumerable<string> ProcessStreamingAsync(
        string systemPrompt,
        string userText,
        string model,
        [EnumeratorCancellation]
        CancellationToken ct
    )
    {
        yield return await ProcessAsync(systemPrompt, userText, model, ct);
    }

    /// <summary>
    ///     Whether <see cref="ProcessStreamingAsync" /> currently streams for <paramref name="model" />.
    ///     After a failed stream the host may repeat the request through <see cref="ProcessAsync" />;
    ///     return false when both send the same request, so a failure is not sent twice.
    /// </summary>
    // ReSharper disable once UnusedMemberInSuper.Global
    bool StreamsResponse(string model) => true;
}
