using System.Text;
using SpeechLib.ModelFormats;
using SpeechLib.Nemotron;

namespace SpeechLib.GigaAm;

/// <summary>Options of <see cref="GigaAmRecognizer"/>.</summary>
public sealed record GigaAmOptions
{
    /// <summary>
    /// Future audio the encoder waits for before it commits a step, in milliseconds: 160, 320 or 640 (more context, better text,
    /// later text). The model's own default when null; a value between the supported ones rounds up. This is the only quality/latency
    /// knob of the recognizer, the same notion as the right context of the Parakeet recognizer.
    /// </summary>
    public int? FutureContextMs { get; init; }

    /// <summary><c>e2e</c> (punctuation, case and digits, the default of the model) or <c>raw</c> (lower case words, no punctuation); null = the model's default.</summary>
    public string? Head { get; init; }

    /// <summary>Intra-op threads of the encoder; null uses the heuristic shared with the Nemotron recognizer.</summary>
    public int? CpuThreads { get; init; }

    /// <summary>One joint run for the rest of a step per prediction output (default) or one per frame; same text.</summary>
    public bool BatchedJoint { get; init; } = true;

    /// <summary>
    /// Seconds of silence appended to the audio before the padded last step on <see cref="GigaAmRecognizer.Flush"/>, so that the last
    /// word of a stream that ends right after it still gets its future context. 0 = flush only what was fed.
    /// </summary>
    public double FlushPaddingSeconds { get; init; }
}

/// <summary>
/// Streaming recognizer for <c>ai-sage/GigaAM-Multilingual-v2</c> (21 languages, MIT) on plain ONNX Runtime, CPU: the encoder
/// runs once per chunk with cached attention keys and values (no window is ever re-encoded), a greedy RNN-T search turns the frames
/// into formatted text. The text of every step is final (a transducer does not revise), so <see cref="PartialText"/> is null.
/// </summary>
/// <remarks>
/// <para><b>Chunk.</b> <see cref="FutureContextMs"/> of 160, 320 or 640 ms is the step: <see cref="ChunkSamples"/> samples of audio per
/// encoder run (a step also needs the 10 ms window overlap of its last mel frame, so it runs when that much has arrived).
/// A token can be emitted for a frame inside a chunk once the whole chunk is there, so the first text of an utterance appears
/// between one and two chunks after the speech.</para>
/// <para><b>Language.</b> <c>auto</c> by default (the model detects it from the audio; short clips are the weak spot, see the model
/// card); <see cref="TrySetLanguage"/> forces one of the 21 supported languages and may be called at any time. Unsupported
/// languages are refused and leave the setting alone.</para>
/// <para><b>Faults.</b> An exception inside <see cref="ProcessAudio"/> or <see cref="Flush"/> leaves the stream undefined: the recognizer
/// is <see cref="IsFaulted"/> and every call throws until <see cref="ResetStreamingState"/>.</para>
/// </remarks>
public sealed class GigaAmRecognizer : IStreamingSpeechRecognizer, ILanguageConfigurable
{
    private readonly IGigaAmChunkEngine _engine;
    private readonly GigaAmModelConfig _config;
    private readonly GigaAmVocabulary _vocabulary;
    private readonly GigaAmStreamingMel _mel;
    private readonly float[] _stepMel;
    private readonly List<NemotronToken> _tokens = [];
    private readonly double _flushPaddingSeconds;
    private bool _disposed;
    private int _step;
    private string _language = "auto";
    private int _lastTokenCount;
    private int _firstTokenOfCall;

