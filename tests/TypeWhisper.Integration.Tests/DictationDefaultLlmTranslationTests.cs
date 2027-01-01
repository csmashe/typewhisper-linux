using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Translation goes to the Default LLM only, although another provider is listed first.</summary>
public sealed class DictationDefaultLlmTranslationTests
{
    private const string ChosenModel = "plugin:chosen:second";

    private readonly RecordingLlm _first = new("first");
    private readonly RecordingLlm _chosen = new("chosen");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public Task Dictation_IsTranslatedByTheDefaultLlm(bool profileTarget) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(ChosenModel);
        if (profileTarget)
        {
            fixture.Settings.Update(current => current with { TranslationTargetLanguage = null });
            fixture.Provider.GetRequiredService<IProfileService>().AddProfile(
                new Profile { Id = "profile", Name = "Profile", TranslationTarget = "de" });
        }

        var result = await DictateAsync(fixture, profileTarget ? "profile" : null);

        Assert.Equal("ready", result.Status);
        Assert.Equal("translated by chosen", result.Text);
        Assert.Equal(["second"], _chosen.Models);
        Assert.Empty(_first.Models);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ProcessText_IsTranslatedByTheDefaultLlm() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(ChosenModel);

        var processed = await fixture.Orchestrator.ProcessTextAsync(new TextProcessingRequest("hello there"));

        Assert.Equal("translated by chosen", processed.Text);
        Assert.Equal(["second"], _chosen.Models);
        Assert.Empty(_first.Models);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task BrokenDefault_KeepsTheDictationForARetry() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(ChosenModel);
        _chosen.IsAvailable = false;

        var result = await DictateAsync(fixture);

        AssertRefusedAndKept(fixture, result, "hello there");

        _chosen.IsAvailable = true;
        fixture.Plugin.EnqueueText("hello there", "en");
        await fixture.Orchestrator.RetryFromHistoryAsync(Assert.Single(fixture.History.Records).Id);

