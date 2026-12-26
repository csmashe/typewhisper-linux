using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Answers a provider's list requests and records them.</summary>
internal sealed class ProviderListHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private readonly ConcurrentQueue<string> _requests = new();

    public ProviderListHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this(request => Task.FromResult(respond(request))) { }

    /// <summary>Path, query and key of every request so far.</summary>
    public string[] Requests => [.. _requests];

    /// <summary>A model list in the OpenAI format.</summary>
    public static HttpResponseMessage Models(params string[] ids) =>
        Json($$"""{"data":[{{string.Join(",", ids.Select(id => $$"""{"id":"{{id}}"}"""))}}]}""");

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static string? KeyOf(HttpRequestMessage request) => request.Headers.Authorization?.Parameter;

    // The token is ignored on purpose: a provider's answer can arrive after the refresh was cancelled.
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _requests.Enqueue($"{request.RequestUri!.PathAndQuery} {KeyOf(request)}");
        return respond(request);
    }
}
