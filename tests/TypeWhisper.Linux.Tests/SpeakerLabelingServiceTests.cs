using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Tests.Vocabulary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class SpeakerLabelingServiceTests
{
    private static string Name(int number) => "Speaker " + number;

    [Fact]
    public void Assign_GivesEachSegmentTheSpeakerItOverlapsLongest()
    {
        TranscriptionSegment[] segments = [new("hello", 0, 2), new("hi", 2, 4), new("how are you", 4, 7)];
        PluginSpeakerTurn[] turns = [new("S1", 0, 2.2), new("S2", 2.2, 4.5), new("S1", 4.5, 7)];

        var labelled = SpeakerLabelingService.Assign(segments, turns, Name);

        Assert.Equal(["Speaker 1", "Speaker 2", "Speaker 1"], labelled.Select(segment => segment.Speaker));
        Assert.Equal(segments.Select(segment => segment.Text), labelled.Select(segment => segment.Text));
    }

    [Fact]
    public void Assign_NumbersSpeakersInTheOrderTheySpeakInTheTranscript()
    {
        // The provider's labels say nothing about order; the transcript's first voice is Speaker 1.
        TranscriptionSegment[] segments = [new("first", 0, 1), new("second", 1, 2)];
        PluginSpeakerTurn[] turns = [new("S2", 0, 1), new("S1", 1, 2)];

        var labelled = SpeakerLabelingService.Assign(segments, turns, Name);

        Assert.Equal(["Speaker 1", "Speaker 2"], labelled.Select(segment => segment.Speaker));
    }

    [Fact]
    public void Assign_UsesTheNearestTurnWithinASecondAndLeavesFartherSegmentsUnlabelled()
    {
        TranscriptionSegment[] segments =
        [
            new("one", 0, 1),
            new("two", 1.5, 2),
            new("three", 3, 4),
            new("far", 20, 21),
        ];
        PluginSpeakerTurn[] turns = [new("S1", 0, 1), new("S2", 2.6, 4)];

        var labelled = SpeakerLabelingService.Assign(segments, turns, Name);

        Assert.Equal(["Speaker 1", "Speaker 1", "Speaker 2", null], labelled.Select(segment => segment.Speaker));
    }

    [Fact]
    public void Assign_OneVoiceOrNoTurns_LeavesTheSegmentsUnchanged()
    {
        TranscriptionSegment[] segments = [new("hello", 0, 2), new("again", 2, 4)];

        Assert.Same(segments, SpeakerLabelingService.Assign(segments, [new PluginSpeakerTurn("S1", 0, 4)], Name));
        Assert.Same(segments, SpeakerLabelingService.Assign(segments, [], Name));
        // A zero-length turn is not a voice.
        PluginSpeakerTurn[] oneVoice = [new("S1", 0, 2), new("S2", 3, 3)];
        Assert.Same(segments, SpeakerLabelingService.Assign(segments, oneVoice, Name));
    }

    [Fact]
    public async Task LabelAsync_SendsTheDecodedSamplesToTheFirstReadyProvider()
    {
        var notReady = new Mock<IAudioDiarizationProvider>();
        notReady.SetupGet(p => p.IsDiarizationConfigured).Returns(true);
        notReady.SetupGet(p => p.AreDiarizationModelsInstalled).Returns(false);
        PluginDiarizationRequest? request = null;
        var ready = new Mock<IAudioDiarizationProvider>();
        ready.SetupGet(p => p.IsDiarizationConfigured).Returns(true);
        ready.SetupGet(p => p.AreDiarizationModelsInstalled).Returns(true);
        ready
            .Setup(p => p.DiarizeAsync(It.IsAny<PluginDiarizationRequest>(), null, It.IsAny<CancellationToken>()))
            .Callback((PluginDiarizationRequest r, IProgress<double>? _, CancellationToken _) => request = r)
            .ReturnsAsync(
                new PluginDiarizationResult([new PluginSpeakerTurn("A", 0, 1), new PluginSpeakerTurn("B", 1, 2)], "test")
            );
        var service = new SpeakerLabelingService(() => [notReady.Object, ready.Object], Name);

        Assert.True(service.IsAvailable);
        var labelled = await service.LabelAsync(
            PcmWavTests.CreateWav([0, 16384, -16384]),
            [new TranscriptionSegment("a", 0, 1), new TranscriptionSegment("b", 1, 2)],
            "/media/talk.mp3",
            "en",
            CancellationToken.None
        );

        Assert.Equal(["Speaker 1", "Speaker 2"], labelled.Select(segment => segment.Speaker));
        Assert.NotNull(request);
        Assert.Equal([0f, 0.5f, -0.5f], request.Samples.ToArray());
        Assert.Equal(("/media/talk.mp3", "en", 16000), (request.AudioPath, request.Language, request.SampleRate));
        notReady.Verify(
            p => p.DiarizeAsync(It.IsAny<PluginDiarizationRequest>(), It.IsAny<IProgress<double>?>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task LabelAsync_WithoutAReadyProvider_ThrowsAClassifiedFailure()
    {
        var faulty = new Mock<IAudioDiarizationProvider>();
        faulty.SetupGet(p => p.IsDiarizationConfigured).Throws(new InvalidOperationException("broken"));
        var service = new SpeakerLabelingService(() => [faulty.Object], Name);

        Assert.False(service.IsAvailable);
        var error = await Assert.ThrowsAsync<PluginDiarizationException>(() =>
            service.LabelAsync(
                PcmWavTests.CreateWav([0, 1]),
                [new TranscriptionSegment("a", 0, 1)],
                null,
                null,
                CancellationToken.None
            )
        );
        Assert.Equal(PluginDiarizationFailureKind.ModelsNotInstalled, error.FailureKind);
    }
}
