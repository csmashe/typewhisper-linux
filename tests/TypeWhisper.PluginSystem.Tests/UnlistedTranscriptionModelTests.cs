using System.Text;
using System.Text.RegularExpressions;
using TypeWhisper.Plugin.Gemini;
using TypeWhisper.Plugin.Meta;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.Plugin.Reson8;
using TypeWhisper.Plugin.Voxtral;
using TypeWhisper.Plugin.Xai;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>The Dictation page names the model that replaces an unlisted one, so it must be the one that is sent.</summary>
public sealed partial class UnlistedTranscriptionModelTests
{
    [Theory]
    [InlineData("OpenAi", "whisper-1", "gpt-transcribe", "gpt-transcribe", "gpt-5.5", "gpt-transcribe")]
    [InlineData("OpenRouter", "old/audio", "openai/whisper-large-v3-turbo", "openai/whisper-large-v3-turbo", "a/audio", "openai/whisper-large-v3-turbo")]
    [InlineData("OpenRouter", "old/audio", "a/audio", "a/audio", "a/audio", "b/audio")]
    [InlineData("Gemini", "gemini-3.1-transcribe", "gemini-3.6-transcribe", "gemini-3.6-transcribe", "gemini-3.5-transcribe", "gemini-3.6-transcribe")]
    [InlineData("Meta", "muse-voice-transcribe-0.9", "muse-voice-transcribe-1.0", "muse-voice-transcribe-1.0", "muse-spark-1.3", "muse-voice-transcribe-1.1", "muse-voice-transcribe-1.0")]
    [InlineData("Meta", "muse-voice-transcribe-0.9", "muse-voice-transcribe-1.2", "muse-voice-transcribe-1.2", "muse-spark-1.3", "muse-voice-transcribe-1.1", "muse-voice-transcribe-1.2")]
    // Reson8 runs the account's default when a request names no model.
    [InlineData("Reson8", "custom-a", Reson8Plugin.DefaultModelId, null, "custom-b")]
    [InlineData("Voxtral", "voxtral-mini-latest", "voxtral-mini-transcribe-3-0", "voxtral-mini-transcribe-3-0")]
    [InlineData("Voxtral", "voxtral-small-transcribe-3", "voxtral-small-transcribe-3-0", "voxtral-small-transcribe-3-0")]
    [InlineData("Xai", "older-id", XaiPlugin.DefaultSttModelId, XaiPlugin.SttApiModelId)]
    public async Task NamesTheModelThatIsSent(string provider, string saved, string named, string? sent, params string[] listed)
    {
        var server = new Provider(listed);
        using var http = new HttpClient(server);
        var (plugin, refresh) = Create(provider, http);
        using var _ = plugin;
        await plugin.ActivateAsync(new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } });
        await refresh();
        using var app = new SavedModelManager(plugin, saved);

        var shown = plugin.TranscriptionModelForUnlistedSelection(saved);
        await app.AcquireAsync();
        await plugin.TranscribeAsync(new byte[3200], "en", false, null, CancellationToken.None);

        Assert.Equal(named, shown);
        Assert.Contains(plugin.TranscriptionModels, model => model.Id == shown);
        Assert.True(server.ReceivedAudio);
        Assert.Equal(sent, server.SentModel);
    }

    [Fact]
    public async Task Reson8_WithoutItsLists_NamesNoReplacement()
    {
        using var http = new HttpClient(new Provider([]));
        using var plugin = new Reson8Plugin(http);
        await plugin.ActivateAsync(new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } });

        ITranscriptionEngineRole engine = plugin;
        Assert.Null(engine.TranscriptionModelForUnlistedSelection("custom-a"));
    }

    private static (ITranscriptionEnginePlugin Plugin, Func<Task> Refresh) Create(string provider, HttpClient http)
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        switch (provider)
        {
            case "OpenAi":
                var openAi = new OpenAiPlugin(http, refreshModelsAutomatically: true, clock: clock);
                return (openAi, () => openAi.ModelRefreshTask);
            case "OpenRouter":
                var openRouter = new OpenRouterPlugin(http, refreshModelsAutomatically: true, clock: clock);
                return (openRouter, () => openRouter.CatalogRefreshTask);
            case "Gemini":
                var gemini = new GeminiPlugin(http, refreshModelsAutomatically: true, clock: clock);
                return (gemini, () => gemini.ModelCatalogRefreshTask);
            case "Meta":
                var meta = new MetaPlugin(http, refreshModelsAutomatically: true, clock: clock);
                return (meta, () => meta.ModelRefreshTask);
            case "Reson8":
                var reson8 = new Reson8Plugin(http, refreshModelsAutomatically: true, clock);
                return (reson8, () => reson8.ModelRefreshTask);
            case "Voxtral":
                return (new VoxtralPlugin(http), () => Task.CompletedTask);
            default:
                return (new XaiPlugin(http), () => Task.CompletedTask);
        }
    }

    // A JSON field, a form field or a query parameter.
    [GeneratedRegex("\"model\"\\s*:\\s*\"(?<id>[^\"]+)|name=\"?model\"?\\s+(?<id>\\S+)|[?&](custom_)?model(_id)?=(?<id>[^&]+)")]
    private static partial Regex ModelInRequest();

    /// <summary>Lists <paramref name="listed" /> in each provider's format and records the model sent with the audio.</summary>
    private sealed class Provider(string[] listed) : HttpMessageHandler
    {
        public bool ReceivedAudio { get; private set; }
        public string? SentModel { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            if (request.Method == HttpMethod.Get)
                return ProviderListHandler.Json(ListFor(url));
            // Gemini uploads the audio before the request that names the model.
            if (url.AbsolutePath.Contains("/upload/", StringComparison.Ordinal))
            {
                var upload = ProviderListHandler.Json("""{"file":{"name":"files/a","uri":"https://files.test/a","state":"ACTIVE"}}""");
                upload.Headers.Add("X-Goog-Upload-URL", url.AbsoluteUri);
                return upload;
            }

            // Gemini deletes the upload afterwards.
            if (request.Method == HttpMethod.Delete)
                return ProviderListHandler.Json("{}");

            var body = Encoding.Latin1.GetString(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            var model = ModelInRequest().Match(body + url.Query);
            ReceivedAudio = true;
            SentModel = model.Success ? model.Groups["id"].Value : null;
            return ProviderListHandler.Json("""{"text":"spoken","transcript":"spoken","status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"spoken"}]}]}""");
        }

        private string ListFor(Uri url)
        {
            if (url.AbsolutePath.EndsWith("/v1/model", StringComparison.Ordinal))
                return """[{"id":"resonant-1","displayName":"Resonant-1","isDefault":true}]""";
            if (url.AbsolutePath.EndsWith("/custom-model", StringComparison.Ordinal))
                return "[" + string.Join(",", listed.Select(id => $$"""{"id":"{{id}}","name":"{{id}}"}""")) + "]";
            return $$"""{"data":[{{string.Join(",", listed.Select(id => $$"""{"id":"{{id}}"}"""))}}],"models":[{{string.Join(",", listed.Select(id => $$"""{"name":"models/{{id}}"}"""))}}]}""";
        }
    }
}
