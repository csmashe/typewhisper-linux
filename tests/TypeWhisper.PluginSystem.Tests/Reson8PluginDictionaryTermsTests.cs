using System.Net;
using System.Web;
using TypeWhisper.Plugin.Reson8;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

// See Reson8PluginTests.cs: the PCM byte arrays are audio, and asserting on the
// captured request inside the handler is what these tests verify.
// ReSharper disable UseUtf8StringLiteral
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local

namespace TypeWhisper.PluginSystem.Tests;

public partial class Reson8PluginTests
{
    private const int MaxAddressLength = 4000;

    [Fact]
    public void Role_OptsIntoStructuredTermsAndLanguageHintsWithReson8Limits()
    {
        var sut = new Reson8Plugin();

        Assert.True(sut.SupportsStructuredDictionaryTerms);
        Assert.True(sut.SupportsLanguageHints);
        Assert.Equal(new DictionaryTermsBudget(MaxTerms: 250, MaxCharsPerTerm: 255), sut.DictionaryTermsBudget);
    }

    [Fact]
    public async Task TranscribeAsync_SendsDictionaryTermsAsPhrasesWithoutCommaTermsOrPromptText()
    {
        string? query = null;
        var sut = await CreateBatchPluginAsync(request => query = request.RequestUri!.Query);

        await sut.TranscribeAsync(
            BuildPcm16Wav([0x00, 0x00]),
            "de",
            false,
            PluginTranscriptionPrompt.Encode("Caller context", ["TypeWhisper", "Washington, D.C.", "Smörgåsbord & Co"]),
            CancellationToken.None);

        var parameters = HttpUtility.ParseQueryString(query!);
        Assert.Equal("TypeWhisper,Smörgåsbord & Co", parameters["phrases"]);
        Assert.Equal("de", parameters["language"]);
        Assert.DoesNotContain("Caller", query);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("plain caller prompt")]
    public async Task TranscribeAsync_OmitsPhrasesWithoutDictionaryTerms(string? prompt)
    {
        string? query = null;
        var sut = await CreateBatchPluginAsync(request => query = request.RequestUri!.Query);

        await sut.TranscribeAsync(BuildPcm16Wav([0x00, 0x00]), null, false, prompt, CancellationToken.None);

        Assert.DoesNotContain("phrases=", query);
    }

    [Fact]
    public async Task TranscribeAsync_SendsNoPhrasesWithACustomModel()
    {
        string? query = null;
        var sut = await CreateBatchPluginAsync(request => query = request.RequestUri!.Query, "domain-model");

        await sut.TranscribeAsync(
            BuildPcm16Wav([0x00, 0x00]),
            null,
            false,
            PluginTranscriptionPrompt.Encode(null, ["TypeWhisper"]),
            CancellationToken.None);

        Assert.Contains("custom_model_id=domain-model", query);
        Assert.DoesNotContain("phrases=", query);
    }

    [Fact]
    public async Task TranscribeAsync_RejectsAMalformedEnvelopeWithoutSending()
    {
        var sent = false;
        var sut = await CreateBatchPluginAsync(_ => sent = true);

        await Assert.ThrowsAsync<FormatException>(() => sut.TranscribeAsync(
            BuildPcm16Wav([0x00, 0x00]),
            null,
            false,
            PluginTranscriptionPrompt.EnvelopePrefix + "{",
            CancellationToken.None));
        Assert.False(sent);
    }

    // {0} is the term's number. Every list is too long for one address.
    [Theory]
    [InlineData("Fachwort {0} äöü", 250)]
    [InlineData("Fachwort-{0}x", 250)]
    [InlineData("Терминологический{0}", 40)]
    [InlineData("专业术语词汇表{0}", 200)]
    [InlineData("ab cd ef ghijkl{0}", 148)]
    [InlineData("R&D 100% + \"{0}\" 😀", 250)]
    public async Task LongDictionary_KeepsBothAddressesWithinTheLimitInOrder(string term, int count)
    {
        var terms = Enumerable.Range(0, count).Select(i => string.Format(term, i.ToString("D3"))).ToList();
        (string BaseUrl, string[] Hints, string Model, string Bias)[] setups =
        [
            ("https://api.reson8.dev", ["de", "nl"], Reson8Plugin.DefaultModelId, "default"),
            ("https://api.reson8.dev", ["de", "en", "fr", "nl", "pl"], "rumble-2", "0.90"),
            ($"https://proxy.example.test/überlang/{new string('p', 2000)}", ["de", "nl"], Reson8Plugin.DefaultModelId, "0.90"),
        ];

        foreach (var (baseUrl, hints, model, bias) in setups)
        {
            var (recording, live) = await CaptureAddressesAsync(baseUrl, hints, terms, model, bias);

            var sent = PhrasesIn(recording);
            Assert.NotEmpty(sent);
            Assert.Equal(terms.Take(sent.Length), sent);
            Assert.Equal(sent, PhrasesIn(live));
            Assert.InRange(live.PathAndQuery.Length, 1, MaxAddressLength);
            Assert.InRange(
                recording.PathAndQuery.Length,
                MaxAddressLength - Uri.EscapeDataString("," + terms[sent.Length]).Length + 1,
                MaxAddressLength);
        }
    }

