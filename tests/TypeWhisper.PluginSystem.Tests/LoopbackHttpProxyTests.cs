extern alias Qwen3Stt;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Moq;
using Qwen3Stt::TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.Plugin.Qwen3Stt;
using TypeWhisper.Plugin.Reson8;
using TypeWhisper.Plugin.Webhook;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.ProcessTestChild;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     .NET reads the proxy variables once per process, so every case runs in a child process with its own environment.
/// </summary>
public sealed class LoopbackHttpProxyTests
{
    private const string ApiKey = "made-up-key";
    private const string GnomeNoProxy = "localhost,127.0.0.0/8,::1";
    private const string ProxyLogin = "user:pass";
    private const string RemoteHost = "192.0.2.1";

    [Theory]
    [InlineData("reson8", "http_proxy", null)]
    [InlineData("reson8", "all_proxy", null)]
    [InlineData("reson8", "http_proxy", GnomeNoProxy)]
    [InlineData("qwen3", "http_proxy", null)]
    [InlineData("qwen3", "all_proxy", null)]
    [InlineData("qwen3", "http_proxy", GnomeNoProxy)]
    [InlineData("webhook", "http_proxy", null)]
    [InlineData("webhook", "all_proxy", null)]
    [InlineData("webhook", "http_proxy", GnomeNoProxy)]
    public async Task ServerOnThisComputer_IsReachedDirectly(string plugin, string variable, string? noProxy)
    {
        await using var proxy = new RecordingServer(IPAddress.Loopback);
        var environment = new Dictionary<string, string> { [variable] = $"http://127.0.0.1:{proxy.Port}" };
        if (noProxy is not null)
            environment["no_proxy"] = noProxy;

        foreach (var host in (string[])["127.0.0.1", "localhost", "[::1]"])
        {
            await using var server = new RecordingServer(host == "[::1]" ? IPAddress.IPv6Loopback : IPAddress.Loopback);

            var (exitCode, error) = await RunAsync(
                nameof(SendRequestsAsync), [plugin, $"http://{host}:{server.Port}"], environment);

            Assert.True(exitCode == 0, error);
            Assert.Empty(proxy.Requests);
            Assert.Contains(server.Requests, request => request.Contains(ApiKey, StringComparison.Ordinal));
        }
    }

    // 192.0.2.1 is reserved for documentation, so nothing answers there without the proxy.
    // Reson8 only talks to other computers over https, which goes through the proxy as a tunnel.
    [Theory]
    [InlineData("reson8", "https", $"CONNECT {RemoteHost}:443 ")]
    [InlineData("qwen3", "http", $"POST http://{RemoteHost}/")]
    [InlineData("webhook", "http", $"POST http://{RemoteHost}/")]
    public async Task ServerOnAnotherComputer_StillUsesTheProxyAndItsLogin(string plugin, string scheme, string expected)
    {
        await using var proxy = new RecordingServer(IPAddress.Loopback, requiresLogin: true);

        var (exitCode, error) = await RunAsync(
            nameof(SendRequestsAsync),
            [plugin, $"{scheme}://{RemoteHost}"],
            new Dictionary<string, string> { [$"{scheme}_proxy"] = $"http://{ProxyLogin}@127.0.0.1:{proxy.Port}" });

        // The test proxy refuses to open Reson8's tunnel, so only the other two get an answer.
        Assert.True(plugin == "reson8" ? exitCode != 0 : exitCode == 0, error);
        Assert.NotEmpty(proxy.Requests);
        Assert.All(proxy.Requests, request => Assert.StartsWith(expected, request));
        Assert.Contains(proxy.Requests, HasProxyLogin);
    }

