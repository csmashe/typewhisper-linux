using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using TypeWhisper.Linux.Services;
using TypeWhisper.Plugin.ElevenLabs;
using TypeWhisper.Plugin.FishAudio;
using TypeWhisper.Plugin.Gemini;
using TypeWhisper.Plugin.Groq;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.Plugin.OpenAiCompatible;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.Plugin.Voxtral;
using TypeWhisper.Plugin.Xai;
using TypeWhisper.Plugin.Zoom;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Services that answer with a status but never finish the body behind it.</summary>
public sealed class UnfinishedErrorAnswerTests
{
    public enum Body { Silent, Dripping, Broken, Endless }

    private const string ErrorStart = """{"error":{"message":"partial test-key""";

    // The error body's limit never exceeds the client's timeout, so a short one keeps these tests fast.
    private static readonly TimeSpan s_short = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(20);

    public static TheoryData<int, Body, bool> UnfinishedErrors
    {
        get
        {
            var data = new TheoryData<int, Body, bool>();
            foreach (var status in new[] { 400, 401, 413, 429, 500 })
                foreach (var body in new[] { Body.Silent, Body.Dripping })
                    foreach (var streamed in new[] { false, true })
                        data.Add(status, body, streamed);
            foreach (var body in new[] { Body.Broken, Body.Endless })
                foreach (var streamed in new[] { false, true })
                    data.Add(401, body, streamed);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(UnfinishedErrors))]
    public async Task UnfinishedErrorBody_FailsLikeAFinishedOne(int status, Body body, bool streamed)
    {
        using var client = Client(_ => Answer(status, body, retryAfter: 7), s_short);
        using var finishedClient = Client(_ => Finished(status, "", retryAfter: 7));

        var unfinished = await FailureAsync(client, streamed);
        var finished = await FailureAsync(finishedClient, streamed);

        Assert.Equal(status, unfinished.HttpStatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), unfinished.RetryAfter);
        Assert.Equal(finished.FailureKind, unfinished.FailureKind);
        Assert.Equal(finished.IsTransient, unfinished.IsTransient);
        Assert.Equal(finished.Message, unfinished.Message);
        Assert.Equal(status switch
        {
            401 => "Invalid API key",
            413 => "Audio too large (max 25 MB)",
            429 => "Rate limit reached, please wait",
            _ => $"API error {status}",
        }, unfinished.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CallerCancellationDuringAnErrorBody_Wins(bool streamed, bool finished)
    {
        using var caller = new CancellationTokenSource();
        using var client = Client(_ =>
        {
            if (!finished)
                return Answer(401, Body.Silent, onRead: caller.Cancel);
            caller.Cancel();
            return Finished(401, "");
        });
        using var request = Request();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenAiApiHelper.SendWithErrorHandlingAsync(
            client, request, Completion(streamed), caller.Token).WaitAsync(s_guard, CancellationToken.None));
    }

    [Fact]
    public async Task ZoomAndFishAudio_ReportTheStatusOfAnUnfinishedError()
    {
        using var client = Client(_ => Answer(401, Body.Silent));
        using var zoom = await WithKeyAsync(new ZoomPlugin(client));
        using var fishAudio = await WithKeyAsync(new FishAudioPlugin(client));

        var failures = await Task.WhenAll(
            Assert.ThrowsAsync<PluginRequestException>(() => zoom.TranscribeAsync(
                new byte[64], "en", false, null, CancellationToken.None).WaitAsync(s_guard)),
            Assert.ThrowsAsync<PluginRequestException>(() => fishAudio.TranscribeAsync(
                new byte[64], "en", false, null, CancellationToken.None).WaitAsync(s_guard)));

        Assert.All(failures, failure => Assert.Equal(PluginRequestFailureKind.Authentication, failure.FailureKind));
    }

