using System.Net;
using System.Net.Sockets;
using System.Text;
using TypeWhisper.Plugin.Reson8;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public partial class Reson8PluginTests
{
    [Theory]
    [InlineData("https://reson8.example.test", true)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://127.0.0.1:8080", true)]
    [InlineData("http://[::1]:8080", true)]
    [InlineData("wss://reson8.example.test", true)]
    [InlineData("ws://localhost:8080", true)]
    [InlineData("http://192.168.1.20:8080", false)]
    [InlineData("http://reson8.lan", false)]
    [InlineData("ws://reson8.lan", false)]
    public void ApiKey_TravelsOnlyOverTlsOrToThisComputer(string url, bool secure) =>
        Assert.Equal(secure, Reson8Plugin.IsSecureServer(new Uri(url)));

    [Fact]
    public async Task HttpServerOnAnotherComputer_IsReportedAndNeverReceivesTheKey()
    {
        var requests = 0;
        using var httpClient = new HttpClient(new CapturingHandler((_, _) =>
        {
            requests++;
            return JsonResponse("""{ "text": "leaked" }""");
        }));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "reson-key" } };
        host.SetSetting("customBaseURL", "http://192.168.1.20:8080");
        var sut = new Reson8Plugin(httpClient);
        await sut.ActivateAsync(host);

        var validation = await sut.ValidateAsync();
        var transcribe = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync(BuildPcm16Wav([0x01, 0x00]), "en", false, null, CancellationToken.None));
        var stream = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.StartStreamingAsync("en", CancellationToken.None));

        Assert.False(validation!.IsSuccess);
        Assert.Equal("Settings.InsecureBaseUrl", validation.Message);
        Assert.Equal(PluginRequestFailureKind.Configuration, transcribe.FailureKind);
        Assert.Equal("Settings.InsecureBaseUrl", transcribe.Message);
        Assert.Equal(PluginRequestFailureKind.Configuration, stream.FailureKind);
        Assert.Equal(0, requests);
        Assert.Equal("http://192.168.1.20:8080", sut.CustomBaseUrl);
    }

    [Fact]
    public void AuthHeader_RefusesAnInsecureRequestBeforeAddingTheKey()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://192.168.1.20:8080/v1/model");

        var error = Assert.Throws<PluginRequestException>(() =>
            Reson8Plugin.AddAuthHeader(request, "reson-key", "Authorization"));

        Assert.Equal(PluginRequestFailureKind.Configuration, error.FailureKind);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task HttpServerOnThisComputer_StillReceivesTheKey()
    {
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local -- asserting on the outgoing request is the point of this test.
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
        {
            Assert.Equal("http://localhost:8080/v1/speech-to-text/prerecorded", request.RequestUri?.GetLeftPart(UriPartial.Path));
            Assert.Equal("ApiKey reson-key", request.Headers.Authorization?.ToString());
            return JsonResponse("""{ "text": "local" }""");
        }));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "reson-key" } };
        host.SetSetting("customBaseURL", "http://localhost:8080");
        var sut = new Reson8Plugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync(BuildPcm16Wav([0x01, 0x00]), "en", false, null, CancellationToken.None);

        Assert.Equal("local", result.Text);
    }

    [Fact]
    public async Task StreamingHandshake_DoesNotFollowARedirectWithTheKey()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var elsewhere = new TcpListener(IPAddress.Loopback, 0);
        var local = new TcpListener(IPAddress.Loopback, 0);
        elsewhere.Start();
        local.Start();
        try
        {
            var elsewherePort = ((IPEndPoint)elsewhere.LocalEndpoint).Port;
            // ReSharper disable AccessToDisposedClosure -- the server task is awaited before timeout is disposed.
            var redirect = Task.Run(async () =>
            {
                using var client = await local.AcceptTcpClientAsync(timeout.Token);
                var stream = client.GetStream();
                _ = await stream.ReadAtLeastAsync(new byte[4096], 1, cancellationToken: timeout.Token);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 302 Found\r\nLocation: ws://127.0.0.1:{elsewherePort}/stream\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                    timeout.Token);
            }, timeout.Token);
            // ReSharper restore AccessToDisposedClosure
            // Not tied to the deadline, so only a followed redirect completes it; Stop ends it.
            // ReSharper disable once MethodSupportsCancellation
            var followed = elsewhere.AcceptTcpClientAsync();

            await Assert.ThrowsAnyAsync<Exception>(() => Reson8StreamingSession.ConnectAsync(
                "reson-key", $"http://localhost:{((IPEndPoint)local.LocalEndpoint).Port}", "X-Reson8-Key",
                null, "en", [], null, timeout.Token));
            await redirect;

            Assert.NotSame(followed, await Task.WhenAny(followed, Task.Delay(300, timeout.Token)));
        }
        finally
        {
            local.Stop();
            elsewhere.Stop();
        }
    }
}
