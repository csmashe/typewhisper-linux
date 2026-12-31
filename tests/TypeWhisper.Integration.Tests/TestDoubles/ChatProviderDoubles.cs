using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Integration.Tests.TestDoubles;

/// <summary>Sends requests through the shared chat helper, as the bundled plugins do.</summary>
internal sealed class ChatProvider : HttpMessageHandler, ILlmProviderRole
{
    private const string Id = "integration.chat-helper";
    private const string BaseUrl = "https://example.test";
    private static readonly OpenAiChatRequestOptions s_options = new() { ProviderName = "Acme" };
    private readonly HttpClient _client;

    internal ChatProvider() => _client = new HttpClient(this, disposeHandler: false);

    public string PluginId => Id;
    public string ProviderName => "Acme";
    public bool IsAvailable => true;
    public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new("model", "Model")];

    internal ConcurrentQueue<string> Bodies { get; } = new();
    /// <summary>When set, answers every request instead of <see cref="Bodies" />.</summary>
    internal Func<HttpResponseMessage>? Respond { get; init; }
    internal bool Streams { get; init; } = true;
    internal int Requests { get; private set; }

    public bool StreamsResponse(string model) => Streams;

    public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct) =>
        OpenAiChatHelper.SendChatCompletionAsync(
            _client, BaseUrl, "key", model, systemPrompt, userText, s_options, ct);

    public async IAsyncEnumerable<string> ProcessStreamingAsync(
        string systemPrompt, string userText, string model, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!Streams)
        {
            yield return await ProcessAsync(systemPrompt, userText, model, ct);
            yield break;
        }

        await foreach (var delta in OpenAiChatHelper.SendChatCompletionStreamingAsync(
            _client, BaseUrl, "key", model, systemPrompt, userText, s_options, ct))
        {
            yield return delta;
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests++;
        if (Respond is not null)
            return Task.FromResult(Respond());
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Bodies.TryDequeue(out var body) ? body : "{}"),
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _client.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class SelectionPlatform : ITextInsertionPlatform
{
    private string? _clipboard;

    internal int Insertions { get; private set; }

    public bool IsClipboardSetAvailable => true;
    public bool IsPasteAvailable => true;
    public bool IsKdePlasma => false;
    public bool PrefersDirectTypingForUnknownTarget => true;
    public InsertionFailureReason LastFailureReason => InsertionFailureReason.None;
    public bool LastTypingDeliveredPartialText => false;

    public Task<string?> TryGetClipboardTextAsync() => Task.FromResult(_clipboard);
    public Task<bool> ClipboardHasNonTextFormatsAsync() => Task.FromResult(false);
    public Task DelayAsync(TimeSpan delay) => Task.CompletedTask;
    public string GetActiveWindowId() => "integration-window";
    public Task<bool> ActivateWindowAsync(string windowId) => Task.FromResult(true);
    public Task<bool> SendEnterAsync() => Task.FromResult(true);

    public Task<bool> SetClipboardTextAsync(string text)
    {
        _clipboard = text;
        return Task.FromResult(true);
    }

    public Task<bool> SendCopyAsync(bool useTerminalShortcut) => SetClipboardTextAsync("selected source text");
    public Task<bool> SendPasteAsync(bool useTerminalShortcut = false) => RecordInsertion();
    public Task<bool> TypeTextAsync(string text) => RecordInsertion();

    private Task<bool> RecordInsertion()
    {
        Insertions++;
        return Task.FromResult(true);
    }
}
