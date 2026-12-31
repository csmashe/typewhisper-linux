using TypeWhisper.PluginSDK;

// File-linked so older hosts need no new SDK types.
// ReSharper disable once CheckNamespace
namespace TypeWhisper.Plugins.Shared.Net;

/// <summary>
///     Requests that fail on a redirect instead of following it. .NET drops only the Authorization header
///     on the way to another host, so a key in any other header, the audio or the text would go along.
/// </summary>
internal static class NoRedirectHttp
{
    internal static HttpClient CreateClient(TimeSpan timeout) => new(CreateHandler()) { Timeout = timeout };

    internal static HttpMessageHandler CreateHandler() =>
        new RefusingHandler(new HttpClientHandler { AllowAutoRedirect = false });

    /// <summary>For opening live connections, each on a connection of its own like <c>ClientWebSocket</c> does by default.</summary>
    internal static HttpMessageInvoker CreateHandshakeInvoker() =>
        new(new RefusingHandler(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.Zero,
        }));

    private sealed class RefusingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is < 300 or > 399)
                return response;

            response.Dispose();
            // Not an HttpRequestException: that counts as a network failure and is retried.
            throw new PluginRequestException(
                "The service sent the request to another address. TypeWhisper stopped to protect the API key.",
                PluginRequestFailureKind.Configuration,
                status);
        }
    }
}
