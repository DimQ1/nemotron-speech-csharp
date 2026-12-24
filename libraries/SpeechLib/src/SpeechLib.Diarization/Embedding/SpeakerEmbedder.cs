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
    /// <param name="features">One utterance: row-major <c>frames x 80</c> (Kaldi front ends) or channels-first <c>80 x frames</c> (NeMo mel).</param>
    float[] Run(float[] features, int frames);

    /// <summary>Several utterances of the same frame count in one graph run (the batch axis is dynamic); the default runs them one by one.</summary>
    float[][] RunBatch(IReadOnlyList<float[]> features, int frames)
    {
        var result = new float[features.Count][];
        for (int i = 0; i < result.Length; i++) result[i] = Run(features[i], frames);
        return result;
    }

    /// <summary>Where the graph runs now (it changes when a WebGPU session is replaced by a CPU one).</summary>
    SpeakerEmbedderProvider Provider => SpeakerEmbedderProvider.Cpu;
}

/// <summary>The real engine: one ONNX Runtime session and one long-lived <see cref="RunOptions"/>, on the CPU or guarded on WebGPU.</summary>
internal sealed class OnnxSpeakerEmbeddingEngine : ISpeakerEmbeddingEngine
{
    internal const string Subject = "the speaker-embedding model";

    private readonly string _modelPath;
    private readonly int _threads;
    private readonly bool _channelsFirst;
    private readonly bool _waveform;
    private readonly IGuardedWebGpu _gpu;
    private readonly bool _quiet;
    private WebGpuUse? _use;
    private InferenceSession _session = null!;
    private string _input = "";
    private string? _lengthInput;
    private string _output = "";

    // One RunOptions for the life of the session: a `new RunOptions()` passed inline to Run() can be finalized by the GC
    // while the native call still uses its handle (0xC0000005, found by the speaker-id spike next to a second ORT session).
    private readonly RunOptions _runOptions = new();