    [Theory]
    [InlineData("http://user:pass@proxy.test:3128")]
    [InlineData("socks5://user:pass@proxy.test:1080")]
    public async Task Proxy_MatchesTheDefaultExceptForThisComputer(string proxy)
    {
        var (exitCode, error) = await RunAsync(
            nameof(CompareWithDefaultProxyAsync),
            [proxy],
            new Dictionary<string, string> { ["all_proxy"] = proxy, ["no_proxy"] = ".internal.test" });

        Assert.True(exitCode == 0, error);
    }

    [Fact]
    public async Task Proxy_WithoutOneConfigured_BypassesEverything()
    {
        var (exitCode, error) = await RunAsync(nameof(CheckNoProxyAsync), [], []);

        Assert.True(exitCode == 0, error);
    }

    private static bool HasProxyLogin(string request) =>
        request.Contains(
            $"Proxy-Authorization: Basic {Convert.ToBase64String(Encoding.ASCII.GetBytes(ProxyLogin))}",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Runs one of the static methods below in a child process that sees only the given proxy variables.</summary>
    private static async Task<(int ExitCode, string Error)> RunAsync(
        string method, string[] arguments, Dictionary<string, string> proxyVariables)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var startInfo = new ProcessStartInfo("dotnet") { RedirectStandardError = true };
        foreach (var argument in (string[])
                 [
                     typeof(ProcessTestChildMarker).Assembly.Location,
                     "invoke",
                     typeof(LoopbackHttpProxyTests).Assembly.Location,
                     typeof(LoopbackHttpProxyTests).FullName!,
                     method,
                     .. arguments,
                 ])
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (var name in (string[])["PATH", "HOME", "TMPDIR", "DOTNET_ROOT"])
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
                startInfo.Environment[name] = value;
        }

        foreach (var (name, value) in proxyVariables)
            startInfo.Environment[name] = value;

