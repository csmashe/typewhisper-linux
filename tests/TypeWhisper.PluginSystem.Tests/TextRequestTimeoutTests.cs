using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using TypeWhisper.Plugin.Cerebras;
using TypeWhisper.Plugin.Fireworks;
using TypeWhisper.Plugin.Groq;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.Plugin.Voxtral;
using TypeWhisper.Plugin.Xai;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     Thinking models can work for minutes before a whole answer arrives. The plugins are built with their
///     public constructors; only the innermost network handler is replaced and the real limits are scaled down.
/// </summary>
public sealed class TextRequestTimeoutTests
{
    // Name, model, and the limit in seconds that covered text requests before.
    public static TheoryData<string, string, int> TextRequests => new()
    {
        { "Fireworks", "accounts/fireworks/models/gpt-oss-120b", 30 },
        { "Cerebras", "gpt-oss-120b", 100 },
        { "Groq", "openai/gpt-oss-120b", 30 },
        { "Voxtral", "magistral-medium-latest", 60 },
        { "OpenAi", "gpt-4o", 120 },
        { "OpenAi", "gpt-5.5", 120 },
        { "OpenAiLogin", "gpt-5.5", 120 },
        { "OpenRouter", "acme/thinker", 120 },
        { "Xai", "grok-4", 120 },
    };

    [Theory]
    [InlineData("Fireworks", null)]
    [InlineData("Cerebras", null)]
    [InlineData("Groq", 30)]
    [InlineData("Voxtral", 60)]
    [InlineData("OpenAi", 120)]
    [InlineData("OpenRouter", 120)]
    [InlineData("Xai", 120)]
    public void Limits(string name, int? otherRequests)
    {
        using var plugin = Create(name);

        Assert.Equal(TimeSpan.FromMinutes(5), TextClient(plugin).Timeout);
        var network = Assert.IsType<SocketsHttpHandler>(NetworkHandler(TextClient(plugin)));
        Assert.Equal(TimeSpan.FromSeconds(15), network.ConnectTimeout);
        Assert.False(network.AllowAutoRedirect);
        if (otherRequests is { } seconds)
            Assert.Equal(TimeSpan.FromSeconds(seconds), OtherClient(plugin).Timeout);
    }

    [Fact]
    public void ModelListsAndKeyChecksOfTextOnlyPlugins_KeepShorterLimits()
    {
        using var fireworks = new FireworksPlugin();
        using var cerebras = new CerebrasPlugin();

        Assert.Equal(TimeSpan.FromSeconds(60), fireworks.ModelDiscoveryDeadline);
        Assert.Equal(TimeSpan.FromSeconds(60), cerebras.ModelDiscoveryDeadline);
        Assert.Equal(TimeSpan.FromSeconds(30), fireworks.KeyCheckDeadline);
        Assert.Equal(TimeSpan.FromSeconds(30), cerebras.KeyCheckDeadline);
    }

