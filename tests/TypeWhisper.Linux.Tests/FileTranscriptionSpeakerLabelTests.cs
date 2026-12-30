using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Vocabulary;
using TypeWhisper.Linux.Tests.Vocabulary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.Processes;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>Covers speaker labels in file transcription through a diarization provider.</summary>
public sealed class FileTranscriptionSpeakerLabelTests
{
    private static readonly PluginTranscriptionSegment[] s_conversation =
    [
        new(" Hello there.", 0, 2),
        new(" Hi, how are you?", 2, 4),
        new(" I am fine.", 4, 5.5),
        new(" Good to hear.", 6, 8),
    ];

    [Fact]
    public async Task LabelSpeakers_WritesOneParagraphPerSpeakerAndLabelsTheSegments()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S7", 0, 2.1), new PluginSpeakerTurn("S3", 2.1, 5.6), new PluginSpeakerTurn("S7", 5.9, 8)]);

        var (result, engine, pipeline) = await ProcessAsync(s_conversation, diarizer, labelSpeakers: true);

        Assert.Equal(
            "Speaker 1: Hello there.\n\nSpeaker 2: Hi, how are you? I am fine.\n\nSpeaker 1: Good to hear.",
            result.ProcessedText
        );
        Assert.Equal(
            ["Speaker 1", "Speaker 2", "Speaker 2", "Speaker 1"],
            result.RawResult.Segments.Select(segment => segment.Speaker)
        );
        Assert.Equal(3, diarizer.Samples);
        Assert.Equal(1, engine.Calls);
        // Each paragraph goes through the pipeline on its own.
        pipeline.Verify(
            p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3)
        );
        Assert.Null(result.SpeakerLabelWarning);
    }

    [Fact]
    public async Task LabelSpeakers_Off_LeavesTheTranscriptAlone()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 8)]);

        var (result, _, _) = await ProcessAsync(s_conversation, diarizer, labelSpeakers: false);

        Assert.Equal("Hello there. Hi, how are you? I am fine. Good to hear.", result.ProcessedText);
        Assert.All(result.RawResult.Segments, segment => Assert.Null(segment.Speaker));
        Assert.Equal(0, diarizer.Samples);
        Assert.Null(result.SpeakerLabelWarning);
    }

    [Fact]
    public async Task LabelSpeakers_WithOnlyTokenTimings_LabelsWords()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 1.1), new PluginSpeakerTurn("S2", 1.2, 3)]);
        VocabularyTokenTiming[] tokens =
        [
            new("\u2581Hel", 0, 0.3), new("lo.", 0.3, 0.6), new("\u2581Hi", 1.2, 1.5), new("\u2581there.", 1.5, 2),
        ];

        var (result, _, _) = await ProcessAsync([], diarizer, labelSpeakers: true, tokens, "Hello. Hi there.");

        Assert.Equal("Speaker 1: Hello.\n\nSpeaker 2: Hi there.", result.ProcessedText);
        // Words are not segments: subtitles still need an engine that returns segments.
        Assert.Empty(result.RawResult.Segments);
    }

    [Fact]
    public async Task LabelSpeakers_KeepsAcousticRescoringOnTheWords()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 1.3), new PluginSpeakerTurn("S2", 1.4, 2.1)]);
        VocabularyTokenTiming[] tokens =
        [
            new("\u2581Ask", 0, 0.5), new("\u2581type", 0.6, 0.8), new("\u2581whis", 0.8, 1), new("per", 1, 1.2), new("\u2581now.", 1.5, 2),
        ];
        var rescorer = new FakeVocabularyRescorerPlugin
        {
            Handler = (request, _) =>
                Task.FromResult(new VocabularyRescoreResult(request.RecordingId, [new VocabularyReplacement(4, 12, "TypeWhisper", 1)])),
        };

        var (result, _, pipeline) = await ProcessAsync([], diarizer, labelSpeakers: true, tokens, "Ask type whisper now.", rescorer);

        Assert.Equal("Speaker 1: Ask TypeWhisper\n\nSpeaker 2: now.", result.ProcessedText);
        pipeline.Verify(
            p => p.ProcessAsync(It.IsAny<string>(), It.Is<PipelineOptions>(o => o.VocabularyBooster == null), It.IsAny<CancellationToken>()),
            Times.Exactly(2)
        );
    }

    [Fact]
    public async Task LabelSpeakers_RescoringAcrossASpeakerChange_KeepsTheFirstSpeaker()
    {
        // "type" is Speaker 1's, "whis per" mostly Speaker 2's.
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 0.8), new PluginSpeakerTurn("S2", 0.8, 2.1)]);
        VocabularyTokenTiming[] tokens =
        [
            new("\u2581Ask", 0, 0.5), new("\u2581type", 0.6, 0.8), new("\u2581whis", 0.8, 1), new("per", 1, 1.2), new("\u2581now.", 1.5, 2),
        ];
        var rescorer = new FakeVocabularyRescorerPlugin
        {
            Handler = (request, _) =>
                Task.FromResult(new VocabularyRescoreResult(request.RecordingId, [new VocabularyReplacement(4, 12, "TypeWhisper", 1)])),
        };

        var (result, _, _) = await ProcessAsync([], diarizer, labelSpeakers: true, tokens, "Ask type whisper now.", rescorer);

        Assert.Equal("Speaker 1: Ask TypeWhisper\n\nSpeaker 2: now.", result.ProcessedText);
    }

    [Fact]
    public async Task LabelSpeakers_RescoringTakingASpeakersOnlyWords_RenumbersTheSpeakersLeft()
    {
        // "whis per" is all Speaker 2 says.
        var diarizer = new FakeDiarizer(
            [new PluginSpeakerTurn("S1", 0, 0.8), new PluginSpeakerTurn("S2", 0.8, 1.3), new PluginSpeakerTurn("S3", 1.4, 2.1)]
        );
        VocabularyTokenTiming[] tokens =
        [
            new("\u2581Ask", 0, 0.5), new("\u2581type", 0.6, 0.8), new("\u2581whis", 0.8, 1), new("per", 1, 1.2), new("\u2581now.", 1.5, 2),
        ];
        var rescorer = new FakeVocabularyRescorerPlugin
        {
            Handler = (request, _) =>
                Task.FromResult(new VocabularyRescoreResult(request.RecordingId, [new VocabularyReplacement(4, 12, "TypeWhisper", 1)])),
        };

        var (result, _, _) = await ProcessAsync([], diarizer, labelSpeakers: true, tokens, "Ask type whisper now.", rescorer);

        Assert.Equal("Speaker 1: Ask TypeWhisper\n\nSpeaker 2: now.", result.ProcessedText);
    }

    [Fact]
    public async Task LabelSpeakers_WithoutSpeechTurns_KeepsTheRegularTranscript()
    {
        var (result, _, pipeline) = await ProcessAsync(s_conversation, new FakeDiarizer([]), labelSpeakers: true);

        Assert.Equal("Hello there. Hi, how are you? I am fine. Good to hear.", result.ProcessedText);
        Assert.All(result.RawResult.Segments, segment => Assert.Null(segment.Speaker));
        pipeline.Verify(
            p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
        Assert.Equal(NoLabels(Loc.Instance["FileTranscription.SpeakerLabelsNoVoices"]), result.SpeakerLabelWarning?.Text);
    }

    [Fact]
    public async Task LabelSpeakers_WithTwoVoicesInOneSegment_KeepsTheRegularTranscriptAndSaysWhy()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 2.1), new PluginSpeakerTurn("S2", 2.1, 8)]);
        const string text = "Hello there. Hi, how are you?";

        var (result, _, _) = await ProcessAsync([new PluginTranscriptionSegment(text, 0, 8)], diarizer, labelSpeakers: true, text: text);

        Assert.Equal(text, result.ProcessedText);
        Assert.All(result.RawResult.Segments, segment => Assert.Null(segment.Speaker));
        Assert.Equal(NoLabels(Loc.Instance["FileTranscription.SpeakerLabelsMixedVoices"]), result.SpeakerLabelWarning?.Text);
    }

    [Fact]
    public async Task LabelSpeakers_WithTwoVoicesInOneOfTheSegments_LeavesOnlyThatOneUnlabelled()
    {
        // S9 speaks first, but only inside the unclear segment.
        var diarizer = new FakeDiarizer(
            [new PluginSpeakerTurn("S9", 0, 1), new PluginSpeakerTurn("S7", 1, 3), new PluginSpeakerTurn("S3", 3, 5.5), new PluginSpeakerTurn("S7", 5.9, 8)]
        );
        PluginTranscriptionSegment[] segments =
        [
            new(" Hello there.", 0, 2), new(" Hi, how are you?", 2, 4), new(" I am fine.", 4, 5.5), new(" ", 5.5, 5.8), new(" Good to hear.", 6, 8),
        ];

        var (result, _, pipeline) = await ProcessAsync(segments, diarizer, labelSpeakers: true);

        Assert.Equal(
            "[Several speakers] Hello there. Hi, how are you?\n\nSpeaker 1: I am fine.\n\nSpeaker 2: Good to hear.",
            result.ProcessedText
        );
        Assert.Equal([null, null, "Speaker 1", "Speaker 1", "Speaker 2"], result.RawResult.Segments.Select(segment => segment.Speaker));
        // The mark is not part of what was said, so corrections never see it.
        pipeline.Verify(
            p => p.ProcessAsync("Hello there. Hi, how are you?", It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
        Assert.Equal(Loc.Instance["FileTranscription.SpeakerLabelsPartial"], result.SpeakerLabelWarning?.Text);
        Assert.Contains("[Several speakers] Hi, how are you?", SubtitleExporter.ToSrt(result.RawResult.Segments));
        var vtt = SubtitleExporter.ToWebVtt(result.RawResult.Segments);
        Assert.Contains("[Several speakers] Hi, how are you?", vtt);
        Assert.Contains("<v Speaker 1>I am fine.", vtt);
    }

    [Fact]
    public async Task LabelSpeakers_WithTwoVoicesInEverySpokenSegment_KeepsTheRegularTranscript()
    {
        var diarizer = new FakeDiarizer(
            [new PluginSpeakerTurn("S1", 0, 1), new PluginSpeakerTurn("S2", 1, 3), new PluginSpeakerTurn("S1", 3, 6)]
        );
        PluginTranscriptionSegment[] segments = [new("Hello there. Hi.", 0, 2), new("How are you?", 2, 4), new(" ", 4, 6)];
        const string text = "Hello there. Hi. How are you?";

        var (result, _, _) = await ProcessAsync(segments, diarizer, labelSpeakers: true, text: text);

        Assert.Equal(text, result.ProcessedText);
        Assert.All(result.RawResult.Segments, segment => Assert.Null(segment.Speaker));
        Assert.Equal(NoLabels(Loc.Instance["FileTranscription.SpeakerLabelsMixedVoices"]), result.SpeakerLabelWarning?.Text);
    }

    [Fact]
    public async Task LabelSpeakers_WithAShortInterjectionInASegment_KeepsTheLabel()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 8), new PluginSpeakerTurn("S2", 3, 3.6)]);

        var (result, _, _) = await ProcessAsync([new PluginTranscriptionSegment("Hello there.", 0, 8)], diarizer, labelSpeakers: true, text: "Hello there.");

        Assert.Equal("Speaker 1: Hello there.", result.ProcessedText);
        Assert.Null(result.SpeakerLabelWarning);
    }

    [Fact]
    public async Task LabelSpeakers_WithTwoVoicesInOneSegmentAndWordTimings_SplitsTheSegment()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 2.1), new PluginSpeakerTurn("S2", 2.1, 8)]);
        VocabularyTokenTiming[] words = [new(" Hello", 0.5, 1), new(" there.", 1, 1.5), new(" Hi,", 2.5, 3), new(" you.", 3, 3.5)];
        const string text = "Hello there. Hi, you.";

        var (result, _, _) = await ProcessAsync([new PluginTranscriptionSegment(text, 0, 8)], diarizer, labelSpeakers: true, words, text);

        Assert.Equal("Speaker 1: Hello there.\n\nSpeaker 2: Hi, you.", result.ProcessedText);
        Assert.Equal(
            [new TranscriptionSegment("Hello there.", 0, 1.5) { Speaker = "Speaker 1" }, new TranscriptionSegment("Hi, you.", 2.5, 8) { Speaker = "Speaker 2" }],
            result.RawResult.Segments
        );
        Assert.Null(result.SpeakerLabelWarning);
    }

    [Fact]
    public async Task LabelSpeakers_WithUntimedText_KeepsTheRegularTranscript()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 2.1), new PluginSpeakerTurn("S2", 2.1, 8)]);

        // The engine left "Hi, how are you?" out of its segments.
        var (result, _, _) = await ProcessAsync([s_conversation[0], s_conversation[2], s_conversation[3]], diarizer, labelSpeakers: true);

        Assert.Equal("Hello there. Hi, how are you? I am fine. Good to hear.", result.ProcessedText);
        Assert.Equal(0, diarizer.Samples);
        Assert.Equal(NoLabels(Loc.Instance["FileTranscription.SpeakerLabelsNoTiming"]), result.SpeakerLabelWarning?.Text);
    }

    [Fact]
    public async Task LabelSpeakers_WhenDiarizationFails_KeepsTheRegularTranscript()
    {
        var diarizer = new FakeDiarizer([]) { Failure = new PluginDiarizationException("boom", PluginDiarizationFailureKind.ProcessingFailed) };

        var (result, _, _) = await ProcessAsync(s_conversation, diarizer, labelSpeakers: true);

        Assert.Equal("Hello there. Hi, how are you? I am fine. Good to hear.", result.ProcessedText);
        Assert.All(result.RawResult.Segments, segment => Assert.Null(segment.Speaker));
        Assert.Equal(NoLabels("boom"), result.SpeakerLabelWarning?.Text);
    }

    [Fact]
    public async Task LabelSpeakers_WithoutSegments_SkipsDiarization()
    {
        var diarizer = new FakeDiarizer([new PluginSpeakerTurn("S1", 0, 8)]);

        var (result, _, _) = await ProcessAsync([], diarizer, labelSpeakers: true);

        Assert.Equal("Hello there. Hi, how are you? I am fine. Good to hear.", result.ProcessedText);
        Assert.Equal(0, diarizer.Samples);
        Assert.Equal(NoLabels(Loc.Instance["FileTranscription.SpeakerLabelsNoTiming"]), result.SpeakerLabelWarning?.Text);
    }

    [Fact]
    public async Task LabelSpeakers_WithSilence_ReportsNoError()
    {
        var (result, _, _) = await ProcessAsync([], new FakeDiarizer([]), labelSpeakers: true, text: "");

        Assert.Null(result.SpeakerLabelWarning);
    }

    [Fact]
    public async Task LabelSpeakers_WithoutAModel_FailsBeforeTranscribing()
    {
        var diarizer = new FakeDiarizer([]) { Installed = false };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProcessAsync(s_conversation, diarizer, labelSpeakers: true)
        );

        Assert.Contains("Nemotron", error.Message);
        Assert.Equal(0, diarizer.Samples);
    }

    private static string NoLabels(string reason) => Loc.Instance.GetString("FileTranscription.SpeakerLabelsFailed", reason);

    private static async Task<(
        FileTranscriptionProcessResult Result,
        SegmentedEngine Engine,
        Mock<IPostProcessingPipeline> Pipeline
    )> ProcessAsync(
        PluginTranscriptionSegment[] segments,
        FakeDiarizer diarizer,
        bool labelSpeakers,
        VocabularyTokenTiming[]? tokens = null,
        string text = "Hello there. Hi, how are you? I am fine. Good to hear.",
        FakeVocabularyRescorerPlugin? rescorer = null
    )
    {
        var engine = new SegmentedEngine(segments, tokens ?? [], text);
        using var plugins = TestPluginManagerFactory.Create(transcriptionEngines: [engine]);
        PluginManagerTestAccess.SetDiarizationProviders(plugins, [diarizer]);
        PluginManagerTestAccess.SetVocabularyRescorers(plugins, rescorer is null ? [] : [rescorer]);
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings
            {
                SelectedModelId = ModelManagerService.GetPluginModelId("test-file", "parakeet-tdt-0.6b"),
                VocabularyBoostingEnabled = true,
            }
        );
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(d => d.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()))
            .Returns((IReadOnlyList<string> texts) => texts);
        dictionary
            .SetupGet(d => d.Entries)
            .Returns([new DictionaryEntry { Id = "term", Original = "TypeWhisper", EntryType = DictionaryEntryType.Term }]);
        dictionary.Setup(d => d.GetEnabledTerms()).Returns([]);
        var pipeline = new Mock<IPostProcessingPipeline>();
        pipeline
            .Setup(p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()))
            .Returns(
                (string input, PipelineOptions _, CancellationToken _) =>
                    Task.FromResult(new PostProcessingResult { Text = input })
            );
        var runner = new FakeProcessRunner
        {
            SupervisorDefault = new ProcessRunOutcome(
                ProcessRunStatus.Exited,
                0,
                PcmWavTests.CreateWav([0, 123, -123]),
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
            pipeline.Object
        );
        var path = TestPaths.NewTempPath("speaker-file.wav");
        try
        {
            await File.WriteAllBytesAsync(path, [0]);
            var result = await processor.ProcessAsync(
                path,
                _ => { },
                new FileTranscriptionProcessOptions(LabelSpeakers: labelSpeakers),
                CancellationToken.None
            );
            return (result, engine, pipeline);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class FakeDiarizer(PluginSpeakerTurn[] turns) : IAudioDiarizationProvider
    {
        public bool Installed { get; init; } = true;
        public Exception? Failure { get; init; }
        public int Samples { get; private set; }
        public string PluginId => "test-diarization";
        public string PluginName => "Test diarization";
        public string PluginVersion => "1.0.0";
        public bool AreDiarizationModelsInstalled => Installed;

        public Task<PluginDiarizationResult> DiarizeAsync(
            PluginDiarizationRequest request,
            IProgress<double>? progress,
            CancellationToken cancellationToken
        )
        {
            Samples = request.Samples.Length;
            return Failure is not null
                ? Task.FromException<PluginDiarizationResult>(Failure)
                : Task.FromResult(new PluginDiarizationResult(turns, "test"));
        }

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;

        public Task DeactivateAsync() => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class SegmentedEngine(PluginTranscriptionSegment[] segments, VocabularyTokenTiming[] tokens, string text)
        : ITranscriptionEngineRole
    {
        public int Calls { get; private set; }
        public string PluginId => "test-file";
        // Parakeet, so the acoustic rescorer accepts its token timings.
        public string ProviderId => "sherpa-onnx";
        public string ProviderDisplayName => "Test file";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new("parakeet-tdt-0.6b", "Test")];
        public string SelectedModelId => "parakeet-tdt-0.6b";
        public bool SupportsTranslation => false;

        public void SelectModel(string modelId) { }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio,
            string? language,
            bool translate,
            string? prompt,
            CancellationToken ct
        )
        {
            Calls++;
            return Task.FromResult(
                new PluginTranscriptionResult(text, "en", 8)
                {
                    Segments = segments,
                    TokenTimings = tokens,
                }
            );
        }
    }
}
