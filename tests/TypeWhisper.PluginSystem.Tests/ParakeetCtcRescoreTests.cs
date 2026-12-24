using Moq;
using TypeWhisper.Plugin.ParakeetCtc;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Whole requests against a stand-in model that "hears" one letter per 80 ms frame.</summary>
public sealed class ParakeetCtcRescoreTests : IDisposable
{
    private const int FrameSamples = 1280;
    private const int Blank = 1024;
    private const string Letters = "▁abcdefghijklmnopqrstuvwxyz";
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ctc-rescore-" + Guid.NewGuid());

    public ParakeetCtcRescoreTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllLines(
            Path.Join(_directory, "tokens.txt"),
            Letters.Select((letter, id) => $"{letter} {id}").Append($"<blk> {Blank}")
        );
        var vocabulary = string.Join(',', Letters.Select((letter, id) => $"\"{letter}\":{id}"));
        File.WriteAllText(
            Path.Join(_directory, "tokenizer.json"),
            $$$"""{"model":{"type":"BPE","vocab":{{{{vocabulary}}}},"merges":[]}}"""
        );
        File.WriteAllText(Path.Join(_directory, "model.int8.onnx"), "");
    }

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public async Task EnglishSpeechKeepsCommonWordsAndCorrectsMisheardNames() =>
        Assert.Equal(
            "the city where Silvia lives",
            await RescoreAsync("the city where sylvia lives", _ => -.5f, "Theo", "Silvia")
        );

    [Fact]
    public async Task SpeechTheModelCannotFollowOnlyGetsLongNearlyIdenticalTerms() =>
        Assert.Equal(
            "wir haben den dienst Supabase gewählt",
            await RescoreAsync(
                "wir haben den dienst superbase gewählt",
                _ => -4,
                "Karen",
                "Deno",
                "Supabase"
            )
        );

    // The misheard name alone fits badly; the words before it show that the model follows the speech.
    [Fact]
    public async Task WordsBeforeALateTermCountAsContext()
    {
        const string before = "last week we moved the whole site to ";
        Assert.Equal(
            before + "Vercel",
            await RescoreAsync(before + "versal", index => index < before.Length ? 0 : -4, "Vercel")
        );
    }

    // The model follows the end of the recording but not its beginning.
    [Fact]
    public async Task ADistantTermDoesNotChangeTheContext()
    {
        const string start = "das sollte heute noch jemand in der firma machen ";
        var end = string.Concat(Enumerable.Repeat("then we talked about it ", 25));
        Assert.Equal(
            start + end + "Supabase",
            await RescoreAsync(
                start + end + "superbase",
                index => index < start.Length ? -4 : 0,
                "Svelte",
                "Supabase"
            )
        );
    }

    // heardAt: how well the character at that index of the text fits the audio.
    private async Task<string> RescoreAsync(
        string text,
        Func<int, float> heardAt,
        params string[] terms
    )
    {
        // Sample i holds the value i, so the model knows which part of the recording it got.
        var spoken = " " + text;
        var audio = Enumerable.Range(0, spoken.Length * FrameSamples).Select(i => (float)i).ToArray();
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.GetSetting<string>("ModelDirectory")).Returns(_directory);
        using var plugin = new ParakeetCtcPlugin(
            new HttpClient(),
            modelFactory: _ => new NemoCtcModel(
                new Dictionary<string, string>
                {
                    ["subsampling_factor"] = "8",
                    ["normalize_type"] = "per_feature",
                },
                () => { },
                Hear
            )
        );
        await plugin.ActivateAsync(host.Object);

        var position = 0;
        var timings = text.Split(' ')
            .Select(word =>
            {
                var start = position;
                position += word.Length + 1;
                return new VocabularyTokenTiming("▁" + word, start * .08, position * .08);
            })
            .ToArray();
        var result = await plugin.RescoreAsync(
            new VocabularyRescoreRequest(
                Guid.NewGuid(),
                text,
                audio,
                16000,
                timings,
                [.. terms.Select(term => new VocabularyTermHint(term))]
            ),
            CancellationToken.None
        );
        return result.Replacements.Reverse().Aggregate(
            text,
            (current, r) => current.Remove(r.Start, r.Length).Insert(r.Start, r.Term)
        );

        CtcEmission Hear(ReadOnlyMemory<float> window)
        {
            var first = (int)(window.Span[0] / FrameSamples);
            var frames = window.Length / FrameSamples;
            var scores = new float[frames * (Blank + 1)];
            Array.Fill(scores, -10);
            for (var frame = 0; frame < frames && first + frame < spoken.Length; frame++)
            {
                scores[frame * (Blank + 1) + Blank] = -3;
                var letter = Letters.IndexOf(spoken[first + frame] == ' ' ? '▁' : spoken[first + frame]);
                if (letter >= 0)
                    scores[frame * (Blank + 1) + letter] = heardAt(first + frame - 1);
            }
            return new CtcEmission(scores, frames, Blank + 1, .08);
        }
    }
}