    public OnnxSpeakerEmbeddingEngine(string modelPath, int threads, SpeakerFeatureKind features, string? requestedProvider = null, IGuardedWebGpu? gpu = null, bool quietFallback = false)
    {
        _modelPath = modelPath;
        _threads = Math.Max(1, threads);
        _channelsFirst = features == SpeakerFeatureKind.NemoMel;
        _waveform = features == SpeakerFeatureKind.Waveform;
        _gpu = gpu ?? PluginGuardedWebGpu.Instance;
        _quiet = quietFallback;

        var d = GuardedWebGpuPolicy.Decide(requestedProvider, _gpu, quietFallback, Subject);
        Provider = new SpeakerEmbedderProvider(d.Requested, d.Effective, d.Adapter, d.Reason);
        if (d.Lease is not null)
            _use = new WebGpuUse(_gpu, d.Lease, Subject, quietFallback);
        try
        {
            if (d.Device is not null)
                OpenOnWebGpu(d.Device);
            else
                Open(CreateOptions(), false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Where the graph runs.</summary>
    public SpeakerEmbedderProvider Provider { get; private set; }

    private SessionOptions CreateOptions()
    {
        var options = new SessionOptions
        {
            IntraOpNumThreads = _threads,
            InterOpNumThreads = 1,
            EnableMemoryPattern = false,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        OrtCpuTuning.DisableThreadSpinning(options);
        return options;
    }

    private void OpenOnWebGpu(WebGpuDeviceInfo device)
    {
        var options = CreateOptions();
        string? error;
        if (_gpu.TryApply(options, device, out error))
        {
            _use!.Arm();
            try
            {
                Open(options, true);
                _gpu.Log($"  Speaker embeddings: on WebGPU ({Provider.Adapter}).");
                return;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                error = $"the session could not be created: {e.Message}";
            }
        }
        else
        {
            options.Dispose();
        }
        GiveUpWebGpu(error ?? "unknown error");
        Open(CreateOptions(), false);
    }

    private void Open(SessionOptions options, bool webGpu)
    {
        try
        {
            _session = _gpu.CreateSession(_modelPath, options, webGpu);
        }
        catch (OnnxRuntimeException e) when (!webGpu)
        {
            throw new DiarizationModelException($"ONNX Runtime could not load the speaker-embedding model '{_modelPath}': {e.Message}", e);
        }
        finally
        {
            options.Dispose();
        }
        var names = _session.InputMetadata.Keys.ToList();
        _input = names[0];
        _lengthInput = _channelsFirst && names.Count > 1 ? names[1] : null;
        _output = OutputName(_session.OutputMetadata.Keys);
    }

    /// <summary>
    /// The embedding output BY NAME: <c>embedding</c> (the hybrid, CAM++ exports), then <c>embs</c> (TitaNet: its FIRST output is <c>logits</c>, the classifier head).
    /// A graph with neither name and several outputs is refused; a single output is the embedding whatever it is called.
    /// </summary>
    internal static string OutputName(IEnumerable<string> outputs)
    {
        var names = outputs.ToList();
        if (names.Contains("embedding"))
            return "embedding";
        if (names.Contains("embs"))
            return "embs";
        if (names.Count == 1)
            return names[0];
        throw new DiarizationModelException(
            $"The speaker-embedding graph has outputs [{string.Join(", ", names)}] and none is called 'embedding' or 'embs'.");
    }

    private void GiveUpWebGpu(string reason)
    {
        _use?.GiveUp(reason);
        _use = null;
        Provider = new SpeakerEmbedderProvider(Provider.Requested, "cpu", null, reason);
    }

    public float[] Run(float[] features, int frames) => RunCore([features], frames)[0];

    public float[][] RunBatch(IReadOnlyList<float[]> features, int frames) => RunCore(features, frames);

    private float[][] RunCore(IReadOnlyList<float[]> features, int frames)
    {
        if (_waveform && features.Count > 1)
        {
            // The waveform graph is batch 1 only (its front ends are per utterance): one run per window.
            var each = new float[features.Count][];
            for (int i = 0; i < each.Length; i++)
                each[i] = RunCore([features[i]], frames)[0];
            return each;
        }
        try
        {
            var result = Provider.Effective == "webgpu" ? _gpu.Schedule(() => RunOnce(features, frames)) : RunOnce(features, frames);
            _use?.RunSucceeded();
            return result;
        }
        catch (OnnxRuntimeException e) when (Provider.Effective == "webgpu")
        {
            // A run that fails on WebGPU moves the model to the CPU for good; WebGPU stays closed for the rest of the process.
            var old = _session;
            GiveUpWebGpu($"a run failed: {e.Message}");
            Open(CreateOptions(), false);
            old.Dispose();
            return RunOnce(features, frames);
        }
    }

    private float[][] RunOnce(IReadOnlyList<float[]> features, int frames)
    {
        int batch = features.Count, perItem = _waveform ? frames : KaldiFbank.Bins * frames;
        // Allocated by ONNX Runtime, not a tensor over the managed array (the spike saw access violations with a moved array).
        long[] shape = _waveform ? [batch, frames] : _channelsFirst ? [batch, KaldiFbank.Bins, frames] : [batch, frames, KaldiFbank.Bins];
        using var x = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Float, shape);
        var dst = x.GetTensorMutableDataAsSpan<float>();
        for (int i = 0; i < batch; i++)
            features[i].AsSpan(0, perItem).CopyTo(dst.Slice(i * perItem, perItem));

        var inputs = new Dictionary<string, OrtValue> { [_input] = x };
        OrtValue? length = null;
        try
        {
            if (_lengthInput is not null)
            {
                length = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Int64, [batch]);
                length.GetTensorMutableDataAsSpan<long>().Fill(frames);
                inputs[_lengthInput] = length;
            }
            using var outs = _session.Run(_runOptions, inputs, [_output]);
            var flat = outs[0].GetTensorDataAsSpan<float>();
            int dim = flat.Length / batch;
            var result = new float[batch][];
            for (int i = 0; i < batch; i++) result[i] = flat.Slice(i * dim, dim).ToArray();
            return result;
        }
        finally
        {
            length?.Dispose();
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
        _runOptions.Dispose();
        _use?.Dispose();   // a clean close: a crash while closing a WebGPU session would have left the marker
        _use = null;
    }
}

/// <summary>How to load a <see cref="SpeakerEmbedder"/>.</summary>
public sealed class SpeakerEmbedderOptions
{
    /// <summary>The model folder (<see cref="SpeakerEmbeddingModelLocator"/>).</summary>
    public string ModelFolder { get; set; } = "";

    /// <summary>Intra-op threads. One is enough for a live stage (32 ms for 3 s of audio on a laptop core; 2 threads: 24 ms).</summary>
    public int Threads { get; set; } = 1;

    /// <summary>
    /// Execution provider: <c>cpu</c> (default) or <c>webgpu</c> (also <c>webgpu:hp</c>). WebGPU is used only on a discrete graphics card,
    /// when no earlier process died on it, when the ASR encoder did not ask for it in this process (it keeps priority) and when the
    /// session can be created; in every other case the model runs on the CPU and <see cref="SpeakerEmbedder.Provider"/> says why.
    /// <c>auto</c> asks for what the model's profile recommends (<see cref="SpeakerModelProfile.RecommendedProvider"/>: the CPU for CAM++, the
    /// hybrid and TitaNet-small, WebGPU for TitaNet-large) and falls back to the CPU without a warning. Anything else is the CPU.
    /// See <c>docs/research/asr/voice-library-phase2-embedder.md</c> for the measured benefit.
    /// </summary>
    public string? ExecutionProvider { get; set; }
}

/// <summary>
/// Speaker embeddings (3D-Speaker CAM++ zh-en advanced by default, NVIDIA TitaNet as an alternative): the model's front end
/// (<see cref="KaldiFbank"/> or <see cref="NemoMelFrontEnd"/>) + one ONNX graph, output L2-normalised (192 floats). Thread-safe: calls
/// are serialized. Cost on a laptop core (spike): 14 ms for 1 s of audio, 32 ms for 3 s, 53 ms for 5 s (CAM++).
/// Nothing here knows about people or names: the voice library is built on top.
/// </summary>
public sealed class SpeakerEmbedder : IDisposable
{
    /// <summary>Shortest audio that gives at least one fbank frame plus enough context for a meaningful vector (0.5 s).</summary>
    public const int MinSamples = 8000;

    private readonly ISpeakerEmbeddingEngine _engine;
    private readonly KaldiFbank? _fbank;
    private readonly NemoMelFrontEnd? _nemo;
    private readonly bool _waveform;
    private readonly object _gate = new();
    private bool _disposed;

    internal SpeakerEmbedder(SpeakerEmbeddingModelDescriptor descriptor, ISpeakerEmbeddingEngine engine)
    {
        Descriptor = descriptor;
        _engine = engine;
        if (descriptor.Features == SpeakerFeatureKind.Waveform)
            _waveform = true;   // no front end here: the graph computes its features from the raw waveform
        else if (descriptor.Features == SpeakerFeatureKind.NemoMel)
            _nemo = new NemoMelFrontEnd();
        else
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

    /// <summary>Where the graph runs now and, for a WebGPU request that fell back, why not.</summary>
    public SpeakerEmbedderProvider Provider => _engine.Provider;

    /// <summary>Loads the model. Throws <see cref="DiarizationModelException"/> when the folder or the graph is unusable.</summary>
    public static SpeakerEmbedder Load(SpeakerEmbedderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!SpeakerEmbeddingModelLocator.TryValidate(options.ModelFolder, out var descriptor, out var error))
            throw new DiarizationModelException(error);
        var requested = options.ExecutionProvider;
        bool auto = string.Equals(requested?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
        if (auto)
            requested = descriptor.Profile.RecommendedProvider;
        return new SpeakerEmbedder(descriptor,
            new OnnxSpeakerEmbeddingEngine(descriptor.ModelPath, options.Threads, descriptor.Features, requested, quietFallback: auto));
    }

    /// <summary>
    /// Embedding of 16 kHz mono float audio, or null when it is shorter than <paramref name="minSamples"/> (nothing is computed then).
    /// Less than <see cref="MinSamples"/> is only worth something for telling the people of one recording apart (<see cref="VoiceDiarizer"/>).
    /// </summary>
    public SpeakerEmbedding? Embed(ReadOnlySpan<float> samples16k, int minSamples = MinSamples)
    {
        if (samples16k.Length < minSamples)
            return null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var feats = Compute(samples16k, out int frames);
            return frames == 0 ? null : Finish(_engine.Run(feats, frames), samples16k.Length);
        }
    }

    /// <summary>
    /// Embeddings of several windows; the result has one entry per window, null for a window shorter than <see cref="MinSamples"/>
    /// (nothing is computed for it). Windows of the same length go through the graph in one run (the batch axis is dynamic), the
    /// others one by one. The vectors equal those of <see cref="Embed"/> up to float rounding.
    /// </summary>
    public IReadOnlyList<SpeakerEmbedding?> EmbedBatch(IReadOnlyList<float[]> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        var result = new SpeakerEmbedding?[windows.Count];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var group in Enumerable.Range(0, windows.Count).Where(i => windows[i].Length >= MinSamples).GroupBy(i => windows[i].Length))
            {
                var indexes = group.ToList();
                var features = new List<float[]>(indexes.Count);
                int frames = 0;
                foreach (var i in indexes)
                    features.Add(Compute(windows[i], out frames));
                if (frames == 0)
                    continue;
                var raw = _engine.RunBatch(features, frames);
                for (int k = 0; k < indexes.Count; k++)
                    result[indexes[k]] = Finish(raw[k], group.Key);
            }
        }
        return result;
    }

    /// <summary>
    /// The features of <paramref name="samples16k"/> as the graph takes them: row-major <c>frames x 80</c> for the Kaldi front ends,
    /// channels-first <c>80 x frames</c> for TitaNet, the waveform itself for the hybrid. Exposed for parity tests.
    /// </summary>
    public float[] Features(ReadOnlySpan<float> samples16k)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Compute(samples16k, out _);
        }
    }

    /// <summary>The embedding of features the caller computed itself (benchmarks and parity tests); layout as <see cref="Features"/>.</summary>
    public SpeakerEmbedding EmbedFeatures(float[] features, int frames, int samples)
    {
        ArgumentNullException.ThrowIfNull(features);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Finish(_engine.Run(features, frames), samples);
        }
    }

    private float[] Compute(ReadOnlySpan<float> samples, out int frames)
    {
        if (_waveform)
        {
            frames = samples.Length;   // for the waveform graph "frames" is the number of samples
            return samples.ToArray();
        }
        if (_nemo is not null)
            return _nemo.Compute(samples, out frames);
        var feats = _fbank!.Compute(samples);
        frames = feats.Length / KaldiFbank.Bins;
        return feats;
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