        using var child = Process.Start(startInfo)!;
        try
        {
            var error = await child.StandardError.ReadToEndAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
            return (child.ExitCode, error);
        }
        finally
        {
            child.Kill();
        }
    }

    private static Task SendRequestsAsync(string plugin, string origin)
    {
        AppContext.SetSwitch("TypeWhisper.Plugins.DisableAutomaticModelRefresh", true);
        return plugin switch
        {
            "reson8" => SendWithReson8Async(origin),
            "qwen3" => SendWithQwen3Async(origin),
            _ => SendWithWebhookAsync(origin),
        };
    }

    private static async Task SendWithReson8Async(string origin)
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.GetSetting<string>("customBaseURL")).Returns(origin);
        host.Setup(h => h.LoadSecretAsync("api-key")).ReturnsAsync(ApiKey);
        using var sut = new Reson8Plugin();
        await sut.ActivateAsync(host.Object);

        Assert.Equal("hello", (await sut.TranscribeAsync(SilentWav(), "en", false, null, CancellationToken.None)).Text);
        Assert.True((await sut.ValidateAsync())!.IsSuccess);
    }

    private static async Task SendWithQwen3Async(string origin)
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.GetSetting<string>("baseUrl")).Returns(origin);
        host.Setup(h => h.LoadSecretAsync("api-key")).ReturnsAsync(ApiKey);
        using var sut = new Qwen3SttPlugin();
        await sut.ActivateAsync(host.Object);

        Assert.Equal("hello", (await sut.TranscribeAsync(SilentWav(), "en", false, null, CancellationToken.None)).Text);
    }

    private static async Task SendWithWebhookAsync(string origin)
    {
        var directory = Directory.CreateTempSubdirectory("tw-webhook-proxy-");
        try
        {
            var host = new Mock<IPluginHostServices>();
            host.Setup(h => h.LoadSecretAsync("header")).ReturnsAsync(ApiKey);
            using var sut = new WebhookService(host.Object, directory.FullName);
            sut.AddWebhook(new WebhookConfig
            {
                Name = "Local",
                Url = $"{origin}/hook",
                HeaderSecretReferences = { ["X-Secret"] = "header" },
            });

            await sut.SendWebhooksAsync(new TranscriptionCompletedEvent { Text = "hello" });

            Assert.Equal(DeliveryOutcome.Delivered, Assert.Single(sut.SnapshotDeliveryLog()).Outcome);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static Task CompareWithDefaultProxyAsync(string proxy)
    {
        var sut = new LoopbackBypassProxy();
        var expected = new Uri(proxy);

        foreach (var url in (string[])["http://127.0.0.1:8000", "https://127.0.0.2", "http://localhost:8000", "http://[::1]:8000"])
        {
            Assert.True(sut.IsBypassed(new Uri(url)));
            Assert.Null(sut.GetProxy(new Uri(url)));
            Assert.False(HttpClient.DefaultProxy.IsBypassed(new Uri(url)));
        }

        foreach (var url in (string[])["http://remote.test", "https://remote.test", "http://192.168.1.20:8000"])
        {
            Assert.False(sut.IsBypassed(new Uri(url)));
            Assert.Equal(expected, sut.GetProxy(new Uri(url)));
        }

        Assert.True(sut.IsBypassed(new Uri("https://stt.internal.test")));
        Assert.NotNull(sut.Credentials);
        Assert.Same(HttpClient.DefaultProxy.Credentials, sut.Credentials);
        Assert.Equal("user", sut.Credentials.GetCredential(sut.GetProxy(new Uri("http://remote.test"))!, "Basic")!.UserName);
        return Task.CompletedTask;
    }

    private static Task CheckNoProxyAsync()
    {
        var sut = new LoopbackBypassProxy();

        foreach (var url in (string[])["http://127.0.0.1:8000", "http://remote.test", "https://remote.test"])
        {
            Assert.True(sut.IsBypassed(new Uri(url)));
            Assert.Null(sut.GetProxy(new Uri(url)));
        }

        Assert.Null(sut.Credentials);
        return Task.CompletedTask;
    }

    private static byte[] SilentWav()
    {
        const int dataLength = 3200;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataLength);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16_000);
        writer.Write(32_000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataLength);
        writer.Write(new byte[dataLength]);
        return stream.ToArray();
    }

    /// <summary>Records each request head and answers it with a transcript or an empty model list; stands in for a server or a proxy.</summary>
    private sealed class RecordingServer : IAsyncDisposable
    {
        private const string Transcript = """{"text":"hello"}""";

        private readonly TcpListener _listener;
        private readonly bool _requiresLogin;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public RecordingServer(IPAddress address, bool requiresLogin = false)
        {
            _requiresLogin = requiresLogin;
            _listener = new TcpListener(address, 0);
            _listener.Start();
            _loop = RunAsync();
        }

        public ConcurrentQueue<string> Requests { get; } = [];
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task RunAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    await AnswerAsync(client.GetStream());
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // The client went away, or the test is over.
                }
            }
        }

        private async Task AnswerAsync(NetworkStream stream)
        {
            var head = new StringBuilder();
            var next = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(next, _stop.Token) == 0)
                    return;
                head.Append((char)next[0]);
            }

            var request = head.ToString();
            Requests.Enqueue(request);
            const string lengthHeader = "\r\nContent-Length: ";
            var start = request.IndexOf(lengthHeader, StringComparison.OrdinalIgnoreCase);
            if (start >= 0)
            {
                start += lengthHeader.Length;
                var length = int.Parse(request[start..request.IndexOf('\r', start)], CultureInfo.InvariantCulture);
                await stream.ReadExactlyAsync(new byte[length], _stop.Token);
            }

            var status = _requiresLogin && !HasProxyLogin(request)
                ? "407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"test\""
                : request.StartsWith("CONNECT ", StringComparison.Ordinal) ? "502 Bad Gateway" : "200 OK";
            // Reson8 counts a key as valid only when the model list can be read.
            var body = request.StartsWith("GET ", StringComparison.Ordinal) ? "[]" : Transcript;
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"),
                _stop.Token);
        }
    }
}
