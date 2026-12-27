using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.FishAudio;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public class FishAudioPluginTests
{
    private const string GermanResponse = """
        {"text":" Bitte schick mir den Entwurf. ","duration":5.64,"language":"German","language_code":"de","segments":[],"request_id":"r"}
        """;

    private static readonly JsonSerializerOptions s_manifestJsonOptions = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public Task RequestFailures_AreClassified() =>
        ProviderFailureAssertions.VerifyAsync<FishAudioPlugin>();

    [Fact]
    public void PluginVersion_MatchesManifestVersion()
    {
        var manifestPath = Path.GetFullPath(Path.Join(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "plugins", "TypeWhisper.Plugin.FishAudio", "manifest.json"));
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifestPath), s_manifestJsonOptions);

        using var sut = new FishAudioPlugin();

        Assert.NotNull(manifest);
        Assert.Equal(manifest.Id, sut.PluginId);
        Assert.Equal(manifest.Version, sut.PluginVersion);
    }

    [Fact]
    public async Task OneModelTwentyNineLanguagesAndDictionaryTerms()
    {
        using var plugin = Offline();
        await plugin.ActivateAsync(Host());

        Assert.Equal("com.typewhisper.fish-audio", plugin.PluginId);
        Assert.Equal("fish-audio", plugin.ProviderId);
        var model = Assert.Single(plugin.TranscriptionModels);
        Assert.Equal(("transcribe-2-pro", "Transcribe 2 Pro", 29, true), (model.Id, model.DisplayName, model.LanguageCount, model.IsRecommended));
        Assert.Equal("transcribe-2-pro", plugin.SelectedModelId);
        Assert.Equal(29, plugin.SupportedLanguages.Count);
        Assert.Contains("de", plugin.SupportedLanguages);
        Assert.Contains("tl", plugin.SupportedLanguages);
        Assert.DoesNotContain("uk", plugin.SupportedLanguages);
        Assert.True(plugin.IsConfigured);
        Assert.True(plugin.SupportsStreaming);
        Assert.True(plugin.SupportsStructuredDictionaryTerms);
        Assert.True(plugin.SupportsLanguageHints);
        Assert.False(plugin.SupportsTranslation);
        Assert.Equal(new DictionaryTermsBudget(MaxTerms: 128, MaxCharsPerTerm: 50, MaxWordsPerTerm: 8, MaxTotalChars: 1000), plugin.DictionaryTermsBudget);

        Assert.True(plugin.SupportsStreamingForPrompt(Terms("TypeWhisper")));
        Assert.False(plugin.SupportsStreamingPreviewForPrompt(Terms("TypeWhisper")));
        Assert.True(plugin.SupportsStreamingForPrompt(null));
        Assert.True(plugin.SupportsStreamingForPrompt(Terms(new string('a', 32))));
        Assert.True(plugin.SupportsStreamingForPrompt(Terms([.. Enumerable.Range(0, 100).Select(i => "T" + i)])));
        // A dictionary a live session cannot take whole streams only for the preview; the recording keeps every term.
        foreach (var larger in new[] { Terms([.. Enumerable.Range(0, 101).Select(i => "T" + i)]), Terms("TypeWhisper", new string('a', 33)) })
        {
            Assert.False(plugin.SupportsStreamingForPrompt(larger));
            Assert.True(plugin.SupportsStreamingPreviewForPrompt(larger));
        }

        plugin.SelectModel("transcribe-2-pro");
        Assert.Throws<ArgumentException>(() => plugin.SelectModel("transcribe-1"));
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("de-DE", "de")]
    [InlineData("pt_BR", "pt")]
    [InlineData(" EN ", "en")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("auto", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("uk", null)]
    public void LanguagesMapToFishAudiosCodes(string? language, string? expected) =>
        Assert.Equal(expected, FishAudioModels.LanguageCode(language));

    [Theory]
    [InlineData(new[] { "de-DE" }, "de")]
    [InlineData(new[] { "de", "de-AT", " ", "xx" }, "de")]
    [InlineData(new[] { "uk" }, "uk")]
    // Fish Audio refuses a live session with several distinct hints or a code outside its hint list.
    [InlineData(new[] { "de", "en" }, null)]
    [InlineData(new[] { "fi" }, null)]
    [InlineData(new[] { "sv", "de" }, null)]
    [InlineData(new[] { "auto" }, null)]
    [InlineData(new string[0], null)]
    public void LiveSessionsSendOneSupportedHintOrLetFishAudioDetect(string[] hints, string? expected) =>
        Assert.Equal(expected is null ? [] : [expected], FishAudioModels.StreamLanguageHints(hints));

    [Fact]
    public void DictionaryTermsLeaveOutWhatFishAudioRefuses()
    {
        string[] terms =
        [
            "TypeWhisper", "typewhisper", "ＴｙｐｅＷｈｉｓｐｅｒ", "Washington, D.C.", "C:\\Temp", "<tag>", "[x]", "{y}", "Tab\tTerm",
            "style: formal", "Glossary: x", "Hillger", "eins zwei drei vier fünf sechs sieben acht",
            "eins zwei drei vier fünf sechs sieben acht neun", new('x', 50), new('y', 51), "東京タワー",
        ];
        Assert.Equal(
            ["TypeWhisper", "Hillger", "eins zwei drei vier fünf sechs sieben acht", new string('x', 50), "東京タワー"],
            FishAudioKeyterms.Terms(Terms(terms)));

        // The budget: 128 terms and 1,000 characters with separators.
        Assert.Equal(128, FishAudioKeyterms.Terms(Terms([.. Enumerable.Range(0, 200).Select(i => "T" + i)])).Count);
        var long40 = FishAudioKeyterms.Terms(Terms([.. Enumerable.Range(0, 40).Select(i => i.ToString("D2") + new string('z', 38))]));
        Assert.Equal(23, long40.Count);
        Assert.True(long40.Sum(t => t.Length) + 2 * (long40.Count - 1) <= 1000);

        // Free prompt text is not a term: Fish Audio has no prompt field.
        Assert.Empty(FishAudioKeyterms.Terms("TypeWhisper, Hillger"));
        Assert.Empty(FishAudioKeyterms.Terms(null));
        Assert.Empty(FishAudioKeyterms.Terms(" "));

        // Live sessions take up to 100 terms of up to 32 characters.
        Assert.True(FishAudioKeyterms.FitLiveSession([.. Enumerable.Range(0, 100).Select(i => "S" + i)]));
        Assert.False(FishAudioKeyterms.FitLiveSession([.. Enumerable.Range(0, 101).Select(i => "S" + i)]));
        Assert.True(FishAudioKeyterms.FitLiveSession([new string('b', 32)]));
        Assert.False(FishAudioKeyterms.FitLiveSession([new string('a', 33)]));
        Assert.True(FishAudioKeyterms.FitLiveSession([]));
    }

    [Fact]
    public async Task RecordingsGoToTranscribe2ProWithTheLanguageAndTerms()
    {
        HttpRequestMessage? sent = null;
        List<Part> parts = [];
        using var plugin = Plugin(async (request, _) =>
        {
            sent = request;
            parts = await PartsAsync(request);
            return Json(GermanResponse);
        });
        await plugin.ActivateAsync(Host());
        var wav = Wav(0.5);

        var result = await plugin.TranscribeAsync(wav, "de-DE", false, Terms("TypeWhisper", "Hillger", "a,b"), CancellationToken.None);

        Assert.Equal(HttpMethod.Post, sent!.Method);
        Assert.Equal(FishAudioPlugin.BatchUrl, sent.RequestUri!.ToString());
        Assert.Equal("Bearer fixture-key", sent.Headers.Authorization!.ToString());
        // The header selects the model; without it Fish Audio bills Transcribe 1.
        Assert.Equal("transcribe-2-pro", Assert.Single(sent.Headers.GetValues("model")));
        Assert.StartsWith("multipart/form-data", sent.Content!.Headers.ContentType!.ToString());
        Assert.Equal(["audio", "language", "diarize", "tag_audio_events", "keyterms", "keyterms"], parts.Select(p => p.Name));
        Assert.Equal(("audio.wav", "audio/wav"), (parts[0].FileName, parts[0].ContentType));
        Assert.Equal(wav, parts[0].Content);
        Assert.Equal(["de", "false", "false", "TypeWhisper", "Hillger"], parts.Skip(1).Select(p => Encoding.UTF8.GetString(p.Content)));
        // Form fields carry no content type, as in a browser form.
        Assert.All(parts.Skip(1), p => Assert.Null(p.ContentType));

        Assert.Equal("Bitte schick mir den Entwurf.", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(5.64, result.DurationSeconds);
    }

    [Theory]
    [InlineData(null, """{"text":"Hello.","language_code":"en"}""", "en")]
    [InlineData("auto", """{"text":"Hello.","language_code":"EN"}""", "en")]
    [InlineData("uk", """{"text":"Привіт."}""", null)]
    [InlineData("fr", """{"text":"Bonjour."}""", "fr")]
    public async Task WithoutAKnownLanguageFishAudioDetectsIt(string? language, string response, string? detected)
    {
        List<string> names = [];
        using var plugin = Plugin(async (request, _) =>
        {
            names = [.. (await PartsAsync(request)).Select(p => p.Name)];
            return Json(response);
        });
        await plugin.ActivateAsync(Host());

        var result = await plugin.TranscribeAsync(Wav(0.1), language, false, null, CancellationToken.None);

        Assert.Equal(language == "fr", names.Contains("language"));
        Assert.DoesNotContain("keyterms", names);
        Assert.Equal(detected, result.DetectedLanguage);
        Assert.Equal(0, result.DurationSeconds);
    }

    [Theory]
    [InlineData(new[] { "de-DE" }, "de")]
    [InlineData(new[] { " ", "xx", "de" }, "de")]
    [InlineData(new[] { "de", "en" }, null)]
    [InlineData(new string[0], null)]
    public async Task OneUsableLanguageHintPinsTheLanguageAndSeveralLeaveItToDetection(string[] hints, string? expected)
    {
        string? language = null;
        using var plugin = Plugin(async (request, _) =>
        {
            language = (await PartsAsync(request)).Where(p => p.Name == "language").Select(p => Encoding.UTF8.GetString(p.Content)).SingleOrDefault();
            return Json("""{"text":"Hallo."}""");
        });
        await plugin.ActivateAsync(Host());

        await plugin.TranscribeWithLanguageHintsAsync(Wav(0.1), hints, false, null, CancellationToken.None);

        Assert.Equal(expected, language);
    }

    [Fact]
    public async Task ARefusedDictionaryTermRetriesOnceWithoutTerms()
    {
        var requests = new List<List<string>>();
        using var plugin = Plugin(async (request, _) =>
        {
            requests.Add([.. (await PartsAsync(request)).Select(p => p.Name)]);
            return requests.Count == 1
                ? Json("""{"status":400,"code":"invalid_parameter","message":"private term"}""", HttpStatusCode.BadRequest)
                : Json("""{"text":"Hallo."}""");
        });
        await plugin.ActivateAsync(Host());

        Assert.Equal("Hallo.", (await plugin.TranscribeAsync(Wav(0.1), "de", false, Terms("TypeWhisper"), CancellationToken.None)).Text);
        Assert.Equal(2, requests.Count);
        Assert.Contains("keyterms", requests[0]);
        Assert.DoesNotContain("keyterms", requests[1]);

        // Without terms the refusal stands.
        requests.Clear();
        var ex = await Assert.ThrowsAsync<PluginRequestException>(
            () => plugin.TranscribeAsync(Wav(0.1), "de", false, null, CancellationToken.None));
        Assert.Single(requests);
        Assert.Equal(PluginRequestFailureKind.InvalidRequest, ex.FailureKind);
        Assert.Contains("(invalid_parameter)", ex.Message);
    }

    [Theory]
    [InlineData(401, """{"status":401,"message":"Invalid token"}""", PluginRequestFailureKind.Authentication, false, null)]
    [InlineData(403, "", PluginRequestFailureKind.Permission, false, null)]
    [InlineData(402, """{"status":402,"message":"private"}""", PluginRequestFailureKind.RateLimit, false, null)]
    [InlineData(429, """{"status":429,"message":"private"}""", PluginRequestFailureKind.RateLimit, true, null)]
    [InlineData(400, """{"status":400,"code":"invalid_audio","message":"private"}""", PluginRequestFailureKind.InvalidRequest, false, "invalid_audio")]
    [InlineData(400, """{"code":"has spaces and private text"}""", PluginRequestFailureKind.InvalidRequest, false, null)]
    [InlineData(413, "<html>private</html>", PluginRequestFailureKind.RequestTooLarge, false, null)]
    [InlineData(503, """{"status":503,"code":"upstream_unavailable","message":"private"}""", PluginRequestFailureKind.ServerError, true, "upstream_unavailable")]
    [InlineData(502, "<html>private</html>", PluginRequestFailureKind.ServerError, true, null)]
    public async Task RejectedRequestsReportTheKindAndFishAudiosCodeOnly(
        int status,
        string response,
        PluginRequestFailureKind kind,
        bool transient,
        string? code)
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(response, (HttpStatusCode)status)));
        await plugin.ActivateAsync(Host());

        var ex = await Assert.ThrowsAsync<PluginRequestException>(
            () => plugin.TranscribeAsync(Wav(0.1), "de", false, null, CancellationToken.None));

        Assert.Equal(kind, ex.FailureKind);
        Assert.Equal(status, ex.HttpStatusCode);
        Assert.Equal(transient, ex.IsTransient);
        Assert.DoesNotContain("private", ex.Message);
        if (code is null)
            Assert.DoesNotContain("(", ex.Message);
        else
            Assert.Contains($"({code})", ex.Message);
        if (status == 402)
            Assert.Contains("no API credit", ex.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"text":5}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task AResponseWithoutTextIsIncomplete(string response)
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(response)));
        await plugin.ActivateAsync(Host());

        var ex = await Assert.ThrowsAsync<PluginRequestException>(
            () => plugin.TranscribeAsync(Wav(0.1), "de", false, null, CancellationToken.None));

        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, ex.FailureKind);
    }

    [Fact]
    public async Task TheCallersCancellationStaysACancellation()
    {
        using var plugin = Plugin(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json("{}");
        });
        await plugin.ActivateAsync(Host());
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => plugin.TranscribeAsync(Wav(0.1), "de", false, null, cancel.Token));
    }

    [Fact]
    public async Task RecordingsNeedAKeyAudioAndNoTranslation()
    {
        using var plugin = Offline();
        await plugin.ActivateAsync(new TestHost());
        Assert.False(plugin.IsConfigured);

        var missing = await Assert.ThrowsAsync<PluginRequestException>(
            () => plugin.TranscribeAsync(Wav(0.1), "de", false, null, CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.Configuration, missing.FailureKind);

        await plugin.SetSettingValueAsync(FishAudioPlugin.ApiKeySettingKey, "key");
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.TranscribeAsync(Wav(0.1), "de", true, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.TranscribeAsync([], "de", false, null, CancellationToken.None));
    }

    [Fact]
    public async Task AudioOverTenMinutesIsTooLargeSoTheHostSplitsIt()
    {
        using var plugin = Offline();
        await plugin.ActivateAsync(Host());

        var ex = await Assert.ThrowsAsync<PluginRequestException>(
            () => plugin.TranscribeAsync(Wav(600.5), "de", false, null, CancellationToken.None));

        Assert.Equal(PluginRequestFailureKind.RequestTooLarge, ex.FailureKind);
    }

    [Theory]
    [InlineData(200, """{"key_type":"classic","scopes":[],"effective_scopes":["billing:read","stt:write","tts:write"]}""", true, "Settings.ApiKeyValid")]
    [InlineData(200, """{"key_type":"scoped","scopes":["stt:write"],"effective_scopes":["stt:write"]}""", true, "Settings.ApiKeyValid")]
    [InlineData(200, """{"key_type":"scoped","scopes":["tts:write"],"effective_scopes":["tts:write"]}""", false, "Settings.ApiKeyNoSpeechScope")]
    [InlineData(200, """{"_id":"x"}""", true, "Settings.ApiKeyValid")]
    [InlineData(401, """{"status":401,"message":"Invalid token"}""", false, "Settings.ApiKeyInvalid")]
    [InlineData(503, """{"status":503,"message":"busy"}""", false, "Settings.CheckFailed")]
    public async Task KeyCheckReadsTheKeysScopesWithoutAudio(int status, string response, bool valid, string message)
    {
        HttpRequestMessage? sent = null;
        using var plugin = Plugin((request, _) =>
        {
            sent = request;
            return Task.FromResult(Json(response, (HttpStatusCode)status));
        });
        var host = Host();
        await plugin.ActivateAsync(host);

        var result = await plugin.ValidateAsync();

        Assert.NotNull(result);
        Assert.Equal(valid, result.IsSuccess);
        Assert.StartsWith(message, result.Message);
        Assert.Equal(HttpMethod.Get, sent!.Method);
        Assert.Equal(FishAudioPlugin.KeyInfoUrl, sent.RequestUri!.ToString());
        Assert.Equal("Bearer fixture-key", sent.Headers.Authorization!.ToString());
        Assert.Null(sent.Content);
    }

    [Fact]
    public async Task KeyCheckWithoutAKeyAsksForOne()
    {
        using var plugin = Offline();
        await plugin.ActivateAsync(new TestHost());

        var result = await plugin.ValidateAsync();

        Assert.False(result!.IsSuccess);
        Assert.Equal("Settings.EnterApiKey", result.Message);
    }

    [Fact]
    public void TermsWithInvisibleFormattingCharactersAreLeftOutAndTheOthersKept() =>
        // Fish Audio refuses a zero-width space and other formatting characters, but takes the zero-width non-joiner and joiner.
        Assert.Equal(
            ["TypeWhisper", "Zero\u200CNon-Joiner", "Zero\u200DJoiner"],
            FishAudioKeyterms.Terms(Terms(
                "Acme\u200BCloud", "TypeWhisper", "Soft\u00ADHyphen", "Word\u2060Joiner", "Tag\U000E0041",
                "Zero\u200CNon-Joiner", "Zero\u200DJoiner")));

    [Fact]
    public async Task SettingsSaveTheModeAndKey()
    {
        using var plugin = Offline();
        var host = Host();
        await plugin.ActivateAsync(host);

        Assert.Equal(
            [FishAudioPlugin.ApiKeySettingKey, FishAudioPlugin.ModeSettingKey],
            plugin.GetSettingDefinitions().Select(d => d.Key));
        Assert.Equal("live", await plugin.GetSettingValueAsync(FishAudioPlugin.ModeSettingKey));

        await plugin.SetSettingValueAsync(FishAudioPlugin.ModeSettingKey, "batch");
        await plugin.SetSettingValueAsync(FishAudioPlugin.ApiKeySettingKey, " new-key ");
        Assert.Equal(FishAudioModes.Batch, plugin.Mode);
        Assert.False(plugin.SupportsStreaming);
        Assert.Equal("new-key", host.Secrets["api-key"]);
        // The mode and the key change what the host offers.
        Assert.Equal(2, host.CapabilityChanges);

        using var restarted = Offline();
        await restarted.ActivateAsync(host);
        Assert.False(restarted.SupportsStreaming);
        Assert.True(restarted.IsConfigured);
        Assert.Equal("batch", await restarted.GetSettingValueAsync(FishAudioPlugin.ModeSettingKey));

        await Assert.ThrowsAsync<ArgumentException>(() => restarted.SetSettingValueAsync(FishAudioPlugin.ModeSettingKey, "async"));
        await restarted.SetSettingValueAsync(FishAudioPlugin.ModeSettingKey, "live");
        Assert.True(restarted.SupportsStreaming);

        await restarted.SetSettingValueAsync(FishAudioPlugin.ApiKeySettingKey, "");
        Assert.Empty(host.Secrets);
        Assert.False(restarted.IsConfigured);
    }

    [Fact]
    public async Task ClearingTheModeRestoresLive()
    {
        using var plugin = Offline();
        var host = Host();
        await plugin.ActivateAsync(host);
        await plugin.SetSettingValueAsync(FishAudioPlugin.ModeSettingKey, "batch");

        await plugin.SetSettingValueAsync(FishAudioPlugin.ModeSettingKey, null);

        Assert.Equal(FishAudioModes.Live, plugin.Mode);
        Assert.True(plugin.SupportsStreaming);
        using var restarted = Offline();
        await restarted.ActivateAsync(host);
        Assert.Equal(FishAudioModes.Live, restarted.Mode);
    }

    [Fact]
    public async Task AnUnknownSavedModeBecomesLive()
    {
        using var plugin = Offline();
        var host = Host();
        host.SetSetting(FishAudioPlugin.ModeSettingKey, "turbo");

        await plugin.ActivateAsync(host);

        Assert.Equal(FishAudioModes.Live, plugin.Mode);
        Assert.True(plugin.IsConfigured);
    }

    [Fact]
    public async Task OnlyTheLiveModeStreamsDictationsWithHintsAndTerms()
    {
        var opened = new List<FishAudioStreamRequest>();
        string? key = null;
        using var plugin = Plugin(
            (_, _) => throw new Xunit.Sdk.XunitException("Unexpected network call"),
            (k, request, _) =>
            {
                key = k;
                opened.Add(request);
                return Task.FromException<IStreamingSession>(new IOException("fixture"));
            });
        await plugin.ActivateAsync(Host());

        // A term too long for a live session needs the complete recording, so no session opens with a shortened list.
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.StartStreamingWithLanguageHintsAndPromptAsync(
            ["de"], Terms("TypeWhisper", new string('x', 40)), CancellationToken.None));
        Assert.Empty(opened);

        await Assert.ThrowsAsync<IOException>(() => plugin.StartStreamingWithLanguageHintsAndPromptAsync(
            [" ", "de-DE", "xx", "de"], Terms("TypeWhisper", new string('x', 32)), CancellationToken.None));
        Assert.Equal("fixture-key", key);
        Assert.Equal(["de"], opened[0].LanguageHints);
        Assert.Equal("de", opened[0].PinnedLanguage);
        Assert.Equal(["TypeWhisper", new string('x', 32)], opened[0].Terms);

        await Assert.ThrowsAsync<IOException>(() => plugin.StartStreamingAsync("auto", CancellationToken.None));
        Assert.Empty(opened[1].LanguageHints);
        Assert.Empty(opened[1].Terms);
        await Assert.ThrowsAsync<IOException>(() => plugin.StartStreamingWithLanguageHintsAsync(["fr-FR"], CancellationToken.None));
        Assert.Equal("fr", opened[2].PinnedLanguage);

        await plugin.SetSettingValueAsync(FishAudioPlugin.ModeSettingKey, "batch");
        Assert.False(plugin.SupportsStreaming);
        Assert.False(plugin.SupportsStreamingForPrompt(null));
        Assert.False(plugin.SupportsStreamingPreviewForPrompt(Terms(new string('a', 33))));
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.StartStreamingAsync("fr", CancellationToken.None));
        Assert.Equal(3, opened.Count);
    }

    [Fact]
    public async Task RefusedLiveSettingsRetryOnceWithoutTerms()
    {
        var opened = new List<FishAudioStreamRequest>();
        using var plugin = Plugin(
            (_, _) => throw new Xunit.Sdk.XunitException("Unexpected network call"),
            (_, request, _) =>
            {
                opened.Add(request);
                return Task.FromException<IStreamingSession>(new FishAudioConfigRejectedException());
            });
        await plugin.ActivateAsync(Host());

        await Assert.ThrowsAsync<FishAudioConfigRejectedException>(() => plugin.StartStreamingWithLanguageHintsAndPromptAsync(
            ["de"], Terms("TypeWhisper"), CancellationToken.None));
        Assert.Equal(2, opened.Count);
        Assert.Equal(["TypeWhisper"], opened[0].Terms);
        Assert.Empty(opened[1].Terms);
        Assert.Equal(["de"], opened[1].LanguageHints);

        // Without terms there is nothing to leave out.
        opened.Clear();
        await Assert.ThrowsAsync<FishAudioConfigRejectedException>(() => plugin.StartStreamingAsync("de", CancellationToken.None));
        Assert.Single(opened);
    }

    [Fact]
    public async Task LiveRequestsWithoutAKeyAreAConfigurationFailure()
    {
        using var plugin = Plugin((_, _) => throw new Xunit.Sdk.XunitException("Unexpected network call"));
        await plugin.ActivateAsync(new TestHost());

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.StartStreamingAsync("de", CancellationToken.None));

        Assert.Equal(PluginRequestFailureKind.Configuration, ex.FailureKind);
    }

    private static string Terms(params string[] terms) => PluginTranscriptionPrompt.Encode(null, terms)!;

    private static FishAudioPlugin Plugin(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        Func<string, FishAudioStreamRequest, CancellationToken, Task<IStreamingSession>>? connectLive = null) =>
        new(new HttpClient(new Handler(handler)), connectLive);

    private static FishAudioPlugin Offline() =>
        Plugin((_, _) => throw new Xunit.Sdk.XunitException("Unexpected network call"));

    private static TestHost Host() => new() { Secrets = { ["api-key"] = "fixture-key" } };

    private static HttpResponseMessage Json(string value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(value, Encoding.UTF8, "application/json") };

    private static byte[] Wav(double seconds)
    {
        var data = (int)(seconds * 32000);
        var wav = new byte[44 + data];
        "RIFF"u8.CopyTo(wav);
        BitConverter.GetBytes(36 + data).CopyTo(wav, 4);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes((short)1).CopyTo(wav, 20);
        BitConverter.GetBytes((short)1).CopyTo(wav, 22);
        BitConverter.GetBytes(16000).CopyTo(wav, 24);
        BitConverter.GetBytes(32000).CopyTo(wav, 28);
        BitConverter.GetBytes((short)2).CopyTo(wav, 32);
        BitConverter.GetBytes((short)16).CopyTo(wav, 34);
        "data"u8.CopyTo(wav.AsSpan(36));
        BitConverter.GetBytes(data).CopyTo(wav, 40);
        return wav;
    }

    private sealed record Part(string Name, string? FileName, string? ContentType, byte[] Content);

    private static async Task<List<Part>> PartsAsync(HttpRequestMessage request)
    {
        var parts = new List<Part>();
        foreach (var part in Assert.IsType<MultipartFormDataContent>(request.Content))
        {
            var disposition = part.Headers.ContentDisposition!;
            parts.Add(new Part(
                disposition.Name!.Trim('"'),
                disposition.FileName?.Trim('"'),
                part.Headers.ContentType?.MediaType,
                await part.ReadAsByteArrayAsync()));
        }

        return parts;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class TestHost : IPluginHostServices
    {
        private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNameCaseInsensitive = true };

        private readonly Dictionary<string, JsonElement> _settings = [];
        public Dictionary<string, string?> Secrets { get; } = [];
        public int CapabilityChanges { get; private set; }

        public Task StoreSecretAsync(string key, string value)
        {
            Secrets[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> LoadSecretAsync(string key) => Task.FromResult(Secrets.GetValueOrDefault(key));

        public Task DeleteSecretAsync(string key)
        {
            Secrets.Remove(key);
            return Task.CompletedTask;
        }

        public T? GetSetting<T>(string key) =>
            _settings.TryGetValue(key, out var value) ? value.Deserialize<T>(s_jsonOptions) : default;

        public void SetSetting<T>(string key, T value) => _settings[key] = JsonSerializer.SerializeToElement(value, s_jsonOptions);

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new TestBus();
        public IReadOnlyList<string> AvailableProfileNames => [];

        public void Log(PluginLogLevel level, string message) { }

        public void NotifyCapabilitiesChanged() => CapabilityChanges++;

        public IPluginLocalization Localization { get; } = new TestLocalization();
    }

    private sealed class TestLocalization : IPluginLocalization
    {
        public string CurrentLanguage => "en";
        public IReadOnlyList<string> AvailableLanguages => ["en"];

        public string GetString(string key) => key;

        public string GetString(string key, params object[] args) => key + ": " + string.Join(", ", args);
    }

    private sealed class TestBus : IPluginEventBus
    {
        public void Publish<T>(T pluginEvent)
            where T : PluginEvent { }

        public IDisposable Subscribe<T>(Func<T, Task> handler)
            where T : PluginEvent => new NoOp();
    }

    private sealed class NoOp : IDisposable
    {
        public void Dispose() { }
    }
}
