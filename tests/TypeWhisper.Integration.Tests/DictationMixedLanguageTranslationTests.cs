using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Live text without one agreed language, dictated under Auto with a translation target.</summary>
public sealed class DictationMixedLanguageTranslationTests
{
    private const string LiveText = "Guten Morgen see you soon";
    private const string BatchText = "Guten Morgen, see you soon.";

    [Theory]
    [InlineData("en")]
    [InlineData(null)]
    [Trait("Category", "Integration")]
    public Task LiveTextWithoutOneLanguage_IsTranscribedAgainAndTranslated(string? lastLanguage) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture("fr");
            fixture.Plugin.EnqueueText(BatchText, "de");

            var result = await DictateAsync(fixture, lastLanguage);

            Assert.Equal("ready", result.Status);
            Assert.Equal(1, fixture.Plugin.TranscriptionCount);
            Assert.Equal([$"[de>fr] {BatchText} "], Typed(fixture));
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task AgreeingLanguages_ReuseTheLiveText() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("fr");

        await DictateAsync(fixture, "de");

        Assert.Equal(0, fixture.Plugin.TranscriptionCount);
        Assert.Equal([$"[de>fr] {LiveText} "], Typed(fixture));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ChosenLanguage_ReusesTheLiveText() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("fr");
        fixture.Settings.Update(current => current with { Language = "de" });

        await DictateAsync(fixture, "en");

        Assert.Equal(0, fixture.Plugin.TranscriptionCount);
        Assert.Equal([$"[de>fr] {LiveText} "], Typed(fixture));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task NoTarget_ReusesTheLiveText() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture(null);

        await DictateAsync(fixture, "en");

        Assert.Equal(0, fixture.Plugin.TranscriptionCount);
        Assert.Equal([LiveText + " "], Typed(fixture));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task AvailableLlmProvider_TranslatesTheLiveText() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("fr");
        fixture.Llm.IsAvailable = true;
        fixture.Llm.EnqueueStream("Bonjour");

        await DictateAsync(fixture, "en");

        Assert.Equal(0, fixture.Plugin.TranscriptionCount);
        Assert.Equal(["Bonjour "], Typed(fixture));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task TargetOnlyAnLlmCanProduce_IsNotTranscribedAgain() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("ja");

        var result = await DictateAsync(fixture, "en");