    [Fact]
    public async Task UnfinishedErrorBodies_AreGivenUpAfterFiveSeconds()
    {
        using var client = Client(_ => Answer(401, Body.Dripping));
        using var voxtralClient = new HttpClient(new MistralErrorHandler(new Handler(_ => Answer(500, Body.Dripping))));
        using var voxtral = await WithKeyAsync(new VoxtralPlugin(voxtralClient));
        var clock = Stopwatch.StartNew();

        var plain = FailureAsync(client, streamed: true);
        var transcription = Assert.ThrowsAsync<PluginRequestException>(() => voxtral.TranscribeAsync(
            new byte[64], "en", false, null, CancellationToken.None).WaitAsync(s_guard));
        await Task.WhenAll(plain, transcription);

        Assert.InRange(clock.Elapsed.TotalSeconds, 4.5, 12);
        Assert.Equal("Invalid API key", (await plain).Message);
        Assert.Equal("Mistral API error 500", (await transcription).Message);
        Assert.Equal(PluginRequestFailureKind.ServerError, (await transcription).FailureKind);
    }

    [Theory]
    [InlineData(401, 1)]
    [InlineData(500, 3)]
    public async Task UnfinishedErrorBody_IsRetriedLikeAFinishedOne(int status, int expectedUploads)
    {
        var uploads = 0;
        using var client = Client(_ =>
        {
            uploads++;
            return Answer(status, Body.Silent);
        }, s_short);
        var retry = new TranscriptionRequestRetry((_, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<PluginRequestException>(() => retry.RunAsync("test", 1000, async ct =>
        {
            using var request = Request();
            using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(client, request, ct);
            return 0;
        }, CancellationToken.None).WaitAsync(s_guard));

        Assert.Equal(expectedUploads, uploads);
    }

    [Theory]
    [InlineData(Body.Silent, PluginRequestFailureKind.Timeout, "API request timed out.")]
    [InlineData(Body.Dripping, PluginRequestFailureKind.Timeout, "API request timed out.")]
    [InlineData(Body.Broken, PluginRequestFailureKind.Network, "Network error: ")]
    public async Task UnfinishedSuccessfulBody_StillObeysTheClient(Body body, PluginRequestFailureKind kind, string message)
    {
        using var client = Client(_ => Answer(200, body), s_short);

        var failure = await FailureAsync(client, streamed: false);

        Assert.Equal(kind, failure.FailureKind);
        Assert.Null(failure.HttpStatusCode);
        Assert.StartsWith(message, failure.Message);
    }

    [Fact]
    public async Task SuccessfulBody_StillObeysTheSizeLimit()
    {
        var text = new string('x', 3 * 1024 * 1024);
        using var client = Client(_ => Finished(200, text));
        using var request = Request();
        using (var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(client, request, CancellationToken.None))
            Assert.Equal(text, await response.Content.ReadAsStringAsync());

        using var small = Client(_ => Finished(200, text));
        small.MaxResponseContentBufferSize = 1000;
        Assert.Equal(PluginRequestFailureKind.Network, (await FailureAsync(small, streamed: false)).FailureKind);
    }

    [Fact]
    public async Task StreamedAnswer_ArrivesBeforeItsBodyIsFinished()
    {
        using var client = Client(_ => Answer(200, Body.Silent));
        using var request = Request();
        using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(
            client, request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None).WaitAsync(s_guard);

        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[ErrorStart.Length];
        await stream.ReadExactlyAsync(buffer);
        Assert.Equal(ErrorStart, Encoding.UTF8.GetString(buffer));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n")]
    [InlineData("""{"error":{"message":""}}""")]
    public async Task ErrorWithoutText_HasNoTrailingColon(string body)
    {
        using var client = Client(_ => Finished(500, body));
        Assert.Equal("API error 500", (await FailureAsync(client, streamed: false)).Message);

        using var request = Request();
        var formatted = await Assert.ThrowsAsync<PluginRequestException>(() => OpenAiApiHelper.SendWithErrorHandlingAsync(
            client, request, HttpCompletionOption.ResponseContentRead, CancellationToken.None,
            (response, _) => $"Service error {(int)response.StatusCode}: "));
        Assert.Equal("Service error 500", formatted.Message);
    }

    [Theory]
    [InlineData("v1/chat/completions", true)]
    [InlineData("openai/deployments/x/chat/completions?api-version=1", true)]
    [InlineData("v1/responses", true)]
    [InlineData("v1/tts", true)]
    [InlineData("v1/audio/transcriptions", false)]
    [InlineData("v1/speech:recognize?key=test-key", false)]
    public async Task TooLargeRequest_SaysWhatWasTooLarge(string path, bool text)
    {
        using var client = Client(_ => Finished(413, ""));
        var failure = await FailureAsync(client, streamed: false, path);

        Assert.Equal(PluginRequestFailureKind.RequestTooLarge, failure.FailureKind);
        Assert.Equal(text ? "The text is too long for this AI service" : "Audio too large (max 25 MB)", failure.Message);
    }

    [Theory]
    [InlineData(401, "Invalid Gemini API key", PluginRequestFailureKind.Authentication)]
    [InlineData(500, "Gemini API error 500", PluginRequestFailureKind.ServerError)]
    public async Task GeminiTranscription_KeepsTheStatus(int status, string message, PluginRequestFailureKind kind)
    {
        using var client = Client(_ => Answer(status, Body.Silent, retryAfter: 7), s_short);
        using var plugin = await WithKeyAsync(new GeminiPlugin(client));

        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.TranscribeAsync(
            new byte[64], null, false, null, CancellationToken.None).WaitAsync(s_guard));

        Assert.Equal(message, failure.Message);
        Assert.Equal(kind, failure.FailureKind);
        Assert.Equal(TimeSpan.FromSeconds(7), failure.RetryAfter);
    }

    [Fact]
    public async Task KeyChecksThatReadTheErrorBody_JudgeWithoutIt()
    {
        // A working ElevenLabs key without one permission gets a 401 too, so the key isn't blamed.
        using var elevenLabsClient = Client(_ => Answer(401, Body.Silent), s_short);
        using var elevenLabs = new ElevenLabsPlugin(elevenLabsClient);
        Assert.Equal(Plugin.ElevenLabs.ApiKeyCheck.Unavailable,
            await elevenLabs.ValidateApiKeyAsync("test-key").WaitAsync(s_guard));

        using var xaiClient = Client(_ => Answer(403, Body.Silent), s_short);
        using var xai = new XaiPlugin(xaiClient);
        Assert.Equal(Plugin.Xai.ApiKeyCheck.Forbidden, await xai.ValidateApiKeyAsync("test-key").WaitAsync(s_guard));
    }

    public static TheoryData<string> ModelLists =>
        new("Groq", "OpenAi", "OpenRouter", "OpenRouterTranscription", "Gemini", "GeminiTranscription",
            "Xai", "XaiVoices", "OpenAiCompatible");

    [Theory]
    [MemberData(nameof(ModelLists))]
    public async Task ModelList_StopsAtAnErrorStatus(string list)
    {
        // The client waits 100 seconds, so only an unread body lets this finish in time.
        using var client = Client(_ => Answer(401, Body.Silent));
        Assert.Equal(0, await CountModelsAsync(list, client).WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Theory]
    [MemberData(nameof(ModelLists))]
    public async Task UnfinishedModelList_StillObeysTheTimeout(string list)
    {
        using var client = Client(_ => Answer(200, Body.Silent), s_short);
        try
        {
            Assert.Equal(0, await CountModelsAsync(list, client).WaitAsync(s_guard));
        }
        catch (TimeoutException ex) when (list == "OpenAiCompatible")
        {
            Assert.IsType<OperationCanceledException>(ex.InnerException, exactMatch: false);
        }
    }

    private static async Task<int> CountModelsAsync(string list, HttpClient client)
    {
        switch (list)
        {
            case "Groq":
                using (var plugin = await WithKeyAsync(new GroqPlugin(client)))
                    return (await plugin.FetchLlmModelsAsync())?.Count ?? 0;
            case "OpenAi":
                using (var plugin = await WithKeyAsync(new OpenAiPlugin(client)))
                    return (await plugin.RefreshAvailableLlmModelsAsync()) == default ? 0 : 1;
            case "OpenRouter":
                using (var plugin = await WithKeyAsync(new OpenRouterPlugin(client)))
                    return (await plugin.FetchModelsAsync()).Count;
            case "OpenRouterTranscription":
                using (var plugin = await WithKeyAsync(new OpenRouterPlugin(client)))
                    return (await plugin.FetchTranscriptionModelsAsync()).Count;
            case "Gemini":
                using (var plugin = await WithKeyAsync(new GeminiPlugin(client)))
                    return (await plugin.FetchLlmModelsAsync())?.Count ?? 0;
            case "GeminiTranscription":
                using (var plugin = await WithKeyAsync(new GeminiPlugin(client)))
                    return (await plugin.FetchTranscriptionModelsAsync())?.Count ?? 0;
            case "Xai":
                using (var plugin = new XaiPlugin(client))
                    return (await plugin.FetchLlmModelsAsync("test-key")).Count;
            case "XaiVoices":
                using (var plugin = new XaiPlugin(client))
                    return (await plugin.FetchVoicesAsync("test-key")).Count;
            default:
                using (var plugin = new OpenAiCompatiblePlugin(client, nonLlmTimeout: client.Timeout))
                {
                    await plugin.SetSettingValueAsync("baseUrl", "https://example.test");
                    return (await plugin.FetchModelsAsync())?.Count ?? 0;
                }
        }
    }

    private static async Task<T> WithKeyAsync<T>(T plugin) where T : IPluginSettingsProvider
    {
        await plugin.SetSettingValueAsync("api-key", "test-key");
        return plugin;
    }

    private static async Task<PluginRequestException> FailureAsync(
        HttpClient client, bool streamed, string path = "v1/audio/transcriptions")
    {
        using var request = Request(path);
        return await Assert.ThrowsAsync<PluginRequestException>(() => OpenAiApiHelper.SendWithErrorHandlingAsync(
            client, request, Completion(streamed), CancellationToken.None).WaitAsync(s_guard));
    }

    private static HttpCompletionOption Completion(bool streamed) =>
        streamed ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;

    private static HttpRequestMessage Request(string path = "v1/audio/transcriptions") =>
        new(HttpMethod.Post, $"https://example.test/{path}");

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond, TimeSpan? timeout = null) =>
        new(new Handler(respond)) { Timeout = timeout ?? TimeSpan.FromSeconds(100) };

    private static HttpResponseMessage Finished(int status, string body, int? retryAfter = null) =>
        WithRetryAfter(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) }, retryAfter);

    private static HttpResponseMessage Answer(int status, Body body, int? retryAfter = null, Action? onRead = null) =>
        WithRetryAfter(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StreamContent(new UnfinishedStream(body, onRead)),
        }, retryAfter);

    private static HttpResponseMessage WithRetryAfter(HttpResponseMessage response, int? seconds)
    {
        if (seconds is { } value)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(value));
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class UnfinishedStream(Body body, Action? onRead) : Stream
    {
        private bool _started;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                return Encoding.UTF8.GetBytes(ErrorStart, buffer.Span);
            }

            onRead?.Invoke();
            switch (body)
            {
                case Body.Broken:
                    throw new IOException("The connection was closed.");
                case Body.Endless:
                    cancellationToken.ThrowIfCancellationRequested();
                    buffer.Span.Fill((byte)'x');
                    return buffer.Length;
                case Body.Dripping:
                    await Task.Delay(10, cancellationToken);
                    buffer.Span[0] = (byte)'x';
                    return 1;
                default:
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return 0;
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
