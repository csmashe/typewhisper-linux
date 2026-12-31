using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.AssemblyAi;
using TypeWhisper.Plugin.Cerebras;
using TypeWhisper.Plugin.Claude;
using TypeWhisper.Plugin.Cohere;
using TypeWhisper.Plugin.Deepgram;
using TypeWhisper.Plugin.ElevenLabs;
using TypeWhisper.Plugin.Fireworks;
using TypeWhisper.Plugin.FishAudio;
using TypeWhisper.Plugin.Gemini;
using TypeWhisper.Plugin.Gladia;
using TypeWhisper.Plugin.GoogleCloudStt;
using TypeWhisper.Plugin.Groq;
using TypeWhisper.Plugin.Meta;
using TypeWhisper.Plugin.MicrosoftAi;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.Plugin.OpenAiCompatible;
using TypeWhisper.Plugin.OpenAiVectorMemory;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.Plugin.SmallestAi;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.Plugin.Speechmatics;
using TypeWhisper.Plugin.Voxtral;
using TypeWhisper.Plugin.Xai;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.WebSockets;
using TypeWhisper.ProcessTestChild;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     Every provider host answers with a redirect to another host. The plugins are built with their public
///     constructors, so this covers the real clients. One child process runs all calls, because its proxy and
///     trusted certificates are process-wide.
/// </summary>
public sealed class RedirectTests(RedirectTests.Fixture fixture) : IClassFixture<RedirectTests.Fixture>
{
    private const string Elsewhere = "elsewhere.test";
    private const string Message =
        "The service sent the request to another address. TypeWhisper stopped to protect the API key.";

