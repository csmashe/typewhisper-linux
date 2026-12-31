using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.FillerWords;
using TypeWhisper.Plugin.Reson8;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Recordings sent with several chosen languages to an engine that may not report which one it heard.</summary>
public sealed class DictationUnknownLanguageTests
{
    private const string Text = "see you soon";

    private static string UnknownLanguageMessage => Loc.Instance["Translation.SourceLanguageUnknown"];

    [Theory]
    [InlineData("de", "en", null)]
    [InlineData("en", "de", null)]
    [InlineData("de", "en", "")]
    [InlineData("en", "de", " ")]
    [Trait("Category", "Integration")]
    public Task NoReportedLanguage_StopsTheTranslationAndKeepsTheDictation(
        string first, string second, string? reported) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture("de", first, second);
            Enqueue(fixture, reported);

            await DictateAsync(fixture);

            Assert.Equal([first, second], fixture.Plugin.ReceivedLanguageHints);
            Assert.Equal(1, fixture.Plugin.TranscriptionCount);
            Assert.Empty(fixture.InsertionPlatform.Typed);
            AssertKeptWithoutLanguage(fixture);
        });

    [Theory]
    [InlineData("de", "en")]
    [InlineData("en", "de")]
    [Trait("Category", "Integration")]
    public Task NoReportedLanguage_IsTranslatedFromAnUnknownSourceByAnLlm(string first, string second) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture("de", first, second);
            fixture.Llm.IsAvailable = true;
            fixture.Llm.EnqueueStream("bis bald");
            Enqueue(fixture, null);

            await DictateAsync(fixture);

            Assert.Equal(["bis bald "], fixture.InsertionPlatform.Typed);
            Assert.StartsWith("Translate from auto to de:", Assert.Single(fixture.Llm.Prompts).User, StringComparison.Ordinal);
            Assert.Null(Assert.Single(fixture.History.Records).Language);
        });

    [Theory]
    [InlineData("de", "en", null)]
    [InlineData("en", "de", null)]
    [InlineData("de", "en", "")]
    [Trait("Category", "Integration")]
    public Task NoTarget_InsertsTheTextAndSavesNoLanguage(string first, string second, string? reported) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(null, first, second);
            Enqueue(fixture, reported);

            await DictateAsync(fixture);

            Assert.Equal([Text + " "], fixture.InsertionPlatform.Typed);
            var record = Assert.Single(fixture.History.Records);
            Assert.Equal(TranscriptionRecordStatus.Succeeded, record.Status);
            Assert.Null(record.Language);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task LanguagesOfAProfile_FollowTheSameRule() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("de", "fr");
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
        {
            Id = "profile", Name = "Profile", InputLanguage = "de", InputLanguageHints = ["en"],
        });
        Enqueue(fixture, null);

        await DictateAsync(fixture, "profile");

        Assert.Empty(fixture.InsertionPlatform.Typed);
        AssertKeptWithoutLanguage(fixture);
    });

    [Theory]
    [InlineData("en", "[en>de] " + Text)]
    [InlineData("de", Text)]
    [Trait("Category", "Integration")]
    public Task ReportedLanguage_IsUsed(string reported, string expected) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("de", "de", "en");
        Enqueue(fixture, reported);

        await DictateAsync(fixture);

        Assert.Equal([expected + " "], fixture.InsertionPlatform.Typed);
        Assert.Equal(reported, Assert.Single(fixture.History.Records).Language);
    });

    // Every case sends the engine only English, if in two variants.
    [Theory]
    [InlineData(true, null, "en")]
    [InlineData(true, "", "en")]
    [InlineData(false, null, "en", "de")]
    [InlineData(true, null, "en", "de", "[en,fr]")]
    [InlineData(true, null, "en", "en-US", "[en,fr]")]
    [InlineData(true, null, "en", "en-US")]
    [Trait("Category", "Integration")]
    public Task OneLanguageSent_IsTheSpokenLanguage(
        bool takesSeveral, string? reported, string first, string? second = null, string? supported = null) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture("de", second is null ? [first] : [first, second]);
            fixture.Plugin.SupportsLanguageHints = takesSeveral;
            fixture.Plugin.SupportedLanguages = supported?.Trim('[', ']').Split(',') ?? [];
            Enqueue(fixture, reported);

            await DictateAsync(fixture);

            Assert.Equal(["en"], fixture.Plugin.ReceivedLanguages);
            Assert.Equal([$"[en>de] {Text} "], fixture.InsertionPlatform.Typed);
            Assert.Equal("en", Assert.Single(fixture.History.Records).Language);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task EngineTranslationToEnglish_IsStillEnglish() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("de", "de", "fr");
        fixture.Plugin.SupportsTranslation = true;
        fixture.Settings.Update(current => current with { TranscriptionTask = "translate" });
        Enqueue(fixture, null);

        await DictateAsync(fixture);

        Assert.Equal([$"[en>de] {Text} "], fixture.InsertionPlatform.Typed);
    });

    [Theory]
    [InlineData(true, "de")]
    [InlineData(false, "de")]
    [InlineData(false, null)]
    [Trait("Category", "Integration")]
    public Task LiveTextFallingBackToTheRecording_FollowsTheSameRule(bool liveTextArrives, string? target) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(target, "de", "en");
            var stream = await EnableLiveTextAsync(fixture, "live words");
            if (!liveTextArrives)
            {
                fixture.Plugin.StreamingSession = null;
            }

            Enqueue(fixture, null);

            await DictateAsync(fixture, afterAudio: liveTextArrives ? stream.FirstAudio.Task : Task.CompletedTask);

            Assert.Equal(1, fixture.Plugin.TranscriptionCount);
            if (target is not null)
            {
                Assert.Empty(fixture.InsertionPlatform.Typed);
                AssertKeptWithoutLanguage(fixture);
                return;
            }

            Assert.Equal([Text + " "], fixture.InsertionPlatform.Typed);
            Assert.Null(Assert.Single(fixture.History.Records).Language);
        });

    [Theory]
    [InlineData("de", "en")]
    [InlineData("en", "de")]
    [Trait("Category", "Integration")]
    public Task Retry_StopsTheTranslationAndClearsTheGuessedLanguage(string first, string second) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture("de", first, second);
            var id = await SaveFailedDictationAsync(fixture, guessedLanguage: first);
            Enqueue(fixture, "");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Orchestrator.RetryFromHistoryAsync(id));

            Assert.Equal(UnknownLanguageMessage, error.Message);
            Assert.Empty(fixture.InsertionPlatform.ClipboardWrites);
            AssertKeptWithoutLanguage(fixture);
        });

    [Theory]
    [InlineData(null, Text)]
    [InlineData("de", "bis bald")]
    [Trait("Category", "Integration")]
    public Task Retry_SavesNoLanguage(string? target, string expected) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(target, "de", "en");
        fixture.Llm.IsAvailable = true;
        fixture.Llm.EnqueueStream("bis bald");
        var id = await SaveFailedDictationAsync(fixture, guessedLanguage: "de");
        Enqueue(fixture, null);

        var recovered = await fixture.Orchestrator.RetryFromHistoryAsync(id);

        Assert.Equal(expected, recovered.FinalText);
        Assert.Null(recovered.Language);
    });

    [Theory]
    [InlineData("en")]
    [InlineData(null)]
    [Trait("Category", "Integration")]
    public Task RetryWithAKnownLanguage_TranslatesTheKeptDictation(string? reported) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("de", "de", "en");
        Enqueue(fixture, null);
        await DictateAsync(fixture);
        var failed = Assert.Single(fixture.History.Records);
        if (reported is null)
        {
            // What the message asks for.
            fixture.Settings.Update(current => current.WithLanguageHints(["en"]));
        }

        Enqueue(fixture, reported);

        var recovered = await fixture.Orchestrator.RetryFromHistoryAsync(failed.Id);

        Assert.Equal($"[en>de] {Text}", recovered.FinalText);
        Assert.Equal("en", recovered.Language);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Reson8Rumble_NeverReportsALanguage() => BoundedTest.RunAsync(async () =>
    {
        await using var server = await Reson8Server.StartAsync();
        using var reson8 = new Reson8Plugin();
        await reson8.ActivateAsync(new Reson8Host(server.Url));
        Assert.True((await reson8.ValidateAsync())!.IsSuccess);
        reson8.SelectModel("rumble-2-flash");
        await using var fixture = CreateFixture("de", "de", "en");
        fixture.AddTranscriptionEngine(reson8);
        var modelId = ModelManagerService.GetPluginModelId(reson8.PluginId, "rumble-2-flash");
        fixture.Settings.Update(current => current with { SelectedModelId = modelId });

        await DictateAsync(fixture);
        await reson8.DeactivateAsync();

        // The key check before it sent a recording without a language.
        Assert.Equal([null, "de,en"], server.Languages);
        Assert.Empty(fixture.InsertionPlatform.Typed);
        AssertKeptWithoutLanguage(fixture);
    });

    // The first chosen language decides, right or wrong, as it did before the language counted as unknown.
    public static TheoryData<string, string, string?, string, string> FormattedTexts => new()
    {
        { "de", "en", null, "Ähm, guten Tag", "Guten Tag" },
        { "de", "en", null, "Treffen ähm um acht", "Treffen um 8" },
        { "de", "en", null, "Um, hello there", "Um, hello there" },
        { "de", "en", null, "Hallo Komma neue Zeile Welt", "Hallo Komma\nWelt" },
        { "de", "en", "", "Treffen ähm um acht", "Treffen ähm um 8" },
        { "en", "de", null, "Um, hello there", "Hello there" },
        { "en", "de", null, "Ähm, guten Tag", "Ähm, guten Tag" },
        { "en", "de", null, "Treffen ähm um acht", "Treffen ähm 8" },
        { "en", "de", "", "meet me um at twenty three", "meet me um at 23" },
        { "en", "en", "", "meet me um at twenty three", "meet me um at 23" },
    };

    [Theory]
    [MemberData(nameof(FormattedTexts))]
    [Trait("Category", "Integration")]
    public Task NoTarget_FormatsTheTextInTheFirstLanguage(
        string first, string second, string? reported, string spoken, string expected) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(null, first, second);
            using var fillerWords = new FillerWordsPlugin();
            PluginManagerTestAccess.SetPostProcessors(fixture.PluginManager, [fillerWords]);
            Enqueue(fixture, reported, spoken);
            await DictateAsync(fixture);
            var record = Assert.Single(fixture.History.Records);
            Enqueue(fixture, reported, spoken);

            var retried = await fixture.Orchestrator.RetryFromHistoryAsync(record.Id);

            Assert.Equal(expected + " ", Delivered(fixture));
            Assert.Equal(expected, retried.FinalText);
        });

    [Theory]
    [InlineData("de", "en", "Haus am See. ")]
    [InlineData("en", "de", "haus am See. ")]
    [Trait("Category", "Integration")]
    public Task NoTarget_FitsThePasteInTheFirstLanguage(string first, string second, string expected) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(null, ("gedit", "Editor"), first, second);
            fixture.Provider.GetRequiredService<TargetAppCorrectionLearningService>().Dispose();
            fixture.Settings.Update(current => current with { TargetAppCorrectionLearningEnabled = true });
            fixture.AtSpi.IsRunning = true;
            fixture.AtSpi.CurrentFocusedElement = new AtSpiElementRef("app", "/field");
            fixture.AtSpi.CaretContext = new DictationInsertionContext("Ich sehe das ", "");
            Enqueue(fixture, null, "Haus am See.");

            await DictateAsync(fixture);

            Assert.Equal(expected, Delivered(fixture));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public Task LiveTextUsedDirectly_IsFormattedInNoLanguage(bool languageDropped) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(null, "de", "en");
        using var fillerWords = new FillerWordsPlugin();
        PluginManagerTestAccess.SetPostProcessors(fixture.PluginManager, [fillerWords]);
        var stream = await EnableLiveTextAsync(fixture, "Treffen ähm um acht");
        var engine = fixture.Plugin;

        await DictateAsync(fixture, afterAudio: AfterLiveTextAsync());

        Assert.Equal(0, fixture.Plugin.TranscriptionCount);
        Assert.Equal("Treffen ähm um 8 ", Delivered(fixture));
        return;

        async Task AfterLiveTextAsync()
        {
            await stream.FirstAudio.Task;
            if (languageDropped)
            {
                // As after a refresh of the engine's model list.
                engine.SupportedLanguages = ["en", "fr"];
            }
        }
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task PluginsBeforeAnUnknownTranslation_GetTheFirstLanguage() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("en", "de", "en");
        using var fillerWords = new FillerWordsPlugin();
        PluginManagerTestAccess.SetPostProcessors(fixture.PluginManager, [fillerWords]);
        fixture.Llm.IsAvailable = true;
        fixture.Llm.EnqueueStream("Good day");
        Enqueue(fixture, null, "Ähm, guten Tag");

        await DictateAsync(fixture);

        Assert.Equal("Translate from auto to en:\n\nGuten Tag", Assert.Single(fixture.Llm.Prompts).User);
        Assert.Equal(["Good day "], fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task RetryWithOneLanguage_ReplacesTheGuessedOne() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("de", "en");
        var id = await SaveFailedDictationAsync(fixture, guessedLanguage: "de");
        Enqueue(fixture, null);

        var recovered = await fixture.Orchestrator.RetryFromHistoryAsync(id);

        Assert.Equal($"[en>de] {Text}", recovered.FinalText);
        Assert.Equal("en", recovered.Language);
    });

    [Theory]
    [InlineData(null, "en")]
    [InlineData("fr", "fr")]
    [Trait("Category", "Integration")]
    public Task RetryFailingAfterTheTranscription_ReplacesTheGuessedLanguage(string? reported, string expected) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture("de", "en");
            var id = await SaveFailedDictationAsync(fixture, guessedLanguage: "de");
            Enqueue(fixture, reported);
            fixture.InsertionPlatform.OnClipboardWrite = _ => throw new InvalidOperationException("clipboard is gone");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Orchestrator.RetryFromHistoryAsync(id));

            var record = Assert.Single(fixture.History.Records);
            Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, record.Status);
            Assert.Equal(Text, record.RawText);
            Assert.Equal(expected, record.Language);
        });

    // Some of the texts are pasted instead of typed.
    private static string Delivered(OrchestratorCompositionFixture fixture) =>
        fixture.InsertionPlatform.Typed.Concat(fixture.InsertionPlatform.ClipboardWrites).First();

    private static void AssertKeptWithoutLanguage(OrchestratorCompositionFixture fixture)
    {
        var record = Assert.Single(fixture.History.Records);
        Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, record.Status);
        Assert.Equal(UnknownLanguageMessage, record.FailureMessage);
        Assert.Equal(Text, record.RawText);
        Assert.Null(record.Language);
        Assert.True(fixture.Provider.GetRequiredService<SessionAudioFileService>().HasAudio(record.AudioFileName));
    }

    private static OrchestratorCompositionFixture CreateFixture(string? target, params string[] languages) =>
        CreateFixture(target, null, languages);

    private static OrchestratorCompositionFixture CreateFixture(
        string? target, (string Process, string? Title)? focusedApp, params string[] languages)
    {
        var fixture = new OrchestratorCompositionFixture(
            focusedApp: focusedApp,
            translation: provider => new OfflineTranslation(provider.GetRequiredService<PluginManager>()));
        fixture.Llm.IsAvailable = false;
        fixture.Plugin.SupportsLanguageHints = true;
        fixture.Settings.Update(current =>
            current.WithLanguageHints(languages) with { TranslationTargetLanguage = target });
        return fixture;
    }

    private static void Enqueue(
        OrchestratorCompositionFixture fixture, string? reportedLanguage, string text = Text) =>
        fixture.Plugin.EnqueueResult(_ => Task.FromResult(new PluginTranscriptionResult(text, reportedLanguage!, 1)));

    private static async Task DictateAsync(
        OrchestratorCompositionFixture fixture, string? profileId = null, Task? afterAudio = null)
    {
        Assert.True(await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(profileId)) > 0);
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(afterAudio ?? Task.CompletedTask);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
    }

    private static async Task<ScriptedStreamingSession> EnableLiveTextAsync(
        OrchestratorCompositionFixture fixture, string text)
    {
        var stream = new ScriptedStreamingSession(text);
        fixture.Plugin.SupportsStreaming = true;
        fixture.Plugin.StreamingSession = stream;
        fixture.Settings.Update(current => current with
        {
            LiveTranscriptionEnabled = true, LiveTranscriptionStreamingEnabled = true,
        });
        await fixture.Provider.GetRequiredService<ModelManagerService>()
            .LoadModelAsync(fixture.Settings.Current.SelectedModelId!);
        return stream;
    }

    private static async Task<string> SaveFailedDictationAsync(
        OrchestratorCompositionFixture fixture, string guessedLanguage)
    {
        fixture.Plugin.EnqueueFailure("provider is down");
        await DictateAsync(fixture);
        var failed = Assert.Single(fixture.History.Records);
        Assert.True(fixture.History.TryReplaceRecord(failed with { Language = guessedLanguage }));
        return failed.Id;
    }

    /// <summary>Answers on this computer as Reson8 does for Rumble-2-Flash.</summary>
    private sealed class Reson8Server(WebApplication app, List<string?> languages) : IAsyncDisposable
    {
        internal string Url => app.Urls.Single();

        internal IReadOnlyList<string?> Languages => languages;

        internal static async Task<Reson8Server> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var languages = new List<string?>();
            app.MapGet("/v1/model", () => Json(
                """[{"id":"rumble-2-flash","displayName":"Rumble-2-Flash","endpoints":["prerecorded"],"languages":["de","en"]}]"""));
            app.MapGet("/v1/custom-model", () => Json("[]"));
            app.MapPost("/v1/speech-to-text/prerecorded", (HttpRequest request) =>
            {
                languages.Add(request.Query["language"]);
                return Json($$"""{"text":"{{Text}}","language":""}""");
            });
            await app.StartAsync();
            return new Reson8Server(app, languages);
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();

        private static IResult Json(string body) => Results.Text(body, "application/json");
    }

    private sealed class Reson8Host(string url) : IPluginHostServices, IPluginLocalization
    {
        private readonly Dictionary<string, JsonElement> _settings = new()
        {
            ["customBaseURL"] = JsonSerializer.SerializeToElement(url),
        };

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus => throw new NotSupportedException();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public IPluginLocalization Localization => this;
        public string CurrentLanguage => "en";
        public IReadOnlyList<string> AvailableLanguages => ["en"];
        public string GetString(string key) => key;
        public string GetString(string key, params object[] args) => key;
        public Task StoreSecretAsync(string key, string value) => Task.CompletedTask;
        public Task<string?> LoadSecretAsync(string key) => Task.FromResult<string?>("not-a-real-key");
        public Task DeleteSecretAsync(string key) => Task.CompletedTask;

        public T? GetSetting<T>(string key) =>
            _settings.TryGetValue(key, out var value) ? value.Deserialize<T>() : default;

        public void SetSetting<T>(string key, T value) => _settings[key] = JsonSerializer.SerializeToElement(value);
        public void Log(PluginLogLevel level, string message) { }
        public void NotifyCapabilitiesChanged() { }
    }
}
