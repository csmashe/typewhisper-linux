using TypeWhisper.Core.Audio;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class TranscriptionLanguageSelectionInvokerTests
{
    [Theory]
    [InlineData(30)]
    [InlineData(12)]
    [InlineData(3)]
    public void LanguageNotSupportedMessage_ListsAtMostTwelveLanguages(int languageCount)
    {
        var codes = Enumerable.Range(1, languageCount).Select(i => $"en-x-{i:00}").ToArray();
        var exception = new TranscriptionLanguageNotSupportedException(
            "test", "test", LanguageSelection.Explicit("xx"), codes);

        var message = LanguageSelectionUiMessage.From(exception);

        Assert.Contains(string.Join(", ", codes.Take(12)), message);
        if (languageCount > 12)
        {
            Assert.Contains(", …", message);
            Assert.DoesNotContain(codes[12], message);
        }
        else
        {
            Assert.DoesNotContain("…", message);
        }

        Assert.Contains(string.Join(", ", codes), exception.Message);
    }

    [Fact]
    public async Task TranscribeAsync_MultipleHints_CallsHintsOverloadWithCanonicalDistinctList()
    {
        var role = new FakeRole { SupportedLanguages = ["de-DE", "en"] };
        await role.TranscribeAsync([], LanguageSelection.Explicit("de-DE"), ["de-de", "en", "DE", "xx!!"], false, null, CancellationToken.None);
        Assert.Equal(["de-DE", "en"], role.LastHints);
        Assert.Equal(0, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_SingleHint_UsesSingleLanguageCall()
    {
        var role = new FakeRole();
        await role.TranscribeAsync([], LanguageSelection.Explicit("de"), ["de"], false, null, CancellationToken.None);
        Assert.Equal("de", role.LastLanguage);
        Assert.Equal(1, role.SingleCalls);
        Assert.Null(role.LastHints);
    }

    [Fact]
    public async Task TranscribeAsync_AutomaticPrimary_DropsHintsForEnginesWithoutNativeSupport()
    {
        var role = new FakeRole();
        await role.TranscribeAsync([], LanguageSelection.Automatic, ["de", "en"], false, null, CancellationToken.None);
        Assert.Equal(1, role.SingleCalls);
        Assert.Null(role.LastLanguage);
        Assert.Null(role.LastHints);
    }

    [Theory]
    [InlineData(new[] { "de", "en" }, new[] { "de", "en" })]
    [InlineData(new[] { "de" }, new[] { "de" })]
    public async Task TranscribeAsync_AutomaticPrimary_PassesAdvisoryHintsToNativeEngines(string[] hints, string[] expected)
    {
        var role = new FakeRole { SupportsLanguageHints = true };
        await role.TranscribeAsync([], LanguageSelection.Automatic, hints, false, null, CancellationToken.None);
        Assert.Equal(expected, role.LastHints);
        Assert.Equal(0, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_UnsupportedExtraHint_IsDroppedWhilePrimaryStaysStrict()
    {
        var role = new FakeRole { SupportedLanguages = ["de", "en"] };
        await role.TranscribeAsync([], LanguageSelection.Explicit("de"), ["de", "fr", "en"], false, null, CancellationToken.None);
        Assert.Equal(["de", "en"], role.LastHints);
        await Assert.ThrowsAsync<TranscriptionLanguageNotSupportedException>(() =>
            role.TranscribeAsync([], LanguageSelection.Explicit("fr"), ["de", "en"], false, null, CancellationToken.None));
    }

    [Fact]
    public async Task TranscribeAsync_BaseOnlyLanguages_FoldsRegionalPrimaryToSingleLanguage()
    {
        var role = new FakeRole { SupportedLanguages = ["de", "en"] };
        await role.TranscribeAsync([], LanguageSelection.Explicit("de-DE"), ["de-DE"], false, null, CancellationToken.None);
        Assert.Equal("de", role.LastLanguage);
        Assert.Equal(1, role.SingleCalls);
        Assert.Null(role.LastHints);
    }

    [Fact]
    public async Task TranscribeAsync_BaseOnlyLanguages_FoldsAndDeduplicatesHints()
    {
        var role = new FakeRole { SupportedLanguages = ["de", "en"] };
        await role.TranscribeAsync([], LanguageSelection.Explicit("de-DE"), ["de-DE", "en-GB", "de"], false, null, CancellationToken.None);
        Assert.Equal(["de", "en"], role.LastHints);
        Assert.Equal(0, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_MixedLanguages_RejectsUnsupportedRegionalPrimary()
    {
        var role = new FakeRole { SupportedLanguages = ["de", "de-CH", "en", "en-US"] };
        var exception = await Assert.ThrowsAsync<TranscriptionLanguageNotSupportedException>(() =>
            role.TranscribeAsync([], LanguageSelection.Explicit("de-DE"), false, null, CancellationToken.None));
        Assert.Equal(
            "Transcription provider 'test' model 'test' does not support language 'de-DE'. Supported languages: de, de-CH, en, en-US.",
            exception.Message);
        Assert.Equal(0, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_MixedLanguages_PreservesSupportedRegionalPrimary()
    {
        var role = new FakeRole { SupportedLanguages = ["de", "de-CH"] };
        await role.TranscribeAsync([], LanguageSelection.Explicit("de-CH"), false, null, CancellationToken.None);
        Assert.Equal("de-CH", role.LastLanguage);
        Assert.Equal(1, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_EmptyLanguages_PreservesRegionalPrimary()
    {
        var role = new FakeRole();
        await role.TranscribeAsync([], LanguageSelection.Explicit("de-DE"), false, null, CancellationToken.None);
        Assert.Equal("de-DE", role.LastLanguage);
        Assert.Equal(1, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_BaseOnlyLanguages_FoldsRegionalExtraHint()
    {
        var role = new FakeRole { SupportedLanguages = ["de", "fr"] };
        await role.TranscribeAsync([], LanguageSelection.Explicit("de"), ["fr-FR"], false, null, CancellationToken.None);
        Assert.Equal(["de", "fr"], role.LastHints);
        Assert.Equal(0, role.SingleCalls);
    }

    [Theory]
    [InlineData(new[] { "de-ch" }, "de-CH", "de-CH")]
    [InlineData(new[] { "de" }, "de-DE", "de")]
    [InlineData(new[] { "de", "en-US" }, "de-DE", null)]
    [InlineData(new[] { "en" }, "de-DE", null)]
    [InlineData(new string[] { }, "xx-YY", "xx-YY")]
    public void ResolveSupportedTag_RespectsProviderList(string[] supportedLanguages, string languageTag, string? expected)
    {
        Assert.Equal(expected, TranscriptionLanguageSelectionInvoker.ResolveSupportedTag(supportedLanguages, languageTag));
    }

    [Fact]
    public void ResolveSupportedTag_NullList_AcceptsAnyTag()
    {
        Assert.Equal("de-DE", TranscriptionLanguageSelectionInvoker.ResolveSupportedTag(null, "de-DE"));
    }

    [Theory]
    [InlineData(true, 0, 1.25)]
    [InlineData(false, 0, 1.25)]
    [InlineData(true, 0.9, 1.25)]
    [InlineData(false, 0.9, 1.25)]
    [InlineData(true, 3.5, 1.25)]
    public async Task DurationIsTheAudioLength(bool splitting, double reported, double expected)
    {
        var role = new FakeRole { SupportsHostSplitting = splitting, Duration = reported };
        var wav = WavEncoder.Encode(new float[20_000]);

        var result = await role.TranscribeAsync(wav, LanguageSelection.Automatic, false, null, CancellationToken.None);

        Assert.Equal(expected, result.DurationSeconds);
        Assert.Single(role.Uploads);
    }

    [Theory]
    [InlineData("streamed", 1.25)]
    [InlineData("extra chunks", 1.25)]
    [InlineData("truncated", 0.5)]
    [InlineData("no samples", 0.9)]
    [InlineData("32-bit float", 0.9)]
    [InlineData("not a WAV", 0.9)]
    public async Task DurationIsTheReportedOneOnlyWhenTheAudioCannotBeMeasured(string kind, double expected)
    {
        var wav = WavEncoder.Encode(new float[20_000]);
        byte[] list = [.. "LIST"u8, 5, 0, 0, 0, 1, 2, 3, 4, 5, 0];
        switch (kind)
        {
            case "streamed":
                // What ffmpeg writes to a pipe.
                wav.AsSpan(4, 4).Fill(0xFF);
                wav.AsSpan(40, 4).Fill(0xFF);
                break;
            case "extra chunks":
                wav = [.. wav[..36], .. list, .. wav[36..], .. list];
                break;
            case "truncated":
                // Half a sample is left at the end.
                wav = wav[..(44 + 16_001)];
                break;
            case "no samples":
                wav = WavEncoder.Encode([]);
                break;
            case "32-bit float":
                wav[20] = 3;
                wav[34] = 32;
                break;
            case "not a WAV":
                wav = [1, 2, 3];
                break;
        }

        var role = new FakeRole { Duration = 0.9 };

        var result = await role.TranscribeAsync(wav, LanguageSelection.Automatic, false, null, CancellationToken.None);

        Assert.Equal(expected, result.DurationSeconds);
    }

    [Fact]
    public async Task TranscribeAsync_TransientFailure_RetriesTheUpload()
    {
        var role = new FakeRole
        {
            Reject = (call, _) => call == 1
                ? new PluginRequestException("busy", PluginRequestFailureKind.RateLimit, 429, TimeSpan.Zero)
                : null,
        };

        var result = await role.TranscribeAsync([], LanguageSelection.Explicit("de"), false, "terms", CancellationToken.None);

        Assert.Equal("text1", result.Text);
        Assert.Equal(2, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_JobBasedEngine_IsNotReplayed()
    {
        var role = new FakeRole
        {
            SupportsHostRetry = false,
            Reject = (_, _) => new PluginRequestException("busy", PluginRequestFailureKind.ServerError, 503, TimeSpan.Zero),
        };

        await Assert.ThrowsAsync<PluginRequestException>(() =>
            role.TranscribeAsync([], LanguageSelection.Explicit("de"), false, null, CancellationToken.None));

        Assert.Equal(1, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_TooLarge_WithoutSplittingSupport_SurfacesTheRejection()
    {
        var wav = WavEncoder.Encode(new float[16_000 * 4]);
        var role = new FakeRole
        {
            SupportsHostSplitting = false,
            Reject = (_, _) => new PluginRequestException("too large", PluginRequestFailureKind.RequestTooLarge, 413),
        };

        await Assert.ThrowsAsync<PluginRequestException>(() =>
            role.TranscribeAsync(wav, LanguageSelection.Explicit("de"), false, null, CancellationToken.None));

        Assert.Equal(1, role.SingleCalls);
    }

    [Fact]
    public async Task TranscribeAsync_TooLarge_SendsHalvesWithTheSameLanguageAndPrompt()
    {
        var wav = WavEncoder.Encode(
            Enumerable.Range(0, 16_000 * 4).Select(i => 0.5f * MathF.Sin(i * 0.1f)).ToArray());
        var role = new FakeRole
        {
            Reject = (_, upload) => upload.Length == wav.Length
                ? new PluginRequestException("too large", PluginRequestFailureKind.RequestTooLarge, 413)
                : null,
        };

        var result = await role.TranscribeAsync(wav, LanguageSelection.Explicit("de"), ["de"], false, "terms", CancellationToken.None);

        Assert.Equal("text1 text2", result.Text);
        Assert.Equal(2, role.Uploads.Count);
        Assert.All(role.Uploads, upload => Assert.Equal("terms", upload.Prompt));
        Assert.Equal("de", role.LastLanguage);
        Assert.Equal(wav[44..], role.Uploads.SelectMany(upload => upload.Wav[44..]).ToArray());
    }

    private sealed class FakeRole : ITranscriptionEngineRole
    {
        public string PluginId => "test";
        public string ProviderId => "test";
        public string ProviderDisplayName => "Test";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [];
        public string SelectedModelId => "test";
        public bool SupportsTranslation => false;
        public IReadOnlyList<string> SupportedLanguages { get; init; } = [];
        public bool SupportsLanguageHints { get; init; }
        public double Duration { get; init; }
        public bool SupportsHostRetry { get; init; } = true;
        public bool SupportsHostSplitting { get; init; } = true;
        public IReadOnlyList<string>? LastHints { get; private set; }
        public int SingleCalls { get; private set; }
        public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
            byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt, CancellationToken ct)
        {
            LastHints = languageHints;
            return Task.FromResult(new PluginTranscriptionResult("text", languageHints[0], 0));
        }

        public string? LastLanguage { get; private set; }
        public void SelectModel(string modelId) { }

        public Func<int, byte[], Exception?>? Reject { get; init; }
        public List<(byte[] Wav, string? Prompt)> Uploads { get; } = [];

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
        {
            SingleCalls++;
            LastLanguage = language;
            if (Reject?.Invoke(SingleCalls, wavAudio) is { } failure)
                throw failure;
            Uploads.Add((wavAudio, prompt));
            return Task.FromResult(new PluginTranscriptionResult($"text{Uploads.Count}", language, Duration, null));
        }

        public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct)
        {
            LastLanguage = language;
            return Task.FromResult<IStreamingSession>(new StubSession());
        }
    }

    private sealed class StubSession : IStreamingSession
    {
        public event Action<StreamingTranscriptEvent> TranscriptReceived { add { } remove { } }
        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct) => Task.CompletedTask;
        public Task FinalizeAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