    [Fact]
    public async Task DictionaryThatFits_IsSentWholeWithoutALogLine()
    {
        var host = new TestPluginHostServices();
        var terms = Enumerable.Range(0, 250).Select(i => $"Begriff{i:D3}").ToList();

        var (recording, live) = await CaptureAddressesAsync("https://api.reson8.dev", ["de", "nl"], terms, host: host);

        Assert.Equal(terms, PhrasesIn(recording));
        Assert.Equal(terms, PhrasesIn(live));
        Assert.DoesNotContain(host.LogMessages, message => message.Contains("dictionary term"));
    }

    [Fact]
    public async Task BaseUrlThatLeavesNoRoom_SendsTheRequestWithoutPhrases()
    {
        var (recording, live) = await CaptureAddressesAsync(
            $"https://proxy.example.test/{new string('p', 4200)}", ["de", "nl"], ["TypeWhisper"], bias: "0.90");

        Assert.DoesNotContain("phrases=", recording.Query);
        Assert.DoesNotContain("bias_strength=", recording.Query);
        Assert.DoesNotContain("phrases=", live.Query);
    }

    [Fact]
    public async Task LeftOutTerms_AreLoggedByCountOnly()
    {
        var host = new TestPluginHostServices();
        List<string> terms = [.. Enumerable.Range(0, 200).Select(i => $"Geheimwort-{i:D3}-{new string('x', 20)}"), "Washington, D.C."];

        var (recording, _) = await CaptureAddressesAsync("https://api.reson8.dev", ["de", "nl"], terms, host: host);

        // One line each for the recording and live; the term with a comma is never sent, so it isn't counted.
        var lines = host.LogMessages.Where(message => message.Contains("dictionary term")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line =>
        {
            Assert.Contains($"Left out {200 - PhrasesIn(recording).Length} dictionary term(s)", line);
            Assert.DoesNotContain("Geheimwort", line);
        });
    }

    [Fact]
    public async Task Phrases_KeepTheTermAndLengthLimits()
    {
        List<string> terms = [new('x', 256), .. Enumerable.Range(0, 300).Select(i => $"t{i}")];

        var (recording, _) = await CaptureAddressesAsync("https://api.reson8.dev", ["de", "nl"], terms);

        Assert.Equal(terms.Skip(1).Take(250), PhrasesIn(recording));
    }

