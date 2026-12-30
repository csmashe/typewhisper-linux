using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace TypeWhisper.Plugin.SupertonicTts;

internal sealed partial class SupertonicOnnxSynthesizer : ISupertonicSynthesizer
{
    private readonly SupertonicTextProcessor _textProcessor;
    private readonly InferenceSession _durationPredictor;
    private readonly InferenceSession _textEncoder;
    private readonly InferenceSession _vectorEstimator;
    private readonly InferenceSession _vocoder;
    private readonly SupertonicConfig _config;
    private readonly Dictionary<string, SupertonicVoiceStyle> _voiceStyleCache = new(StringComparer.OrdinalIgnoreCase);

    public SupertonicOnnxSynthesizer(string assetRoot)
    {
        SupertonicNativeRuntime.RegisterResolver();
        var onnxDir = Path.Join(assetRoot, "onnx");
        using var options = new SessionOptions();
        options.IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2);
        options.InterOpNumThreads = 1;

        _config = SupertonicConfig.Load(Path.Join(onnxDir, "tts.json"));
        _textProcessor = new SupertonicTextProcessor(Path.Join(onnxDir, "unicode_indexer.json"));
        // A later session can fail to load; release the native sessions already created.
        var sessions = new List<InferenceSession>();
        try
        {
            _durationPredictor = Load("duration_predictor.onnx");
            _textEncoder = Load("text_encoder.onnx");
            _vectorEstimator = Load("vector_estimator.onnx");
            _vocoder = Load("vocoder.onnx");
        }
        catch
        {
            foreach (var session in sessions)
                session.Dispose();
            throw;
        }

        return;

