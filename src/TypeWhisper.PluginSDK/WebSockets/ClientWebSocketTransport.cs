using System.Net;
using System.Net.WebSockets;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.PluginSDK.WebSockets;

public sealed class ClientWebSocketTransportFactory : IWebSocketTransportFactory
{
    public static ClientWebSocketTransportFactory Instance { get; } = new();

    private ClientWebSocketTransportFactory() { }

    public IWebSocketTransport Create() => new ClientWebSocketTransport();
}

public sealed class ClientWebSocketTransport : IWebSocketTransport
{
    // A followed redirect would take keys in custom headers, and everything sent later, to another host.
    private static readonly HttpMessageInvoker s_invoker = CreateInvoker(useProxy: true);
    private static readonly HttpMessageInvoker s_loopbackInvoker = CreateInvoker(useProxy: false);

    private readonly WebSocket _socket;
    private readonly ClientWebSocket? _clientSocket;
    private int _disposed;

    public ClientWebSocketTransport()
    {
        _clientSocket = new ClientWebSocket();
        _socket = _clientSocket;
    }

    /// <summary>
    ///     Wraps an already-open socket. The transport takes ownership: <see cref="DisposeAsync" />
    ///     disposes <paramref name="connectedSocket" />, so the caller must not dispose it too.
    /// </summary>
    public ClientWebSocketTransport(WebSocket connectedSocket)
    {
        ArgumentNullException.ThrowIfNull(connectedSocket);
        _socket = connectedSocket;
    }

    public WebSocketState State => _socket.State;

    public async ValueTask ConnectAsync(
        WebSocketConnectionOptions options,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_clientSocket is null)
        {
            if (_socket.State != WebSocketState.Open)
            {
                throw new InvalidOperationException(
                    "A connected WebSocket transport must already be open."
                );
            }

            return;
        }

        // .NET would otherwise send ws:// traffic for this computer through the user's proxy.
        var loopback = LoopbackEndpoint.IsLoopback(new UriBuilder(options.Uri) { Scheme = Uri.UriSchemeHttp }.Uri);

        if (options.Headers is not null)
        {
            foreach (var (name, value) in options.Headers)
                _clientSocket.Options.SetRequestHeader(name, value);
        }

        if (options.SubProtocols is not null)
        {
            foreach (var subProtocol in options.SubProtocols)
                _clientSocket.Options.AddSubProtocol(subProtocol);
        }

        _clientSocket.Options.CollectHttpResponseDetails = true;
        try
        {
            await _clientSocket.ConnectAsync(options.Uri, loopback ? s_loopbackInvoker : s_invoker, ct);
        }
        catch (WebSocketException ex) when (
            _clientSocket.HttpStatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest)
        {
            throw new PluginRequestException(
                "The service sent the request to another address. TypeWhisper stopped to protect the API key.",
                PluginRequestFailureKind.Configuration,
                (int)_clientSocket.HttpStatusCode,
                innerException: ex);
        }
        catch (WebSocketException ex) when (_clientSocket.HttpStatusCode >= HttpStatusCode.BadRequest)
        {
            // The original exception has the status only in its message.
            throw new WebSocketException(ex.WebSocketErrorCode, ex.Message,
                new HttpRequestException(ex.Message, ex, _clientSocket.HttpStatusCode));
        }
    }

    // Lifetime zero: a connection kept from a refused session could be dead by the next one.
    private static HttpMessageInvoker CreateInvoker(bool useProxy) =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = useProxy,
            PooledConnectionLifetime = TimeSpan.Zero,
        });

    public async ValueTask SendAsync(
        WebSocketOutboundMessage message,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _socket.SendAsync(message.Payload, message.MessageType, true, ct);
    }

    public async ValueTask<WebSocketReceiveChunk> ReceiveAsync(
        Memory<byte> buffer,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var result = await _socket.ReceiveAsync(buffer, ct);
        return new WebSocketReceiveChunk(
            result.Count,
            result.MessageType,
            result.EndOfMessage,
            result.MessageType == WebSocketMessageType.Close ? _socket.CloseStatus : null,
            result.MessageType == WebSocketMessageType.Close
                ? _socket.CloseStatusDescription
                : null
        );
    }

    public async ValueTask CloseAsync(
        WebSocketCloseStatus status,
        string? description,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _socket.CloseAsync(status, description, ct);
    }

    // Silent no-op rather than the throw the other members use: the pump aborts defensively
    // during teardown, and a disposed socket is already aborted.
    public void Abort()
    {
        if (Volatile.Read(ref _disposed) == 0)
            _socket.Abort();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _socket.Dispose();

        return ValueTask.CompletedTask;
    }
}