    [Fact]
    public async Task RefusedLiveConnection_FallsBackToARecordingTheServerAccepts()
    {
        var terms = Enumerable.Range(0, 250).Select(i => $"Fachwort-{i:D4}").ToList();
        var (result, statuses) = await WithLoopbackServerAsync(
            request => request.RawUrl!.Length > 4082 ? 414 : request.IsWebSocketRequest ? 503 : 200,
            requestCount: 2,
            sut => sut.TranscribeStreamingWithLanguageHintsAsync(
                BuildPcm16Wav([0x00, 0x00]), ["de", "nl"], false,
                PluginTranscriptionPrompt.Encode(null, terms), _ => true, CancellationToken.None));

        Assert.Equal("recording", result.Text);
        Assert.Equal([503, 200], statuses);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddressTheServerFindsTooLong_HasItsOwnMessage(bool live)
    {
        var (error, _) = await WithLoopbackServerAsync(
            _ => 414,
            requestCount: 1,
            sut => Assert.ThrowsAsync<PluginRequestException>(() => live
                ? sut.StartStreamingAsync("de", CancellationToken.None)
                : sut.TranscribeAsync(BuildPcm16Wav([0x00, 0x00]), "de", false, null, CancellationToken.None)));

        Assert.Equal("Settings.RequestAddressTooLong", error.Message);
        Assert.Equal(414, error.HttpStatusCode);
        Assert.Equal(PluginRequestFailureKind.InvalidRequest, error.FailureKind);
    }

    [Fact]
    public void AddressTooLongMessage_IsTranslated()
    {
        string[] languages = ["de", "en", "es", "ja", "ru", "zh"];
        var messages = languages
            .Select(language => LoadLocalization(language).GetProperty("Settings.RequestAddressTooLong").GetString())
            .ToList();

        Assert.All(messages, message => Assert.False(string.IsNullOrWhiteSpace(message)));
        Assert.Equal(messages.Count, messages.Distinct().Count());
    }

    [Theory]
    [InlineData(new[] { "de", "en" }, "de,en")]
    [InlineData(new[] { "de", "auto", " en ", "DE" }, "de,en")]
    [InlineData(new[] { "de" }, null)]
    [InlineData(new string[0], null)]
    public async Task TranscribeWithLanguageHintsAsync_ConstrainsDetectionToSeveralHintsOnly(
        string[] hints,
        string? expectedLanguage)
    {
        string? query = null;
        var sut = await CreateBatchPluginAsync(request => query = request.RequestUri!.Query, response: """{ "text": "Hallo" }""");

        var result = await sut.TranscribeWithLanguageHintsAsync(
            BuildPcm16Wav([0x00, 0x00]),
            hints,
            false,
            null,
            CancellationToken.None);

        Assert.Equal(expectedLanguage, HttpUtility.ParseQueryString(query!)["language"]);
        // A candidate list says nothing about which language was spoken.
        Assert.Null(result.DetectedLanguage);
    }

    [Fact]
    public async Task StartStreamingWithLanguageHintsAndPromptAsync_PinsOneHintListsSeveralAndCarriesPhrases()
    {
        var requests = new List<Reson8StreamingRequest>();
        var sut = await CreateStreamingPluginAsync(
            (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult<IStreamingSession>(new FakeStreamingSession());
            },
            () => { });
        var prompt = PluginTranscriptionPrompt.Encode(null, ["TypeWhisper", "Washington, D.C."]);

        await using (await sut.StartStreamingWithLanguageHintsAndPromptAsync(["de"], prompt, CancellationToken.None)) { }
        await using (await sut.StartStreamingWithLanguageHintsAndPromptAsync(["de", "nl"], prompt, CancellationToken.None)) { }
        await using (await sut.StartStreamingWithLanguageHintsAsync(["de"], CancellationToken.None)) { }

        Assert.Equal("de", requests[0].Language);
        Assert.Equal(["TypeWhisper"], requests[0].Phrases);
        // The session connects with the model the phrases were chosen for.
        Assert.Equal(Reson8Plugin.DefaultModelId, requests[0].ModelId);
        Assert.Equal("de,nl", requests[1].Language);
        Assert.Null(requests[2].Language);
        Assert.Empty(requests[2].Phrases);
    }

    [Fact]
    public async Task TranscribeStreamingWithLanguageHintsAsync_ReportsTheDetectedLanguageAndFallsBackWithTheSameRequest()
    {
        Reson8StreamingRequest? streamed = null;
        var session = new FakeStreamingSession
        {
            OnFinalize = (fake, _) =>
            {
                fake.Raise(new StreamingTranscriptEvent("Hallo wereld", true) { DetectedLanguage = "nl" });
                return Task.CompletedTask;
            },
        };
        var sut = await CreateStreamingPluginAsync(
            (request, _) =>
            {
                streamed = request;
                return Task.FromResult<IStreamingSession>(session);
            },
            () => { });

        var result = await sut.TranscribeStreamingWithLanguageHintsAsync(
            BuildPcm16Wav([0x00, 0x00]),
            ["de", "nl"],
            false,
            PluginTranscriptionPrompt.Encode(null, ["TypeWhisper"]),
            _ => true,
            CancellationToken.None);

        Assert.Equal("de,nl", streamed!.Language);
        Assert.Equal(["TypeWhisper"], streamed.Phrases);
        Assert.Equal(Reson8Plugin.DefaultModelId, streamed.ModelId);
        Assert.Equal("nl", result.DetectedLanguage);
    }

    [Fact]
    public async Task TranscribeStreamingAsync_BatchFallbackKeepsLanguageListAndPhrases()
    {
        string? batchQuery = null;
        var handler = new CapturingHandler((request, _) =>
        {
            batchQuery = request.RequestUri!.Query;
            return JsonResponse("""{ "text": "batch" }""");
        });
        var sut = new Reson8Plugin(new HttpClient(handler))
        {
            StreamingConnectTimeout = TimeSpan.FromMilliseconds(200),
            StreamingFinalizeGrace = TimeSpan.FromMilliseconds(200),
            StreamingSessionFactory = (_, _) => throw new InvalidOperationException("connect failed"),
        };
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "reson-key" } });

        var result = await sut.TranscribeStreamingWithLanguageHintsAsync(
            BuildPcm16Wav([0x00, 0x00]),
            ["de", "nl"],
            false,
            PluginTranscriptionPrompt.Encode(null, ["TypeWhisper"]),
            _ => true,
            CancellationToken.None);

        Assert.Equal("batch", result.Text);
        var parameters = HttpUtility.ParseQueryString(batchQuery!);
        Assert.Equal("de,nl", parameters["language"]);
        Assert.Equal("TypeWhisper", parameters["phrases"]);
    }

    [Fact]
    public void RealtimeUri_CarriesPhrasesAndALanguageList()
    {
        var uri = Reson8StreamingSession.BuildRealtimeUri(
            "https://api.reson8.dev",
            null,
            "de,en",
            ["TypeWhisper", "Smörgåsbord & Co"]);

        var parameters = HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("de,en", parameters["language"]);
        Assert.Equal("TypeWhisper,Smörgåsbord & Co", parameters["phrases"]);

        Assert.DoesNotContain(
            "phrases=",
            Reson8StreamingSession.BuildRealtimeUri("https://api.reson8.dev", null, null, []).Query);
    }

    private static string[] PhrasesIn(Uri uri) => HttpUtility.ParseQueryString(uri.Query)["phrases"]?.Split(',') ?? [];

    private static async Task<(Uri Recording, Uri Live)> CaptureAddressesAsync(
        string baseUrl,
        string[] languageHints,
        IReadOnlyList<string> terms,
        string model = Reson8Plugin.DefaultModelId,
        string bias = "default",
        TestPluginHostServices? host = null)
    {
        Uri? recording = null;
        Reson8StreamingRequest? live = null;
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
        {
            recording = request.RequestUri;
            return JsonResponse("""{ "text": "Hallo" }""");
        }));
        var sut = new Reson8Plugin(httpClient)
        {
            StreamingSessionFactory = (request, _) =>
            {
                live = request;
                return Task.FromResult<IStreamingSession>(new FakeStreamingSession());
            },
        };
        host ??= new TestPluginHostServices();
        host.Secrets["api-key"] = "reson-key";
        host.SetSetting("customBaseURL", baseUrl);
        await sut.ActivateAsync(host);
        sut.SetFetchedListedModels([s_resonant, new Reson8Model("rumble-2", "Rumble-2", IsDefault: false)]);
        sut.SelectModel(model);
        sut.SetBiasStrength(bias);
        var prompt = PluginTranscriptionPrompt.Encode(null, terms);

        await sut.TranscribeWithLanguageHintsAsync(BuildPcm16Wav([0x00, 0x00]), languageHints, false, prompt, CancellationToken.None);
        await using (await sut.StartStreamingWithLanguageHintsAndPromptAsync(languageHints, prompt, CancellationToken.None)) { }

        return (recording!, Reson8StreamingSession.BuildRealtimeUri(baseUrl, live!.ModelId, live.Language, live.Phrases, live.Options));
    }

    // Real connections, for both the recording and the live handshake.
    private static async Task<(T Result, List<int> Statuses)> WithLoopbackServerAsync<T>(
        Func<HttpListenerRequest, int> statusFor,
        int requestCount,
        Func<Reson8Plugin, Task<T>> act)
    {
        using var listener = new HttpListener();
        var baseUrl = $"http://127.0.0.1:{FreeTcpPort()}";
        listener.Prefixes.Add($"{baseUrl}/");
        listener.Start();
        var statuses = new List<int>();
        var serve = Task.Run(async () =>
        {
            while (statuses.Count < requestCount)
            {
                // ReSharper disable once AccessToDisposedClosure -- serve is awaited below, inside the listener's using-scope.
                var context = await listener.GetContextAsync();
                var status = statusFor(context.Request);
                statuses.Add(status);
                await context.Request.InputStream.CopyToAsync(Stream.Null);
                context.Response.StatusCode = status;
                // A refusal can come from a proxy, with a body that isn't Reson8's JSON object.
                context.Response.Close(
                    status == 200 ? """{ "text": "recording" }"""u8.ToArray() : "\"refused\""u8.ToArray(), willBlock: true);
            }
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "reson-key" } };
        host.SetSetting("customBaseURL", baseUrl);
        using var sut = new Reson8Plugin(new HttpClient(new SocketsHttpHandler { UseProxy = false }));
        await sut.ActivateAsync(host);

        var result = await act(sut);
        await serve.WaitAsync(TimeSpan.FromSeconds(10));
        return (result, statuses);
    }

    private static async Task<Reson8Plugin> CreateBatchPluginAsync(
        Action<HttpRequestMessage> onRequest,
        string? selectedModel = null,
        string response = """{ "text": "Hallo", "language": "de" }""")
    {
        var handler = new CapturingHandler((request, _) =>
        {
            onRequest(request);
            return JsonResponse(response);
        });
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "reson-key" } };
        if (selectedModel is not null)
        {
            host.SetSetting("selectedModel", selectedModel);
            host.SetSetting("fetchedCustomModels", new[] { new Reson8CustomModel(selectedModel, "Domain Model", null, null) });
        }

        var sut = new Reson8Plugin(new HttpClient(handler));
        await sut.ActivateAsync(host);
        return sut;
    }
}