    /// <summary>Loads a model folder (<c>config.json</c> with <c>model_type "gigaam-multilingual-streaming"</c>).</summary>
    /// <param name="modelPath">The model folder.</param>
    /// <param name="executionProvider">Always CPU; every value (a stale <c>cuda</c>/<c>dml</c>, <c>webgpu</c>) runs on the CPU.</param>
    /// <param name="language">BCP-47 code, Nemotron numeric id or <c>auto</c>/null; an unsupported value means auto.</param>
    /// <param name="options">Chunk, head and threads.</param>
    public GigaAmRecognizer(string modelPath, string executionProvider = "cpu", string? language = null, GigaAmOptions? options = null)
        : this(modelPath, GigaAmModelConfig.Load(modelPath), language, options ?? new GigaAmOptions())
    {
        _ = executionProvider;   // CPU only: see the class remarks of RecognizerFactory
    }

    private GigaAmRecognizer(string modelPath, GigaAmModelConfig config, string? language, GigaAmOptions options)
        : this(
            CreateEngine(modelPath, config, options),
            config,
            GigaAmVocabulary.Load(Path.Combine(modelPath, config.Heads[options.Head ?? config.DefaultHead].VocabFile), config.Heads[options.Head ?? config.DefaultHead].BlankId),
            language,
            options)
    {
    }

    internal GigaAmRecognizer(IGigaAmChunkEngine engine, GigaAmModelConfig config, GigaAmVocabulary vocabulary, string? language, GigaAmOptions options)
    {
        _engine = engine;
        _config = config;
        _vocabulary = vocabulary;
        _flushPaddingSeconds = Math.Max(0, options.FlushPaddingSeconds);
        _mel = new GigaAmStreamingMel(config.SampleRate, config.NumMels, config.NFft, config.WinLength, config.HopLength);
        _stepMel = new float[engine.MelFramesPerStep * config.NumMels];
        if (language is not null)
            TrySetLanguage(language);
    }

    /// <summary>Whether <paramref name="modelDir"/> is a GigaAM-Multilingual ONNX export.</summary>
    public static bool IsGigaAmModel(string? modelDir) => GigaAmModelDetector.IsGigaAmModel(modelDir);

    public int SampleRate => _config.SampleRate;

    /// <summary>Samples per encoder step: 2560, 5120 or 10240 for 160, 320 and 640 ms.</summary>
    public int ChunkSamples => _config.SamplesPerChunk(_engine.ChunkFrames);

    /// <summary>Future context of a step in milliseconds (160, 320 or 640).</summary>
    public int FutureContextMs => _engine.ChunkFrames * _config.FrameMs;

    /// <summary>Encoder frames (40 ms each) per step.</summary>
    public int ChunkFrames => _engine.ChunkFrames;

    /// <summary>The language in force: <c>auto</c> or an ISO 639-1 code of the model's 21 languages.</summary>
    public string Language => _language;

    /// <summary>The ISO 639-1 codes the model was trained on.</summary>
    public IReadOnlyList<string> SupportedLanguages => _config.Languages;

    /// <summary>Which head produces the text: <c>e2e</c> or <c>raw</c>.</summary>
    public string Head => (_engine as GigaAmEngine)?.HeadName ?? _config.DefaultHead;

    /// <summary>True after a failure inside <see cref="ProcessAudio"/> or <see cref="Flush"/>; <see cref="ResetStreamingState"/> recovers.</summary>
    public bool IsFaulted { get; private set; }

    /// <summary>The model's partial text is final: nothing revisable.</summary>
    public string? PartialText => null;

    public int LastTokenCount => _lastTokenCount;

    /// <summary>NaN or infinite input samples replaced by silence since construction.</summary>
    public long NonFiniteSamples => _mel.NonFiniteSamples;

    /// <summary>Every token of the stream since the last reset with its place on the 40 ms frame grid (tests and word times).</summary>
    internal IReadOnlyList<NemotronToken> Tokens => _tokens;

    /// <summary>The tokens emitted by the most recent <see cref="ProcessAudio"/> or <see cref="Flush"/> call.</summary>
    internal IReadOnlyList<NemotronToken> LastTokens => _tokens.GetRange(_firstTokenOfCall, _tokens.Count - _firstTokenOfCall);

    internal GigaAmEngine? Engine => _engine as GigaAmEngine;

