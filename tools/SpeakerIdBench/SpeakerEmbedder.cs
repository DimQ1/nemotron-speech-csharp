using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SpeakerIdBench;

/// <summary>One ONNX speaker-embedding model (WeSpeaker / 3D-Speaker CAM++ or ResNet): Kaldi fbank in, embedding out.</summary>
public sealed class SpeakerEmbedder : IDisposable
{
    private readonly InferenceSession _session;
    private readonly KaldiFbank _fbank;
    private readonly string _in, _out;
    // Kept alive on purpose: a throwaway `new RunOptions()` can be finalized by the GC while Run is still using its handle (0xC0000005).
    private readonly RunOptions _run = new();

    public SpeakerEmbedder(string onnxPath, string kind, int threads)
    {
        var o = new SessionOptions { IntraOpNumThreads = threads, InterOpNumThreads = 1, EnableMemoryPattern = false, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        o.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        _session = new InferenceSession(onnxPath, o);
        _in = _session.InputMetadata.Keys.First();
        _out = _session.OutputMetadata.Keys.First();
        _fbank = kind == "wespeaker" ? new KaldiFbank(hamming: true, sampleScale: 32768f) : new KaldiFbank(hamming: false, sampleScale: 1f);
    }

    public float[][] Features(ReadOnlySpan<float> samples) => _fbank.Compute(samples);

    public float[] EmbedFeatures(float[][] feats)
    {
        int t = feats.Length, d = 80;
        // Allocated by ONNX Runtime: a tensor over a managed array is not pinned and crashed (0xC0000005) when the GC moved it
        // while other threads allocate.
        using var x = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Float, [1, t, d]);
        var dst = x.GetTensorMutableDataAsSpan<float>();
        for (int i = 0; i < t; i++) feats[i].CopyTo(dst.Slice(i * d, d));
        using var r = _session.Run(_run, new Dictionary<string, OrtValue> { [_in] = x }, [_out]);
        return r[0].GetTensorDataAsSpan<float>().ToArray();
    }

    public float[] Embed(ReadOnlySpan<float> samples) => EmbedFeatures(Features(samples));

    public void Dispose() { _session.Dispose(); _run.Dispose(); }
}
