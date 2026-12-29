extern alias Nemotron;
using System.Buffers.Binary;
using Nemotron::TypeWhisper.Plugin.NemotronDiarization;
using Xunit.Abstractions;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     Runs the real Nemotron model when <c>TYPEWHISPER_NEMOTRON_MODEL_DIR</c> names a directory
///     with the downloaded model.onnx and model.onnx_data, and <c>TYPEWHISPER_DIARIZATION_AUDIO</c>
///     a 16 kHz mono PCM16 WAV with at least two voices.
/// </summary>
public sealed class NemotronLiveModelTests(ITestOutputHelper output)
{
    [NemotronLiveFact]
    public void SeparatesTwoVoices()
    {
        var samples = ReadWav(Environment.GetEnvironmentVariable("TYPEWHISPER_DIARIZATION_AUDIO")!);
        using var session = NemotronOnnxSession.Open(
            Path.Join(Environment.GetEnvironmentVariable("TYPEWHISPER_NEMOTRON_MODEL_DIR")!, "model.onnx")
        );

        var probabilities = new NemotronStreamingDiarizer(session, NemotronProfile.Fast32).Run(samples, null, CancellationToken.None);
        var turns = SpeakerTurns.FromProbabilities(probabilities);
        foreach (var turn in turns)
        {
            output.WriteLine($"{turn.SpeakerLabel} {turn.Start:0.00}-{turn.End:0.00} ({turn.Confidence:0.00})");
        }

        Assert.True(turns.Select(turn => turn.SpeakerLabel).Distinct().Count() >= 2);
    }

    // Walks the RIFF chunks: ffmpeg may write a LIST chunk before the samples.
    private static float[] ReadWav(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4));
            var body = offset + 8;
            if (bytes.AsSpan(offset, 4).SequenceEqual("data"u8))
            {
                var samples = new float[Math.Min(size, bytes.Length - body) / 2];
                for (var index = 0; index < samples.Length; index++)
                {
                    samples[index] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(body + 2 * index)) / 32768f;
                }

                return samples;
            }

            offset = body + size + (size & 1);
        }

        throw new InvalidDataException("No data chunk.");
    }

    private sealed class NemotronLiveFactAttribute : FactAttribute
    {
        public NemotronLiveFactAttribute()
        {
            if (
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TYPEWHISPER_NEMOTRON_MODEL_DIR"))
                || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TYPEWHISPER_DIARIZATION_AUDIO"))
            )
            {
                Skip = "Set TYPEWHISPER_NEMOTRON_MODEL_DIR and TYPEWHISPER_DIARIZATION_AUDIO to run the real Nemotron model.";
            }
        }
    }
}
