using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Moq;
using TypeWhisper.Plugin.Zoom;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class ZoomPluginTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private const string GermanResponse = """
        {"request_id":"r","duration_sec":5.64,"result":{"text_display":"Bitte schick mir den Entwurf.","segments":[
        {"id":"utt_0000","start":0.12,"end":2.5,"text":"Bitte schick mir","words":[],"language":"de"},
        {"id":"utt_0001","start":2.5,"end":5.64,"text":"den Entwurf.","words":[]}]},"model":"zoom-scribe-de"}
        """;

    [Fact]
    public Task RequestFailures_AreClassified() => ProviderFailureAssertions.VerifyAsync<ZoomPlugin>();

    [Theory]
    [InlineData(null, "zoom-scribe-multilingual", false)]
    [InlineData("stale", "zoom-scribe-multilingual", true)]
    [InlineData("zoom-scribe-language", "zoom-scribe-language", false)]
    [InlineData("zoom-scribe-en-pro", "zoom-scribe-en-pro", false)]
    public async Task ActivateAsync_RestoresTheModelAndOffersEveryLanguageOfScribeMultilingual(
        string? stored,
        string expected,
        bool rewritten
    )
    {
        var settings = new Dictionary<string, object?> { ["selectedModel"] = stored };
        using var plugin = Offline();
        await plugin.ActivateAsync(CreateHost(settings).Object);

        Assert.Equal(expected, plugin.SelectedModelId);
        Assert.Equal(rewritten ? expected : stored, settings["selectedModel"]);
        // Each model hands the languages it lacks to Scribe Multilingual.
        Assert.Equal(["en", "de", "es", "fr", "it", "pt", "ja", "ko", "zh", "ar"], plugin.SupportedLanguages);
        Assert.True(plugin.IsConfigured);
        Assert.True(plugin.SupportsStreaming);
        Assert.True(plugin.SupportsStructuredDictionaryTerms);
        Assert.False(plugin.SupportsTranslation);
        Assert.Equal(new DictionaryTermsBudget(MaxTerms: 100, MaxCharsPerTerm: 100), plugin.DictionaryTermsBudget);
        Assert.Equal(
            ["zoom-scribe-multilingual", "zoom-scribe-language", "zoom-scribe-en-pro"],
            plugin.TranscriptionModels.Select(static model => model.Id)
        );
        Assert.Equal("zoom-scribe-multilingual", Assert.Single(plugin.TranscriptionModels, static model => model.IsRecommended).Id);
    }

    [Theory]
    [InlineData("zoom-scribe-multilingual", "de", "zoom-scribe-multilingual", "de-DE", false)]
    [InlineData("zoom-scribe-multilingual", "ko", "zoom-scribe-multilingual", "ko-KR", false)]
    [InlineData("zoom-scribe-multilingual", null, "zoom-scribe-multilingual", null, false)]
    [InlineData("zoom-scribe-multilingual", "auto", "zoom-scribe-multilingual", null, false)]
    [InlineData("zoom-scribe-multilingual", "nl", "zoom-scribe-multilingual", null, false)]
    [InlineData("zoom-scribe-language", "de", "zoom-scribe-de", "de-DE", true)]
    [InlineData("zoom-scribe-language", "pt-PT", "zoom-scribe-pt", "pt-BR", true)]
    [InlineData("zoom-scribe-language", "zh_Hans", "zoom-scribe-zh", "zh-CN", true)]
    [InlineData("zoom-scribe-language", "ko", "zoom-scribe-multilingual", "ko-KR", false)]
    [InlineData("zoom-scribe-language", null, "zoom-scribe-multilingual", null, false)]
    [InlineData("zoom-scribe-en-pro", "EN", "zoom-scribe-en-pro", "en-US", true)]
    [InlineData("zoom-scribe-en-pro", "de", "zoom-scribe-multilingual", "de-DE", false)]
    [InlineData("zoom-scribe-en-pro", null, "zoom-scribe-multilingual", null, false)]
    public void ZoomRequest_PicksTheModelAndLocaleForTheLanguage(
        string model,
        string? language,
        string expectedModel,
        string? locale,
        bool vocabulary
    )
    {
        var request = ZoomRequest.For(
            ZoomModels.Find(model)!,
            language,
            PluginTranscriptionPrompt.Encode(null, ["TypeWhisper", "Hillger"])
        );

        Assert.Equal(expectedModel, request.Model);
        Assert.Equal(locale, request.Locale);
        Assert.Equal(vocabulary ? ["TypeWhisper", "Hillger"] : [], request.Vocabulary);
        var config = JsonSerializer.SerializeToElement(request.Config());
        Assert.Equal(expectedModel, config.GetProperty("model").GetString());
        if (locale is null)
        {
            Assert.False(config.TryGetProperty("language", out _));
            Assert.Equal("continuous", config.GetProperty("language_detection").GetProperty("mode").GetString());
        }
        else
        {
            Assert.Equal(locale, config.GetProperty("language").GetString());
            Assert.False(config.TryGetProperty("language_detection", out _));
        }

        Assert.Equal(vocabulary, config.TryGetProperty("vocabulary", out _));
        Assert.False(config.TryGetProperty("interim_results", out _));
    }

    [Fact]
    public void ZoomRequest_KeepsTermPunctuationAndStaysInZoomsBudget()
    {
        string[] terms = ["Washington, D.C.", "Äpfel; Öl"];
        Assert.Equal(terms, ZoomRequest.For(ZoomModels.Language, "de", PluginTranscriptionPrompt.Encode(null, terms)).Vocabulary);

        var many = Enumerable.Range(0, 150).Select(static i => "Term" + i).Prepend(new string('x', 101));
        var clipped = ZoomRequest.For(ZoomModels.EnglishPro, "en", PluginTranscriptionPrompt.Encode(null, many)).Vocabulary;
        Assert.Equal(100, clipped.Count);
        Assert.Equal("Term0", clipped[0]);

        // A plain prompt is the API caller's text, not dictionary terms.
        Assert.Empty(ZoomRequest.For(ZoomModels.EnglishPro, "en", "TypeWhisper, Hillger").Vocabulary);
    }

    [Fact]
    public async Task TranscribeAsync_SendsTheRecordingToTheFastModeWithTheLanguageModelAndTerms()
    {
        HttpRequestMessage? sent = null;
        JsonElement body = default;
        using var plugin = Plugin(async (request, ct) =>
        {
            sent = request;
            body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsByteArrayAsync(ct));
            return Json(GermanResponse);
        });
        await plugin.ActivateAsync(CreateHost([]).Object);
        await plugin.SetSettingValueAsync("selectedModel", "zoom-scribe-language");
        var wav = Wav(0.5);

        var result = await plugin.TranscribeAsync(wav, "de", false, PluginTranscriptionPrompt.Encode("ignored", ["TypeWhisper"]), CancellationToken.None);

        Assert.Equal(HttpMethod.Post, sent!.Method);
        Assert.Equal(ZoomPlugin.FastUrl, sent.RequestUri!.ToString());
        Assert.Equal("Bearer zoom-key", sent.Headers.Authorization!.ToString());
        Assert.Equal("application/json", sent.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("data:audio/wav;base64," + Convert.ToBase64String(wav), body.GetProperty("file").GetString());
        var config = body.GetProperty("config");
        Assert.Equal("zoom-scribe-de", config.GetProperty("model").GetString());
        Assert.Equal("de-DE", config.GetProperty("language").GetString());
        Assert.Equal("TypeWhisper", Assert.Single(config.GetProperty("vocabulary").GetProperty("phrases").EnumerateArray()).GetString());

        Assert.Equal("Bitte schick mir den Entwurf.", result.Text);
        // The segment's language counts when the result has none.
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(5.64, result.DurationSeconds);
        Assert.Equal(
            [("Bitte schick mir", 0.12, 2.5), ("den Entwurf.", 2.5, 5.64)],
            result.Segments.Select(static segment => (segment.Text, segment.Start, segment.End))
        );
    }

    [Fact]
    public void ParseFastResult_FallsBackToTheSegmentsAndTheRequestLanguage()
    {
        using var document = JsonDocument.Parse(
            """{"result":{"segments":[{"text":" Hola "},{"start":1,"end":2,"text":"mundo."},{"text":"Adiós."},{"start":3,"end":4,"text":" "}]}}"""
        );
        var result = ZoomPlugin.ParseFastResult(document.RootElement, ZoomRequest.For(ZoomModels.Multilingual, "es", null));
        Assert.Equal("Hola mundo. Adiós.", result.Text);
        Assert.Equal("es", result.DetectedLanguage);
        Assert.Equal(2, result.DurationSeconds);
        var segment = Assert.Single(result.Segments);
        Assert.Equal(("Hola mundo. Adiós.", 1.0, 2.0), (segment.Text, segment.Start, segment.End));

        using var detected = JsonDocument.Parse("""{"result":{"text_display":"Olá.","language":"pt-BR","segments":[]}}""");
        Assert.Equal(
            "pt",
            ZoomPlugin.ParseFastResult(detected.RootElement, ZoomRequest.For(ZoomModels.Multilingual, null, null)).DetectedLanguage
        );

        // Chinese and Japanese segments join without spaces, in subtitle segments too.
        using var chinese = JsonDocument.Parse(
            """{"result":{"segments":[{"text":"你好。"},{"start":0,"end":1,"text":"世界"},{"text":"再见"},{"start":2,"end":3,"text":"OK"}]}}"""
        );
        var cjk = ZoomPlugin.ParseFastResult(chinese.RootElement, ZoomRequest.For(ZoomModels.Multilingual, "zh", null));
        Assert.Equal("你好。世界再见 OK", cjk.Text);
        Assert.Equal(["你好。世界再见", "OK"], cjk.Segments.Select(static s => s.Text));

        using var silence = JsonDocument.Parse("""{"result":{"text_display":"","segments":[]}}""");
        Assert.Equal("", ZoomPlugin.ParseFastResult(silence.RootElement, ZoomRequest.For(ZoomModels.Multilingual, null, null)).Text);

        // Blank display text falls back to the segments; explicit silence stays empty.
        using var blankDisplay = JsonDocument.Parse("""{"result":{"text_display":" ","segments":[{"start":0,"end":1,"text":"Hola"}]}}""");
        Assert.Equal("Hola", ZoomPlugin.ParseFastResult(blankDisplay.RootElement, ZoomRequest.For(ZoomModels.Multilingual, null, null)).Text);
        foreach (var json in new[]
                 {
                     """{"result":{"segments":[]}}""",
                     """{"result":{"text_display":" ","segments":[]}}""",
                     """{"result":{"text_display":"","segments":[{"start":0,"end":1}]}}""",
                 })
        {
            using var empty = JsonDocument.Parse(json);
            Assert.Equal("", ZoomPlugin.ParseFastResult(empty.RootElement, ZoomRequest.For(ZoomModels.Multilingual, null, null)).Text);
        }

        foreach (var json in new[]
                 {
                     """{"text":"no result"}""",
                     """{"result":{}}""",
                     """{"result":{"segments":{}}}""",
                     """{"result":{"segments":[{"start":0,"end":1}]}}""",
                     """{"result":{"segments":[{"start":0,"end":1,"text":" "}]}}""",
                 })
        {
            using var broken = JsonDocument.Parse(json);
            var failure = Assert.Throws<PluginRequestException>(
                () => ZoomPlugin.ParseFastResult(broken.RootElement, ZoomRequest.For(ZoomModels.Multilingual, null, null))
            );
            Assert.Equal(PluginRequestFailureKind.OutputIncomplete, failure.FailureKind);
        }
    }

    [Theory]
    [InlineData(401, """{"message":"Invalid API key"}""", PluginRequestFailureKind.Authentication, null)]
    [InlineData(400, """{"message":"private text","reason":"UNSUPPORTED_MODEL"}""", PluginRequestFailureKind.InvalidRequest, "UNSUPPORTED_MODEL")]
    [InlineData(400, """{"reason":"has spaces and private text"}""", PluginRequestFailureKind.InvalidRequest, null)]
    [InlineData(402, "not json", PluginRequestFailureKind.RateLimit, null)]
    [InlineData(429, """{"code":124}""", PluginRequestFailureKind.RateLimit, "124")]
    [InlineData(413, "", PluginRequestFailureKind.RequestTooLarge, null)]
    [InlineData(503, "<html>private</html>", PluginRequestFailureKind.ServerError, null)]
    public async Task TranscribeAsync_ReportsTheKindAndOnlyZoomsReason(
        int status,
        string response,
        PluginRequestFailureKind kind,
        string? reason
    )
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(response, (HttpStatusCode)status)));
        await plugin.ActivateAsync(CreateHost([]).Object);

        var ex = await Assert.ThrowsAsync<PluginRequestException>(
            () => plugin.TranscribeAsync(Wav(0.1), "de", false, null, CancellationToken.None)
        );

        Assert.Equal(kind, ex.FailureKind);
        Assert.Equal(status, ex.HttpStatusCode);
        Assert.DoesNotContain("private", ex.Message);
        Assert.DoesNotContain("Invalid API key", ex.Message);
        if (reason is null)
            Assert.DoesNotContain("(", ex.Message);
        else
            Assert.Contains($"({reason})", ex.Message);
        // Out of Build Credits does not clear up on a retry.
        Assert.Equal(status is 429 or 503, ex.IsTransient);
    }

    [Fact]
    public async Task TranscribeAsync_AsksTheHostToSplitAudioOverTheBodyLimitWithoutSendingIt()
    {
        using var plugin = Offline();
        await plugin.ActivateAsync(CreateHost([]).Object);
        await plugin.SetSettingValueAsync("selectedModel", "zoom-scribe-en-pro");
        var terms = PluginTranscriptionPrompt.Encode(null, Enumerable.Range(0, 100).Select(static i => i + new string('x', 97)));

        // 45 seconds with 100 long terms still fits in one request.
        Assert.True(ZoomPlugin.FastBody(Wav(45), plugin.RequestFor("en", terms)).Length <= ZoomPlugin.MaximumBodyBytes);
        // 50 seconds is over the limit before encoding; 49 seconds only with the terms in the body.
        foreach (var seconds in new[] { 50, 49 })
        {
            var ex = await Assert.ThrowsAsync<PluginRequestException>(
                () => plugin.TranscribeAsync(Wav(seconds), "en", false, terms, CancellationToken.None)
            );
            Assert.Equal(PluginRequestFailureKind.RequestTooLarge, ex.FailureKind);
            Assert.Equal(413, ex.HttpStatusCode);
        }
    }

    [Theory]
    [InlineData(400, true, "Settings.ApiKeyValid")]
    [InlineData(200, true, "Settings.ApiKeyValid")]
    [InlineData(401, false, "Settings.ApiKeyInvalid")]
    [InlineData(403, false, "Settings.ApiKeyInvalid")]
    [InlineData(500, false, "Settings.CheckFailed")]
    public async Task ValidateAsync_TellsAValidKeyFromAnInvalidOneWithoutAudio(int status, bool success, string message)
    {
        JsonElement body = default;
        string? authorization = null;
        using var plugin = Plugin(async (request, ct) =>
        {
            authorization = request.Headers.Authorization?.ToString();
            body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsByteArrayAsync(ct));
            return Json("""{"message":"Unsupported model","reason":"UNSUPPORTED_MODEL"}""", (HttpStatusCode)status);
        });
        await plugin.ActivateAsync(CreateHost([]).Object);

        var result = await plugin.ValidateAsync();

        Assert.Equal(success, result!.IsSuccess);
        Assert.Equal(message, result.Message);
        Assert.Equal("Bearer zoom-key", authorization);
        Assert.Equal("data:audio/wav;base64,", body.GetProperty("file").GetString());
        Assert.Equal("typewhisper-key-check", body.GetProperty("config").GetProperty("model").GetString());
    }

    [Fact]
    public async Task ValidateAsync_AsksForAKeyFirst()
    {
        using var plugin = Offline();
        await plugin.ActivateAsync(CreateHost([], apiKey: null).Object);

        var result = await plugin.ValidateAsync();

        Assert.False(result!.IsSuccess);
        Assert.Equal("Settings.EnterApiKey", result.Message);
    }

    [Fact]
    public async Task Settings_SaveTheModeModelAndKey()
    {
        var settings = new Dictionary<string, object?>();
        var host = CreateHost(settings);
        using var plugin = Offline();
        await plugin.ActivateAsync(host.Object);

        await plugin.SetSettingValueAsync("transcriptionMode", "batch");
        await plugin.SetSettingValueAsync("selectedModel", "zoom-scribe-en-pro");

        Assert.False(plugin.SupportsStreaming);
        Assert.Equal("batch", settings["transcriptionMode"]);
        Assert.Equal("zoom-scribe-en-pro", settings["selectedModel"]);
        Assert.Equal("batch", await plugin.GetSettingValueAsync("transcriptionMode"));
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Once);
        Assert.Equal(
            ["live", "batch"],
            plugin.GetSettingDefinitions().Single(static d => d.Key == "transcriptionMode").Options!.Select(static o => o.Value)
        );

        using var restarted = Offline();
        await restarted.ActivateAsync(CreateHost(settings).Object);
        Assert.False(restarted.SupportsStreaming);
        Assert.Equal("zoom-scribe-en-pro", restarted.SelectedModelId);
        Assert.Throws<ArgumentException>(() => restarted.SelectModel("zoom-scribe-de"));

        await plugin.SetSettingValueAsync("api-key", " new-key ");
        host.Verify(h => h.StoreSecretAsync("api-key", "new-key"));
        await plugin.SetSettingValueAsync("api-key", "");
        host.Verify(h => h.DeleteSecretAsync("api-key"));
        Assert.False(plugin.IsConfigured);
        var missing = await Assert.ThrowsAsync<PluginRequestException>(
            () => plugin.TranscribeAsync(Wav(0.1), "en", false, null, CancellationToken.None)
        );
        Assert.Equal(PluginRequestFailureKind.Configuration, missing.FailureKind);
    }

    [Fact]
    public async Task Settings_KeepThePreviousKeyWhenTheSecretStoreFails()
    {
        var host = CreateHost(new Dictionary<string, object?>());
        host.Setup(h => h.StoreSecretAsync("api-key", It.IsAny<string>())).ThrowsAsync(new IOException("store failed"));
        host.Setup(h => h.DeleteSecretAsync("api-key")).ThrowsAsync(new IOException("delete failed"));
        using var plugin = Offline();
        await plugin.ActivateAsync(host.Object);

        await Assert.ThrowsAsync<IOException>(() => plugin.SetSettingValueAsync("api-key", "new-key"));
        Assert.Equal("zoom-key", await plugin.GetSettingValueAsync("api-key"));
        await Assert.ThrowsAsync<IOException>(() => plugin.SetSettingValueAsync("api-key", ""));
        Assert.Equal("zoom-key", await plugin.GetSettingValueAsync("api-key"));
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Never);
    }

    [Fact]
    public async Task StartStreaming_OpensALiveSessionOnlyInTheLiveMode()
    {
        ZoomRequest? opened = null;
        string? key = null;
        using var plugin = Plugin(
            (_, _) => throw new InvalidOperationException("Unexpected network call"),
            (apiKey, request, _) =>
            {
                key = apiKey;
                opened = request;
                return Task.FromException<IStreamingSession>(new IOException("fixture"));
            }
        );
        await plugin.ActivateAsync(CreateHost([]).Object);
        await plugin.SetSettingValueAsync("selectedModel", "zoom-scribe-language");

        await Assert.ThrowsAsync<IOException>(
            () => plugin.StartStreamingWithLanguageHintsAndPromptAsync([" ", "fr"], PluginTranscriptionPrompt.Encode(null, ["Lyon"]), CancellationToken.None)
        );
        Assert.Equal("zoom-key", key);
        Assert.Equal(("zoom-scribe-fr", "fr-FR"), (opened!.Model, opened.Locale));
        Assert.Equal(["Lyon"], opened.Vocabulary);

        await plugin.SetSettingValueAsync("transcriptionMode", "batch");
        Assert.False(plugin.SupportsStreaming);
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.StartStreamingAsync("fr", CancellationToken.None));
    }

    [Fact]
    public async Task LiveSession_SendsItsSettingsAfterSessionCreatedAndStreamsAfterSessionUpdated()
    {
        var transport = new ScriptedWebSocketTransport();
        var request = ZoomRequest.For(ZoomModels.Language, "de", PluginTranscriptionPrompt.Encode(null, ["TypeWhisper"]));
        var starting = WebSocketSessionPump.StartConnectedAsync(new ZoomWebSocketAdapter("key", request), transport, CancellationToken.None);

        await Task.Delay(50);
        Assert.Empty(transport.DrainSent());
        transport.EnqueueText("""{"type":"session.created"}""");
        var update = await transport.NextSentAsync();
        Assert.Equal(WebSocketMessageType.Text, update.MessageType);
        using (var document = JsonDocument.Parse(update.Payload))
        {
            var root = document.RootElement;
            Assert.Equal("session.update", root.GetProperty("type").GetString());
            Assert.Equal("pcm16", root.GetProperty("audio").GetProperty("format").GetString());
            var config = root.GetProperty("config");
            Assert.Equal("zoom-scribe-de", config.GetProperty("model").GetString());
            Assert.Equal("de-DE", config.GetProperty("language").GetString());
            Assert.True(config.GetProperty("interim_results").GetBoolean());
            Assert.Equal("TypeWhisper", Assert.Single(config.GetProperty("vocabulary").GetProperty("phrases").EnumerateArray()).GetString());
        }

        await Task.Delay(50);
        Assert.False(starting.IsCompleted);
        transport.EnqueueText("""{"type":"session.updated"}""");
        await using var pump = await starting.WaitAsync(s_timeout);

        // 100 ms frames; the rest waits for the next audio or the stop.
        await pump.SendAudioAsync(new byte[5000], CancellationToken.None).WaitAsync(s_timeout);
        var frame = await transport.NextSentAsync();
        Assert.Equal((WebSocketMessageType.Binary, ZoomWebSocketAdapter.FrameBytes), (frame.MessageType, frame.Payload.Length));
        Assert.Empty(transport.DrainSent());

        var finalize = pump.FinalizeAsync(CancellationToken.None);
        var residual = await transport.NextSentAsync();
        Assert.Equal((WebSocketMessageType.Binary, 5000 - ZoomWebSocketAdapter.FrameBytes), (residual.MessageType, residual.Payload.Length));
        var close = await transport.NextSentAsync();
        Assert.Equal("""{"type":"session.close"}""", Encoding.UTF8.GetString(close.Payload.Span));
        transport.EnqueueText("""{"type":"session.closed"}""");
        await finalize.WaitAsync(s_timeout);
    }

    [Fact]
    public async Task LiveSession_PreviewsTheWholeTranscriptAndSendsOneFinalAtSessionClosed()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartLiveAsync(transport, ZoomRequest.For(ZoomModels.Multilingual, null, null));
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        pump.TranscriptReceived += events.Enqueue;

        transport.EnqueueText("""{"type":"transcription.delta","item_id":"a","delta":"Bitte"}""");
        transport.EnqueueText("""{"type":"transcription.delta","item_id":"a","delta":"Bitte schick"}""");
        transport.EnqueueText("""{"type":"transcription.completed","item_id":"a","transcript":"Bitte schick mir","language":"de-DE"}""");
        // A late delta for a finished item changes nothing.
        transport.EnqueueText("""{"type":"transcription.delta","item_id":"a","delta":"Bitte"}""");
        transport.EnqueueText("""{"type":"transcription.delta","item_id":"b","delta":"den"}""");
        transport.EnqueueText("""{"type":"error","error":{"fatal":false,"message":"ignored"}}""");
        transport.EnqueueText("""{"type":"transcription.completed","item_id":"b","transcript":"den Entwurf."}""");

        var finalize = pump.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        transport.EnqueueText("""{"type":"session.closed"}""");
        await finalize.WaitAsync(s_timeout);

        Assert.Equal(
            [
                new StreamingTranscriptEvent("Bitte", false),
                new StreamingTranscriptEvent("Bitte schick", false),
                new StreamingTranscriptEvent("Bitte schick mir", false),
                new StreamingTranscriptEvent("Bitte schick mir den", false),
                new StreamingTranscriptEvent("Bitte schick mir den Entwurf.", false),
                new StreamingTranscriptEvent("Bitte schick mir den Entwurf.", true) { DetectedLanguage = "de" },
            ],
            events
        );
    }

    [Fact]
    public void LiveSession_JoinsChineseAndJapaneseItemsWithoutSpaces()
    {
        var adapter = new ZoomWebSocketAdapter("key", ZoomRequest.For(ZoomModels.Multilingual, "ja", null));
        Handle(adapter, """{"type":"transcription.completed","item_id":"1","transcript":"こんにちは。"}""");
        Handle(adapter, """{"type":"transcription.completed","item_id":"2","transcript":"元気です"}""");
        Handle(adapter, """{"type":"transcription.completed","item_id":"3","transcript":"OK"}""");
        Assert.Equal("こんにちは。元気です OK", adapter.CurrentText);

        // Korean is written with spaces.
        var korean = new ZoomWebSocketAdapter("key", ZoomRequest.For(ZoomModels.Multilingual, "ko", null));
        Handle(korean, """{"type":"transcription.completed","item_id":"1","transcript":"안녕하세요"}""");
        Handle(korean, """{"type":"transcription.completed","item_id":"2","transcript":"반갑습니다"}""");
        Assert.Equal("안녕하세요 반갑습니다", korean.CurrentText);
    }

    [Fact]
    public async Task LiveSession_FinalReportsThePinnedLanguageWhenZoomNamesNone()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartLiveAsync(transport, ZoomRequest.For(ZoomModels.Multilingual, "fr", null));
        var final = new TaskCompletionSource<StreamingTranscriptEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        pump.TranscriptReceived += transcript =>
        {
            if (transcript.IsFinal)
                final.TrySetResult(transcript);
        };

        transport.EnqueueText("""{"type":"transcription.completed","item_id":"a","transcript":"Bonjour."}""");
        var finalize = pump.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        transport.EnqueueText("""{"type":"session.closed"}""");
        await finalize.WaitAsync(s_timeout);

        Assert.Equal(new StreamingTranscriptEvent("Bonjour.", true) { DetectedLanguage = "fr" }, await final.Task.WaitAsync(s_timeout));
    }

    [Fact]
    public async Task LiveSession_FinalLeavesTheLanguageUnsetWhenItemsDisagree()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartLiveAsync(transport, ZoomRequest.For(ZoomModels.Multilingual, "fr", null));
        var final = new TaskCompletionSource<StreamingTranscriptEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        pump.TranscriptReceived += transcript =>
        {
            if (transcript.IsFinal)
                final.TrySetResult(transcript);
        };

        transport.EnqueueText("""{"type":"transcription.completed","item_id":"a","transcript":"Hallo.","language":"de-DE"}""");
        transport.EnqueueText("""{"type":"transcription.completed","item_id":"b","transcript":"Hello.","language":"en"}""");
        transport.EnqueueText("""{"type":"transcription.completed","item_id":"c","transcript":"Hallo.","language":"de"}""");
        var finalize = pump.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        transport.EnqueueText("""{"type":"session.closed"}""");
        await finalize.WaitAsync(s_timeout);

        Assert.Equal(new StreamingTranscriptEvent("Hallo. Hello. Hallo.", true), await final.Task.WaitAsync(s_timeout));
    }

    [Fact]
    public async Task LiveSession_SameLanguageInDifferentFormsStillAgrees()
    {
        var adapter = new ZoomWebSocketAdapter("key", ZoomRequest.For(ZoomModels.Multilingual, null, null));
        Handle(adapter, """{"type":"transcription.completed","item_id":"a","transcript":"Hallo.","language":"de-DE"}""");
        Handle(adapter, """{"type":"transcription.completed","item_id":"b","transcript":"Tschüss.","language":"DE"}""");
        await BeginCloseAsync(adapter);

        var final = Assert.Single(Handle(adapter, """{"type":"session.closed"}""").Transcripts);
        Assert.Equal("de", final.DetectedLanguage);
    }

    [Theory]
    [InlineData("""{"type":"transcription.completed","item_id":"b"}""")]
    [InlineData("""{"type":"transcription.completed","item_id":"b","transcript":null}""")]
    [InlineData("""{"type":"transcription.completed","item_id":"b","transcript":7}""")]
    [InlineData("""{"type":"transcription.completed","transcript":"den Entwurf."}""")]
    [InlineData("""{"type":"transcription.completed","item_id":"","transcript":"den Entwurf."}""")]
    public void LiveSession_FailsOnAnIncompleteCompletedItem(string completed)
    {
        var adapter = new ZoomWebSocketAdapter("key", ZoomRequest.For(ZoomModels.Multilingual, null, null));
        Handle(adapter, """{"type":"transcription.completed","item_id":"a","transcript":"Bitte schick mir"}""");
        Handle(adapter, """{"type":"transcription.delta","item_id":"b","delta":"den"}""");

        var result = Handle(adapter, completed);

        Assert.Contains("incomplete live transcript", Assert.IsType<InvalidOperationException>(result.Fault).Message);
        Assert.Empty(result.Transcripts);
        Assert.Equal("Bitte schick mir den", adapter.CurrentText);
    }

    [Fact]
    public async Task LiveSession_AcceptsAnEmptyCompletedItem()
    {
        var adapter = new ZoomWebSocketAdapter("key", ZoomRequest.For(ZoomModels.Multilingual, null, null));
        Handle(adapter, """{"type":"transcription.completed","item_id":"a","transcript":"Done."}""");
        Handle(adapter, """{"type":"transcription.delta","item_id":"b","delta":"um"}""");

        Assert.Null(Handle(adapter, """{"type":"transcription.completed","item_id":"b","transcript":""}""").Fault);
        await BeginCloseAsync(adapter);
        Assert.Equal("Done.", Assert.Single(Handle(adapter, """{"type":"session.closed"}""").Transcripts).Text);
    }

    [Fact]
    public async Task LiveSession_SilenceEndsWithoutAFinal()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartLiveAsync(transport, ZoomRequest.For(ZoomModels.Multilingual, null, null));
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        pump.TranscriptReceived += events.Enqueue;

        var finalize = pump.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        transport.EnqueueText("""{"type":"session.closed"}""");
        await finalize.WaitAsync(s_timeout);

        Assert.Empty(events);
    }

    [Fact]
    public async Task LiveSession_FailsWhenAnItemIsNeverCompleted()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartLiveAsync(transport, ZoomRequest.For(ZoomModels.Multilingual, null, null));
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        pump.TranscriptReceived += events.Enqueue;

        transport.EnqueueText("""{"type":"transcription.completed","item_id":"a","transcript":"Done."}""");
        transport.EnqueueText("""{"type":"transcription.delta","item_id":"b","delta":"Half"}""");
        var finalize = pump.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        transport.EnqueueText("""{"type":"session.closed"}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => finalize.WaitAsync(s_timeout));
        Assert.Contains("before the final transcript was confirmed", ex.Message);
        Assert.DoesNotContain(events, static transcript => transcript.IsFinal);
    }

    [Fact]
    public async Task LiveSession_FailsWhenZoomClosesTheSessionBeforeTheStop()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartLiveAsync(transport, ZoomRequest.For(ZoomModels.Multilingual, null, null));

        transport.EnqueueText("""{"type":"session.closed"}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WaitForFaultThenFinalizeAsync(pump)
        );
        Assert.Contains("before the dictation ended", ex.Message);
    }

    [Fact]
    public async Task LiveSession_FatalErrorKeepsOnlyZoomsCode()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartLiveAsync(transport, ZoomRequest.For(ZoomModels.Multilingual, null, null));

        transport.EnqueueText("""{"type":"error","error":{"code":"INVALID_AUDIO","message":"private text"}}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => WaitForFaultThenFinalizeAsync(pump));
        Assert.Contains("(INVALID_AUDIO)", ex.Message);
        Assert.DoesNotContain("private", ex.Message);
    }

    [Fact]
    public async Task LiveSession_ErrorBeforeSessionCreatedFailsTheStartAtOnce()
    {
        var transport = new ScriptedWebSocketTransport();
        var starting = WebSocketSessionPump.StartConnectedAsync(
            new ZoomWebSocketAdapter("key", ZoomRequest.For(ZoomModels.Multilingual, null, null)),
            transport,
            CancellationToken.None
        );

        transport.EnqueueText("""{"type":"error","error":{"reason":"UNSUPPORTED_MODEL"}}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => starting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("(UNSUPPORTED_MODEL)", ex.Message);
        Assert.Empty(transport.DrainSent());
    }

    [Fact]
    public async Task LiveSession_GivesUpWhenZoomNeverCreatesTheSession()
    {
        var transport = new ScriptedWebSocketTransport();
        var starting = WebSocketSessionPump.StartConnectedAsync(
            new ZoomWebSocketAdapter("key", ZoomRequest.For(ZoomModels.Multilingual, null, null), TimeSpan.FromMilliseconds(100)),
            transport,
            CancellationToken.None
        );

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => starting.WaitAsync(s_timeout));
        Assert.Contains("did not start", ex.Message);
        Assert.Empty(transport.DrainSent());
    }

    private static async Task<WebSocketSessionPump> StartLiveAsync(ScriptedWebSocketTransport transport, ZoomRequest request)
    {
        var starting = WebSocketSessionPump.StartConnectedAsync(new ZoomWebSocketAdapter("key", request), transport, CancellationToken.None);
        transport.EnqueueText("""{"type":"session.created"}""");
        await transport.NextSentAsync();
        transport.EnqueueText("""{"type":"session.updated"}""");
        return await starting.WaitAsync(s_timeout);
    }

    private static async Task WaitForFaultThenFinalizeAsync(WebSocketSessionPump pump)
    {
        var deadline = DateTime.UtcNow + s_timeout;
        while (pump.State != WebSocketSessionState.Faulted && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await pump.FinalizeAsync(CancellationToken.None).WaitAsync(s_timeout);
    }

    private static WebSocketInboundResult Handle(ZoomWebSocketAdapter adapter, string json) =>
        adapter.HandleMessage(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json));

    private static async Task BeginCloseAsync(ZoomWebSocketAdapter adapter) =>
        await adapter.BeginFinalizeAsync(CancellationToken.None);

    private static ZoomPlugin Plugin(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        Func<string, ZoomRequest, CancellationToken, Task<IStreamingSession>>? connectLive = null
    ) =>
        new(new HttpClient(new Handler(respond)), connectLive);

    private static ZoomPlugin Offline() =>
        Plugin((_, _) => throw new InvalidOperationException("Unexpected network call"));

    private static Mock<IPluginHostServices> CreateHost(Dictionary<string, object?> settings, string? apiKey = "zoom-key")
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.LoadSecretAsync("api-key")).ReturnsAsync(apiKey);
        host.Setup(h => h.GetSetting<string>(It.IsAny<string>()))
            .Returns((string key) => settings.GetValueOrDefault(key) as string);
        host.Setup(h => h.SetSetting(It.IsAny<string>(), It.IsAny<It.IsAnyType>()))
            .Callback(new InvocationAction(invocation =>
                settings[(string)invocation.Arguments[0]] = invocation.Arguments[1]));
        return host;
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static byte[] Wav(double seconds)
    {
        var data = (int)(seconds * 32000);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + data);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16000);
        writer.Write(32000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(data);
        writer.Write(new byte[data]);
        return stream.ToArray();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