        Assert.Equal(0, fixture.Plugin.TranscriptionCount);
        Assert.Equal(Loc.Instance["Translation.JapaneseNeedsLlm"], result.Message);
        AssertLiveTextKept(fixture, result);
    });

    [Theory]
    [InlineData(null, "fr", 1)]
    [InlineData("fr", "", 0)]
    [Trait("Category", "Integration")]
    public Task ProfileTarget_DecidesOverTheGlobalOne(string? globalTarget, string profileTarget, int batchCalls) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(globalTarget);
            fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
            {
                Id = "profile", Name = "Profile", TranslationTarget = profileTarget,
            });
            fixture.Plugin.EnqueueText(BatchText, "de");

            await DictateAsync(fixture, "en", "profile");

            Assert.Equal(batchCalls, fixture.Plugin.TranscriptionCount);
            Assert.Equal(
                [batchCalls == 0 ? LiveText + " " : $"[de>fr] {BatchText} "],
                Typed(fixture)
            );
        });

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("", "de", null)]
    [InlineData(BatchText, null, null)]
    [InlineData(BatchText, " ", null)]
    [InlineData(BatchText, "de", 0.9f)]
    [InlineData("Thank you.", "en", 0.5f)]
    [Trait("Category", "Integration")]
    public Task UnusableSecondTranscription_KeepsTheLiveTextInHistory(
        string? batchText, string? batchLanguage, float? noSpeechProbability) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture("fr");
            fixture.Settings.Update(current => current with { TranscribeShortQuietClipsAggressively = false });
            if (batchText is null)
            {
                fixture.Plugin.EnqueueFailure("provider is down");
            }
            else
            {
                fixture.Plugin.EnqueueResult(_ => Task.FromResult(
                    new PluginTranscriptionResult(batchText, batchLanguage, 1, noSpeechProbability)));
            }

            var result = await DictateAsync(fixture, "en");

            Assert.Equal(1, fixture.Plugin.TranscriptionCount);
            Assert.Equal(Loc.Instance["Translation.SourceLanguageUnknown"], result.Message);
            AssertLiveTextKept(fixture, result);
            Assert.Equal(
                batchText is null,
                fixture.Provider.GetRequiredService<IErrorLogService>().Entries
                    .Any(entry => entry.Message.Contains("provider is down", StringComparison.Ordinal))
            );
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelDuringTheSecondTranscription_LeavesNothingBehind() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = CreateFixture("fr");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Plugin.EnqueueResult(async ct =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new PluginTranscriptionResult(BatchText, "de", 1);
        });
        var (session, stop) = await StopAsync(fixture, "en");
        await BoundedTest.WaitAsync(entered.Task);

        await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());

        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        await BoundedTest.WaitAsync(stop);
        Assert.Empty(Typed(fixture));
        Assert.Empty(fixture.History.Records);
    });

    private static void AssertLiveTextKept(OrchestratorCompositionFixture fixture, DictationSessionResult result)
    {
        Assert.Equal("failed", result.Status);
        Assert.Empty(Typed(fixture));
        var record = Assert.Single(fixture.History.Records);
        Assert.Equal(TranscriptionRecordStatus.ProcessingFailed, record.Status);
        Assert.Equal(LiveText, OneLine(record.RawText));
        Assert.Equal(result.Message, record.FailureMessage);
        Assert.True(fixture.Provider.GetRequiredService<SessionAudioFileService>().HasAudio(record.AudioFileName));
    }

    private static IEnumerable<string> Typed(OrchestratorCompositionFixture fixture) =>
        fixture.InsertionPlatform.Typed.Select(OneLine);

    // How live segments are joined is not under test here.
    private static string OneLine(string text) => text.Replace('\n', ' ');

    private static OrchestratorCompositionFixture CreateFixture(string? target)
    {
        var fixture = new OrchestratorCompositionFixture(
            translation: provider => new OfflineTranslation(provider.GetRequiredService<PluginManager>()));
        fixture.Llm.IsAvailable = false;
        fixture.Plugin.SupportsStreaming = true;
        fixture.Settings.Update(current => current with
        {
            LiveTranscriptionEnabled = true,
            LiveTranscriptionStreamingEnabled = true,
            TranslationTargetLanguage = target,
        });
        return fixture;
    }

    private static async Task<DictationSessionResult> DictateAsync(
        OrchestratorCompositionFixture fixture, string? lastLanguage, string? profileId = null)
    {
        var (session, stop) = await StopAsync(fixture, lastLanguage, profileId);
        await BoundedTest.WaitAsync(stop);
        return await fixture.WaitForResultAsync(session);
    }

    private static async Task<(int Session, Task Stop)> StopAsync(
        OrchestratorCompositionFixture fixture, string? lastLanguage, string? profileId = null)
    {
        var stream = new LabelledStreamingSession(
            new StreamingTranscriptEvent("Guten Morgen", true) { DetectedLanguage = "de" },
            new StreamingTranscriptEvent("see you soon", true) { DetectedLanguage = lastLanguage });
        fixture.Plugin.CustomStreamingSession = stream;
        await fixture.Provider.GetRequiredService<ModelManagerService>()
            .LoadModelAsync(fixture.Settings.Current.SelectedModelId!);
        var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(profileId));
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(stream.FirstAudio.Task);
        return (session, fixture.Orchestrator.StopAsync());
    }

    /// <summary>Answers the first audio chunk with the given segments.</summary>
    private sealed class LabelledStreamingSession(params StreamingTranscriptEvent[] segments) : IStreamingSession
    {
        public event Action<StreamingTranscriptEvent>? TranscriptReceived;

        internal TaskCompletionSource FirstAudio { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct)
        {
            if (FirstAudio.Task.IsCompleted)
            {
                return Task.CompletedTask;
            }

            foreach (var segment in segments)
            {
                TranscriptReceived?.Invoke(segment);
            }

            FirstAudio.TrySetResult();
            return Task.CompletedTask;
        }

        public Task FinalizeAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The real service, except that a known language is translated without a local model.</summary>
    private sealed class OfflineTranslation(PluginManager plugins) : ITranslationService, IDisposable
    {
        private readonly TranslationService _real = new(plugins);

        public bool NeedsSourceLanguage(string targetLang) => _real.NeedsSourceLanguage(targetLang);

        public Task<string> TranslateAsync(string text, string sourceLang, string targetLang,
            LlmCallCapture? capture = null, CancellationToken ct = default) =>
            sourceLang == "auto"
                ? _real.TranslateAsync(text, sourceLang, targetLang, capture, ct)
                : Task.FromResult($"[{sourceLang}>{targetLang}] {text}");

        public Task<IReadOnlyList<string?>> TranslateSegmentsAsync(IReadOnlyList<string> texts, string sourceLang,
            string targetLang, LlmCallCapture? capture = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public void Dispose() => _real.Dispose();
    }
}
