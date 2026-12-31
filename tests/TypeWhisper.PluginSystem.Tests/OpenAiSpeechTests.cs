extern alias OpenAi;
using OpenAiRealtimeStreamingSession = OpenAi::TypeWhisper.Plugins.Shared.OpenAi.OpenAiRealtimeStreamingSession;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.PluginSystem.Tests;

public partial class OpenAiPluginTests
{
    // Tests of the legacy built-in transcription models run before OpenAI shuts them down.
    private static readonly TimeProvider s_beforeTranscriptionShutdown =
        new SettableClock(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private const string SpeechDone = """{"type":"response.done","response":{"status":"completed"}}""";

    private static string SpeechAudio(params byte[] pcm) =>
        JsonSerializer.Serialize(new { type = "response.output_audio.delta", delta = Convert.ToBase64String(pcm) });

    [Fact]
    public async Task SpeakAsync_SpeaksThroughRealtimeSessionAndPlaysCollectedPcm()
    {
        var transport = new ScriptedWebSocketTransport(connected: false);
        transport.EnqueueText("""{"type":"session.created"}""");
        transport.EnqueueText(SpeechAudio(0, 1));
        // A long event can arrive in several frames.
        var split = SpeechAudio(2, 3);
        transport.EnqueueText(split[..10], endOfMessage: false);
        transport.EnqueueText(split[10..]);
        transport.EnqueueText(SpeechDone);
        using var httpClient = new HttpClient();
        var playback = new RecordingPcmPlaybackService();
        var host = new TestPluginHostServices { PcmPlayback = playback, Secrets = { ["api-key"] = "sk-live" } };
        var sut = new OpenAiPlugin(httpClient, new ScriptedWebSocketTransportFactory(transport));
        await sut.ActivateAsync(host);
        sut.SelectVoice("coral");
        sut.SetTtsInstructions("Speak calmly.");

        var session = await sut.SpeakAsync(new TtsSpeakRequest(" Read this ", "en"), CancellationToken.None);

        Assert.True(session.IsActive);
        Assert.Equal(OpenAiTtsConfiguration.RealtimeUri, transport.ConnectionOptions?.Uri);
        Assert.Equal("Bearer sk-live", transport.ConnectionOptions?.Headers?["Authorization"]);
        var sent = transport.DrainSent()
            .Select(message => JsonDocument.Parse(message.Payload).RootElement)
            .ToList();
        Assert.Equal(
            ["session.update", "conversation.item.create", "response.create"],
            sent.Select(message => message.GetProperty("type").GetString()));
        var config = sent[0].GetProperty("session");
        Assert.Equal("coral", config.GetProperty("audio").GetProperty("output").GetProperty("voice").GetString());
        Assert.EndsWith("Speak calmly.", config.GetProperty("instructions").GetString());
        Assert.Equal(
            "Read this",
            sent[1].GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        var played = Assert.Single(playback.Requests);
        Assert.Equal([0, 1, 2, 3], played.Payload.ToArray());
        Assert.Equal(24_000, played.SampleRate);
        Assert.Equal(1, played.Channels);
        Assert.Equal(PcmSampleFormat.Signed16LittleEndian, played.Format);
        Assert.Equal(1, transport.CloseCount);
        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task SavedRetiredVoice_StaysSelectedAsUnavailableAndSpeechAsksForAnother()
    {
        var transport = new ScriptedWebSocketTransport(connected: false);
        using var httpClient = new HttpClient();
        var host = new TestPluginHostServices
        {
            PcmPlayback = new RecordingPcmPlaybackService(),
            Secrets = { ["api-key"] = "sk-live" },
        };
        host.SetSetting("selectedVoice", "nova");
        var sut = new OpenAiPlugin(httpClient, new ScriptedWebSocketTransportFactory(transport));
        await sut.ActivateAsync(host);
        host.SettingWrites.Clear();

        Assert.Equal("nova", sut.SelectedVoiceId);
        Assert.Equal("nova", await sut.GetSettingValueAsync("selectedVoice"));
        var retired = sut.AvailableVoices[^1];
        Assert.Equal(("nova", "Nova (no longer available)"), (retired.Id, retired.DisplayName));
        Assert.Equal(11, sut.AvailableVoices.Count);
        Assert.Equal("Voice: Nova (no longer available); OpenAI", sut.SettingsSummary);
        var voiceSetting = sut.GetSettingDefinitions().Single(setting => setting.Key == "selectedVoice");
        Assert.Contains(voiceSetting.Options!, option => option.Value == "nova");

        // Re-applying the saved voice (as the Audio settings picker does) keeps it.
        sut.SelectVoice("nova");
        Assert.Equal("nova", sut.SelectedVoiceId);
        Assert.Empty(host.SettingWrites);

        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.SpeakAsync(new TtsSpeakRequest("Read this"), CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.Configuration, error.FailureKind);
        Assert.Equal("OpenAI no longer offers the Nova voice. Choose another voice.", error.Message);
        Assert.Null(transport.ConnectionOptions);

        sut.SelectVoice("coral");
        Assert.Equal("coral", host.GetSetting<string>("selectedVoice"));
        Assert.Equal(OpenAiTtsConfiguration.AvailableVoices, sut.AvailableVoices);

        // A retired voice that isn't the saved one falls back to the default.
        sut.SelectVoice("onyx");
        Assert.Equal("marin", sut.SelectedVoiceId);
    }

    public static TheoryData<string[], PluginRequestFailureKind> SpeechFailures => new()
    {
        { [SpeechAudio(0, 1), """{"type":"error","error":{"type":"invalid_request_error","code":"invalid_api_key","message":"secret"}}"""], PluginRequestFailureKind.Authentication },
        { ["""{"type":"error","error":{"type":"invalid_request_error","code":"rate_limit_exceeded"}}"""], PluginRequestFailureKind.RateLimit },
        { ["""{"type":"error","error":{"type":"invalid_request_error","code":"unknown_voice"}}"""], PluginRequestFailureKind.InvalidRequest },
        { ["""{"type":"response.done","response":{"status":"failed","status_details":{"error":{"type":"server_error"}}}}"""], PluginRequestFailureKind.ServerError },
        { ["""{"type":"response.done","response":{"status":"failed"}}"""], PluginRequestFailureKind.ServerError },
        { ["""{"type":"response.done","response":{"status":"cancelled"}}"""], PluginRequestFailureKind.InvalidRequest },
        { [SpeechAudio(0, 1), "close"], PluginRequestFailureKind.Network },
    };

    [Theory]
    [MemberData(nameof(SpeechFailures))]
    public async Task RealtimeSpeech_ClassifiesProviderFailuresWithoutQuotingThem(
        string[] events, PluginRequestFailureKind expected)
    {
        var transport = new ScriptedWebSocketTransport();
        foreach (var serverEvent in events)
        {
            if (serverEvent == "close")
                transport.EnqueueClose();
            else
                transport.EnqueueText(serverEvent);
        }

        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            OpenAiRealtimeSpeech.SynthesizeAsync(
                _ => Task.FromResult<IWebSocketTransport>(transport), "Read this", "marin", null, CancellationToken.None));

        Assert.Equal(expected, error.FailureKind);
        Assert.DoesNotContain("secret", error.Message);
        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task RealtimeSpeech_TimesOutWithoutAResponseButHonoursCallerCancellation()
    {
        var silent = new ScriptedWebSocketTransport();
        var timeout = await Assert.ThrowsAsync<PluginRequestException>(() =>
            OpenAiRealtimeSpeech.SynthesizeAsync(
                _ => Task.FromResult<IWebSocketTransport>(silent), "Read this", "marin", null,
                CancellationToken.None, requestTimeout: TimeSpan.FromMilliseconds(100)));
        Assert.Equal(PluginRequestFailureKind.Timeout, timeout.FailureKind);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var cancelled = new ScriptedWebSocketTransport();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenAiRealtimeSpeech.SynthesizeAsync(
                _ => Task.FromResult<IWebSocketTransport>(cancelled), "Read this", "marin", null, cts.Token));
    }

    [Fact]
    public async Task RealtimeSpeech_StalledCloseDoesNotHoldBackTheAudio()
    {
        var transport = new ScriptedWebSocketTransport { BlockCloseUntilAbort = true };
        transport.EnqueueText(SpeechAudio(4, 5));
        transport.EnqueueText(SpeechDone);
        var stopwatch = Stopwatch.StartNew();

        var pcm = await OpenAiRealtimeSpeech.SynthesizeAsync(
            _ => Task.FromResult<IWebSocketTransport>(transport), "Read this", "marin", null, CancellationToken.None);

        Assert.Equal([4, 5], pcm);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"close took {stopwatch.Elapsed}");
        Assert.Equal(1, transport.AbortCount);
        Assert.Equal(1, transport.DisposeCount);
    }

    [Theory]
    [InlineData(401, PluginRequestFailureKind.Authentication, null)]
    [InlineData(403, PluginRequestFailureKind.Permission, null)]
    [InlineData(429, PluginRequestFailureKind.RateLimit, 7)]
    [InlineData(503, PluginRequestFailureKind.ServerError, 7)]
    [InlineData(400, PluginRequestFailureKind.InvalidRequest, null)]
    [InlineData(408, PluginRequestFailureKind.Timeout, null)]
    [InlineData(413, PluginRequestFailureKind.RequestTooLarge, null)]
    public async Task RealtimeSpeech_RejectedUpgradeKeepsItsHttpFailureKind(
        int status, PluginRequestFailureKind expected, int? retryAfterSeconds)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = RejectUpgradeAsync(listener, status);

        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            OpenAiRealtimeSpeech.ConnectAsync(
                new Uri($"ws://127.0.0.1:{port}/v1/realtime"), "sk-live", CancellationToken.None));

