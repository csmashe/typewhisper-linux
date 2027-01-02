using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Moq;
using TypeWhisper.Linux.Services;
using TypeWhisper.Plugin.AssemblyAi;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class AssemblyAiPluginTests
{
    [Fact]
    public Task RequestFailures_AreClassified() =>
        ProviderFailureAssertions.VerifyAsync<AssemblyAiPlugin>();

    [Theory]
    [InlineData(true, """["Washington, D.C.","TypeWhisper"]""")]
    [InlineData(false, null)]
    public async Task TranscribeAsync_SendsDictionaryTermsWholeOnlyWhenEnabled(bool enabled, string? expectedKeyterms)
    {
        string? submitBody = null;
        using var httpClient = new HttpClient(new CapturingHandler((request, body) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v2/upload":
                    return Json("""{"upload_url":"https://cdn.example/audio"}""");
                case "/v2/transcript":
                    submitBody = body;
                    return Json("""{"id":"t1"}""");
                default:
                    return Json("""{"status":"completed","text":"ok","audio_duration":1.5,"language_code":"de"}""");
            }
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        await sut.SetSettingValueAsync("useDictionaryTerms", enabled ? "true" : "false");
        await sut.SetSettingValueAsync("transcriptionMode", "async");

        var prompt = PluginTranscriptionPrompt.Encode("Prompt text", ["Washington, D.C.", "TypeWhisper"]);
        var result = await sut.TranscribeAsync([1, 2, 3], "de", false, prompt, CancellationToken.None);

        Assert.Equal("ok", result.Text);
        using var body = JsonDocument.Parse(submitBody!);
        var root = body.RootElement;
        Assert.Equal("https://cdn.example/audio", root.GetProperty("audio_url").GetString());
        Assert.Equal("""["assemblyai-stt-3-7","universal-2"]""", root.GetProperty("speech_models").GetRawText());
        Assert.False(root.GetProperty("disfluencies").GetBoolean());
        Assert.Equal("de", root.GetProperty("language_code").GetString());
        Assert.False(root.TryGetProperty("prompt", out _));
        Assert.Equal(
            expectedKeyterms,
            root.TryGetProperty("keyterms_prompt", out var keyterms) ? keyterms.GetRawText() : null);
    }

    [Fact]
    public async Task TranscribeAsync_KeepsTheModelChosenAtStartWhenSettingsChangeDuringUpload()
    {
        string? submitBody = null;
        var handler = new CapturingHandler((request, body) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v2/upload":
                    return Json("""{"upload_url":"https://cdn.example/audio"}""");
                case "/v2/transcript":
                    submitBody = body;
                    return Json("""{"id":"t1"}""");
                default:
                    return Json("""{"status":"completed","text":"ok"}""");
            }
        });
        using var httpClient = new HttpClient(handler);
        using var sut = new AssemblyAiPlugin(httpClient);
        // ReSharper disable once AccessToDisposedClosure -- runs during TranscribeAsync, before sut is disposed.
        handler.OnUpload = () => sut.SelectModel("universal-2");
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        await sut.SetSettingValueAsync("useDictionaryTerms", "true");

        var prompt = PluginTranscriptionPrompt.Encode(null, Enumerable.Range(0, 300).Select(i => $"Term{i}"));
        await sut.TranscribeAsync([1, 2, 3], null, false, prompt, CancellationToken.None);

        using var body = JsonDocument.Parse(submitBody!);
        Assert.Equal("""["assemblyai-stt-3-7","universal-2"]""", body.RootElement.GetProperty("speech_models").GetRawText());
        Assert.Equal(300, body.RootElement.GetProperty("keyterms_prompt").GetArrayLength());
    }

    private const string PromptTooLongJob =
        """
        {"status":"error","error":"The prompt is too long for the model. Your prompt has 2956 text tokens, but the maximum allowed is 2672 text tokens. Please shorten your prompt."}
        """;

    [Theory]
    [InlineData(900, 0)]
    [InlineData(200, 40)]
    public async Task TranscribeAsync_CapsTheKeytermTextOfAsyncStt37Jobs(int termCount, int termLength)
    {
        var terms = Enumerable.Range(0, termCount).Select(i => $"Term{i:D3}".PadRight(termLength, 'x')).ToList();
        var api = new AsyncApi("""{"status":"completed","text":"ok"}""");

        await api.TranscribeAsync("assemblyai-stt-3-7", terms);

        var sent = Keyterms(Assert.Single(api.Submits));
        Assert.Equal(terms.Take(sent.Count), sent);
        Assert.InRange(sent.Sum(static term => term.Length), 4000 - terms[0].Length + 1, 4000);
    }

    [Fact]
    public async Task TranscribeAsync_DoesNotCapTheKeytermTextOfUniversal2Jobs()
    {
        var terms = Enumerable.Range(0, 200).Select(i => $"Term{i:D3}".PadRight(40, 'x')).ToList();
        var api = new AsyncApi("""{"status":"completed","text":"ok"}""");

        await api.TranscribeAsync("universal-2", terms);

        Assert.Equal(terms, Keyterms(Assert.Single(api.Submits)));
    }

    [Fact]
    public async Task TranscribeAsync_DoesNotCapTheKeytermTextOfSyncRequests()
    {
        var terms = Enumerable.Range(0, 100).Select(i => $"Term{i:D3}".PadRight(80, 'x')).ToList();
        string? syncBody = null;
        using var httpClient = new HttpClient(new CapturingHandler((_, body) =>
        {
            syncBody = body;
            return Json("""{"text":"ok"}""");
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        await sut.SetSettingValueAsync("useDictionaryTerms", "true");

        await sut.TranscribeAsync(
            CreateWav(TimeSpan.FromSeconds(1)), "en", false, PluginTranscriptionPrompt.Encode(null, terms), CancellationToken.None);

        Assert.Contains($"\"keyterms_prompt\":{JsonSerializer.Serialize(terms)}", syncBody);
    }

    [Fact]
    public async Task TranscribeAsync_RetriesATooLongPromptOnceWithoutKeyterms()
    {
        var api = new AsyncApi(
            PromptTooLongJob,
            """
            {"status":"completed","text":"plain","utterances":[{"speaker":"A","text":"Hallo","start":0,"end":500}]}
            """);

        var result = await api.TranscribeAsync("assemblyai-stt-3-7", ["Acme"], speakerLabels: true);

        Assert.Equal("Speaker A: Hallo", result.Text);
        Assert.Equal(2, api.Submits.Count);
        Assert.Equal(["Acme"], Keyterms(api.Submits[0]));
        // The retry differs only in its upload and the missing keyterms.
        Assert.Equal(
            api.Submits[0].Replace(",\"keyterms_prompt\":[\"Acme\"]", "").Replace("audio1", "audio2"),
            api.Submits[1]);
        Assert.Contains("\"language_code\":\"de\"", api.Submits[1]);
        Assert.Contains("\"speaker_labels\":true", api.Submits[1]);
        api.Host.Verify(h => h.Log(PluginLogLevel.Warning, It.IsAny<string>()), Times.Once);
    }

    [Theory]
    [InlineData(PromptTooLongJob, "The prompt is too long")]
    [InlineData("""{"status":"error","error":"Audio file is corrupt"}""", "Audio file is corrupt")]
    public async Task TranscribeAsync_ReportsTheSecondFailureWithoutAThirdJob(string secondJob, string expected)
    {
        var api = new AsyncApi(PromptTooLongJob, secondJob);

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => api.TranscribeAsync("assemblyai-stt-3-7", ["Acme"]));

        Assert.Equal(PluginRequestFailureKind.InvalidRequest, ex.FailureKind);
        Assert.Contains(expected, ex.Message);
        Assert.Equal(2, api.Submits.Count);
    }

    [Fact]
    public async Task TranscribeAsync_RetriesOnceWhenTheSubmissionIsRejectedAsTooLong()
    {
        var recovered = new AsyncApi("", """{"status":"completed","text":"ok"}""") { RejectedSubmits = 1 };
        Assert.Equal("ok", (await recovered.TranscribeAsync("assemblyai-stt-3-7", ["Acme"])).Text);
        Assert.Equal(2, recovered.Submits.Count);
        Assert.DoesNotContain("keyterms_prompt", recovered.Submits[1]);

        var rejected = new AsyncApi { RejectedSubmits = 3 };
        var ex = await Assert.ThrowsAsync<PluginRequestException>(() =>
            rejected.TranscribeAsync("assemblyai-stt-3-7", ["Acme"]));
        Assert.Contains("prompt is too long", ex.Message);
        Assert.Equal(2, rejected.Submits.Count);
    }

    [Theory]
    // Another failure, then a prompt that is too long although no keyterms were sent.
    [InlineData("""{"status":"error","error":"Audio file is too long"}""", "Acme")]
    [InlineData(PromptTooLongJob, null)]
    public async Task TranscribeAsync_DoesNotRetryJobsThatKeytermsDidNotFail(string job, string? term)
    {
        var api = new AsyncApi(job);

        await Assert.ThrowsAsync<PluginRequestException>(() =>
            api.TranscribeAsync("assemblyai-stt-3-7", term is null ? [] : [term]));

        Assert.Single(api.Submits);
    }

    [Fact]
    public async Task TranscribeAsync_StopsWhenCancelledDuringTheRetry()
    {
        using var cts = new CancellationTokenSource();
        var api = new AsyncApi(PromptTooLongJob, """{"status":"completed","text":"ok"}""") { OnSecondSubmit = cts.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            api.TranscribeAsync("assemblyai-stt-3-7", ["Acme"], ct: cts.Token));

        Assert.Equal(2, api.Submits.Count);
        // One for the first job, and one that finds the cancelled job ended before it is deleted.
        Assert.Equal(["1", "2"], api.Polls);
        Assert.Equal(["1", "2"], api.Deletes.Order());
    }

    [Fact]
    public void CreateSubmitBody_OmitsKeytermsWhenThereAreNone()
    {
        var body = AssemblyAiPlugin.CreateSubmitBody(
            new AssemblyAiPlugin.SubmitOptions("https://cdn.example/audio", ["universal-2"], null, []));

        Assert.True((bool)body["language_detection"]);
        Assert.False((bool)body["disfluencies"]);
        Assert.False(body.ContainsKey("keyterms_prompt"));
        Assert.False(body.ContainsKey("speaker_labels"));
    }

    [Fact]
    public void KeytermsFor_IgnoresPromptTextAndLegacyCommaPrompts()
    {
        Assert.Empty(AssemblyAiPlugin.KeytermsFor("Acme, Beta", true, AssemblyAiPlugin.BudgetFor("assemblyai-stt-3-7")));
        Assert.Equal(
            ["Acme"],
            AssemblyAiPlugin.KeytermsFor(
                PluginTranscriptionPrompt.Encode("Beta, Gamma", ["Acme"]),
                true,
                AssemblyAiPlugin.BudgetFor("assemblyai-stt-3-7")));
    }

    [Fact]
    public void KeytermsFor_DropsPhrasesOverSixWordsAndCapsTotalWordsPerModel()
    {
        var terms = Enumerable.Range(0, 600).Select(i => $"alpha{i} beta{i}").Prepend("one two three four five six seven");
        var prompt = PluginTranscriptionPrompt.Encode(null, terms);

        var pro = AssemblyAiPlugin.KeytermsFor(prompt, true, AssemblyAiPlugin.BudgetFor("assemblyai-stt-3-7"));
        var universal2 = AssemblyAiPlugin.KeytermsFor(prompt, true, AssemblyAiPlugin.BudgetFor("universal-2"));

        Assert.Equal(500, pro.Count);
        Assert.Equal("alpha0 beta0", pro[0]);
        Assert.Equal(100, universal2.Count);
        Assert.Equal("alpha99 beta99", universal2[^1]);
    }

    [Fact]
    public void DictionaryTermsBudget_FollowsSelectedModel()
    {
        using var sut = new AssemblyAiPlugin();

        Assert.Equal(1000, sut.DictionaryTermsBudget.MaxTerms);
        sut.SelectModel("universal-2");
        Assert.Equal(200, sut.DictionaryTermsBudget.MaxTerms);
        Assert.Equal(6, sut.DictionaryTermsBudget.MaxWordsPerTerm);
    }

    [Fact]
    public void KeytermsFor_RejectsMalformedEnvelope()
    {
        Assert.Throws<FormatException>(() =>
            AssemblyAiPlugin.KeytermsFor(
                PluginTranscriptionPrompt.EnvelopePrefix + "{\"text\":\"x\"}",
                true,
                AssemblyAiPlugin.BudgetFor(null)));
    }

    [Fact]
    public async Task StreamingUri_CarriesKeytermsAsJsonArray()
    {
        var keyterms = AssemblyAiPlugin.StreamingKeytermsFor(
            PluginTranscriptionPrompt.Encode(null, ["Washington, D.C.", "Zoë & Co", new string('x', 51)]),
            true);
        var options = await new AssemblyAiWebSocketAdapter("key", "de", keyterms)
            .GetConnectionOptionsAsync(CancellationToken.None);

        var query = System.Web.HttpUtility.ParseQueryString(options.Uri.Query);
        Assert.Equal("assemblyai-stt-3-7-realtime-agent", query["speech_model"]);
        var keytermsPrompt = JsonSerializer.Deserialize<string[]>(query["keyterms_prompt"]!);
        Assert.NotNull(keytermsPrompt);
        Assert.Equal(["Washington, D.C.", "Zoë & Co"], keytermsPrompt);
    }

    [Fact]
    public async Task StreamingUri_OmitsKeytermsWhenDisabledOrEmpty()
    {
        var prompt = PluginTranscriptionPrompt.Encode(null, ["Acme"]);
        var options = await new AssemblyAiWebSocketAdapter("key", "en", AssemblyAiPlugin.StreamingKeytermsFor(prompt, false))
            .GetConnectionOptionsAsync(CancellationToken.None);

        Assert.DoesNotContain("keyterms_prompt", options.Uri.Query);
    }

    [Theory]
    // 150 two-word terms fit the recorded-audio budget, but a stream takes only 100 terms.
    [InlineData("assemblyai-stt-3-7", 150, true, false, true)]
    // Universal-2 has no live sessions.
    [InlineData("universal-2", 150, true, false, false)]
    [InlineData("assemblyai-stt-3-7", 10, true, true, false)]
    [InlineData("assemblyai-stt-3-7", 150, false, true, false)]
    public async Task StreamingForPrompt_PreviewsWhenTheStreamWouldDropTerms(
        string model, int termCount, bool useDictionaryTerms, bool streams, bool previews)
    {
        using var sut = new AssemblyAiPlugin();
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        sut.SelectModel(model);
        await sut.SetSettingValueAsync("useDictionaryTerms", useDictionaryTerms ? "true" : "false");
        var prompt = PluginTranscriptionPrompt.Encode(null, Enumerable.Range(0, termCount).Select(i => $"Term {i}"));

        Assert.Equal(streams, sut.SupportsStreamingForPrompt(prompt));
        Assert.Equal(previews, sut.SupportsStreamingPreviewForPrompt(prompt));
    }

    [Fact]
    public async Task StreamingForPrompt_IsFalseWithSpeakerLabels()
    {
        using var sut = new AssemblyAiPlugin();
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        await sut.SetSettingValueAsync("speakerLabels", "true");

        Assert.False(sut.SupportsStreamingForPrompt(null));
        Assert.False(sut.SupportsStreamingPreviewForPrompt(null));
    }

    [Fact]
    public void StreamingKeytermsFor_LimitsCountAndEncodedLength()
    {
        var shortTerms = PluginTranscriptionPrompt.Encode(null, Enumerable.Range(0, 150).Select(i => $"Term {i}"));
        Assert.Equal(100, AssemblyAiPlugin.StreamingKeytermsFor(shortTerms, true).Count);

        // Each 50-character non-ASCII term escapes to several hundred URL characters.
        var wideTerms = PluginTranscriptionPrompt.Encode(
            null,
            Enumerable.Range(0, 100).Select(i => $"{i:D3}" + new string('ü', 47)));
        var limited = AssemblyAiPlugin.StreamingKeytermsFor(wideTerms, true);

        var next = $"{limited.Count:D3}" + new string('ü', 47);
        Assert.InRange(limited.Count, 1, 99);
        Assert.Equal("000", limited[0][..3]);
        Assert.True(EncodedLength(limited) <= AssemblyAiPlugin.MaxStreamingKeytermsQueryLength);
        Assert.True(EncodedLength([.. limited, next]) > AssemblyAiPlugin.MaxStreamingKeytermsQueryLength);
    }

    [Fact]
    public async Task UseDictionaryTerms_DefaultsOffAndPersists()
    {
        var settings = new Dictionary<string, object?>();
        using var sut = new AssemblyAiPlugin();
        await sut.ActivateAsync(CreateHost(settings).Object);

        Assert.False(sut.SupportsStructuredDictionaryTerms);
        Assert.Equal("false", await sut.GetSettingValueAsync("useDictionaryTerms"));

        await sut.SetSettingValueAsync("useDictionaryTerms", "true");

        Assert.True(sut.SupportsStructuredDictionaryTerms);
        Assert.Equal(true, settings["useDictionaryTerms"]);

        using var reloaded = new AssemblyAiPlugin();
        await reloaded.ActivateAsync(CreateHost(settings).Object);
        Assert.True(reloaded.SupportsStructuredDictionaryTerms);
    }

    [Fact]
    public void Catalog_ListsAssemblyAiStt37FirstAndRecommended()
    {
        using var sut = new AssemblyAiPlugin();

        Assert.Equal(["assemblyai-stt-3-7", "universal-2"], sut.TranscriptionModels.Select(model => model.Id));
        Assert.True(sut.TranscriptionModels[0].IsRecommended);
        Assert.False(sut.TranscriptionModels[1].IsRecommended);
        Assert.Equal(32, sut.TranscriptionModels[0].LanguageCount);
        Assert.Equal("assemblyai-stt-3-7", sut.SelectedModelId);
    }

    [Theory]
    [InlineData("universal-3-pro", "assemblyai-stt-3-7")]
    [InlineData("universal-3-5-pro", "assemblyai-stt-3-7")]
    [InlineData("retired-model", "assemblyai-stt-3-7")]
    [InlineData("universal-2", "universal-2")]
    public async Task ActivateAsync_MovesRetiredOrUnknownSavedModelsToTheDefault(string saved, string expected)
    {
        var settings = new Dictionary<string, object?> { ["selectedModel"] = saved };
        using var sut = new AssemblyAiPlugin();

        await sut.ActivateAsync(CreateHost(settings).Object);

        Assert.Equal(expected, sut.SelectedModelId);
        Assert.Equal(expected, settings["selectedModel"]);
    }

    [Theory]
    [InlineData("universal-3-pro")]
    [InlineData("universal-3-5-pro")]
    public void SelectModel_AcceptsTheRetiredProIdsAndRejectsUnknownIds(string retired)
    {
        using var sut = new AssemblyAiPlugin();
        sut.SelectModel("universal-2");

        sut.SelectModel(retired);

        Assert.Equal("assemblyai-stt-3-7", sut.SelectedModelId);
        Assert.Throws<ArgumentException>(() => sut.SelectModel("universal-3"));
    }

    [Theory]
    [InlineData("universal-3-pro", "assemblyai-stt-3-7")]
    [InlineData("universal-3-5-pro", "assemblyai-stt-3-7")]
    [InlineData("universal-2", "universal-2")]
    public void RequestsNamingARetiredProId_ResolveToTheDefault(string requested, string expected)
    {
        using var sut = new AssemblyAiPlugin();

        var (engine, model) = Assert.Single(ModelManagerService.FindTranscriptionModels([sut], requested));

        Assert.Same(sut, engine);
        Assert.Equal(expected, model.Id);
        Assert.Equal(expected, ModelManagerService.FindTranscriptionModel(sut.TranscriptionModels, requested)?.Id);
        Assert.Equal(
            ModelManagerService.GetPluginModelId(sut.PluginId, expected),
            ModelManagerService.ResolveCurrentModelId([sut], ModelManagerService.GetPluginModelId(sut.PluginId, requested)));
    }

    [Fact]
    public void SupportedLanguages_FollowSelectedModel()
    {
        using var sut = new AssemblyAiPlugin();

        Assert.Contains("yue", sut.SupportedLanguages);
        Assert.DoesNotContain("pl", sut.SupportedLanguages);
        sut.SelectModel("universal-2");
        Assert.Contains("pl", sut.SupportedLanguages);
    }

    [Theory]
    [InlineData("assemblyai-stt-3-7-realtime-agent", null, "assemblyai-stt-3-7-realtime-agent", null)]
    [InlineData("assemblyai-stt-3-7-realtime", "en-US", "assemblyai-stt-3-7-realtime", """["en"]""")]
    [InlineData("assemblyai-stt-3-7-realtime-agent", "ja", "assemblyai-stt-3-7-realtime-agent", """["ja"]""")]
    // Universal-Streaming retires on 1 February 2027; anything else streams to the default live model.
    [InlineData("universal-streaming-multilingual", "de", "assemblyai-stt-3-7-realtime-agent", """["de"]""")]
    public async Task StreamingUri_NamesTheLiveModel(
        string liveModel,
        string? language,
        string expectedSpeechModel,
        string? expectedLanguageCodes)
    {
        var options = await new AssemblyAiWebSocketAdapter("key", language, null, liveModel)
            .GetConnectionOptionsAsync(CancellationToken.None);

        var query = System.Web.HttpUtility.ParseQueryString(options.Uri.Query);
        Assert.Equal(expectedSpeechModel, query["speech_model"]);
        Assert.Equal("pcm_s16le", query["encoding"]);
        Assert.Equal(expectedLanguageCodes, query["language_codes"]);
        Assert.Null(query["format_turns"]);
        Assert.Equal("true", query["language_detection"]);
    }

    [Fact]
    public async Task StartStreaming_RejectsUniversal2AndLanguagesWithoutLiveSessionsBeforeConnecting()
    {
        using var universal2 = new AssemblyAiPlugin();
        await universal2.ActivateAsync(CreateHost(new Dictionary<string, object?> { ["selectedModel"] = "universal-2" }).Object);

        Assert.False(universal2.SupportsStreaming);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            universal2.StartStreamingWithLanguageHintsAndPromptAsync(["en"], null, CancellationToken.None));

        using var stt37 = new AssemblyAiPlugin();
        await stt37.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            stt37.StartStreamingWithLanguageHintsAndPromptAsync(["pl"], null, CancellationToken.None));
    }

    [Fact]
    public async Task SelectModel_ReportsTheStreamingChangeToTheHost()
    {
        var host = CreateHost(new Dictionary<string, object?>());
        using var sut = new AssemblyAiPlugin();
        await sut.ActivateAsync(host.Object);

        sut.SelectModel("universal-2");
        Assert.False(sut.SupportsStreaming);
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Once);

        sut.SelectModel("universal-2");
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Once);

        sut.SelectModel("assemblyai-stt-3-7");
        Assert.True(sut.SupportsStreaming);
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Exactly(2));
    }

    [Fact]
    public async Task LiveModel_DefaultsToRealtimeAgentAndPersists()
    {
        var settings = new Dictionary<string, object?>();
        using var sut = new AssemblyAiPlugin();
        await sut.ActivateAsync(CreateHost(settings).Object);

        Assert.Equal("assemblyai-stt-3-7-realtime-agent", await sut.GetSettingValueAsync("liveModel"));

        await sut.SetSettingValueAsync("liveModel", "assemblyai-stt-3-7-realtime");

        Assert.Equal("assemblyai-stt-3-7-realtime", settings["liveModel"]);
        using var reloaded = new AssemblyAiPlugin();
        await reloaded.ActivateAsync(CreateHost(settings).Object);
        Assert.Equal("assemblyai-stt-3-7-realtime", await reloaded.GetSettingValueAsync("liveModel"));

        settings["liveModel"] = "universal-streaming-english";
        using var unknown = new AssemblyAiPlugin();
        await unknown.ActivateAsync(CreateHost(settings).Object);
        Assert.Equal("assemblyai-stt-3-7-realtime-agent", await unknown.GetSettingValueAsync("liveModel"));

        var definition = sut.GetSettingDefinitions().Single(static setting => setting.Key == "liveModel");
        Assert.Equal(
            ["assemblyai-stt-3-7-realtime-agent", "assemblyai-stt-3-7-realtime"],
            definition.Options!.Select(static option => option.Value));
    }

    [Fact]
    public async Task SpeakerLabels_DefaultOffAndDisableStreamingWhenOn()
    {
        var settings = new Dictionary<string, object?>();
        var host = CreateHost(settings);
        using var sut = new AssemblyAiPlugin();
        await sut.ActivateAsync(host.Object);

        Assert.True(sut.SupportsStreaming);
        Assert.Equal("false", await sut.GetSettingValueAsync("speakerLabels"));

        await sut.SetSettingValueAsync("speakerLabels", "true");

        Assert.False(sut.SupportsStreaming);
        Assert.Equal(true, settings["speakerLabels"]);
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Once);

        using var reloaded = new AssemblyAiPlugin();
        await reloaded.ActivateAsync(CreateHost(settings).Object);
        Assert.False(reloaded.SupportsStreaming);
    }

    [Fact]
    public async Task TranscribeAsync_WithSpeakerLabelsReturnsLabelledUtterances()
    {
        string? submitBody = null;
        using var httpClient = new HttpClient(new CapturingHandler((request, body) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v2/upload":
                    return Json("""{"upload_url":"https://cdn.example/audio"}""");
                case "/v2/transcript":
                    submitBody = body;
                    return Json("""{"id":"t1"}""");
                default:
                    return Json("""
                        {"status":"completed","text":"Hello there. Hi.","audio_duration":3,
                         "utterances":[
                           {"speaker":"A","text":"Hello there.","start":0,"end":1500},
                           {"speaker":"B","text":"Hi.","start":1600,"end":3400},
                           {"speaker":"C","text":"","start":3400,"end":3500}]}
                        """);
            }
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        await sut.SetSettingValueAsync("speakerLabels", "true");

        var result = await sut.TranscribeAsync([1, 2, 3], null, false, null, CancellationToken.None);

        using var body = JsonDocument.Parse(submitBody!);
        Assert.True(body.RootElement.GetProperty("speaker_labels").GetBoolean());
        Assert.Equal("Speaker A: Hello there.\nSpeaker B: Hi.", result.Text);
        Assert.Equal(2, result.Segments.Count);
        Assert.Equal(1.6, result.Segments[1].Start, 3);
        Assert.Equal(3.4, result.DurationSeconds, 3);
    }

    [Fact]
    public void ParseCompleted_KeepsThePlainTextWhenAnUtteranceHasInvalidTiming()
    {
        using var doc = JsonDocument.Parse("""
            {"status":"completed","text":"Hello there. Hi.","utterances":[
              {"speaker":"A","text":"Hello there.","start":0,"end":1500},
              {"speaker":"B","text":"Hi.","start":3400,"end":1600}]}
            """);

        var result = AssemblyAiPlugin.ParseCompleted(doc.RootElement, true);

        Assert.Equal("Hello there. Hi.", result.Text);
        Assert.Empty(result.Segments);
    }

    [Fact]
    public void ParseCompleted_AcceptsNullTextAndRejectsMissingText()
    {
        using var silent = JsonDocument.Parse("""{"status":"completed","text":null}""");
        using var missing = JsonDocument.Parse("""{"status":"completed"}""");

        Assert.Equal("", AssemblyAiPlugin.ParseCompleted(silent.RootElement, false).Text);
        var ex = Assert.Throws<PluginRequestException>(() => AssemblyAiPlugin.ParseCompleted(missing.RootElement, false));
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, ex.FailureKind);
    }

    [Theory]
    [InlineData("""{"upload_url":"http://cdn.example/audio"}""", null, PluginRequestFailureKind.OutputIncomplete)]
    [InlineData("""["https://cdn.example/audio"]""", null, PluginRequestFailureKind.OutputIncomplete)]
    [InlineData("""{"upload_url":"https://cdn.example/audio"}""", """{"status":"paused"}""", PluginRequestFailureKind.OutputIncomplete)]
    [InlineData("""{"upload_url":"https://cdn.example/audio"}""", """{"status":"error","error":"Audio too short"}""", PluginRequestFailureKind.InvalidRequest)]
    public async Task TranscribeAsync_RejectsInvalidProviderResponses(
        string uploadResponse,
        string? pollResponse,
        PluginRequestFailureKind expected)
    {
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
            request.RequestUri!.AbsolutePath switch
            {
                "/v2/upload" => Json(uploadResponse),
                "/v2/transcript" => Json("""{"id":"t1"}"""),
                _ => Json(pollResponse!),
            }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        await sut.SetSettingValueAsync("transcriptionMode", "async");

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([1, 2, 3], null, false, null, CancellationToken.None));

        Assert.Equal(expected, ex.FailureKind);
        if (expected == PluginRequestFailureKind.InvalidRequest)
            Assert.Contains("Audio too short", ex.Message);
    }

    [Fact]
    public void StreamingTurns_SkipARedeliveredFinalAndReportTheDetectedLanguage()
    {
        var adapter = new AssemblyAiWebSocketAdapter("key", null);

        var partial = Handle(adapter, """{"type":"Turn","turn_order":0,"transcript":"hola","end_of_turn":false,"turn_is_formatted":false}""");
        var final = Handle(adapter, """{"type":"Turn","turn_order":0,"transcript":"Hola.","end_of_turn":true,"turn_is_formatted":true,"language_code":"es"}""");
        var repeated = Handle(adapter, """{"type":"Turn","turn_order":0,"transcript":"Hola.","end_of_turn":true,"turn_is_formatted":true,"language_code":"es"}""");
        var next = Handle(adapter, """{"type":"Turn","turn_order":1,"transcript":"Hola.","end_of_turn":true,"turn_is_formatted":true}""");
        var termination = Handle(adapter, """{"type":"Termination"}""");

        Assert.False(Assert.Single(partial.Transcripts).IsFinal);
        var finalEvent = Assert.Single(final.Transcripts);
        Assert.True(finalEvent.IsFinal);
        Assert.Equal("es", finalEvent.DetectedLanguage);
        Assert.Empty(repeated.Transcripts);
        Assert.True(Assert.Single(next.Transcripts).IsFinal);
        Assert.Null(termination.Fault);
        Assert.Equal(WebSocketSessionSignal.Terminal, termination.Signals);
    }

    [Fact]
    public void StreamingTurns_FaultWhenUnconfirmedTextWouldBeLost()
    {
        var terminated = new AssemblyAiWebSocketAdapter("key", null);
        Handle(terminated, """{"type":"Turn","turn_order":0,"transcript":"hello","end_of_turn":false,"turn_is_formatted":false}""");
        Assert.NotNull(Handle(terminated, """{"type":"Termination"}""").Fault);

        var skipped = new AssemblyAiWebSocketAdapter("key", null);
        Handle(skipped, """{"type":"Turn","turn_order":0,"transcript":"hello","end_of_turn":true,"turn_is_formatted":false}""");
        Assert.NotNull(Handle(skipped, """{"type":"Turn","turn_order":1,"transcript":"next","end_of_turn":false,"turn_is_formatted":false}""").Fault);

        var reordered = new AssemblyAiWebSocketAdapter("key", null);
        Handle(reordered, """{"type":"Turn","turn_order":2,"transcript":"Two.","end_of_turn":true,"turn_is_formatted":true}""");
        Assert.NotNull(Handle(reordered, """{"type":"Turn","turn_order":1,"transcript":"One.","end_of_turn":true,"turn_is_formatted":true}""").Fault);

        var missingOrder = new AssemblyAiWebSocketAdapter("key", null);
        Assert.NotNull(Handle(missingOrder, """{"type":"Turn","transcript":"x","end_of_turn":true,"turn_is_formatted":true}""").Fault);
    }

    [Fact]
    public void StreamingTurns_AcceptAnEmptyUnfinishedClosingTurn()
    {
        var adapter = new AssemblyAiWebSocketAdapter("key", "en");
        Handle(adapter, """{"type":"Turn","turn_order":0,"transcript":"Done.","end_of_turn":true,"turn_is_formatted":true}""");
        var closing = Handle(adapter, """{"type":"Turn","turn_order":1,"transcript":"","end_of_turn":false,"turn_is_formatted":false}""");

        Assert.Empty(closing.Transcripts);
        Assert.Null(Handle(adapter, """{"type":"Termination"}""").Fault);
    }

    [Fact]
    public void Localization_DefinesDictionaryTermSettingInEveryLanguage()
    {
        var directory = Path.GetFullPath(
            Path.Join("..", "..", "..", "..", "..", "plugins", "TypeWhisper.Plugin.AssemblyAi", "Localization"),
            AppContext.BaseDirectory);
        string[] keys =
        [
            "Settings.UseDictionaryTerms", "Settings.UseDictionaryTermsDescription", "Settings.SpeakerLabels",
            "Settings.SpeakerLabelsDescription", "Settings.TranscriptionMode", "Settings.TranscriptionModeDescription",
            "Settings.TranscriptionMode.Live", "Settings.TranscriptionMode.Sync", "Settings.TranscriptionMode.Async",
            "Settings.LiveModel", "Settings.LiveModelDescription", "Settings.LiveModel.RealtimeAgent", "Settings.LiveModel.Realtime",
            "Errors.ApiKeyRejected",
        ];
        foreach (var language in new[] { "en", "de", "es", "ru", "ja", "zh" })
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Join(directory, $"{language}.json")));
            foreach (var key in keys)
                Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty(key).GetString()), $"{language}: {key}");
        }
    }

    [Theory]
    [InlineData("live")]
    [InlineData("sync")]
    public async Task TranscribeAsync_SendsProRecordingsToTheSyncApi(string mode)
    {
        var paths = new List<string>();
        HttpRequestMessage? syncRequest = null;
        string? syncBody = null;
        using var httpClient = new HttpClient(new CapturingHandler((request, body) =>
        {
            paths.Add(request.RequestUri!.Host + request.RequestUri.AbsolutePath);
            syncRequest = request;
            syncBody = body;
            return Json("""
                {"text":"Hello TypeWhisper.","audio_duration_ms":2000,
                 "words":[{"text":"Hello","start":100,"end":500},{"text":"TypeWhisper.","start":600,"end":1400}]}
                """);
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);
        await sut.SetSettingValueAsync("useDictionaryTerms", "true");
        await sut.SetSettingValueAsync("transcriptionMode", mode);

        var prompt = PluginTranscriptionPrompt.Encode("Prompt text", ["Washington, D.C.", "TypeWhisper"]);
        var result = await sut.TranscribeAsync(CreateWav(TimeSpan.FromSeconds(2)), "de", false, prompt, CancellationToken.None);

        Assert.Equal(["sync.assemblyai.com/v1/transcribe"], paths);
        Assert.Equal("aai-key", syncRequest!.Headers.GetValues("Authorization").Single());
        Assert.Equal("universal-3-6-pro", syncRequest.Headers.GetValues("X-AAI-Model").Single());
        Assert.Contains("name=audio; filename=audio.wav", syncBody);
        Assert.Contains("""{"timestamps":true,"language_codes":["de"],"keyterms_prompt":["Washington, D.C.","TypeWhisper"]}""", syncBody);
        Assert.Equal("Hello TypeWhisper.", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(2, result.DurationSeconds, 3);
        var segment = Assert.Single(result.Segments);
        Assert.Equal("Hello TypeWhisper.", segment.Text);
        Assert.Equal(0.1, segment.Start, 3);
        Assert.Equal(1.4, segment.End, 3);
    }

    [Fact]
    public async Task TranscribeAsync_LeavesOutTermsTheSyncRequestDoesNotNeed()
    {
        string? syncBody = null;
        using var httpClient = new HttpClient(new CapturingHandler((_, body) =>
        {
            syncBody = body;
            return Json("""{"text":null}""");
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);

        var result = await sut.TranscribeAsync(CreateWav(TimeSpan.FromSeconds(3)), "en", false, null, CancellationToken.None);

        Assert.Contains("""{"timestamps":true,"language_codes":["en"]}""", syncBody);
        Assert.Equal("", result.Text);
        Assert.Equal("en", result.DetectedLanguage);
        Assert.Equal(3, result.DurationSeconds, 3);
        Assert.Empty(result.Segments);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway, "<html>Bad gateway</html>")]
    [InlineData(HttpStatusCode.BadGateway, "")]
    public async Task TranscribeAsync_FallsBackToTheAsyncApiWhenTheSyncRequestFails(
        HttpStatusCode status, string body = """{"error":"no"}""")
    {
        var paths = new List<string>();
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
        {
            paths.Add($"{request.Method} {request.RequestUri!.Host}{request.RequestUri.AbsolutePath}");
            return request.RequestUri.AbsolutePath switch
            {
                "/v1/transcribe" => new HttpResponseMessage(status) { Content = new StringContent(body) },
                "/v2/upload" => Json("""{"upload_url":"https://cdn.example/audio"}"""),
                "/v2/transcript" => Json("""{"id":"t1"}"""),
                _ => Json("""{"status":"completed","text":"from async","language_code":"en"}"""),
            };
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);

        var result = await sut.TranscribeAsync(CreateWav(TimeSpan.FromSeconds(1)), "en", false, null, CancellationToken.None);

        Assert.Equal("from async", result.Text);
        await sut.FirstCleanupTries;
        Assert.Equal(
            [
                "POST sync.assemblyai.com/v1/transcribe",
                "POST api.assemblyai.com/v2/upload",
                "POST api.assemblyai.com/v2/transcript",
                "GET api.assemblyai.com/v2/transcript/t1",
                "DELETE api.assemblyai.com/v2/transcript/t1",
            ],
            paths);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("upload")]
    [InlineData("submit")]
    [InlineData("poll")]
    public async Task TranscribeAsync_ReportsARejectedKeyWithAFixedText(string step)
    {
        const string body = """{"status":401,"title":"Unauthorized","detail":"Authentication error, API token missing/invalid"}""";

        var ex = await FailAtAsync(step, HttpStatusCode.Unauthorized, body);

        Assert.Equal("Errors.ApiKeyRejected", ex.Message);
        Assert.Equal(PluginRequestFailureKind.Authentication, ex.FailureKind);
        Assert.Equal(401, ex.HttpStatusCode);
    }

    public static TheoryData<string, string, string> ErrorBodies()
    {
        (string Body, string Expected)[] bodies =
        [
            ("""{"error":"Bad audio","detail":"Other","message":"Third"}""", ": Bad audio"),
            ("""{"status":422,"title":"Unprocessable","detail":"Bad audio"}""", ": Bad audio"),
            ("""{"message":"Bad audio","request_id":"r1"}""", ": Bad audio"),
            ("""{"error":{"message":"Nested"},"detail":["List"],"message":"Bad audio"}""", ": Bad audio"),
            ("""{"error":" ","detail":null,"message":"Bad audio"}""", ": Bad audio"),
            ("""{"error":{"message":"Nested"},"detail":17,"message":null}""", ""),
            ("""{"title":"Unprocessable"}""", ""),
            ("""["Bad audio"]""", ""),
            ("\"Bad audio\"", ""),
            ("", ""),
            ("<html><body>Bad gateway</body></html>", ""),
            ("""{"error":"Bad au""", ""),
            ("""{"error":"\ud800"}""", ""),
            ("""{"error":"The key aai-key is blocked"}""", ": The key [redacted] is blocked"),
        ];
        var data = new TheoryData<string, string, string>();
        foreach (var step in new[] { "upload", "submit", "poll" })
        {
            foreach (var (body, expected) in bodies)
                data.Add(step, body, expected);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ErrorBodies))]
    public async Task TranscribeAsync_ReportsOnlyTheServicesOwnSentence(string step, string body, string expected)
    {
        var ex = await FailAtAsync(step, HttpStatusCode.UnprocessableEntity, body);

        Assert.Equal($"AssemblyAI {step} error 422{expected}", ex.Message);
        Assert.Equal(PluginRequestFailureKind.InvalidRequest, ex.FailureKind);
        Assert.Equal(422, ex.HttpStatusCode);
    }

    [Theory]
    [InlineData("upload")]
    [InlineData("submit")]
    [InlineData("poll")]
    public async Task TranscribeAsync_ShortensAVeryLongErrorSentence(string step)
    {
        var ex = await FailAtAsync(
            step, HttpStatusCode.ServiceUnavailable, JsonSerializer.Serialize(new { error = new string('x', 5000) }));

        Assert.StartsWith($"AssemblyAI {step} error 503: xxx", ex.Message);
        Assert.Equal(300, ex.Message.Length);
        Assert.Equal(PluginRequestFailureKind.ServerError, ex.FailureKind);
    }

    // Fails the request of one step; only "sync" goes through the Sync API.
    private static async Task<PluginRequestException> FailAtAsync(string step, HttpStatusCode status, string body)
    {
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
        {
            var (current, answer) = request.RequestUri!.AbsolutePath switch
            {
                "/v1/transcribe" => ("sync", "{}"),
                "/v2/upload" => ("upload", """{"upload_url":"https://cdn.example/audio"}"""),
                "/v2/transcript" => ("submit", """{"id":"t1"}"""),
                _ => ("poll", "{}"),
            };
            return current == step ? new HttpResponseMessage(status) { Content = new StringContent(body) } : Json(answer);
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost([]).Object);
        await sut.SetSettingValueAsync("transcriptionMode", step == "sync" ? "sync" : "async");

        return await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync(CreateWav(TimeSpan.FromSeconds(1)), "en", false, null, CancellationToken.None));
    }

    [Theory]
    [InlineData("""{"detail":"The prompt is too long"}""")]
    [InlineData("""{"error":"Bad Request","message":"The Prompt is too long"}""")]
    public async Task TranscribeAsync_RetriesATooLongPromptWhicheverFieldNamesIt(string body)
    {
        var api = new AsyncApi("", """{"status":"completed","text":"ok"}""") { RejectedSubmits = 1, RejectionBody = body };

        Assert.Equal("ok", (await api.TranscribeAsync("assemblyai-stt-3-7", ["Acme"])).Text);
        Assert.Equal(2, api.Submits.Count);
    }

    [Fact]
    public async Task TranscribeAsync_FallsBackWhenTheSyncResponseIsInvalid()
    {
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
            request.RequestUri!.AbsolutePath switch
            {
                "/v1/transcribe" => Json("""{"words":[]}"""),
                "/v2/upload" => Json("""{"upload_url":"https://cdn.example/audio"}"""),
                "/v2/transcript" => Json("""{"id":"t1"}"""),
                _ => Json("""{"status":"completed","text":"from async"}"""),
            }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);

        var result = await sut.TranscribeAsync(CreateWav(TimeSpan.FromSeconds(1)), "en", false, null, CancellationToken.None);

        Assert.Equal("from async", result.Text);
    }

    [Fact]
    public async Task TranscribeAsync_DoesNotRetryAnInvalidKeyOnTheAsyncApi()
    {
        var calls = 0;
        using var httpClient = new HttpClient(new CapturingHandler((_, _) =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync(CreateWav(TimeSpan.FromSeconds(1)), "en", false, null, CancellationToken.None));

        Assert.Equal(PluginRequestFailureKind.Authentication, ex.FailureKind);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TranscribeAsync_StopsWhenCancelledDuringTheSyncRequest()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        using var httpClient = new HttpClient(new CapturingHandler((_, _) =>
        {
            calls++;
            // ReSharper disable once AccessToDisposedClosure -- runs during TranscribeAsync, before cts is disposed.
            cts.Cancel();
            throw new TaskCanceledException();
        }));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.TranscribeAsync(CreateWav(TimeSpan.FromSeconds(1)), "en", false, null, cts.Token));

        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("async", false, "assemblyai-stt-3-7", "en", 0, 60, false)]
    [InlineData("live", true, "assemblyai-stt-3-7", "en", 0, 60, false)]
    [InlineData("live", false, "universal-2", "en", 0, 60, false)]
    [InlineData("live", false, "assemblyai-stt-3-7", "pl", 0, 60, false)]
    [InlineData("live", false, "assemblyai-stt-3-7", "en", 101, 60, false)]
    [InlineData("live", false, "assemblyai-stt-3-7", "en", 0, 1201, false)]
    [InlineData("live", false, "assemblyai-stt-3-7", "en", 100, 1200, true)]
    // Only the async API reports the language it detected.
    [InlineData("sync", false, "assemblyai-stt-3-7", null, 0, 60, false)]
    [InlineData("sync", false, "assemblyai-stt-3-7", "de", 0, 60, true)]
    public void SyncRequestFor_RoutesWhatTheSyncApiRejectsToTheAsyncApi(
        string mode, bool speakerLabels, string modelId, string? language, int termCount, int seconds, bool expected)
    {
        var terms = Enumerable.Range(0, termCount).Select(i => $"Term{i}").ToArray();

        var sync = AssemblyAiPlugin.SyncRequestFor(
            AssemblyAiModels.Resolve(modelId), mode, speakerLabels, language, terms, TimeSpan.FromSeconds(seconds), 1000);

        Assert.Equal(expected, sync is not null);
    }

    [Fact]
    public void SyncRequestFor_SendsLargeOrUnmeasuredRecordingsOnlyWithinTheSyncLimits()
    {
        var model = AssemblyAiModels.Resolve("assemblyai-stt-3-7");
        string[] longTerms = [new('a', 4000), new('b', 4001)];

        Assert.Null(AssemblyAiPlugin.SyncRequestFor(model, "live", false, "en", [], null, 256L * 1024 * 1024 + 1));
        Assert.Null(AssemblyAiPlugin.SyncRequestFor(model, "live", false, "en", longTerms, null, 1000));
        Assert.NotNull(AssemblyAiPlugin.SyncRequestFor(model, "live", false, "en", [], null, 256L * 1024 * 1024));
    }

    [Fact]
    public async Task SyncSegments_KeepWordsTheSyncApiCouldNotAlign()
    {
        using var httpClient = new HttpClient(new CapturingHandler((_, _) => Json("""
            {"text":"Well, hello there friend uh again.","words":[
              {"text":"Well,"},
              {"text":"hello","start":200,"end":400},
              {"text":"there"},
              {"text":"friend","start":100,"end":900},
              {"text":"uh","start":950,"end":950},
              {"text":" "},
              {"text":"again.","start":1200,"end":1400}]}
            """)));
        using var sut = new AssemblyAiPlugin(httpClient);
        await sut.ActivateAsync(CreateHost(new Dictionary<string, object?>()).Object);

        var result = await sut.TranscribeAsync(CreateWav(TimeSpan.FromSeconds(2)), "en", false, null, CancellationToken.None);

        Assert.Equal(["Well, hello there friend uh", "again."], result.Segments.Select(static segment => segment.Text));
        Assert.Equal(0.2, result.Segments[0].Start, 3);
        Assert.Equal(1.2, result.Segments[1].Start, 3);
    }

    [Fact]
    public void WavDuration_ReadsTheHeaderAndCountsOnlyBytesPresentForAnOpenDataSize()
    {
        Assert.Equal(2.5, AssemblyAiPlugin.WavDuration(CreateWav(TimeSpan.FromSeconds(2.5)))!.Value.TotalSeconds, 3);
        Assert.Equal(1, AssemblyAiPlugin.WavDuration(CreateWav(TimeSpan.FromSeconds(1), uint.MaxValue))!.Value.TotalSeconds, 3);
        Assert.Null(AssemblyAiPlugin.WavDuration([1, 2, 3]));
        Assert.Null(AssemblyAiPlugin.WavDuration("RIFF\0\0\0\0WAVEdata\0\0\0\0"u8.ToArray()));
    }

    [Fact]
    public async Task TranscriptionMode_DefaultsToLivePersistsAndOnlyLiveStreams()
    {
        var settings = new Dictionary<string, object?>();
        var host = CreateHost(settings);
        using var sut = new AssemblyAiPlugin();
        await sut.ActivateAsync(host.Object);

        Assert.Equal("live", await sut.GetSettingValueAsync("transcriptionMode"));
        Assert.True(sut.SupportsStreaming);

        await sut.SetSettingValueAsync("transcriptionMode", "sync");
        Assert.False(sut.SupportsStreaming);
        Assert.Equal("sync", settings["transcriptionMode"]);
        await sut.SetSettingValueAsync("transcriptionMode", "sync");
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Once);

        await sut.SetSettingValueAsync("transcriptionMode", "async");
        Assert.False(sut.SupportsStreaming);

        using var reloaded = new AssemblyAiPlugin();
        await reloaded.ActivateAsync(CreateHost(settings).Object);
        Assert.Equal("async", await reloaded.GetSettingValueAsync("transcriptionMode"));

        settings["transcriptionMode"] = "turbo";
        using var unknown = new AssemblyAiPlugin();
        await unknown.ActivateAsync(CreateHost(settings).Object);
        Assert.Equal("live", await unknown.GetSettingValueAsync("transcriptionMode"));
        Assert.True(unknown.SupportsStreaming);
    }

    [Fact]
    public void TranscriptionMode_IsOfferedAsADropdownWithThreeChoices()
    {
        using var sut = new AssemblyAiPlugin();

        var definition = sut.GetSettingDefinitions().Single(static setting => setting.Key == "transcriptionMode");

        Assert.Equal(["live", "sync", "async"], definition.Options!.Select(static option => option.Value));
    }

    private static Mock<IPluginHostServices> CreateHost(Dictionary<string, object?> settings)
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.LoadSecretAsync("api-key")).ReturnsAsync("aai-key");
        host.Setup(h => h.GetSetting<string>(It.IsAny<string>()))
            .Returns((string key) => settings.GetValueOrDefault(key) as string);
        host.Setup(h => h.GetSetting<bool?>(It.IsAny<string>()))
            .Returns((string key) => settings.GetValueOrDefault(key) as bool?);
        host.Setup(h => h.SetSetting(It.IsAny<string>(), It.IsAny<It.IsAnyType>()))
            .Callback(new InvocationAction(invocation =>
                settings[(string)invocation.Arguments[0]] = invocation.Arguments[1]));
        return host;
    }

    private static WebSocketInboundResult Handle(AssemblyAiWebSocketAdapter adapter, string json) =>
        adapter.HandleMessage(System.Net.WebSockets.WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json));

    private static int EncodedLength(IReadOnlyList<string> keyterms) =>
        Uri.EscapeDataString(JsonSerializer.Serialize(keyterms)).Length;

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static byte[] CreateWav(TimeSpan duration, uint? declaredDataBytes = null)
    {
        var dataBytes = (int)(duration.TotalSeconds * 32000);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16000);
        writer.Write(32000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(declaredDataBytes ?? (uint)dataBytes);
        writer.Write(new byte[dataBytes]);
        return stream.ToArray();
    }

    private static List<string> Keyterms(string submitBody)
    {
        using var body = JsonDocument.Parse(submitBody);
        return [.. body.RootElement.GetProperty("keyterms_prompt").EnumerateArray().Select(static term => term.GetString()!)];
    }

    // Stands in for the async API: each submitted job answers its first poll with the next of the given responses.
    private sealed class AsyncApi(params string[] jobs)
    {
        private int _uploads;

        public List<string> Submits { get; } = [];
        public ConcurrentQueue<string> Polls { get; } = [];
        public ConcurrentQueue<string> Deletes { get; } = [];
        public Action? OnSecondSubmit { get; init; }
        // How many submissions fail with an HTTP 400 instead of creating a job.
        public int RejectedSubmits { get; init; }
        public string RejectionBody { get; init; } = PromptTooLongJob;
        public Mock<IPluginHostServices> Host { get; } = CreateHost([]);

        public async Task<PluginTranscriptionResult> TranscribeAsync(
            string model,
            IReadOnlyList<string> terms,
            bool speakerLabels = false,
            CancellationToken ct = default)
        {
            using var httpClient = new HttpClient(new CapturingHandler(Respond));
            using var sut = new AssemblyAiPlugin(httpClient);
            await sut.ActivateAsync(Host.Object);
            sut.SelectModel(model);
            await sut.SetSettingValueAsync("useDictionaryTerms", "true", ct);
            await sut.SetSettingValueAsync("transcriptionMode", "async", ct);
            await sut.SetSettingValueAsync("speakerLabels", speakerLabels ? "true" : "false", ct);
            try
            {
                return await sut.TranscribeAsync([1, 2, 3], "de", false, PluginTranscriptionPrompt.Encode(null, terms), ct);
            }
            finally
            {
                await sut.FirstCleanupTries;
            }
        }

        private HttpResponseMessage Respond(HttpRequestMessage request, string? body)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v2/upload":
                    return Json($$"""{"upload_url":"https://cdn.example/audio{{++_uploads}}"}""");
                case "/v2/transcript":
                    Submits.Add(body!);
                    if (Submits.Count == 2)
                        OnSecondSubmit?.Invoke();
                    return Submits.Count <= RejectedSubmits
                        ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(RejectionBody) }
                        : Json($$"""{"id":"{{Submits.Count}}"}""");
                default:
                    var id = request.RequestUri.Segments[^1];
                    if (request.Method == HttpMethod.Delete)
                    {
                        Deletes.Enqueue(id);
                        return Json("{}");
                    }

                    Polls.Enqueue(id);
                    return Json(jobs[int.Parse(id) - 1]);
            }
        }
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public Action? OnUpload { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/v2/upload")
                OnUpload?.Invoke();
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }
}
