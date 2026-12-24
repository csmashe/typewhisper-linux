using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Moq;
using TypeWhisper.Plugin.OpenAiCompatible;
using TypeWhisper.Plugin.Reson8;
using TypeWhisper.PluginSDK;
using TypeWhisper.ProcessTestChild;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class LoopbackWebSocketProxyTests
{
    private const string ApiKey = "made-up-key";
    private const string RangeNoProxy = "localhost,127.0.0.0/8,::1";

    [Theory]
    [InlineData("openai-compatible", "127.0.0.1", "http_proxy", null)]
    [InlineData("openai-compatible", "127.0.0.1", "http_proxy", RangeNoProxy)]
    [InlineData("openai-compatible", "localhost", "all_proxy", null)]
    [InlineData("openai-compatible", "[::1]", "http_proxy", null)]
    [InlineData("reson8", "127.0.0.1", "http_proxy", null)]
    public async Task ServerOnThisComputer_IsReachedDirectly(string plugin, string host, string variable, string? noProxy)
    {
        var (reached, request) = await ConnectAsync(plugin, $"http://{host}", variable, noProxy);

        Assert.Equal("server", reached);
        Assert.StartsWith("GET /", request);
        Assert.Contains(ApiKey, request);
    }

    // 192.0.2.1 is reserved for documentation, so nothing answers there without the proxy.
    [Theory]
    [InlineData("openai-compatible", "http")]
    [InlineData("reson8", "https")]
    public async Task ServerOnAnotherComputer_StillUsesTheProxy(string plugin, string scheme)
    {
        var (reached, request) = await ConnectAsync(plugin, $"{scheme}://192.0.2.1", $"{scheme}_proxy", null);

        Assert.Equal("proxy", reached);
        Assert.StartsWith("CONNECT 192.0.2.1:", request);
    }

    /// <summary>Connects in a child process and returns which listener it reached first, with the request it sent.</summary>
    private static async Task<(string Reached, string Request)> ConnectAsync(
        string plugin, string origin, string variable, string? noProxy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var server = new TcpListener(origin.EndsWith("[::1]", StringComparison.Ordinal) ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        proxy.Start();

        var startInfo = new ProcessStartInfo("dotnet")
        {
            ArgumentList =
            {
                typeof(ProcessTestChildMarker).Assembly.Location,
                "invoke",
                typeof(LoopbackWebSocketProxyTests).Assembly.Location,
                typeof(LoopbackWebSocketProxyTests).FullName!,
                nameof(OpenConnectionAsync),
                plugin,
                $"{origin}:{((IPEndPoint)server.LocalEndpoint).Port}",
            },
        };
        foreach (var name in startInfo.Environment.Keys.Where(k => k.EndsWith("_proxy", StringComparison.OrdinalIgnoreCase)).ToList())
            startInfo.Environment.Remove(name);
        startInfo.Environment[variable] = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}";
        if (noProxy is not null)
            startInfo.Environment["no_proxy"] = noProxy;

        using var child = Process.Start(startInfo)!;
        try
        {
            var toServer = server.AcceptTcpClientAsync(timeout.Token).AsTask();
            var toProxy = proxy.AcceptTcpClientAsync(timeout.Token).AsTask();
            var first = await Task.WhenAny(toServer, toProxy);
            using var client = await first;
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
            var request = new StringBuilder();
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
                request.AppendLine(line);
            return (first == toServer ? "server" : "proxy", request.ToString());
        }
        finally
        {
            child.Kill();
        }
    }

    private static async Task OpenConnectionAsync(string plugin, string baseUrl)
    {
        if (plugin == "reson8")
        {
            await Reson8StreamingSession.ConnectAsync(
                ApiKey, baseUrl, Reson8Plugin.DefaultAuthHeader, null, null, [], null, CancellationToken.None);
            return;
        }

        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.GetSetting<string>("baseUrl")).Returns(baseUrl);
        host.Setup(h => h.GetSetting<string>("selectedModel")).Returns("gpt-live-transcribe");
        host.Setup(h => h.LoadSecretAsync("api-key")).ReturnsAsync(ApiKey);
        using var sut = new OpenAiCompatiblePlugin();
        await sut.ActivateAsync(host.Object);
        await sut.StartStreamingAsync(null, CancellationToken.None);
    }
}
