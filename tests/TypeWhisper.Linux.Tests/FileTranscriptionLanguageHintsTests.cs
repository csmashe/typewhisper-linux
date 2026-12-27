using Moq;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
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
    public async Task ModelOverrideTheEngineNoLongerLists_IsPassedToTheEngine()
    {
        var engine = new TimedTranscriptionEngine("type whisper");

        await ProcessAsync("type whisper", EnglishOutputVariant.AsTranscribed, new FakeVocabularyRescorerPlugin(), engine,
            new FileTranscriptionProcessOptions(engine.ProviderId, "retired"));

        Assert.Equal("retired", engine.RequestedModel);
    }

    [Fact]
    public async Task FileProgressUsesTheInterfaceLanguage()
    {
        var old = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "de";
            var progress = new List<string>();
            await ProcessAsync("hello", EnglishOutputVariant.AsTranscribed, new FakeVocabularyRescorerPlugin(),
                onProgress: update => progress.Add(update.StatusText));
            Assert.Equal(["Audio wird geladen...", "Wird transkribiert..."], progress);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = old;
        }
    }

    [Fact]
    public async Task DecoderErrorsDoNotExposeFfmpegOutput()
    {
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            ProcessAsync("hello", EnglishOutputVariant.AsTranscribed, new FakeVocabularyRescorerPlugin(),
                decodeError: "[in#0 @ 0x1234] Error opening input: Permission denied"));

        Assert.DoesNotContain("0x1234", error.Message);
        Assert.Equal(Loc.Instance["FileTranscription.DecodeFailed"], error.Message);
    }

    [Fact]
    public async Task CorrectedSubtitleMarkupAndParagraphsAreSafeForPlayers()
    {
        var engine = new TimedTranscriptionEngine("compare next")
        {
            Segments = [new PluginTranscriptionSegment("compare", 1, 2), new PluginTranscriptionSegment("next", 2, 3)],
        };
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(d => d.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()))
            .Returns(["a < b\n\nA --> B", "next"]);

        var (result, _) = await ProcessAsync("compare next", EnglishOutputVariant.AsTranscribed,
            new FakeVocabularyRescorerPlugin(), engine, suppliedDictionary: dictionary);
        var segments = result.RawResult.Segments;

        Assert.Contains("a &lt; b\nA --&gt; B\n\n00:00:02.000 --> 00:00:03.000\nnext",
            SubtitleExporter.ToWebVtt(segments).ReplaceLineEndings("\n"));
        Assert.Contains("a < b\nA --> B\n\n2\n00:00:02,000 --> 00:00:03,000\nnext",
            SubtitleExporter.ToSrt(segments).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task SubtitleExportsUseTheDictionaryWithoutCountingCorrectionsAgain()
    {
        var engine = new TimedTranscriptionEngine("Teh color") { Segments = [new PluginTranscriptionSegment("Teh color", 1, 2)] };
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(d => d.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()))
            .Returns((IReadOnlyList<string> texts) => texts.Select(text => text.Replace("Teh", "The")).ToList());

        var (result, _) = await ProcessAsync("Teh color", EnglishOutputVariant.UnitedKingdom,
            new FakeVocabularyRescorerPlugin(), engine, suppliedDictionary: dictionary);
        var segments = result.RawResult.Segments;

        Assert.Contains("The colour", SubtitleExporter.ToSrt(segments));
        Assert.Contains("The colour", SubtitleExporter.ToWebVtt(segments));
        Assert.Equal((1d, 2d), (segments[0].Start, segments[0].End));
        dictionary.Verify(d => d.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()), Times.Once);
        dictionary.Verify(d => d.ApplyCorrections(It.IsAny<string>()), Times.Never);
    }

    private static async Task<(FileTranscriptionProcessResult Result, Mock<IPostProcessingPipeline> Pipeline)> ProcessAsync(
        string engineText,
        EnglishOutputVariant englishOutputVariant,
        FakeVocabularyRescorerPlugin rescorer,
        TimedTranscriptionEngine? engine = null,
        FileTranscriptionProcessOptions? options = null,
        Action<FileTranscriptionProcessProgress>? onProgress = null,
        string? decodeError = null,
        Mock<IDictionaryService>? suppliedDictionary = null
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
            }
        );
        var dictionary = suppliedDictionary ?? new Mock<IDictionaryService>();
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
                decodeError is null ? 0 : 1,
                PcmWavTests.CreateWav([0, 123, -123], list: true, dataSize: uint.MaxValue),
                System.Text.Encoding.UTF8.GetBytes(decodeError ?? ""),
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
            pipeline.Object
        );
        var path = TestPaths.NewTempPath("vocabulary-file.wav");
        try
        {
            await File.WriteAllBytesAsync(path, [0]);
            var result = await processor.ProcessAsync(path, onProgress ?? (_ => { }), options, CancellationToken.None);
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
        public IReadOnlyList<PluginTranscriptionSegment> Segments { get; init; } = [];
        public bool Structured { get; init; }
        public bool SupportsStructuredDictionaryTerms => Structured;
        public string? LastPrompt { get; private set; }

        public string? RequestedModel { get; private set; }

        public void SelectModel(string modelId) => RequestedModel = modelId;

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
