extern alias SherpaOnnx;

using SherpaOnnx::TypeWhisper.Plugin.SherpaOnnx;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class SherpaOnnxUnknownTokensTests
{
    [Theory]
    [InlineData("whether that's an M<unk>A or supporting new products", "whether that's an M&A or supporting new products")]
    [InlineData("booked directly into P<unk>L, into the selling cost line.", "booked directly into P&L, into the selling cost line.")]
    [InlineData("die Ä<unk>Ö-Regel", "die Ä&Ö-Regel")]
    [InlineData("hello <unk>… world", "hello… world")]
    [InlineData("{set <unk>} done", "{set} done")]
    [InlineData("compared by infrared spectroscopy <unk> FTIR.", "compared by infrared spectroscopy FTIR.")]
    [InlineData("alongside the word <unk>say<unk> for you", "alongside the word say for you")]
    [InlineData("Er sagte: <unk>Morgen geht es los.<unk>", "Er sagte: Morgen geht es los.")]
    [InlineData("is the 'pay amolai<unk>, bred with olive oil", "is the 'pay amolai, bred with olive oil")]
    [InlineData("<unk>Hello there<unk>", "Hello there")]
    [InlineData("no markers  here", "no markers  here")]
    // A range keeps its two numbers apart.
    [InlineData("it takes 10<unk>20 minutes", "it takes 10–20 minutes")]
    [InlineData("a 5<unk>10% rise", "a 5–10% rise")]
    [InlineData("from 1914<unk>1918.", "from 1914–1918.")]
    // Greek final sigma, Italian and Estonian quotes, Maltese apostrophes.
    [InlineData("Η δέκα τη καταιγίδα τη<unk> εποχή<unk> των Ατλαντικών", "Η δέκα τη καταιγίδα της εποχής των Ατλαντικών")]
    [InlineData("Επίση<unk>, μετά την επανάσταση", "Επίσης, μετά την επανάσταση")]
    [InlineData("εναντίον του<unk>.", "εναντίον τους.")]
    [InlineData("τοῖ<unk> λόγοι<unk>.", "τοῖς λόγοις.")]
    [InlineData("\u1F08<unk>.", "\u1F08.")]
    [InlineData("Se avete visto il film<unk>Il mistero dei Templari<unk>, potreste", "Se avete visto il film Il mistero dei Templari, potreste")]
    [InlineData("Se avete visto il film,<unk>Il mistero dei Templari<unk>, potreste", "Se avete visto il film, Il mistero dei Templari, potreste")]
    [InlineData("hakati nimetama<unk>Kopersiooniks Dragoon.", "hakati nimetama Kopersiooniks Dragoon.")]
    [InlineData("Karpaneto kompeta f<unk>żewġ triela", "Karpaneto kompeta f'żewġ triela")]
    [InlineData("ħafna mezzi oħra ta<unk> trasport.", "ħafna mezzi oħra ta trasport.")]
    public void Remove_UsesTheCharacterTheContextCallsForOrDropsTheMarker(string raw, string expected) =>
        Assert.Equal(expected, UnknownTokens.Remove(raw));

    [Fact]
    public void Remove_DropsMarkerTimingsSoEveryRemainingTokenIsInTheText()
    {
        VocabularyTokenTiming[] timings =
        [
            new("▁an", 0.0, 0.1), new("▁M", 0.1, 0.2), new("<unk>", 0.2, 0.3), new("A", 0.3, 0.4),
            new("▁<unk>", 0.4, 0.5), new("▁deal", 0.5, 0.6), new("<unk>", 0.6, 0.7),
        ];
        var text = UnknownTokens.Remove("an M<unk>A <unk>deal<unk>");

        var kept = UnknownTokens.Remove(timings);

        Assert.Equal("an M&A deal", text);
        Assert.Equal(["▁an", "▁M", "A", "▁deal"], kept.Select(timing => timing.Text));
        AssertTokensSpellInOrder(text, kept);

        VocabularyTokenTiming[] clean = [new("▁hello", 0, 0.1)];
        Assert.Equal(clean, UnknownTokens.Remove(clean));
    }

    // The CPU recognizer and the Vulkan session both decode through the coordinator.
    [Fact]
    public void Transducer_SingleChunk_PublishesCleanTextAndTimings()
    {
        var audio = new float[SherpaDecodeCoordinator.SampleRate * 2];
        var coordinator = new SherpaDecodeCoordinator(_ => new SherpaDecodeChunk(
            " an M<unk>A <unk>deal",
            ["▁an", "▁M", "<unk>", "A", "▁<unk>", "deal"],
            [0.1f, 0.3f, 0.4f, 0.5f, 0.7f, 0.8f],
            [0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.2f]
        ));

        var result = coordinator.Decode(audio, parseCanaryPayload: false, CancellationToken.None);

        Assert.Equal("an M&A deal", result.Text);
        Assert.Equal(["▁an", "▁M", "A", "deal"], result.TokenTimings.Select(timing => timing.Text));
        AssertTokensSpellInOrder(result.Text, result.TokenTimings);
    }

    [Fact]
    public void Canary_RemovesMarkersFromThePayloadText()
    {
        var audio = new float[SherpaDecodeCoordinator.SampleRate * 2];
        var coordinator = new SherpaDecodeCoordinator(_ =>
            new SherpaDecodeChunk("""{"text":"R<unk>D budget <unk>","lang":"en"}"""));

        var result = coordinator.Decode(audio, parseCanaryPayload: true, CancellationToken.None);

        Assert.Equal("R&D budget", result.Text);
        Assert.Equal("en", result.DetectedLanguage);
    }

    private static void AssertTokensSpellInOrder(string text, IEnumerable<VocabularyTokenTiming> timings)
    {
        var cursor = 0;
        foreach (var token in timings.Select(timing => timing.Text.Replace('▁', ' ').Trim()))
        {
            cursor = text.IndexOf(token, cursor, StringComparison.OrdinalIgnoreCase);
            Assert.True(cursor >= 0, token);
            cursor += token.Length;
        }
    }
}