        InferenceSession Load(string fileName)
        {
            var session = new InferenceSession(Path.Join(onnxDir, fileName), options);
            sessions.Add(session);
            return session;
        }
    }

    public SupertonicSynthesisResult Synthesize(SupertonicSynthesisRequest request, CancellationToken ct)
    {
        var style = GetVoiceStyle(request.VoiceStylePath);
        var samples = new List<float>();
        var maximumSamples = SupertonicAudioLimits.MaximumSamples(_config.SampleRate);
        // ReSharper disable once MergeIntoLogicalPattern -- subjective style; kept as-is.
        var chunks = ChunkText(request.Text, request.Language == "ko" || request.Language == "ja" ? 120 : 300);

        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            var separatorLength = samples.Count > 0 ? (int)(0.3 * _config.SampleRate) : 0;
            var remainingSamples = maximumSamples - samples.Count - separatorLength;
            SupertonicAudioLimits.ValidateSampleCount(1, remainingSamples);
            var result = InferSingle(chunk, request.Language, style, request.DenoisingSteps, (float)request.Speed, remainingSamples, ct);
            if (separatorLength > 0)
                samples.AddRange(new float[separatorLength]);
            samples.AddRange(result);
        }

        return new SupertonicSynthesisResult(samples.ToArray(), _config.SampleRate);
    }

    public void Dispose()
    {
        _durationPredictor.Dispose();
        _textEncoder.Dispose();
        _vectorEstimator.Dispose();
        _vocoder.Dispose();
    }

    private float[] InferSingle(
        string text,
        string language,
        SupertonicVoiceStyle style,
        int totalSteps,
        float speed,
        long maximumSamples,
        CancellationToken ct)
    {
        var features = _textProcessor.Process([text], [language]);
        float[] duration;
        DenseTensor<float> textEmbedding;

        using (var durationOutputs = _durationPredictor.Run(
        [
            NamedOnnxValue.CreateFromTensor("text_ids", features.TextIds),
            NamedOnnxValue.CreateFromTensor("style_dp", style.Dp),
            NamedOnnxValue.CreateFromTensor("text_mask", features.TextMask),
        ]))
        {
            duration = durationOutputs.First(output => output.Name == "duration").AsTensor<float>().ToArray();
        }

        for (var i = 0; i < duration.Length; i++)
            duration[i] /= speed;

        using (var textEncoderOutputs = _textEncoder.Run(
        [
            NamedOnnxValue.CreateFromTensor("text_ids", features.TextIds),
            NamedOnnxValue.CreateFromTensor("style_ttl", style.Ttl),
            NamedOnnxValue.CreateFromTensor("text_mask", features.TextMask),
        ]))
        {
            textEmbedding = CopyTensor(textEncoderOutputs.First(output => output.Name == "text_emb").AsTensor<float>());
        }

        var latentDim = _config.LatentDim * _config.ChunkCompressFactor;
        var chunkSize = _config.BaseChunkSize * _config.ChunkCompressFactor;
        // Checked before allocating the latent, which scales with the predicted duration.
        var predictedSamples = Math.Ceiling((double)duration.Max() * _config.SampleRate);
        SupertonicAudioLimits.ValidateSampleCount(predictedSamples, maximumSamples);
        var wavLength = Math.Max(1, (long)predictedSamples);
        var latentLength = Math.Max(1, (int)((wavLength + chunkSize - 1) / chunkSize));
        var latent = SampleNoisyLatent(latentDim, latentLength);
        var latentMask = BuildLatentMask(wavLength, chunkSize, latentLength);

        for (var step = 0; step < totalSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            using var vectorOutputs = _vectorEstimator.Run(
            [
                NamedOnnxValue.CreateFromTensor("noisy_latent", new DenseTensor<float>(latent, new[] { 1, latentDim, latentLength })),
                NamedOnnxValue.CreateFromTensor("text_emb", textEmbedding),
                NamedOnnxValue.CreateFromTensor("style_ttl", style.Ttl),
                NamedOnnxValue.CreateFromTensor("text_mask", features.TextMask),
                // ReSharper disable once UseCollectionExpression -- explicit int[]/float[] keeps the DenseTensor constructor overload unambiguous.
                NamedOnnxValue.CreateFromTensor("latent_mask", new DenseTensor<float>(latentMask, new[] { 1, 1, latentLength })),
                // ReSharper disable once UseCollectionExpression -- explicit int[]/float[] keeps the DenseTensor constructor overload unambiguous.
                NamedOnnxValue.CreateFromTensor("total_step", new DenseTensor<float>(new[] { (float)totalSteps }, new[] { 1 })),
                // ReSharper disable once UseCollectionExpression -- explicit int[]/float[] keeps the DenseTensor constructor overload unambiguous.
                NamedOnnxValue.CreateFromTensor("current_step", new DenseTensor<float>(new[] { (float)step }, new[] { 1 })),
            ]);
            latent = vectorOutputs.First(output => output.Name == "denoised_latent").AsTensor<float>().ToArray();
        }

        using var vocoderOutputs = _vocoder.Run(
        [
            NamedOnnxValue.CreateFromTensor("latent", new DenseTensor<float>(latent, new[] { 1, latentDim, latentLength })),
        ]);
        var wav = vocoderOutputs.First(output => output.Name == "wav_tts").AsTensor<float>().ToArray();
        var trimLength = Math.Min(wav.Length, Math.Max(0, (int)(duration[0] * _config.SampleRate)));
        return trimLength == wav.Length ? wav : wav.Take(trimLength).ToArray();
    }

    private SupertonicVoiceStyle GetVoiceStyle(string voiceStylePath)
    {
        if (_voiceStyleCache.TryGetValue(voiceStylePath, out var style))
            return style;

        style = SupertonicVoiceStyleLoader.Load(voiceStylePath);
        _voiceStyleCache[voiceStylePath] = style;
        return style;
    }

    private static DenseTensor<float> CopyTensor(Tensor<float> tensor) =>
        new(tensor.ToArray(), tensor.Dimensions.ToArray());

    private static float[] SampleNoisyLatent(int latentDim, int latentLength)
    {
        var values = new float[latentDim * latentLength];
        for (var i = 0; i < values.Length; i += 2)
        {
            var u1 = 1.0 - Random.Shared.NextDouble();
            var u2 = 1.0 - Random.Shared.NextDouble();
            var radius = Math.Sqrt(-2.0 * Math.Log(u1));
            var angle = 2.0 * Math.PI * u2;
            values[i] = (float)(radius * Math.Cos(angle));
            if (i + 1 < values.Length)
                values[i + 1] = (float)(radius * Math.Sin(angle));
        }

        return values;
    }

    private static float[] BuildLatentMask(long wavLength, int chunkSize, int latentLength)
    {
        var activeLength = Math.Min(latentLength, Math.Max(1, (int)((wavLength + chunkSize - 1) / chunkSize)));
        var mask = new float[latentLength];
        Array.Fill(mask, 1.0f, 0, activeLength);
        return mask;
    }

    [GeneratedRegex(@"\n\s*\n+")]
    private static partial Regex ParagraphSplitRegex();

    internal static List<string> ChunkText(string text, int maxLength)
    {
        var chunks = new List<string>();
        foreach (var paragraph in ParagraphSplitRegex().Split(text.Trim()).Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            var remaining = paragraph.Trim();
            while (remaining.Length > maxLength)
            {
                var split = FindSplitIndex(remaining, maxLength);
                // Never cut a surrogate pair (emoji, supplementary CJK) in half.
                if (split > 0 && split < remaining.Length && char.IsHighSurrogate(remaining[split - 1]) && char.IsLowSurrogate(remaining[split]))
                    split--;
                chunks.Add(remaining[..split].Trim());
                remaining = remaining[split..].Trim();
            }

            if (remaining.Length > 0)
                chunks.Add(remaining);
        }

        return chunks.Count == 0 ? [text] : chunks;
    }

    [GeneratedRegex(@"\b(?:Mr|Mrs|Ms|Dr|Prof|Sr|Jr|St|vs|e\.g|i\.e)\.\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AbbreviationRegex();

    private static bool IsJapanese(char c) =>
        c is >= '\u3005' and <= '\u30FF' // Kana, brackets and iteration marks
            or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF' // Han
            or >= '\uFF66' and <= '\uFF9F'; // Half-width Katakana

    private static bool IsHangul(char c) =>
        c is >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F' or >= '\uAC00' and <= '\uD7AF';

    private static int FindSplitIndex(string text, int maxLength)
    {
        // This is called only when text exceeds the limit, so text[split] is available.
        var comma = 0;
        var word = 0;
        for (var split = maxLength; split > 0; split--)
        {
            var previous = text[split - 1];
            // ASCII punctuation inside a decimal, address or URL is not a pause.
            var followedBySpace = char.IsWhiteSpace(text[split]);
            switch (previous)
            {
                case '。' or '！' or '？':
                    return split;
                case '、' when comma == 0:
                    comma = split;
                    break;
                case '.' when followedBySpace && AbbreviationRegex().IsMatch(text.AsSpan(0, split)):
                    continue;
                case '.' or '!' or '?' or ';' when followedBySpace:
                // Japanese and Korean may write no space after these. Hangul before one can be a URL path.
                case '!' or '?' when IsHangul(text[split]) || IsJapanese(text[split]) || (split > 1 && IsJapanese(text[split - 2])):
                    return split;
            }

            if (word == 0 && followedBySpace && !char.IsWhiteSpace(previous))
                word = split;
        }

        if (comma != 0)
            return comma;
        return word != 0 ? word : maxLength;
    }

    private sealed record SupertonicConfig(
        int SampleRate,
        int BaseChunkSize,
        int ChunkCompressFactor,
        int LatentDim)
    {
        public static SupertonicConfig Load(string path)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            return new SupertonicConfig(
                root.GetProperty("ae").GetProperty("sample_rate").GetInt32(),
                root.GetProperty("ae").GetProperty("base_chunk_size").GetInt32(),
                root.GetProperty("ttl").GetProperty("chunk_compress_factor").GetInt32(),
                root.GetProperty("ttl").GetProperty("latent_dim").GetInt32());
        }
    }
}
