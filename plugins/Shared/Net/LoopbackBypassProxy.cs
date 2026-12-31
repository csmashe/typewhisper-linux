using System.Net;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.Plugins.Shared.Net;

/// <summary>
///     The user's proxy, except that servers on this computer are always reached directly. .NET would
///     send them through the proxy too, and it doesn't understand <c>no_proxy</c> entries such as
///     <c>127.0.0.0/8</c> and <c>::1</c>.
/// </summary>
internal sealed class LoopbackBypassProxy : IWebProxy
{
    public ICredentials? Credentials
    {
        get => HttpClient.DefaultProxy.Credentials;
        set => throw new NotSupportedException();
    }

    public Uri? GetProxy(Uri destination) =>
        LoopbackEndpoint.IsLoopback(destination) ? null : HttpClient.DefaultProxy.GetProxy(destination);

    public bool IsBypassed(Uri host) =>
        LoopbackEndpoint.IsLoopback(host) || HttpClient.DefaultProxy.IsBypassed(host);
}
