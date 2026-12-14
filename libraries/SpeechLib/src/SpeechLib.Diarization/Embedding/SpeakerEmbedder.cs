using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SpeechLib.Diarization;

/// <summary>An L2-normalised speaker embedding and the model that made it.</summary>
/// <param name="ModelId">Identity of the model (<see cref="SpeakerEmbeddingModelDescriptor.ModelId"/>); only vectors with the same id may be compared.</param>
/// <param name="Vector">Unit-length vector (192 floats for CAM++).</param>
/// <param name="Seconds">Seconds of audio it was computed from.</param>
public sealed record SpeakerEmbedding(string ModelId, float[] Vector, double Seconds)
{
    /// <summary>Cosine similarity of two unit vectors of the same model (their dot product).</summary>
    public static float Cosine(SpeakerEmbedding a, SpeakerEmbedding b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (!string.Equals(a.ModelId, b.ModelId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Embeddings of different models ('{a.ModelId}' and '{b.ModelId}') cannot be compared.");
        return Dot(a.Vector, b.Vector);
    }

    internal static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException("The vectors have different lengths.");
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += (double)a[i] * b[i];
        return (float)s;
    }
}

/// <summary>One speaker-embedding graph: features in, raw (not normalised) embedding out. Faked in unit tests.</summary>
internal interface ISpeakerEmbeddingEngine : IDisposable
{
    /// <param name="features">Row-major <c>frames x 80</c>.</param>
    float[] Run(float[] features, int frames);
}

/// <summary>The real engine: one ONNX Runtime session and one long-lived <see cref="RunOptions"/>.</summary>
internal sealed class OnnxSpeakerEmbeddingEngine : ISpeakerEmbeddingEngine
{
    private readonly InferenceSession _session;
    private readonly string _input;
    private readonly string _output;

    // One RunOptions for the life of the session: a `new RunOptions()` passed inline to Run() can be finalized by the GC
    // while the native call still uses its handle (0xC0000005, found by the speaker-id spike next to a second ORT session).
    private readonly RunOptions _runOptions = new();

    public OnnxSpeakerEmbeddingEngine(string modelPath, int threads)
    {
        var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Max(1, threads),
            InterOpNumThreads = 1,
            EnableMemoryPattern = false,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        OrtCpuTuning.DisableThreadSpinning(options);
        try
        {
            _session = new InferenceSession(modelPath, options);
        }
        catch (OnnxRuntimeException e)
        {
            throw new DiarizationModelException($"ONNX Runtime could not load the speaker-embedding model '{modelPath}': {e.Message}", e);
        }
        finally
        {
            options.Dispose();
        }
        _input = _session.InputMetadata.Keys.First();
        _output = _session.OutputMetadata.Keys.First();
    }

    public float[] Run(float[] features, int frames)
    {
        // Allocated by ONNX Runtime, not a tensor over the managed array (the spike saw access violations with a moved array).
        using var x = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Float, [1, frames, KaldiFbank.Bins]);
        features.AsSpan(0, frames * KaldiFbank.Bins).CopyTo(x.GetTensorMutableDataAsSpan<float>());
        using var outs = _session.Run(_runOptions, new Dictionary<string, OrtValue> { [_input] = x }, [_output]);
        return outs[0].GetTensorDataAsSpan<float>().ToArray();
    }

    public void Dispose()
    {
        _session.Dispose();
        _runOptions.Dispose();
    }
}

/// <summary>How to load a <see cref="SpeakerEmbedder"/>.</summary>
public sealed class SpeakerEmbedderOptions
{
    /// <summary>The model folder (<see cref="SpeakerEmbeddingModelLocator"/>).</summary>
    public string ModelFolder { get; set; } = "";

    /// <summary>Intra-op threads. One is enough for a live stage (32 ms for 3 s of audio on a laptop core; 2 threads: 24 ms).</summary>
    public int Threads { get; set; } = 1;
}

