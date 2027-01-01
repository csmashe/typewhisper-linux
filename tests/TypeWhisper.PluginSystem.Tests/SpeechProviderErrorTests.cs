using System.Net;
using System.Net.WebSockets;
using System.Text;
using Moq;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.Deepgram;
using TypeWhisper.Plugin.ElevenLabs;
using TypeWhisper.Plugin.Gladia;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class SpeechProviderErrorTests
{
    private const string Key = "made-up-key-0123456789";
    private const string Term = "Zanzibar Protocol";
    private const string Html = "<html><body><h1>502 Bad Gateway</h1></body></html>";
    private const string NoCreditElevenLabs =
        "This ElevenLabs API key has used up its credit quota. Raise the key's limit or add credits in your ElevenLabs account.";
    private const string NoCreditGladia = "Your Gladia account has no credit left. Add credit in your Gladia account.";

    private const PluginRequestFailureKind Authentication = PluginRequestFailureKind.Authentication;
    private const PluginRequestFailureKind Permission = PluginRequestFailureKind.Permission;
    private const PluginRequestFailureKind InvalidRequest = PluginRequestFailureKind.InvalidRequest;
    private const PluginRequestFailureKind RequestTooLarge = PluginRequestFailureKind.RequestTooLarge;
    private const PluginRequestFailureKind RateLimit = PluginRequestFailureKind.RateLimit;
    private const PluginRequestFailureKind ServerError = PluginRequestFailureKind.ServerError;

    private static string Deepgram(string code, string message) =>
        $$"""{"err_code":"{{code}}","err_msg":"{{message}}","request_id":"req-1"}""";

    private static string ElevenLabs(string code, string message) =>
        $$$"""{"detail":{"type":"x","code":"{{{code}}}","message":"{{{message}}}","status":"{{{code}}}","request_id":"req-1","param":null}}""";

    private static string Gladia(int status, string message, string extra = "") =>
        $$"""{"timestamp":"2026-01-01T00:00:00.000Z","path":"/v2/x","request_id":"G-req","statusCode":{{status}},"message":"{{message}}"{{extra}}}""";

    public static TheoryData<string, int, string, PluginRequestFailureKind, string> Refusals => new()
    {
        { "Deepgram", 401, Deepgram("INVALID_AUTH", "Invalid credentials."), Authentication, "Deepgram rejected the API key." },
        { "Deepgram", 401, Deepgram("INSUFFICIENT_PERMISSIONS", "User does not have sufficient permissions."), Authentication, "Deepgram error 401: User does not have sufficient permissions." },
        { "Deepgram", 402, Deepgram("ASR_PAYMENT_REQUIRED", "Project does not have enough credits."), InvalidRequest, "Your Deepgram project has no credit left. Add credit in the Deepgram console." },
        { "Deepgram", 403, Deepgram("INSUFFICIENT_PERMISSIONS", "Project does not have access to the requested model."), Permission, "Deepgram error 403: Project does not have access to the requested model." },
        { "Deepgram", 400, Deepgram("Bad Request", "Bad Request: failed to process audio"), InvalidRequest, "Deepgram error 400: Bad Request: failed to process audio" },
        { "Deepgram", 400, """{"category":"INVALID_JSON","message":"Invalid JSON submitted.","details":"Json deserialize error","request_id":"req-1"}""", InvalidRequest, "Deepgram error 400: Invalid JSON submitted." },
        { "Deepgram", 413, Deepgram("PAYLOAD_TOO_LARGE", "Payload size exceeds limit."), RequestTooLarge, "Deepgram error 413: Payload size exceeds limit." },
        { "Deepgram", 429, Deepgram("TOO_MANY_REQUESTS", "Too many requests."), RateLimit, "Deepgram error 429: Too many requests." },
        { "Deepgram", 502, Html, ServerError, "Deepgram error 502" },
        { "Deepgram", 400, Deepgram("Bad Request", "Upstream said {nested}"), InvalidRequest, "Deepgram error 400" },

        { "ElevenLabs", 401, ElevenLabs("invalid_api_key", "Invalid API key"), Authentication, "ElevenLabs rejected the API key." },
        { "ElevenLabs", 403, ElevenLabs("invalid_api_key", "Invalid API key"), Permission, "ElevenLabs rejected the API key." },
        { "ElevenLabs", 402, ElevenLabs("insufficient_credits", "You do not have enough credits."), Permission, NoCreditElevenLabs },
        { "ElevenLabs", 400, """{"detail":{"type":"invalid_request","code":"quota_exceeded","message":"m","status":"other"}}""", Permission, NoCreditElevenLabs },
        { "ElevenLabs", 403, ElevenLabs("model_access_denied", "You do not have access to this model."), Permission, "ElevenLabs error 403: You do not have access to this model." },
        { "ElevenLabs", 400, ElevenLabs("invalid_audio", "The audio file is corrupted."), InvalidRequest, "ElevenLabs error 400: The audio file is corrupted." },
        { "ElevenLabs", 422, """{"detail":[{"type":"missing","loc":["body","model_id"],"msg":"Field required","input":"Zanzibar Protocol"},{"msg":"Bad number","input":null}]}""", InvalidRequest, "ElevenLabs error 422: Field required; Bad number" },
        { "ElevenLabs", 400, """{"detail":"Not supported"}""", InvalidRequest, "ElevenLabs error 400: Not supported" },
        { "ElevenLabs", 413, ElevenLabs("request_too_large", "The request is too large."), RequestTooLarge, "ElevenLabs error 413: The request is too large." },
        { "ElevenLabs", 429, ElevenLabs("concurrent_limit_exceeded", "Too many concurrent requests."), RateLimit, "ElevenLabs error 429: Too many concurrent requests." },
        { "ElevenLabs", 502, Html, ServerError, "ElevenLabs error 502" },
        { "ElevenLabs", 400, """{"detail":{"message":"Keyterm 'zanzibar  protocol' is not allowed"}}""", InvalidRequest, "ElevenLabs error 400: Keyterm '[redacted]' is not allowed" },

        { "Gladia", 401, Gladia(401, "gladia key not found"), Authentication, "Gladia rejected the API key." },
        { "Gladia", 402, Gladia(402, "Quota exceeded"), InvalidRequest, NoCreditGladia },
        { "Gladia", 403, Gladia(403, "API key scope denied", ",\"error_code\":\"api_key_scope_denied\""), Permission, "Gladia error 403: API key scope denied" },
        { "Gladia", 400, Gladia(400, "Invalid parameter(s)", ",\"validation_errors\":[\"languages.0 must be a valid language\",\"vocabulary.0 'Zanzibar Protocol' is too long\"]"), InvalidRequest, "Gladia error 400: Invalid parameter(s): languages.0 must be a valid language; vocabulary.0 '[redacted]' is too long" },
        { "Gladia", 413, Gladia(413, "Payload too large"), RequestTooLarge, "Gladia error 413: Payload too large" },
        { "Gladia", 429, Gladia(429, "Too many requests"), RateLimit, "Gladia error 429: Too many requests" },
        { "Gladia", 502, Html, ServerError, "Gladia error 502" },
        { "Gladia", 500, "", ServerError, "Gladia error 500" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedRecording_IsExplainedInPlainWords(
        string provider, int status, string body, PluginRequestFailureKind kind, string message)
    {
        // Gladia sees dictionary terms only when it is asked to transcribe the uploaded file.
        var ex = await FailureAsync(provider, path => provider == "Gladia" && path == "/v2/upload" ? null : (status, body));

        Assert.Equal(message, ex.Message);
        Assert.Equal(kind, ex.FailureKind);
        Assert.Equal(status, ex.HttpStatusCode);
        Assert.Equal(kind is RateLimit or ServerError, ex.IsTransient);
    }

    [Fact]
    public async Task ElevenLabsWithoutCredit_IsNotRepeatedEvenAsARateLimit()
    {
        var ex = await FailureAsync("ElevenLabs", _ => (429, ElevenLabs("quota_exceeded", "Quota exceeded.")));

        Assert.Equal(NoCreditElevenLabs, ex.Message);
        Assert.False(ex.IsTransient);
        // The host repeats every 429.
        Assert.Equal(402, ex.HttpStatusCode);
    }

    [Theory]
    [InlineData("Deepgram", "err_msg")]
    [InlineData("Gladia", "message")]
    public async Task ALongSentence_IsCutAndNeverShowsTheKey(string provider, string field)
    {
        var ex = await FailureAsync(provider, _ => (400, $$"""{"{{field}}":"Bad {{Key}} {{new string('x', 900)}}"}"""));

        Assert.StartsWith($"{provider} error 400: Bad [redacted] xxx", ex.Message);
        Assert.InRange(ex.Message.Length, 200, 300);
        Assert.EndsWith("…", ex.Message);
    }

    [Theory]
    [InlineData("Deepgram", Html)]
    [InlineData("Deepgram", "{}")]
    [InlineData("Deepgram", "[]")]
    [InlineData("Deepgram", """{"err_code":"X","err_msg":"Something failed"}""")]
    [InlineData("Deepgram", """{"results":{"channels":[]},"metadata":{"duration":1}}""")]
    [InlineData("Deepgram", """{"results":{"channels":[{"alternatives":[{"transcript":null}]}]},"metadata":{"duration":1}}""")]
    [InlineData("ElevenLabs", Html)]
    [InlineData("ElevenLabs", "{}")]
    [InlineData("ElevenLabs", "[]")]
    [InlineData("ElevenLabs", """{"detail":{"code":"internal_error","message":"Something failed"}}""")]
    [InlineData("ElevenLabs", """{"text":null}""")]
    [InlineData("Gladia", Html)]
    [InlineData("Gladia", "{}")]
    [InlineData("Gladia", "[]")]
    [InlineData("Gladia", """{"statusCode":500,"message":"Something failed"}""")]
    public async Task ASuccessfulAnswerWithoutATranscript_IsAFailure(string provider, string body)
    {
        var ex = await FailureAsync(provider, _ => (200, body));

        AssertIncomplete(provider, ex);
    }

    [Theory]
    [InlineData("400", 400, InvalidRequest, "Gladia error 400")]
    [InlineData("500", 500, ServerError, "Gladia error 500")]
    [InlineData("\"402\"", 402, Permission, NoCreditGladia)]
    [InlineData("401", 401, Authentication, "Gladia rejected the API key.")]
    [InlineData("null", null, PluginRequestFailureKind.Unknown, "Gladia error")]
    public async Task AFailedGladiaJob_IsClassifiedByItsErrorCode(
        string errorCode, int? status, PluginRequestFailureKind kind, string message)
    {
        var ex = await FailureAsync("Gladia", path => path == "/job"
            ? (200, $$"""{"id":"j","request_id":"G-req","status":"error","error_code":{{errorCode}},"result":null}""")
            : null);

        Assert.Equal(message, ex.Message);
        Assert.Equal(kind, ex.FailureKind);
        Assert.Equal(status, ex.HttpStatusCode);
    }

    [Theory]
    [InlineData("""{"id":"j","status":"paused"}""")]
    [InlineData("""{"id":"j","status":"done","result":null}""")]
    [InlineData("""{"id":"j","status":"done","result":{"transcription":{"languages":["en"]}}}""")]
    public async Task AnUnusableGladiaJob_IsIncomplete(string job)
    {
        var ex = await FailureAsync("Gladia", path => path == "/job" ? (200, job) : null);

        AssertIncomplete("Gladia", ex);
    }

    [Theory]
    [InlineData("Deepgram", """{"results":{"channels":[{"alternatives":[{"transcript":""}]}]},"metadata":{"duration":1}}""")]
    [InlineData("ElevenLabs", """{"text":"","language_code":"eng","words":[]}""")]
    [InlineData("Gladia", """{"status":"done","result":{"transcription":{"full_transcript":""}}}""")]
    public async Task Silence_IsStillAnEmptyText(string provider, string body)
    {
        using var plugin = await CreateAsync(
            provider, path => provider != "Gladia" || path == "/job" ? (200, body) : null);

        var result = await TranscribeAsync(plugin);

        Assert.Equal("", result.Text);
    }

    [Theory]
    [InlineData(400, "invalid_parameters", "could not")]
    [InlineData(403, "model_access_denied", "could not")]
    [InlineData(413, "request_too_large", "could not")]
    [InlineData(422, "invalid_parameters", "could not")]
    [InlineData(429, "rate_limited", "could not")]
    [InlineData(503, "service_unavailable", "could not")]
    [InlineData(401, "invalid_api_key", "API key is invalid.")]
    [InlineData(403, "invalid_api_key", "API key is invalid.")]
    [InlineData(401, "quota_exceeded", NoCreditElevenLabs)]
    [InlineData(402, "insufficient_credits", NoCreditElevenLabs)]
    public async Task ElevenLabsKeyCheck_CallsOnlyARejectedKeyInvalid(int status, string code, string expected)
    {
        using var plugin = await CreateAsync("ElevenLabs", _ => (status, ElevenLabs(code, "Details")));

        var result = await ((IPluginSettingsProvider)plugin).ValidateAsync();

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal(
            expected == "could not"
                ? "Could not verify the API key with ElevenLabs. Check your connection and try again later."
                : expected,
            result.Message);
    }

    [Theory]
    [InlineData(401, "{\"message\":\"gladia key not found\"}", Authentication, "Gladia rejected the API key.")]
    [InlineData(402, "{\"message\":\"Quota exceeded\"}", InvalidRequest, NoCreditGladia)]
    [InlineData(400, "{\"message\":\"Bad\",\"validation_errors\":[\"Zanzibar Protocol\"],\"request_id\":\"G\"}", InvalidRequest, "Gladia error 400: Bad: [redacted]")]
    [InlineData(502, Html, ServerError, "Gladia error 502")]
    [InlineData(200, "{}", PluginRequestFailureKind.OutputIncomplete, "Gladia returned an invalid or incomplete response.")]
    [InlineData(200, "[]", PluginRequestFailureKind.OutputIncomplete, "Gladia returned an invalid or incomplete response.")]
    [InlineData(200, "{\"url\":\"nonsense\"}", PluginRequestFailureKind.OutputIncomplete, "Gladia returned an invalid or incomplete response.")]
    public async Task GladiaLiveSetup_IsExplainedInPlainWords(
        int status, string body, PluginRequestFailureKind kind, string message)
    {
        using var plugin = await CreateAsync("Gladia", _ => (status, body));

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() =>
            ((ITranscriptionEngineRole)plugin).StartStreamingWithLanguageHintsAndPromptAsync(
                [], PluginTranscriptionPrompt.Encode(null, [Term]), CancellationToken.None));

        Assert.Equal(message, ex.Message);
        Assert.Equal(kind, ex.FailureKind);
    }

    [Theory]
    [InlineData("""{"message_type":"error","detail":{"x":1}}""", "ElevenLabs streaming provider error: The live transcription failed.")]
    [InlineData("""{"message_type":"error","error":"<html>"}""", "ElevenLabs streaming provider error: The live transcription failed.")]
    [InlineData("""{"message_type":"auth_error","error":"Bad key made-up-key-0123456789"}""", "ElevenLabs streaming provider error: Bad key [redacted]")]
    [InlineData("""{"message_type":"auth_error","error":"Bad keymade-up-key-0123456789x"}""", "ElevenLabs streaming provider error: Bad key[redacted]x")]
    [InlineData("<html>", "ElevenLabs streaming provider error: ElevenLabs sent malformed JSON.")]
    public void ElevenLabsLiveErrors_NeverShowTheRawMessage(string json, string expected) =>
        AssertFault(new ElevenLabsWebSocketAdapter(Key, "scribe_v2_realtime", null, true), json, expected);

    [Fact]
    public void AKeyWhereALongLiveErrorIsCut_IsStillRedacted()
    {
        var adapter = new ElevenLabsWebSocketAdapter(Key, "scribe_v2_realtime", null, true);
        var json = $$"""{"message_type":"error","error":"{{new string('x', 240)}} {{Key}}"}""";

        var result = adapter.HandleMessage(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json));

        Assert.NotNull(result.Fault);
        Assert.DoesNotContain(Key[..6], result.Fault.Message);
    }

    [Theory]
    [InlineData("""{"type":"Error","description":"Bad audio","request_id":"r"}""", "Deepgram streaming provider error: Bad audio")]
    [InlineData("""{"type":"Error","description":"{\"a\":1}","message":"Bad made-up-key-0123456789"}""", "Deepgram streaming provider error: Bad [redacted]")]
    public void DeepgramLiveErrors_NeverShowTheRawMessage(string json, string expected) =>
        AssertFault(new DeepgramWebSocketAdapter(Key, "nova-3", null), json, expected);

    [Theory]
    [InlineData("""{"type":"error","message":"Term Zanzibar Protocol, key made-up-key-0123456789"}""", "Gladia streaming error: Term [redacted], key [redacted]")]
    [InlineData("""{"type":"error","message":"<html>"}""", "Gladia streaming error: request rejected")]
    public void GladiaLiveErrors_NeverShowRequestContent(string json, string expected)
    {
        using var client = new HttpClient();
        AssertFault(new GladiaWebSocketAdapter(client, Key, null, [Term]), json, expected);
    }

    [Theory]
    [InlineData("Deepgram")]
    [InlineData("ElevenLabs")]
    [InlineData("Gladia")]
    public void EveryLanguage_HasTheErrorTexts(string provider)
    {
        string[] keys = ["Errors.ApiKeyRejected", provider == "ElevenLabs" ? "Errors.QuotaExceeded" : "Errors.NoCredit"];
        foreach (var key in keys)
        {
            var texts = new[] { "en", "de", "es", "ja", "ru", "zh" }
                .Select(language => new PluginLocalization(PluginDirectory(provider), language).GetString(key))
                .ToList();
            Assert.All(texts, text => Assert.Contains(provider, text));
            Assert.Equal(texts.Count, texts.Distinct().Count());
        }
    }

    private static void AssertFault(IWebSocketSessionAdapter adapter, string json, string expected)
    {
        var result = adapter.HandleMessage(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json));

        Assert.NotNull(result.Fault);
        Assert.Equal(expected, result.Fault.Message);
    }

    private static void AssertIncomplete(string provider, PluginRequestException ex)
    {
        Assert.Equal($"{provider} returned an invalid or incomplete response.", ex.Message);
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, ex.FailureKind);
        Assert.False(ex.IsTransient);
    }

    private static async Task<PluginRequestException> FailureAsync(
        string provider, Func<string, (int Status, string Body)?> respond)
    {
        using var plugin = await CreateAsync(provider, respond);
        return await Assert.ThrowsAsync<PluginRequestException>(() => TranscribeAsync(plugin));
    }

    private static Task<PluginTranscriptionResult> TranscribeAsync(ITypeWhisperPlugin plugin) =>
        ((ITranscriptionEngineRole)plugin).TranscribeAsync(
            [1, 2, 3], null, false, PluginTranscriptionPrompt.Encode(null, [Term]), CancellationToken.None);

    // A null answer stands for Gladia's normal one, so a test can fail a later step.
    private static async Task<ITypeWhisperPlugin> CreateAsync(
        string provider, Func<string, (int Status, string Body)?> respond)
    {
        var client = new HttpClient(new Handler(respond));
        ITypeWhisperPlugin plugin = provider switch
        {
            "Deepgram" => new DeepgramPlugin(client),
            "ElevenLabs" => new ElevenLabsPlugin(client),
            _ => new GladiaPlugin(client, pollDelay: TimeSpan.Zero),
        };
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.LoadSecretAsync("api-key")).ReturnsAsync(Key);
        host.Setup(h => h.GetSetting<bool?>("useDictionaryTerms")).Returns(true);
        host.SetupGet(h => h.Localization).Returns(new PluginLocalization(PluginDirectory(provider), "en"));
        await plugin.ActivateAsync(host.Object);
        return plugin;
    }

    private static string PluginDirectory(string provider) =>
        Path.GetFullPath(Path.Join("..", "..", "..", "..", "..", "plugins", $"TypeWhisper.Plugin.{provider}"),
            AppContext.BaseDirectory);

    private sealed class Handler(Func<string, (int Status, string Body)?> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var (status, body) = request.Method == HttpMethod.Delete
                ? (202, "{}")
                : respond(path) ?? path switch
                {
                    "/v2/upload" => (200, """{"audio_url":"https://api.gladia.io/file/u"}"""),
                    "/v2/pre-recorded" => (201, """{"id":"j","result_url":"https://api.gladia.io/job"}"""),
                    _ => throw new InvalidOperationException($"Unexpected request: {path}"),
                };
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
