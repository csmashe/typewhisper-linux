using Microsoft.ML.OnnxRuntime;
using TypeWhisper.Plugins.Shared.Onnx;

namespace TypeWhisper.Plugin.NemotronDiarization;

/// <summary>The exported Nemotron graph in an ONNX Runtime session on the CPU.</summary>
internal sealed class NemotronOnnxSession : INemotronStep, IDisposable
{
    private static readonly string[] s_inputNames = ["input_features", "cached_embeds", "attention_mask"];
    private static readonly string[] s_outputNames = ["logits", "chunk_embeds", "silence_embeds"];
    private readonly InferenceSession _session;

    private NemotronOnnxSession(InferenceSession session) => _session = session;

    /// <summary>Opens the exported model.onnx; its weights load from model.onnx_data beside it.</summary>
    internal static NemotronOnnxSession Open(string model)
    {
        OnnxRuntimeNativeLibrary.EnsureRegistered();
        // The session keeps what it needs from the options, so they go when this method returns.
        using var options = new SessionOptions();
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        options.IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2);
        options.InterOpNumThreads = 1;
        return new NemotronOnnxSession(new InferenceSession(model, options));
    }

    public NemotronStepOutput Run(
        float[] features,
        int melFrames,
        float[] cached,
        int cachedFrames,
        long[] mask,
        CancellationToken cancellationToken
    )
    {
        // Held for the whole call: a RunOptions created inline can be finalized while the native call still uses it.
        using var runOptions = new RunOptions();
        // ReSharper disable once AccessToDisposedClosure -- the registration is disposed first, and its Dispose waits for a running callback.
        using var stop = cancellationToken.Register(() => runOptions.Terminate = true);
        using var inputFeatures = OrtValue.CreateTensorValueFromMemory(features, [1, melFrames, MelFrontend.Mels]);
        using var cachedEmbeds = OrtValue.CreateTensorValueFromMemory(
            cached,
            [1, cachedFrames, NemotronStreamingDiarizer.Hidden]
        );
        using var attentionMask = OrtValue.CreateTensorValueFromMemory(mask, [1, mask.Length]);
        try
        {
            using var results = _session.Run(
                runOptions,
                s_inputNames,
                [inputFeatures, cachedEmbeds, attentionMask],
                s_outputNames
            );
            return new NemotronStepOutput(
                results[0].GetTensorDataAsSpan<float>().ToArray(),
                results[1].GetTensorDataAsSpan<float>().ToArray(),
                results[2].GetTensorDataAsSpan<float>().ToArray()
            );
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    public void Dispose() => _session.Dispose();
}
