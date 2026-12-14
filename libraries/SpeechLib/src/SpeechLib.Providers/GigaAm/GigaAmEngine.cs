using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SpeechLib.Nemotron;

namespace SpeechLib.GigaAm;

/// <summary>The model side of the GigaAM recognizer behind a seam, so that buffering, timeline and text logic can be tested without a model.</summary>
internal interface IGigaAmChunkEngine : IDisposable
{
    /// <summary>Encoder frames per step (4, 8 or 16 = 160, 320 or 640 ms of future context).</summary>
    int ChunkFrames { get; }

    /// <summary>Mel frames per step (four per encoder frame).</summary>
    int MelFramesPerStep { get; }

    /// <summary>Language slot of the next steps (0 = auto).</summary>
    int LanguageSlot { get; set; }

    /// <summary>Back to the start of a stream: zero caches and decoder state.</summary>
    void Reset();

    /// <summary>
    /// Runs one step on <paramref name="melFrames"/> mel frames (rows of 64, at most <see cref="MelFramesPerStep"/>; fewer only for the
    /// last, padded step of a stream) and appends the tokens of its frames.
    /// </summary>
    int Step(ReadOnlySpan<float> mel, int melFrames, int stepIndex, List<NemotronToken> sink);
}

/// <summary>How the sessions of the engine are created.</summary>
/// <param name="ChunkFrames">Encoder frames per step; must be one of the manifest's <c>chunk_frames</c>.</param>
/// <param name="Head"><c>e2e</c> (formatted text) or <c>raw</c> (lower case, no punctuation); null = the manifest's default.</param>
/// <param name="CpuThreads">Intra-op threads of the encoder; null derives them from the core count.</param>
/// <param name="SmallGraphThreads">Intra-op threads of the decoder and the joint (default 1).</param>
/// <param name="BatchedJoint">One joint run for the rest of the chunk per prediction output (see <see cref="RnntGreedyDecoder.BatchedJoint"/>).</param>
internal sealed record GigaAmEngineOptions(
    int ChunkFrames,
    string? Head = null,
    int? CpuThreads = null,
    int SmallGraphThreads = 1,
    bool BatchedJoint = true);

/// <summary>
/// The GigaAM-Multilingual cache-aware streaming transducer on plain ONNX Runtime: one encoder step graph (mel front-end convolutions,
/// 25 zapformer layers with cached attention keys/values, convolution and mean state, language fusion and the joint's encoder
/// projection), and the greedy RNN-T search over the decoder and joint graphs.
/// </summary>
/// <remarks>
/// The step graph takes any of the manifest's chunk sizes (its mel axis is dynamic), and its cache tensors have static shapes read from
/// the manifest and checked against the graph. They ping-pong between two sets of pinned buffers bound as inputs and outputs, so a
/// step allocates nothing on the managed heap and copies none of the cache. The host keeps the only other state, the number of
/// valid cached frames, and passes it in.
/// </remarks>
internal sealed class GigaAmEngine : IGigaAmChunkEngine
{
    private readonly GigaAmModelConfig _config;
    private readonly GigaAmHeadConfig _head;
    private readonly InferenceSession _encoder;
    private readonly SessionOptions _encoderOptions;
    private readonly SessionOptions _smallOptions;
    private readonly InferenceSession _decoderSession;
    private readonly InferenceSession _jointSession;
    private readonly RunOptions _runOptions = new();
    private readonly GigaAmOnnxStepModel _stepModel;
    private readonly RnntGreedyDecoder _decoder;

    private readonly float[] _mel;
    private readonly long[] _melLength = new long[1];
    private readonly long[] _cacheValid = new long[1];
    private readonly float[] _language;
    private readonly float[] _encoderOutput;
    private readonly long[] _encodedLength = new long[1];
    private readonly float[][][] _cacheBuffers = new float[2][][];
    private readonly OrtValue[][] _cacheValues = new OrtValue[2][];
    private readonly OrtValue _melValue;
    private readonly OrtValue _melLengthValue;
    private readonly OrtValue _cacheValidValue;
    private readonly OrtValue _languageValue;
    private readonly OrtValue _encoderOutputValue;
    private readonly OrtValue _encodedLengthValue;
    private readonly string[] _inputNames;
    private readonly string[] _outputNames;
    private readonly OrtValue[] _inputs;
    private readonly OrtValue[] _outputs;
    private const int FirstCacheInput = 4;      // mel, mel_len, cache_valid, language_vector
    private const int FirstCacheOutput = 2;     // enc_<head>, encoded_len
    private int _current;                       // the cache set the next step reads
    private int _valid;