    [Theory]
    [InlineData("AssemblyAi", "check", "transcribe", "live")]
    [InlineData("Cerebras", "check", "text")]
    [InlineData("Claude", "check", "text")]
    [InlineData("Cohere", "check", "transcribe", "text")]
    [InlineData("Deepgram", "check", "transcribe", "live")]
    [InlineData("ElevenLabs", "check", "transcribe", "live")]
    [InlineData("Fireworks", "check", "text")]
    [InlineData("FishAudio", "live")]
    [InlineData("Gemini", "check", "transcribe", "live", "text")]
    [InlineData("Gladia", "transcribe", "live")]
    [InlineData("GoogleCloudStt", "transcribe")]
    [InlineData("Groq", "check", "transcribe", "text")]
    [InlineData("Meta", "check", "transcribe", "live", "text")]
    [InlineData("MicrosoftAi", "check", "transcribe")]
    [InlineData("OpenAi", "check", "transcribe", "live", "text", "speak")]
    [InlineData("OpenAiLogin", "check")]
    [InlineData("Azure", "check", "transcribe", "text")]
    [InlineData("AzureLive", "live")]
    [InlineData("OpenAiVectorMemory", "memory")]
    [InlineData("OpenRouter", "check", "transcribe", "text")]
    [InlineData("SmallestAi", "check", "transcribe", "live")]
    [InlineData("Soniox", "check", "transcribe", "live")]
    [InlineData("Speechmatics", "transcribe", "live")]
    [InlineData("Voxtral", "check", "transcribe", "text")]
    [InlineData("Xai", "check", "transcribe", "live", "text")]
    public async Task Redirect_IsNotFollowedAndNotRetried(string plugin, params string[] operations)
    {
        var results = await fixture.ResultsAsync();

        foreach (var status in (int[])[302, 307])
        foreach (var operation in operations)
        {
            var result = results[$"{plugin} {operation} {status}"];
            var name = $"{plugin} {operation} {status}: {result.Outcome}";
            Assert.True(result.Elsewhere == 0, name);
            var expected = (plugin, operation) switch
            {
                // Falls back from the Sync API to the async one, which has another address.
                ("AssemblyAi", "transcribe") => 2,
                // Looks for the key in every region.
                ("Soniox", "check") => 4,
                _ => 1,
            };
            Assert.True(result.First == expected, $"{name} ({result.First} requests)");
            Assert.DoesNotContain(Elsewhere, result.Outcome);
            if (operation == "check")
            {
                Assert.StartsWith("failed: ", result.Outcome);
                Assert.DoesNotContain("invalid", result.Outcome, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("rejected", result.Outcome, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.Equal($"{nameof(PluginRequestException)}: {(plugin == "MicrosoftAi" ? "Error.Redirected" : Message)}", result.Outcome);
            }
        }
    }

    [Fact]
    public async Task AzureCheck_NamesTheRedirectStatus() =>
        Assert.Equal("failed: Settings.CatalogHttpError", (await fixture.ResultsAsync())["Azure check 307"].Outcome);

    [Fact]
    public async Task OpenAiCompatibleServerWithoutKey_StillFollowsRedirects()
    {
        var results = await fixture.ResultsAsync();

        foreach (var operation in (string[])["check", "transcribe", "text"])
        foreach (var status in (int[])[302, 307])
            Assert.NotEqual(0, results[$"Custom {operation} {status}"].Elsewhere);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    public async Task LocalWebSocketRedirect_IsNotFollowed(int status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var elsewhere = new TcpListener(IPAddress.Loopback, 0);
        using var local = new TcpListener(IPAddress.Loopback, 0);
        elsewhere.Start();
        local.Start();
        var redirect = RedirectOnceAsync();
        await using var transport = ClientWebSocketTransportFactory.Instance.Create();

        var error = await Assert.ThrowsAsync<PluginRequestException>(() => transport.ConnectAsync(
            new WebSocketConnectionOptions(
                new Uri($"ws://127.0.0.1:{((IPEndPoint)local.LocalEndpoint).Port}/live"),
                new Dictionary<string, string> { ["x-key"] = "made-up-key" }),
            timeout.Token).AsTask());
        await redirect;

        Assert.Equal(Message, error.Message);
        Assert.Equal(status, error.HttpStatusCode);
        Assert.False(error.IsTransient);
        Assert.False(elsewhere.Pending());

        async Task RedirectOnceAsync()
        {
            using var client = await local.AcceptTcpClientAsync(timeout.Token);
            var stream = client.GetStream();
            _ = await stream.ReadAtLeastAsync(new byte[4096], 1, cancellationToken: timeout.Token);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} Redirect\r\nLocation: ws://127.0.0.1:{((IPEndPoint)elsewhere.LocalEndpoint).Port}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                timeout.Token);
        }
    }

    [Fact]
    public async Task RefusedWebSocket_LeavesNoConnectionForTheNextSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        // Kept open but silent after one answer, like a connection lost in a network change.
        using var first = await RefuseAsync();
        using var second = await RefuseAsync();

        async Task<TcpClient> RefuseAsync()
        {
            await using var transport = ClientWebSocketTransportFactory.Instance.Create();
            var connecting = Assert.ThrowsAsync<WebSocketException>(() => transport.ConnectAsync(
                new WebSocketConnectionOptions(new Uri($"ws://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/live")),
                timeout.Token).AsTask());
            var client = await server.AcceptTcpClientAsync(timeout.Token);
            var stream = client.GetStream();
            _ = await stream.ReadAtLeastAsync(new byte[4096], 1, cancellationToken: timeout.Token);
            await stream.WriteAsync("HTTP/1.1 429 Too Many Requests\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token);
            await connecting;
            return client;
        }
    }

    public sealed record Result(int First, int Elsewhere, string Outcome);

    public sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tw-redirect-");
        private readonly Lazy<Task<Dictionary<string, Result>>> _results;

        public Fixture() => _results = new Lazy<Task<Dictionary<string, Result>>>(RunAsync);

        public Task<Dictionary<string, Result>> ResultsAsync() => _results.Value;

        public void Dispose() => _directory.Delete(true);

        private async Task<Dictionary<string, Result>> RunAsync()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=TypeWhisper redirect test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var caFile = Path.Combine(_directory.FullName, "ca.pem");
            var output = Path.Combine(_directory.FullName, "results.json");
            await File.WriteAllTextAsync(caFile, ca.ExportCertificatePem() + "\n" + rsa.ExportPkcs8PrivateKeyPem());

            var startInfo = new ProcessStartInfo("dotnet")
            {
                RedirectStandardError = true,
                ArgumentList =
                {
                    typeof(ProcessTestChildMarker).Assembly.Location,
                    "invoke",
                    typeof(RedirectTests).Assembly.Location,
                    typeof(RedirectTests).FullName!,
                    nameof(CallPluginsAsync),
                    caFile,
                    output,
                },
            };
            startInfo.Environment.Clear();
            foreach (var name in (string[])["PATH", "HOME", "TMPDIR", "DOTNET_ROOT"])
            {
                if (Environment.GetEnvironmentVariable(name) is { } value)
                    startInfo.Environment[name] = value;
            }
            startInfo.Environment["SSL_CERT_FILE"] = caFile;
            startInfo.Environment["SSL_CERT_DIR"] = _directory.FullName;

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            using var child = Process.Start(startInfo)!;
            try
            {
                var error = await child.StandardError.ReadToEndAsync(timeout.Token);
                await child.WaitForExitAsync(timeout.Token);
                Assert.True(child.ExitCode == 0, error);
            }
            finally
            {
                child.Kill(true);
            }

            return JsonSerializer.Deserialize<Dictionary<string, Result>>(await File.ReadAllTextAsync(output))!;
        }
    }