        Assert.Equal("translated by chosen", Assert.Single(fixture.History.Records).FinalText);
        Assert.Equal(["second"], _chosen.Models);
        Assert.Empty(_first.Models);
    });

    [Theory]
    [InlineData("auto")]
    [InlineData("en")]
    [Trait("Category", "Integration")]
    public Task BrokenDefault_KeepsLiveTextWithoutASecondTranscription(string language) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(ChosenModel);
        _chosen.IsAvailable = false;
        fixture.Plugin.SupportsStreaming = true;
        fixture.Settings.Update(current => current with
        {
            Language = language, LiveTranscriptionEnabled = true, LiveTranscriptionStreamingEnabled = true,
        });
        var stream = new OneSegmentStream("live words");
        fixture.Plugin.CustomStreamingSession = stream;
        await fixture.Provider.GetRequiredService<ModelManagerService>()
            .LoadModelAsync(fixture.Settings.Current.SelectedModelId!);
        var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(stream.FirstAudio.Task);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());

        var result = await fixture.WaitForResultAsync(session);

        Assert.Equal(0, fixture.Plugin.TranscriptionCount);
        AssertRefusedAndKept(fixture, result, "live words");
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task BrokenDefault_FailsProcessTextButNotTextInTheTargetLanguage() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("plugin:missing:model");

        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            fixture.Orchestrator.ProcessTextAsync(new TextProcessingRequest("hello there")));
        var german = await fixture.Orchestrator.ProcessTextAsync(new TextProcessingRequest("guten Tag", Language: "de"));

        Assert.Equal(PluginRequestFailureKind.Configuration, error.FailureKind);
        Assert.Equal(Loc.Instance.GetString("Prompts.SelectedProviderMissing", "missing · model"), error.Message);
        Assert.Equal("guten Tag", german.Text, ignoreCase: true);
        Assert.Empty(_first.Models);
        Assert.Empty(_chosen.Models);
    });

    [Theory]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("\"\"", false)]
    [InlineData("\u200B", false)]
    [InlineData("", true)]
    [Trait("Category", "Integration")]
    public Task EmptyTranslation_KeepsTheDictationForARetry(string answer, bool afterPrompt) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(ChosenModel);
        if (afterPrompt) AddPromptProfile(fixture);
        _chosen.Translation = answer;
        var requests = afterPrompt ? 2 : 1;

        var result = await DictateAsync(fixture, afterPrompt ? "profile" : null);

        Assert.Equal("failed", result.Status);
        Assert.Equal(EmptyAnswer, result.Message);
        Assert.Empty(fixture.InsertionPlatform.Typed);
        Assert.Equal(requests, _chosen.Models.Count);
        var record = Assert.Single(fixture.History.Records);
        Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, record.Status);
        Assert.Equal("hello there", record.RawText);

        _chosen.Translation = "hallo";
        fixture.Plugin.EnqueueText("hello there", "en");
        await fixture.Orchestrator.RetryFromHistoryAsync(record.Id);

        Assert.Equal("hallo", Assert.Single(fixture.History.Records).FinalText);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public Task EmptyTranslation_FailsTextProcessing(bool afterPrompt) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(ChosenModel);
        if (afterPrompt) AddPromptProfile(fixture);
        _chosen.Translation = " ";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        fixture.Settings.Update(current => current with
        {
            ApiServerEnabled = true, ApiServerBearerToken = "integration-token", ApiServerPort = port,
        });
        var api = fixture.Provider.GetRequiredService<HttpApiService>();
        await BoundedTest.WaitAsync(Task.Run(api.ApplySettings));
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "integration-token");

        using var response = await BoundedTest.WaitAsync(client.PostAsJsonAsync(
            $"http://127.0.0.1:{port}/v1/text/process",
            new { text = "hello there", profile_id = afterPrompt ? "profile" : null }));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Equal("provider_failed", body!["reason"]);
        Assert.Equal(EmptyAnswer, body["error"]);
    });

    private string EmptyAnswer => Loc.Instance.GetString("Translation.EmptyAnswer", _chosen.ProviderName);

    private static void AddPromptProfile(OrchestratorCompositionFixture fixture)
    {
        fixture.Provider.GetRequiredService<IPromptActionService>().AddAction(
            new PromptAction { Id = "prompt", Name = "Prompt", SystemPrompt = "Return the text." });
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(
            new Profile { Id = "profile", Name = "Profile", PromptActionId = "prompt", TranslationTarget = "de" });
    }

    private void AssertRefusedAndKept(OrchestratorCompositionFixture fixture, DictationSessionResult result, string text)
    {
        var problem = Loc.Instance.GetString("Prompts.SelectedProviderUnavailable", _chosen.ProviderName);
        Assert.Equal("failed", result.Status);
        Assert.Equal(problem, result.Message);
        Assert.Empty(fixture.InsertionPlatform.Typed);
        Assert.Empty(_first.Models);
        Assert.Empty(_chosen.Models);
        var record = Assert.Single(fixture.History.Records);
        Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, record.Status);
        Assert.Equal(text, record.RawText);
        Assert.True(fixture.Provider.GetRequiredService<SessionAudioFileService>().HasAudio(record.AudioFileName));
        // The app passes its own resolver, so the problem is logged like a broken prompt provider.
        Assert.Single(fixture.Provider.GetRequiredService<IErrorLogService>().Entries,
            entry => entry.Message == problem && entry.Category == ErrorCategory.Prompt);
    }

    private OrchestratorCompositionFixture CreateFixture(string defaultLlm)
    {
        var fixture = new OrchestratorCompositionFixture();
        fixture.ReplaceLlmProviders(_first, _chosen);
        fixture.Settings.Update(current => current with
        {
            Language = "en", TranslationTargetLanguage = "de", DefaultLlmProvider = defaultLlm,
        });
        return fixture;
    }

    private static async Task<DictationSessionResult> DictateAsync(
        OrchestratorCompositionFixture fixture, string? profileId = null)
    {
        fixture.Plugin.EnqueueText("hello there", "en");
        var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(profileId));
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        return await fixture.WaitForResultAsync(session);
    }

    private sealed class RecordingLlm(string id) : ILlmProviderRole
    {
        public string PluginId => id;
        public string ProviderName => $"LLM {id}";
        public bool IsAvailable { get; set; } = true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } =
            [new("default", "Default"), new("second", "Second")];
        internal List<string> Models { get; } = [];
        internal string Translation { get; set; } = $"translated by {id}";

        public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
        {
            Models.Add(model);
            return Task.FromResult(userText.StartsWith("Translate from", StringComparison.Ordinal)
                ? Translation
                : "prompted");
        }
    }

    /// <summary>Answers the first audio chunk with one segment that names no language.</summary>
    private sealed class OneSegmentStream(string text) : IStreamingSession
    {
        public event Action<StreamingTranscriptEvent>? TranscriptReceived;

        internal TaskCompletionSource FirstAudio { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct)
        {
            if (!FirstAudio.Task.IsCompleted)
            {
                TranscriptReceived?.Invoke(new StreamingTranscriptEvent(text, true));
                FirstAudio.TrySetResult();
            }

            return Task.CompletedTask;
        }

        public Task FinalizeAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