    public GigaAmEngine(string modelDirectory, GigaAmModelConfig config, GigaAmEngineOptions options)
    {
        _config = config;
        if (!config.ChunkFrames.Contains(options.ChunkFrames))
            throw new ArgumentOutOfRangeException(nameof(options), options.ChunkFrames, $"The model supports {string.Join(", ", config.ChunkFrames)} frames per step.");
        var headName = options.Head ?? config.DefaultHead;
        if (!config.Heads.TryGetValue(headName, out var head))
            throw new ArgumentException($"Unknown head \"{headName}\" (the model has {string.Join(", ", config.Heads.Keys)}).", nameof(options));
        _head = head;
        ChunkFrames = options.ChunkFrames;
        MelFramesPerStep = options.ChunkFrames * config.SubsamplingFactor;
        var threads = options.CpuThreads ?? DefaultThreads(Environment.ProcessorCount);
        if (threads <= 0 || options.SmallGraphThreads <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "CPU thread counts must be positive.");

        _encoderOptions = CreateOptions(threads);
        _smallOptions = CreateOptions(options.SmallGraphThreads);
        try
        {
            _encoder = new InferenceSession(Path.Combine(modelDirectory, config.EncoderFile), _encoderOptions);
            _decoderSession = new InferenceSession(Path.Combine(modelDirectory, head.DecoderFile), _smallOptions);
            _jointSession = new InferenceSession(Path.Combine(modelDirectory, head.JointFile), _smallOptions);
            CheckGraph();

            var hidden = head.PredHidden;
            _mel = new float[MelFramesPerStep * config.NumMels];
            _melValue = OrtValue.CreateTensorValueFromMemory(_mel, [1, MelFramesPerStep, config.NumMels]);
            _melLengthValue = OrtValue.CreateTensorValueFromMemory(_melLength, [1]);
            _cacheValidValue = OrtValue.CreateTensorValueFromMemory(_cacheValid, [1]);
            _language = new float[config.LanguageSlots];
            _language[0] = 1f;     // slot 0 = auto
            _languageValue = OrtValue.CreateTensorValueFromMemory(_language, [1, config.LanguageSlots]);
            _encoderOutput = new float[ChunkFrames * hidden];
            _encoderOutputValue = OrtValue.CreateTensorValueFromMemory(_encoderOutput, [1, ChunkFrames, hidden]);
            _encodedLengthValue = OrtValue.CreateTensorValueFromMemory(_encodedLength, [1]);
            for (var set = 0; set < 2; set++)
            {
                _cacheBuffers[set] = new float[config.Caches.Count][];
                _cacheValues[set] = new OrtValue[config.Caches.Count];
                for (var i = 0; i < config.Caches.Count; i++)
                {
                    _cacheBuffers[set][i] = new float[config.Caches[i].Length];
                    _cacheValues[set][i] = OrtValue.CreateTensorValueFromMemory(_cacheBuffers[set][i], config.Caches[i].Shape);
                }
            }

            _inputNames = new string[FirstCacheInput + config.Caches.Count];
            _inputs = new OrtValue[_inputNames.Length];
            _inputNames[0] = config.MelInput;
            _inputNames[1] = config.MelLengthInput;
            _inputNames[2] = config.CacheValidInput;
            _inputNames[3] = config.LanguageInput;
            _inputs[0] = _melValue;
            _inputs[1] = _melLengthValue;
            _inputs[2] = _cacheValidValue;
            _inputs[3] = _languageValue;
            _outputNames = new string[FirstCacheOutput + config.Caches.Count];
            _outputs = new OrtValue[_outputNames.Length];
            _outputNames[0] = head.EncoderOutput;
            _outputNames[1] = config.EncodedLengthOutput;
            _outputs[0] = _encoderOutputValue;
            _outputs[1] = _encodedLengthValue;
            for (var i = 0; i < config.Caches.Count; i++)
            {
                _inputNames[FirstCacheInput + i] = config.Caches[i].Name;
                _outputNames[FirstCacheOutput + i] = "next_" + config.Caches[i].Name;
            }

            _stepModel = new GigaAmOnnxStepModel(_decoderSession, _jointSession, head, _encoderOutput);
            _decoder = new RnntGreedyDecoder(_stepModel, head.BlankId, head.MaxSymbolsPerStep) { BatchedJoint = options.BatchedJoint };
            Reset();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int ChunkFrames { get; }
    public int MelFramesPerStep { get; }
    public string HeadName => _head.Name;

    public int LanguageSlot
    {
        get
        {
            for (var i = 0; i < _language.Length; i++)
                if (_language[i] != 0f)
                    return i;
            return 0;
        }
        set
        {
            if (value < 0 || value >= _language.Length)
                throw new ArgumentOutOfRangeException(nameof(value));
            Array.Clear(_language);
            _language[value] = 1f;
        }
    }

    /// <summary>Joint runs, prediction runs and the time inside them (diagnostics).</summary>
    public long JointCalls => _decoder.JointCalls;
    public long PredictionCalls => _decoder.PredictionCalls;
    public TimeSpan JointTime => _decoder.JointTime;
    public TimeSpan PredictionTime => _decoder.PredictionTime;
    public long NonFiniteJoints => _decoder.NonFiniteJoints;

    public bool BatchedJoint
    {
        get => _decoder.BatchedJoint;
        set => _decoder.BatchedJoint = value;
    }

    public void Reset()
    {
        foreach (var buffer in _cacheBuffers[0])
            Array.Clear(buffer);
        foreach (var buffer in _cacheBuffers[1])
            Array.Clear(buffer);
        _current = 0;
        _valid = 0;
        BindCaches();
        _decoder.Reset();
    }

    public int Step(ReadOnlySpan<float> mel, int melFrames, int stepIndex, List<NemotronToken> sink)
    {
        if (melFrames <= 0 || melFrames > MelFramesPerStep)
            throw new ArgumentOutOfRangeException(nameof(melFrames), melFrames, $"A step takes 1 to {MelFramesPerStep} mel frames.");
        var floats = melFrames * _config.NumMels;
        if (mel.Length < floats)
            throw new ArgumentException("Fewer mel values than frames.", nameof(mel));
        mel[..floats].CopyTo(_mel);
        if (floats < _mel.Length)
            Array.Clear(_mel, floats, _mel.Length - floats);
        _melLength[0] = melFrames;
        _cacheValid[0] = _valid;

        _encoder.Run(_runOptions, _inputNames, _inputs, _outputNames, _outputs);

        _current = 1 - _current;
        BindCaches();
        var encoded = (int)Math.Min(ChunkFrames, _encodedLength[0]);
        _valid = Math.Min(_valid + encoded, _config.LeftContextFrames);
        return _decoder.DecodeChunk(encoded, stepIndex, ChunkFrames, sink);
    }

    public void Dispose()
    {
        _stepModel?.Dispose();
        _melValue?.Dispose();
        _melLengthValue?.Dispose();
        _cacheValidValue?.Dispose();
        _languageValue?.Dispose();
        _encoderOutputValue?.Dispose();
        _encodedLengthValue?.Dispose();
        foreach (var set in _cacheValues)
            if (set is not null)
                foreach (var value in set)
                    value?.Dispose();
        _encoder?.Dispose();
        _decoderSession?.Dispose();
        _jointSession?.Dispose();
        _runOptions.Dispose();
        _encoderOptions.Dispose();
        _smallOptions.Dispose();
    }

    // The step reads the current set and writes the other one.
    private void BindCaches()
    {
        var read = _cacheValues[_current];
        var write = _cacheValues[1 - _current];
        for (var i = 0; i < read.Length; i++)
        {
            _inputs[FirstCacheInput + i] = read[i];
            _outputs[FirstCacheOutput + i] = write[i];
        }
    }

    private void CheckGraph()
    {
        var inputs = _encoder.InputMetadata;
        var outputs = _encoder.OutputMetadata;
        foreach (var name in new[] { _config.MelInput, _config.MelLengthInput, _config.CacheValidInput, _config.LanguageInput })
            if (!inputs.ContainsKey(name))
                throw new InvalidDataException($"The encoder graph has no input \"{name}\" (found: {string.Join(", ", inputs.Keys)}).");
        foreach (var name in new[] { _head.EncoderOutput, _config.EncodedLengthOutput })
            if (!outputs.ContainsKey(name))
                throw new InvalidDataException($"The encoder graph has no output \"{name}\" (found: {string.Join(", ", outputs.Keys)}).");
        foreach (var cache in _config.Caches)
        {
            if (!inputs.TryGetValue(cache.Name, out var input) || !outputs.TryGetValue("next_" + cache.Name, out _))
                throw new InvalidDataException($"The encoder graph lacks the cache tensor \"{cache.Name}\" or its \"next_\" output.");
            if (input.ElementDataType != TensorElementType.Float)
                throw new NotSupportedException($"Cache tensor \"{cache.Name}\" is {input.ElementDataType}; only float32 caches are supported.");
            var dims = input.Dimensions;
            if (dims.Length != cache.Shape.Length)
                throw new InvalidDataException($"Cache input \"{cache.Name}\" has rank {dims.Length}, the manifest says {cache.Shape.Length}.");
            for (var i = 0; i < dims.Length; i++)
                if (dims[i] > 0 && dims[i] != cache.Shape[i])
                    throw new InvalidDataException($"Cache input \"{cache.Name}\" is [{string.Join(", ", dims)}], the manifest says [{string.Join(", ", cache.Shape)}].");
        }
        if (inputs[_config.MelInput].ElementDataType != TensorElementType.Float)
            throw new NotSupportedException($"The encoder takes {inputs[_config.MelInput].ElementDataType} mel features; only float32 is supported.");
    }

    private static SessionOptions CreateOptions(int threads)
    {
        var options = new SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        };
        OrtCpuTuning.DisableThreadSpinning(options);
        return options;
    }

    /// <summary>Intra-op threads of the encoder (the heuristic of the Nemotron recognizer: half the logical cores on hybrid parts, headroom for the host threads on large ones).</summary>
    internal static int DefaultThreads(int logicalCores) => NemotronRnntEngine.ComputeOptimalIntraThreads(logicalCores);
}