/// <summary>
/// Speaker embeddings (3D-Speaker CAM++ zh-en advanced): Kaldi fbank (<see cref="KaldiFbank"/>) + one ONNX graph, output
/// L2-normalised (192 floats). Thread-safe: calls are serialized. Cost on a laptop core (spike): 14 ms for 1 s of audio, 32 ms for
/// 3 s, 53 ms for 5 s. Nothing here knows about people or names: the voice library is a later phase.
/// </summary>
public sealed class SpeakerEmbedder : IDisposable
{
    /// <summary>Shortest audio that gives at least one fbank frame plus enough context for a meaningful vector (0.5 s).</summary>
    public const int MinSamples = 8000;

    private readonly ISpeakerEmbeddingEngine _engine;
    private readonly KaldiFbank _fbank;
    private readonly object _gate = new();
    private bool _disposed;

    internal SpeakerEmbedder(SpeakerEmbeddingModelDescriptor descriptor, ISpeakerEmbeddingEngine engine)
    {
        Descriptor = descriptor;
        _engine = engine;
        if (descriptor.Features == SpeakerFeatureKind.NemoMel)
            throw new NotSupportedException("The NeMo mel front end of TitaNet is not implemented yet.");
        _fbank = descriptor.Features == SpeakerFeatureKind.WeSpeaker
            ? new KaldiFbank(FbankWindow.Hamming, 32768f)
            : new KaldiFbank(FbankWindow.Povey, 1f);
    }

    /// <summary>Model folder, id and dimension.</summary>
    public SpeakerEmbeddingModelDescriptor Descriptor { get; }

    /// <summary>The model's profile: vector space, thresholds.</summary>
    public SpeakerModelProfile Profile => Descriptor.Profile;

    /// <summary>Identity of the model, copied into every <see cref="SpeakerEmbedding"/>.</summary>
    public string ModelId => Descriptor.ModelId;

    /// <summary>Loads the model. Throws <see cref="DiarizationModelException"/> when the folder or the graph is unusable.</summary>
    public static SpeakerEmbedder Load(SpeakerEmbedderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!SpeakerEmbeddingModelLocator.TryValidate(options.ModelFolder, out var descriptor, out var error))
            throw new DiarizationModelException(error);
        return new SpeakerEmbedder(descriptor, new OnnxSpeakerEmbeddingEngine(descriptor.ModelPath, options.Threads));
    }

    /// <summary>
    /// Embedding of 16 kHz mono float audio, or null when it is shorter than <see cref="MinSamples"/>.
    /// </summary>
    public SpeakerEmbedding? Embed(ReadOnlySpan<float> samples16k)
    {
        if (samples16k.Length < MinSamples)
            return null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var feats = _fbank.Compute(samples16k);
            return Finish(_engine.Run(feats, feats.Length / KaldiFbank.Bins), samples16k.Length);
        }
    }

    /// <summary>The Kaldi features of <paramref name="samples16k"/> (row-major <c>frames x 80</c>); exposed for parity tests.</summary>
    public float[] Features(ReadOnlySpan<float> samples16k)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _fbank.Compute(samples16k);
        }
    }

    private SpeakerEmbedding Finish(float[] raw, int samples)
    {
        if (raw.Length != Descriptor.Dimension)
            throw new InvalidOperationException(
                $"The graph returned {raw.Length} values, the model folder declares {Descriptor.Dimension}.");
        double norm = 0;
        foreach (var v in raw) norm += (double)v * v;
        norm = Math.Sqrt(norm);
        var unit = new float[raw.Length];
        if (norm > 1e-12)
        {
            for (int i = 0; i < raw.Length; i++) unit[i] = (float)(raw[i] / norm);
        }
        return new SpeakerEmbedding(Descriptor.ModelId, unit, samples / (double)DiarizationConfig.SampleRate);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _engine.Dispose();
        }
    }
}