        Assert.Equal(expected, error.FailureKind);
        Assert.Equal(status, error.HttpStatusCode);
        Assert.Equal(retryAfterSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, error.RetryAfter);
        Assert.IsType<WebSocketException>(error.InnerException);
        Assert.Contains("Authorization: Bearer sk-live", await server, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> RejectUpgradeAsync(TcpListener listener, int status)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var request = new StringBuilder();
        var buffer = new byte[4096];
        while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0)
                break;
            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        var response = $"HTTP/1.1 {status} Rejected\r\nRetry-After: 7\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
        return request.ToString();
    }

    [Fact]
    public async Task BuiltInTranscriptionModels_LeaveTheListOnTheirShutdownDateWhileTheAppRuns()
    {
        var clock = new SettableClock(new DateTimeOffset(2027, 2, 25, 23, 59, 0, TimeSpan.Zero));
        string? sentBody = null;
        using var httpClient = new HttpClient(new CapturingHandler((_, body) =>
        {
            sentBody = body;
            return Task.FromResult(JsonResponse("""{"text":"hello"}"""));
        }));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("selectedModel", "whisper-1");
        var sut = new OpenAiPlugin(httpClient, clock: clock);
        await sut.ActivateAsync(host);

        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.True(sut.SupportsTranslation);
        Assert.Contains(sut.TranscriptionModels, model => model.Id == "gpt-4o-mini-transcribe");

        clock.Now = new DateTimeOffset(2027, 2, 26, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        Assert.Equal("gpt-transcribe", sut.TranscriptionModelForUnlistedSelection("whisper-1"));
        Assert.False(sut.SupportsTranslation);
        Assert.DoesNotContain(
            sut.TranscriptionModels,
            model => model.Id is "whisper-1" or "gpt-4o-transcribe" or "gpt-4o-mini-transcribe");
        Assert.Contains(sut.TranscriptionModels, model => model.Id == OpenAiRealtimeStreamingSession.LiveModelId);
        // The saved preference stays; only the model used changes.
        Assert.Equal("whisper-1", host.GetSetting<string>("selectedModel"));

        await sut.TranscribeAsync(CreateSilentWav(), null, false, null, CancellationToken.None);
        Assert.Contains("gpt-transcribe", sentBody);
        Assert.DoesNotContain("whisper-1", sentBody);
    }

    [Fact]
    public async Task CachedTranscriptionCatalog_DropsModelsOnTheirShutdownDate()
    {
        var clock = new SettableClock(new DateTimeOffset(2027, 2, 25, 23, 59, 0, TimeSpan.Zero));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("fetchedTranscriptionModels", new List<OpenAiFetchedModel>
        {
            new("whisper-1", "openai"),
            new("gpt-4o-mini-transcribe-2025-03-20", "openai"),
            new("gpt-4o-mini-transcribe-2025-12-15", "openai"),
            new("gpt-4o-mini-transcribe-2026-06-01", "openai"),
            new("gpt-transcribe", "openai"),
        });
        host.SetSetting("selectedModel", "whisper-1");
        using var httpClient = new HttpClient();
        var sut = new OpenAiPlugin(httpClient, clock: clock);
        await sut.ActivateAsync(host);
        Assert.Equal("whisper-1", sut.SelectedModelId);
        // This snapshot shut down on 20 January 2027.
        Assert.DoesNotContain(sut.TranscriptionModels, model => model.Id == "gpt-4o-mini-transcribe-2025-03-20");
        Assert.Contains(sut.TranscriptionModels, model => model.Id == "gpt-4o-mini-transcribe-2025-12-15");

        clock.Now = new DateTimeOffset(2027, 2, 26, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        // A snapshot without an announced shutdown stays.
        Assert.Equal(
            ["gpt-transcribe", "gpt-4o-mini-transcribe-2026-06-01"],
            sut.TranscriptionModels.Select(model => model.Id));
        Assert.Equal("whisper-1", host.GetSetting<string>("selectedModel"));
    }

    [Fact]
    public async Task CachedCatalogOfOnlyShutDownModels_FallsBackToTheBuiltInList()
    {
        var clock = new SettableClock(new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("fetchedTranscriptionModels", new List<OpenAiFetchedModel> { new("whisper-1", "openai") });
        host.SetSetting("selectedModel", "whisper-1");
        using var httpClient = new HttpClient();
        var sut = new OpenAiPlugin(httpClient, clock: clock);
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        Assert.Equal("gpt-transcribe", sut.TranscriptionModels[0].Id);
        Assert.DoesNotContain(sut.TranscriptionModels, model => model.Id == "whisper-1");
    }

    [Fact]
    public async Task BuiltInTextModels_LeaveOutModelsOpenAiShutDown()
    {
        using var httpClient = new HttpClient();
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });

        Assert.Equal(
            ["gpt-5.5", "gpt-4.1-mini", "gpt-4.1", "gpt-4o", "gpt-4o-mini"],
            sut.SupportedModels.Select(model => model.Id));
    }

    private static byte[] CreateSilentWav()
    {
        const int sampleRate = 16_000;
        var samples = new byte[sampleRate / 10 * sizeof(short)];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples.Length);
        writer.Write(samples);
        writer.Flush();
        return stream.ToArray();
    }

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