    private static async Task CallPluginsAsync(string caFile, string output)
    {
        AppContext.SetSwitch("TypeWhisper.Plugins.DisableAutomaticModelRefresh", true);
        var results = new ConcurrentDictionary<string, Result>();
        using var proxy = new RedirectingProxy(await File.ReadAllTextAsync(caFile));
        HttpClient.DefaultProxy = new WebProxy(proxy.Address);
        foreach (var status in (int[])[302, 307])
        {
            proxy.Status = status;
            foreach (var (name, create) in Plugins)
            {
                using var plugin = create();
                var host = new RefreshTestHost();
                if (name != "Custom")
                {
                    host.Secrets["api-key"] = host.Secrets["apiKey"] =
                        name == "Claude" ? "sk-ant-made-up-key" : "made-up-key";
                }
                // Groq ignores the switch above and loads a list without a recent date when it is activated.
                host.SetSetting("fetchedLlmModelsAtUtc", DateTimeOffset.UtcNow);
                foreach (var (key, value) in Settings.GetValueOrDefault(name, []))
                    host.SetSetting(key, value);
                if (name == "OpenAiLogin")
                {
                    host.Secrets["oauth-access-token"] = "made-up-access";
                    host.Secrets["oauth-refresh-token"] = "made-up-refresh";
                    host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddDays(-1));
                }

                await plugin.ActivateAsync(host);
                foreach (var (operation, call) in Operations(plugin))
                {
                    proxy.Reset();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var outcome = "succeeded";
                    try
                    {
                        outcome = await call(timeout.Token) ?? outcome;
                    }
                    catch (Exception ex)
                    {
                        outcome = $"{ex.GetType().Name}: {ex.Message}";
                    }

                    results[$"{name} {operation} {status}"] = new Result(proxy.First, proxy.Elsewhere, outcome);
                }
            }
        }

        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(results));
    }

    private static readonly (string Name, Func<ITypeWhisperPlugin> Create)[] Plugins =
    [
        ("AssemblyAi", () => new AssemblyAiPlugin()),
        ("Cerebras", () => new CerebrasPlugin()),
        ("Claude", () => new ClaudePlugin()),
        ("Cohere", () => new CoherePlugin()),
        ("Deepgram", () => new DeepgramPlugin()),
        ("ElevenLabs", () => new ElevenLabsPlugin()),
        ("Fireworks", () => new FireworksPlugin()),
        ("FishAudio", () => new FishAudioPlugin()),
        ("Gemini", () => new GeminiPlugin()),
        ("Gladia", () => new GladiaPlugin()),
        ("GoogleCloudStt", () => new GoogleCloudSttPlugin()),
        ("Groq", () => new GroqPlugin()),
        ("Meta", () => new MetaPlugin()),
        ("MicrosoftAi", () => new MicrosoftAiPlugin()),
        ("OpenAi", () => new OpenAiPlugin()),
        ("OpenAiLogin", () => new OpenAiPlugin()),
        ("Azure", () => new OpenAiCompatiblePlugin()),
        ("AzureLive", () => new OpenAiCompatiblePlugin()),
        ("Custom", () => new OpenAiCompatiblePlugin()),
        ("OpenAiVectorMemory", () => new OpenAiVectorMemoryPlugin()),
        ("OpenRouter", () => new OpenRouterPlugin()),
        ("SmallestAi", () => new SmallestAiPlugin()),
        ("Soniox", () => new SonioxPlugin()),
        ("Speechmatics", () => new SpeechmaticsPlugin()),
        ("Voxtral", () => new VoxtralPlugin()),
        ("Xai", () => new XaiPlugin()),
    ];

    private static readonly Dictionary<string, Dictionary<string, string>> Settings = new()
    {
        ["MicrosoftAi"] = new() { ["endpoint"] = "https://made-up.cognitiveservices.azure.com" },
        ["OpenAiLogin"] = new()
        {
            ["authMode"] = "chatgpt", ["oauthClientId"] = "made-up-client", ["oauthGrantedScopes"] = "chatgpt.tokens.use.direct",
        },
        ["Azure"] = new()
        {
            ["baseUrl"] = "https://made-up.openai.azure.com", ["selectedModel"] = "whisper-1", ["selectedLlmModel"] = "gpt-x",
        },
        ["AzureLive"] = new()
        {
            ["baseUrl"] = "https://made-up.openai.azure.com", ["selectedModel"] = "gpt-live-transcribe",
        },
        ["Custom"] = new()
        {
            ["baseUrl"] = "http://custom.test", ["selectedModel"] = "whisper-1", ["selectedLlmModel"] = "gpt-x",
        },
    };

    private static IEnumerable<(string Name, Func<CancellationToken, Task<string?>> Call)> Operations(ITypeWhisperPlugin plugin)
    {
        if (plugin is IPluginSettingsProvider settings)
        {
            yield return ("check", async ct => await settings.ValidateAsync(ct) is { } result
                ? $"{(result.IsSuccess ? "passed" : "failed")}: {result.Message}"
                : null);
        }

        if (plugin is ITranscriptionEngineRole engine)
        {
            yield return ("transcribe", async ct =>
            {
                if (engine.SelectedModelId is null)
                    engine.SelectModel(engine.TranscriptionModels[0].Id);
                await engine.TranscribeAsync(Wav(), "en", false, null, ct);
                return null;
            });
            yield return ("live", async ct =>
            {
                foreach (var model in engine.TranscriptionModels.Where(_ => !engine.SupportsStreaming))
                    engine.SelectModel(model.Id);
                await (await engine.StartStreamingAsync("en", ct)).DisposeAsync();
                return null;
            });
        }

        if (plugin is ILlmProviderRole llm)
        {
            yield return ("text", async ct =>
            {
                await llm.ProcessAsync("system", "text", llm.SupportedModels.Select(model => model.Id).FirstOrDefault() ?? "model", ct);
                return null;
            });
        }

        if (plugin is IMemoryStoragePlugin memory)
        {
            yield return ("memory", async ct =>
            {
                await memory.StoreAsync("text", ct);
                return null;
            });
        }

        if (plugin is OpenAiPlugin)
        {
            yield return ("speak", async ct =>
            {
                await (await OpenAiRealtimeSpeech.ConnectAsync(OpenAiTtsConfiguration.RealtimeUri, "made-up-key", ct)).DisposeAsync();
                return null;
            });
        }
    }

    private static byte[] Wav()
    {
        var pcm = new byte[32000];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + pcm.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16000);
        writer.Write(32000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(pcm.Length);
        writer.Write(pcm);
        return stream.ToArray();
    }

    /// <summary>Plays every host behind a proxy: <see cref="Elsewhere" /> answers 200, all others redirect to it.</summary>
    private sealed class RedirectingProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<string, X509Certificate2> _certificates = new();
        private readonly X509Certificate2 _ca;
        private int _first;
        private int _elsewhere;

        public RedirectingProxy(string caPem)
        {
            _ca = X509Certificate2.CreateFromPem(caPem, caPem);
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Address => $"http://{_listener.LocalEndpoint}";
        public int Status { get; set; }
        public int First => Volatile.Read(ref _first);
        public int Elsewhere => Volatile.Read(ref _elsewhere);

        public void Reset()
        {
            Volatile.Write(ref _first, 0);
            Volatile.Write(ref _elsewhere, 0);
        }

        public void Dispose()
        {
            _listener.Dispose();
            _ca.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _ = HandleAsync(await _listener.AcceptTcpClientAsync());
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Dispose ends the loop.
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    Stream stream = client.GetStream();
                    var target = await ReadRequestAsync(stream);
                    if (!target.StartsWith("CONNECT ", StringComparison.Ordinal))
                    {
                        await AnswerAsync(stream, new Uri(target.Split(' ')[1]).Host);
                        return;
                    }

                    var host = target.Split(' ')[1].Split(':')[0];
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray());
                    await using var ssl = new SslStream(stream);
                    await ssl.AuthenticateAsServerAsync(_certificates.GetOrAdd(host, CreateCertificate));
                    await ReadRequestAsync(ssl);
                    await AnswerAsync(ssl, host);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The client gave up.
            }
        }

        private async Task AnswerAsync(Stream stream, string host)
        {
            var elsewhere = host == RedirectTests.Elsewhere;
            Interlocked.Increment(ref elsewhere ? ref _elsewhere : ref _first);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(elsewhere
                ? "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"
                : $"HTTP/1.1 {Status} Redirect\r\nLocation: https://{RedirectTests.Elsewhere}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        }

        /// <summary>Reads one request with its body and returns the request line.</summary>
        private static async Task<string> ReadRequestAsync(Stream stream)
        {
            using var received = new MemoryStream();
            var buffer = new byte[65536];
            while (true)
            {
                var read = await stream.ReadAsync(buffer);
                if (read == 0)
                    throw new IOException("The connection closed.");
                received.Write(buffer, 0, read);
                var text = Encoding.Latin1.GetString(received.GetBuffer(), 0, (int)received.Length);
                var headEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headEnd < 0)
                    continue;
                var head = text[..headEnd].Split("\r\n");
                var length = head.FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                var chunked = head.Any(line => line.StartsWith("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase));
                if (chunked
                    ? text.EndsWith("0\r\n\r\n", StringComparison.Ordinal)
                    : text.Length >= headEnd + 4 + (length is null ? 0 : int.Parse(length.Split(':')[1])))
                {
                    return head[0];
                }
            }
        }

        private X509Certificate2 CreateCertificate(string host)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest($"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(host);
            request.CertificateExtensions.Add(names.Build());
            using var certificate = request.Create(_ca, _ca.NotBefore, _ca.NotAfter, RandomNumberGenerator.GetBytes(8));
            return certificate.CopyWithPrivateKey(rsa);
        }
    }
}
