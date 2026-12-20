using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Linux.Services.Vocabulary;
using TypeWhisper.Linux.Tests.Vocabulary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.Processes;
using TypeWhisper.Tests;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>Covers how a queued file resolves its ordered language hints from options and settings.</summary>
public sealed class FileTranscriptionLanguageHintsTests
{
    private static readonly AppSettings s_settings = AppSettings.Default.WithLanguageHints(["de", "en"]);

    [Fact]
    public void ResolveLanguageHints_ExplicitLanguage_Wins() =>
        Assert.Equal(["fr"], FileTranscriptionProcessor.ResolveLanguageHints(new FileTranscriptionProcessOptions(Language: "fr", LanguageHints: ["de"]), s_settings));

    [Fact]
    public void ResolveLanguageHints_AutoLanguage_IsAutomatic() =>
        Assert.Empty(FileTranscriptionProcessor.ResolveLanguageHints(new FileTranscriptionProcessOptions(Language: "auto"), s_settings));

    [Fact]
    public void ResolveLanguageHints_SuppliedList_IsUsedAsIs() =>
        Assert.Equal(["fr", "it"], FileTranscriptionProcessor.ResolveLanguageHints(new FileTranscriptionProcessOptions(LanguageHints: [" fr ", "it", "FR"]), s_settings));

    [Fact]
    public void ResolveLanguageHints_EmptySuppliedList_StaysAutomatic() =>
        Assert.Empty(FileTranscriptionProcessor.ResolveLanguageHints(new FileTranscriptionProcessOptions(LanguageHints: []), s_settings));

    [Fact]
    public void ResolveLanguageHints_NoList_InheritsSettings()
    {
        Assert.Equal(["de", "en"], FileTranscriptionProcessor.ResolveLanguageHints(new FileTranscriptionProcessOptions(), s_settings));
        Assert.Equal(["de", "en"], FileTranscriptionProcessor.ResolveLanguageHints(null, s_settings));
    }

