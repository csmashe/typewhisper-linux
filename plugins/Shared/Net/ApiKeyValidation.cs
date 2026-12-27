using System.Net;
using System.Net.Sockets;
using TypeWhisper.PluginSDK;

// File-linked so older hosts need no new SDK types.
// ReSharper disable once CheckNamespace
namespace TypeWhisper.Plugins.Shared.Net;

internal static class ApiKeyValidation
{
    // True means accepted, false means rejected, null means the provider
    // could not confirm either. Never surface an exception or response body.
    internal static async Task<bool?> CheckAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken ct,
        Func<HttpStatusCode, bool>? alsoAccepted = null)
    {
        using var response = await TrySendAsync(client, request, ct);
        return Classify(response, alsoAccepted);
    }

    internal static bool? Classify(HttpResponseMessage? response, Func<HttpStatusCode, bool>? alsoAccepted = null)
    {
        if (response is null)
            return null;
        if (response.IsSuccessStatusCode || alsoAccepted?.Invoke(response.StatusCode) == true)
            return true;
        return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? false : null;
    }

    internal static PluginSettingsValidationResult Failure(IPluginLocalization? loc, bool? valid) =>
        new(false, loc.L(valid == false ? "Settings.ApiKeyInvalid" : "Settings.ApiKeyUnavailable"));

    // xAI inspects the body of a 403 response to distinguish account restrictions.
    internal static async Task<HttpResponseMessage?> TrySendAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var response = await client.SendAsync(request, ct);
            if (!ct.IsCancellationRequested)
                return response;

            response.Dispose();
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or TimeoutException or IOException or SocketException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