    public string? ProcessAudio(float[] chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ThrowIfUnusable();
        _firstTokenOfCall = _tokens.Count;
        _lastTokenCount = 0;
        try
        {
            _mel.Push(chunk);
            return RunReadySteps(final: false);
        }
        catch
        {
            IsFaulted = true;
            throw;
        }
    }

    public string? Flush()
    {
        ThrowIfUnusable();
        _firstTokenOfCall = _tokens.Count;
        _lastTokenCount = 0;
        try
        {
            if (_flushPaddingSeconds > 0)
                _mel.Push(new float[(int)(_flushPaddingSeconds * _config.SampleRate)]);
            return RunReadySteps(final: true);
        }
        catch
        {
            IsFaulted = true;
            throw;
        }
    }

    public void ResetStreamingState()
    {
        ThrowIfDisposed();
        _mel.Reset();
        _engine.Reset();
        _tokens.Clear();
        _firstTokenOfCall = 0;
        _lastTokenCount = 0;
        _step = 0;
        IsFaulted = false;
    }

    /// <summary>
    /// One step on silence, long enough to complete a whole step (the window overlap of the last mel frame included), then a reset: the first
    /// run of the encoder allocates its arenas and picks its kernels, which would otherwise stall the start of the user's speech.
    /// </summary>
    public void WarmUp()
    {
        ThrowIfDisposed();
        ProcessAudio(new float[ChunkSamples + _config.WinLength]);
        ResetStreamingState();
    }

    /// <summary>
    /// Sets the language of the next steps: <c>auto</c>, an ISO 639-1 or BCP-47 code of a supported language (<c>ru</c>, <c>de-DE</c>,
    /// <c>kz</c> for Kazakh), or a Nemotron numeric language id as <see cref="LanguageMapper"/> gives them. False (and no change) for a
    /// language the model was not trained on.
    /// </summary>
    public bool TrySetLanguage(string language)
    {
        ThrowIfDisposed();
        var slot = GigaAmLanguages.TrySlot(_config, language, out var code);
        if (slot is null)
            return false;
        _engine.LanguageSlot = slot.Value;
        _language = code;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _engine.Dispose();
    }

    // Runs every complete step (and, on a flush, the padded remainder); null when no step ran, "" when steps ran without text.
    private string? RunReadySteps(bool final)
    {
        var stepFrames = _engine.MelFramesPerStep;
        StringBuilder? text = null;
        var before = _tokens.Count;
        var ran = 0;
        while (_mel.FramesReady >= stepFrames)
        {
            _mel.Take(stepFrames, _stepMel);
            RunStep(stepFrames, ref text);
            ran++;
        }
        if (final && _mel.FramesReady > 0)
        {
            var rest = _mel.FramesReady;
            _mel.Take(rest, _stepMel);
            RunStep(rest, ref text);
            ran++;
        }
        _lastTokenCount = _tokens.Count - before;
        return ran == 0 ? null : text?.ToString() ?? "";
    }

    private void RunStep(int melFrames, ref StringBuilder? text)
    {
        var first = _tokens.Count;
        _engine.Step(_stepMel, melFrames, _step, _tokens);
        _step++;
        for (var i = first; i < _tokens.Count; i++)
        {
            var piece = _vocabulary.Piece(_tokens[i].Id);
            if (piece.Length > 0)
                (text ??= new StringBuilder()).Append(piece);
        }
    }

    private static IGigaAmChunkEngine CreateEngine(string modelPath, GigaAmModelConfig config, GigaAmOptions options)
    {
        var chunk = config.ChunkFramesFor(options.FutureContextMs ?? config.DefaultFutureContextMs);
        return new GigaAmEngine(modelPath, config, new GigaAmEngineOptions(chunk, options.Head, options.CpuThreads, BatchedJoint: options.BatchedJoint));
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void ThrowIfUnusable()
    {
        ThrowIfDisposed();
        if (IsFaulted)
            throw new InvalidOperationException("The recognizer faulted during an earlier call; call ResetStreamingState() to start a new stream.");
    }
}