    [Fact]
    public async Task EligibleRescorer_RefinesPipelineAndSkipsBooster()
    {
        var rescorer = new FakeVocabularyRescorerPlugin();
        var (result, pipeline) = await ProcessAsync("type whisper", EnglishOutputVariant.AsTranscribed, rescorer);
        Assert.Equal("type whisper", result.RawResult.Text);
        Assert.Equal("TypeWhisper", result.ProcessedText);
        pipeline.Verify(
            p =>
                p.ProcessAsync(
                    "TypeWhisper",
                    It.Is<PipelineOptions>(o => o.VocabularyBooster == null),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
        Assert.Equal(1, rescorer.CallCount);
    }

    [Fact]
    public async Task Rescorer_SeesEngineTextBeforeOutputNormalization()
    {
        var rescorer = new FakeVocabularyRescorerPlugin
        {
            Handler = (request, _) => Task.FromResult(new VocabularyRescoreResult(request.RecordingId, [])),
        };
        var (result, _) = await ProcessAsync("colour", EnglishOutputVariant.UnitedStates, rescorer);
        Assert.Equal("colour", rescorer.Request?.Text);
        Assert.Equal("color", result.RawResult.Text);
        Assert.Equal("colour", result.ProcessedText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DictionaryTerms_ReachOnlyAStructuredEngine(bool structured)
    {
        var engine = new TimedTranscriptionEngine("type whisper") { Structured = structured };

        await ProcessAsync("type whisper", EnglishOutputVariant.AsTranscribed, new FakeVocabularyRescorerPlugin(), engine);

        if (structured)
        {
            Assert.Equal(["Washington, D.C."], PluginTranscriptionPrompt.Parse(engine.LastPrompt).DictionaryTerms);
        }
        else
        {
            Assert.Null(engine.LastPrompt);
        }
    }

    [Fact]
    public async Task LabelSpeakers_On_LabelsTheSegmentsOfTheDecodedFile()
    {
        var labels = new Mock<ISpeakerLabelingService>();
        labels.SetupGet(l => l.IsAvailable).Returns(true);
        labels
            .Setup(l => l.LabelAsync(It.IsAny<byte[]>(), It.IsAny<IReadOnlyList<TranscriptionSegment>>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] _, IReadOnlyList<TranscriptionSegment> segments, string? _, string? _, CancellationToken _) =>
                segments.Select((segment, index) => segment with { Speaker = "Speaker " + (index + 1) }).ToArray());
        var progress = new List<string>();

        var (result, _) = await ProcessAsync("hello there", EnglishOutputVariant.AsTranscribed, new FakeVocabularyRescorerPlugin(), SegmentedEngine(), labels.Object, labelSpeakers: true, progress);

        Assert.Equal(["Speaker 1", "Speaker 2"], result.RawResult.Segments.Select(segment => segment.Speaker));
        Assert.Null(result.SpeakerLabelError);
        Assert.Contains("Labelling speakers...", progress);
        labels.Verify(l => l.LabelAsync(It.Is<byte[]>(wav => wav.Length > 44), It.IsAny<IReadOnlyList<TranscriptionSegment>>(), It.Is<string?>(path => path!.Contains("vocabulary-file.wav")), "en", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LabelSpeakers_Off_LeavesTheSegmentsUnlabelled()
    {
        var labels = new Mock<ISpeakerLabelingService>();
        labels.SetupGet(l => l.IsAvailable).Returns(true);

        var (result, _) = await ProcessAsync("hello there", EnglishOutputVariant.AsTranscribed, new FakeVocabularyRescorerPlugin(), SegmentedEngine(), labels.Object, labelSpeakers: false);

        Assert.All(result.RawResult.Segments, segment => Assert.Null(segment.Speaker));
        labels.Verify(l => l.LabelAsync(It.IsAny<byte[]>(), It.IsAny<IReadOnlyList<TranscriptionSegment>>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LabelSpeakers_Failure_KeepsTheTranscriptAndReportsWhy()
    {
        var labels = new Mock<ISpeakerLabelingService>();
        labels.SetupGet(l => l.IsAvailable).Returns(true);
        labels
            .Setup(l => l.LabelAsync(It.IsAny<byte[]>(), It.IsAny<IReadOnlyList<TranscriptionSegment>>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PluginDiarizationException("The model failed.", PluginDiarizationFailureKind.ProcessingFailed));

        var (result, _) = await ProcessAsync("hello there", EnglishOutputVariant.AsTranscribed, new FakeVocabularyRescorerPlugin(), SegmentedEngine(), labels.Object, labelSpeakers: true);

        Assert.Equal("hello there", result.RawResult.Text);
        Assert.Equal(2, result.RawResult.Segments.Count);
        Assert.Equal("The model failed.", result.SpeakerLabelError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LabelSpeakers_NoProviderReady_ReportsWhy(bool hasService)
    {
        var labels = new Mock<ISpeakerLabelingService>();
        labels.SetupGet(l => l.IsAvailable).Returns(false);

        var (result, _) = await ProcessAsync("hello there", EnglishOutputVariant.AsTranscribed, new FakeVocabularyRescorerPlugin(), SegmentedEngine(), hasService ? labels.Object : null, labelSpeakers: true);

        Assert.Equal("hello there", result.RawResult.Text);
        Assert.False(string.IsNullOrWhiteSpace(result.SpeakerLabelError));
        labels.Verify(l => l.LabelAsync(It.IsAny<byte[]>(), It.IsAny<IReadOnlyList<TranscriptionSegment>>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static TimedTranscriptionEngine SegmentedEngine() =>
        new("hello there") { Segments = [new PluginTranscriptionSegment("hello", 0, 0.5), new PluginTranscriptionSegment("there", 0.5, 1)] };

    private static async Task<(FileTranscriptionProcessResult Result, Mock<IPostProcessingPipeline> Pipeline)> ProcessAsync(
        string engineText,
        EnglishOutputVariant englishOutputVariant,
        FakeVocabularyRescorerPlugin rescorer,
        TimedTranscriptionEngine? engine = null,
        ISpeakerLabelingService? speakerLabels = null,
        bool labelSpeakers = false,
        List<string>? progress = null
    )
    {
        using var plugins = TestPluginManagerFactory.Create(transcriptionEngines: [engine ?? new TimedTranscriptionEngine(engineText)]);
        PluginManagerTestAccess.SetVocabularyRescorers(plugins, [rescorer]);
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings
            {
                SelectedModelId = ModelManagerService.GetPluginModelId(
                    "test-file",
                    "parakeet-tdt-0.6b"
                ),
                VocabularyBoostingEnabled = true,
                EnglishOutputVariant = englishOutputVariant,
                FileTranscriptionLabelSpeakers = labelSpeakers,
            }
        );
        var dictionary = new Mock<IDictionaryService>();
        dictionary
            .SetupGet(d => d.Entries)
            .Returns([
                new DictionaryEntry
                {
                    Id = "term",
                    Original = "TypeWhisper",
                    EntryType = DictionaryEntryType.Term,
                },
            ]);
        dictionary.Setup(d => d.GetEnabledTerms()).Returns(["Washington, D.C."]);
        var pipeline = new Mock<IPostProcessingPipeline>();
        pipeline
            .Setup(p =>
                p.ProcessAsync(
                    It.IsAny<string>(),
                    It.IsAny<PipelineOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(
                (string text, PipelineOptions _, CancellationToken _) =>
                    Task.FromResult(new PostProcessingResult { Text = text })
            );
        var runner = new FakeProcessRunner
        {
            SupervisorDefault = new ProcessRunOutcome(
                ProcessRunStatus.Exited,
                0,
                PcmWavTests.CreateWav([0, 123, -123], list: true, dataSize: uint.MaxValue),
                [],
                ProcessOutputStatus.Complete,
                null
            ),
        };
        var commands = new SystemCommandAvailabilityService(runner);
        commands.RaiseSnapshotChangedForTests(commands.GetSnapshot() with { HasFfmpeg = true });
        using var models = new ModelManagerService(plugins, settings.Object);
        var processor = new FileTranscriptionProcessor(
            models,
            settings.Object,
            new AudioFileService(commands, runner),
            dictionary.Object,
            Mock.Of<IVocabularyBoostingService>(),
            new VocabularyRescoringService(plugins, settings.Object, dictionary.Object, models),
            pipeline.Object,
            speakerLabels
        );
        var path = TestPaths.NewTempPath("vocabulary-file.wav");
        try
        {
            await File.WriteAllBytesAsync(path, [0]);
            var result = await processor.ProcessAsync(path, update => progress?.Add(update.StatusText), null, CancellationToken.None);
            return (result, pipeline);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class TimedTranscriptionEngine(string text) : ITranscriptionEngineRole
    {
        public string PluginId => "test-file";
        public string ProviderId => "sherpa-onnx";
        public string ProviderDisplayName => "Test file";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels =>
            [new("parakeet-tdt-0.6b", "Test")];
        public string SelectedModelId => "parakeet-tdt-0.6b";
        public bool SupportsTranslation => false;
        public bool Structured { get; init; }
        public IReadOnlyList<PluginTranscriptionSegment> Segments { get; init; } = [];
        public bool SupportsStructuredDictionaryTerms => Structured;
        public string? LastPrompt { get; private set; }

        public void SelectModel(string modelId) { }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
        {
            LastPrompt = prompt;
            return Task.FromResult(new PluginTranscriptionResult(text, "en", 1)
            {
                TokenTimings = [new VocabularyTokenTiming(text, 0, 1)],
                Segments = Segments,
            });
        }
    }
}
