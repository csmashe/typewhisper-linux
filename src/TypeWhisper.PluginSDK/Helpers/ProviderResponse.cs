namespace TypeWhisper.PluginSDK.Helpers;

// Also compiled into plugins so they work with hosts shipping an older SDK.
internal static class ProviderResponse
{
    private const long MaxErrorBodyBytes = 1024 * 1024;

    private static readonly TimeSpan s_errorBodyLimit = TimeSpan.FromSeconds(5);

    /// <summary>Sends a request and buffers a successful answer. A failed one is returned with its body unread.</summary>
    internal static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        // The client's own timeout ends at the headers, so this one covers the body too.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(client.Timeout);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return response;

        try
        {
            await response.Content.LoadIntoBufferAsync(client.MaxResponseContentBufferSize, limit.Token)
                .ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Buffers the body of a failed answer, or empties it when it doesn't arrive whole in time: the
    ///     status already says what failed. A partial body could hold part of a key that redaction misses.
    /// </summary>
    internal static async Task BufferErrorBodyAsync(
        HttpResponseMessage response, CancellationToken ct, HttpClient? client = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(
            client is not null && client.Timeout != Timeout.InfiniteTimeSpan && client.Timeout < s_errorBodyLimit
                ? client.Timeout
                : s_errorBodyLimit);
        try
        {
            await response.Content.LoadIntoBufferAsync(MaxErrorBodyBytes, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            response.Content.Dispose();
            response.Content = new ByteArrayContent([]);
        }

        ct.ThrowIfCancellationRequested();
    }
}