    [Theory]
    [MemberData(nameof(TextRequests))]
    public async Task SlowWholeAnswer_ArrivesAfterTheOldLimit(string name, string model, int oldSeconds)
    {
        using var plugin = Create(name);
        var client = TextClient(plugin);
        client.Timeout /= 100;
        var server = Serve(client, async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(oldSeconds) / 100 + TimeSpan.FromMilliseconds(300), ct);
            return Json("""{"status":"completed","output_text":"full answer","choices":[{"message":{"content":"full answer"},"finish_reason":"stop"}]}""");
        });
        await plugin.ActivateAsync(Host(name));

        var answer = await ((ILlmProviderRole)plugin).ProcessAsync("system", "text", model, CancellationToken.None);

        Assert.Equal("full answer", answer);
        Assert.Single(server.Paths);
    }

    [Theory]
    [MemberData(nameof(TextRequests))]
    public async Task SilentServer_EndsWithATimeoutAndOneRequest(string name, string model, int oldSeconds)
    {
        await Task.WhenAll(CheckAsync(streamed: false), CheckAsync(streamed: true));

        async Task CheckAsync(bool streamed)
        {
            using var plugin = Create(name);
            var client = TextClient(plugin);
            client.Timeout /= 500;
            var server = Serve(client, NeverAnswerAsync);
            await plugin.ActivateAsync(Host(name));

            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<PluginRequestException>(
                () => AskAsync(plugin, model, streamed, CancellationToken.None));

            Assert.Equal(PluginRequestFailureKind.Timeout, error.FailureKind);
            Assert.Null(error.HttpStatusCode);
            Assert.True(watch.Elapsed > TimeSpan.FromSeconds(oldSeconds) / 500 + TimeSpan.FromMilliseconds(200), $"{watch.Elapsed}");
            Assert.Single(server.Paths);
        }
    }

    [Theory]
    [MemberData(nameof(TextRequests))]
    public async Task UnreachableServer_EndsLongBeforeTheAnswerLimit(string name, string model, int oldSeconds)
    {
        using var plugin = Create(name);
        var network = Assert.IsType<SocketsHttpHandler>(NetworkHandler(TextClient(plugin)));
        network.ConnectTimeout /= 100;
        network.UseProxy = false;
        var connections = 0;
        network.ConnectCallback = async (_, ct) =>
        {
            Interlocked.Increment(ref connections);
            await Task.Delay(Timeout.Infinite, ct);
            throw new UnreachableException();
        };
        await plugin.ActivateAsync(Host(name));

        var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<PluginRequestException>(
            () => AskAsync(plugin, model, streamed: false, CancellationToken.None));

        Assert.Equal(PluginRequestFailureKind.Timeout, error.FailureKind);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(oldSeconds) / 2, $"{watch.Elapsed}");
        Assert.Equal(1, connections);
    }

    [Theory]
    [MemberData(nameof(TextRequests))]
    public async Task UserCancel_StopsTheRequestAtOnce(string name, string model, int _)
    {
        foreach (var streamed in (bool[])[false, true])
        {
            using var plugin = Create(name);
            using var user = new CancellationTokenSource();
            var server = Serve(TextClient(plugin), (path, ct) =>
            {
                user.Cancel();
                return NeverAnswerAsync(path, ct);
            });
            await plugin.ActivateAsync(Host(name));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => AskAsync(plugin, model, streamed, user.Token).WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.Single(server.Paths);
        }
    }

    [Theory]
    [InlineData("Groq", "openai/gpt-oss-120b", "/openai/v1/audio/transcriptions", "/openai/v1/models")]
    [InlineData("Voxtral", "magistral-medium-latest", "/v1/audio/transcriptions", "/v1/models")]
    [InlineData("OpenAi", "gpt-4o", "/v1/audio/transcriptions", "/v1/models")]
    [InlineData("OpenAi", "gpt-5.5", "/v1/audio/transcriptions", "/v1/models")]
    [InlineData("OpenRouter", "acme/thinker", "/api/v1/audio/transcriptions", "/api/v1/auth/key", "/api/v1/models")]
    [InlineData("Xai", "grok-4", "/v1/stt", "/v1/tts", "/v1/models")]
    public async Task OnlyTextRequestsUseTheTextClient(string name, string model, params string[] otherPaths)
    {
        using var plugin = Create(name);
        var text = Serve(TextClient(plugin), (_, _) => Task.FromResult(Json(
            """{"status":"completed","output_text":"answer","choices":[{"message":{"content":"answer"},"finish_reason":"stop"}]}""")));
        var other = Serve(OtherClient(plugin), (_, _) => Task.FromResult(Json("""{"text":"spoken","data":[{"id":"some-model"}]}""")));
        await plugin.ActivateAsync(Host(name));

        await ((ILlmProviderRole)plugin).ProcessAsync("system", "text", model, CancellationToken.None);
        Assert.Single(text.Paths);
        Assert.Empty(other.Paths);

        var engine = (ITranscriptionEngineRole)plugin;
        if (engine.SelectedModelId is null)
            engine.SelectModel(engine.TranscriptionModels[0].Id);
        await engine.TranscribeAsync([1, 2, 3], "en", false, null, CancellationToken.None);
        await ((IPluginSettingsProvider)plugin).ValidateAsync();
        if (plugin is XaiPlugin xai)
            await xai.SpeakAsync(new TtsSpeakRequest("Read this", "en"), CancellationToken.None);
        Assert.Single(text.Paths);
        Assert.Superset(otherPaths.ToHashSet(), other.Paths.ToHashSet());
    }

    [Fact]
    public async Task ChatGptTokenRefresh_KeepsTheOtherClient()
    {
        using var plugin = Create("OpenAiLogin");
        var text = Serve(TextClient(plugin), NeverAnswerAsync);
        var other = Serve(OtherClient(plugin), (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)));
        var host = Host("OpenAiLogin");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddDays(-1));
        await plugin.ActivateAsync(host);

        await Assert.ThrowsAnyAsync<Exception>(
            () => AskAsync(plugin, "gpt-5.5", streamed: false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Empty(text.Paths);
        Assert.Single(other.Paths);
    }

    [Fact]
    public async Task VoxtralTextClient_StillShowsMistralsOwnMessage()
    {
        using var plugin = Create("Voxtral");
        Serve(TextClient(plugin), (_, _) => Task.FromResult(Json(
            """{"object":"error","message":"Prompt is too long","code":"3051"}""", HttpStatusCode.BadRequest)));
        await plugin.ActivateAsync(Host("Voxtral"));

        var error = await Assert.ThrowsAsync<PluginRequestException>(
            () => AskAsync(plugin, "magistral-medium-latest", streamed: false, CancellationToken.None));

        Assert.Equal("API error 400: Prompt is too long", error.Message);
    }

    [Theory]
    [InlineData("Fireworks")]
    [InlineData("Cerebras")]
    [InlineData("Groq")]
    [InlineData("Voxtral")]
    [InlineData("OpenAi")]
    [InlineData("OpenRouter")]
    [InlineData("Xai")]
    public async Task Dispose_ClosesBothClients(string name)
    {
        var plugin = Create(name);
        var clients = new[] { TextClient(plugin), OtherClient(plugin) };

        plugin.Dispose();

        foreach (var client in clients)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetAsync("http://127.0.0.1:1/"));
    }

    private static ITypeWhisperPlugin Create(string name) => name switch
    {
        "Fireworks" => new FireworksPlugin(),
        "Cerebras" => new CerebrasPlugin(),
        "Groq" => new GroqPlugin(),
        "Voxtral" => new VoxtralPlugin(),
        "OpenRouter" => new OpenRouterPlugin(),
        "Xai" => new XaiPlugin(),
        _ => new OpenAiPlugin(),
    };

    private static RefreshTestHost Host(string name)
    {
        var host = new RefreshTestHost { PcmPlayback = new RecordingPcmPlaybackService() };
        host.Secrets["api-key"] = host.Secrets["apiKey"] = "made-up-key";
        // Groq loads a list without a recent date when it is activated.
        host.SetSetting("fetchedLlmModelsAtUtc", DateTimeOffset.UtcNow);
        if (name != "OpenAiLogin")
            return host;

        host.Secrets["oauth-access-token"] = "made-up-access";
        host.Secrets["oauth-refresh-token"] = "made-up-refresh";
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddDays(1));
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthClientId", "made-up-client");
        host.SetSetting("oauthGrantedScopes", "chatgpt.tokens.use.direct");
        return host;
    }

    private static async Task AskAsync(ITypeWhisperPlugin plugin, string model, bool streamed, CancellationToken ct)
    {
        var llm = (ILlmProviderRole)plugin;
        if (!streamed)
        {
            await llm.ProcessAsync("system", "text", model, ct);
            return;
        }

        await foreach (var _ in llm.ProcessStreamingAsync("system", "text", model, ct))
        {
            // Drain the stream so the request is sent.
        }
    }

    // Plugins that only do text have one client for everything.
    private static HttpClient TextClient(object plugin) =>
        Field(plugin, "_textClient") is { } field ? (HttpClient)field.GetValue(plugin)! : OtherClient(plugin);

    private static HttpClient OtherClient(object plugin) => (HttpClient)Field(plugin, "_httpClient")!.GetValue(plugin)!;

    private static FieldInfo? Field(object plugin, string name) =>
        plugin.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

    private static DelegatingHandler LastDelegatingHandler(HttpClient client)
    {
        var handler = (DelegatingHandler)typeof(HttpMessageInvoker)
            .GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        while (handler.InnerHandler is DelegatingHandler inner)
            handler = inner;
        return handler;
    }

    private static HttpMessageHandler NetworkHandler(HttpClient client) => LastDelegatingHandler(client).InnerHandler!;

    private static Server Serve(HttpClient client, Func<string, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        var server = new Server(answer);
        LastDelegatingHandler(client).InnerHandler = server;
        return server;
    }

    private static async Task<HttpResponseMessage> NeverAnswerAsync(string path, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new UnreachableException(path);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Server(Func<string, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Enqueue(request.RequestUri!.AbsolutePath);
            return answer(request.RequestUri.AbsolutePath, cancellationToken);
        }
    }
}
