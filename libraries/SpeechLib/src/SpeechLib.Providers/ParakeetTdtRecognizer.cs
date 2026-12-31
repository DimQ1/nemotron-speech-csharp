using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SpeechLib.GigaAm;
using SpeechLib.Models;

namespace SpeechLib.ParakeetTdt;

/// <summary>
/// Parakeet TDT 0.6B v3 ASR recognizer on plain ONNX Runtime.
///
/// Executes the onnx-asr exported artifacts (inside a quantization folder
/// fp32/ | int8/ | int4/):
///   - nemo128.onnx                  (log-mel preprocessor: waveform -> [1,128,T])
///   - encoder-model.onnx            (FastConformer encoder)
///   - decoder_joint-model.onnx      (TDT decoder + joint: token + duration)
///   - vocab.txt + config.json
///
/// The TDT greedy decode loop is ported from onnx-asr's
/// <c>NemoConformerTdt</c> / <c>_AsrWithTransducerDecoding</c>.
///
/// <para><b>Streaming.</b> The encoder uses full ("regular") attention, so NeMo's
/// cache-aware streaming is not available for this export. Instead every step
/// encodes one window <c>[left context | uncommitted audio]</c> and splits its
/// frames in two:</para>
/// <list type="bullet">
///   <item>frames that already have <c>rightContext</c> of audio after them are
///   <b>committed</b>: decoded with the persistent TDT decoder state and released
///   as final text;</item>
///   <item>the trailing <c>rightContext</c> is <b>previewed</b>: decoded from a copy
///   of the decoder state and exposed as revisable partial text
///   (<see cref="PartialText"/> / <see cref="StreamingResult.Partial"/>), then
///   discarded.</item>
/// </list>
/// <para>A step runs every <c>chunk</c> of new audio, so words show up within about
/// one chunk of being spoken and are committed one right-context later. The decoder
/// state (and the TDT duration overshoot) is carried across steps, so committed text
/// is contiguous. Trailing silence closes the utterance without waiting for the next
/// word: once the last committed token is older than <c>stopHistoryEou</c> and the
/// preview holds no speech, the held text is finalized.</para>
/// <para><b>Word timings.</b> The decoder's per-token frame positions leave the recognizer as
/// <see cref="StreamingResult.FinalWords"/> / <see cref="StreamingResult.PartialWords"/> and
/// <see cref="TranscribeWords"/> (<see cref="ITimedUtteranceRecognizer"/>): every token carries the
/// absolute sample of the 80 ms encoder frame that emitted it (window start + frame × 1280, so
/// chunking, left/right/onset context, trimmed audio and skipped silence do not shift it) up to the
/// end of its TDT duration; words group tokens at '▁' markers. The raw positions are early by up to
/// ~300 ms for the first word after a pause and late by up to ~300 ms for a sentence-final word, so
/// they are snapped to the speech energy by <see cref="TokenTimingRefiner"/> (<c>refineTimings</c>).</para>
/// </summary>
public sealed class ParakeetTdtRecognizer : IStreamingSpeechRecognizer, ITimedUtteranceRecognizer, ILanguageConfigurable
{
    private static readonly Regex DecodeSpacePattern = new(@"\A\s|\s\B|(\s)\b", RegexOptions.Compiled);

    /// <summary>Audio samples per encoder frame (160 samples/mel frame × 8 subsampling).</summary>
    private const int DefaultSamplesPerFrame = 1280;

    /// <summary>Encoder output width.</summary>
    private const int EncoderDim = 1024;

    /// <summary>Flattened size of each TDT decoder LSTM state ([2, 1, 640]).</summary>
    private const int StateSize = 2 * 640;

    /// <summary>Shortest window worth sending through the encoder for a preview.</summary>
    private const int MinPreviewSamples = 6 * DefaultSamplesPerFrame; // 0.48 s

    /// <summary>
    /// Ceiling on the silence threshold (≈ −54 dBFS peak). The effective threshold is the
    /// smaller of this and 1 % of the loudest peak seen in the session, so a very quiet
    /// recording (Common Voice has clips peaking at −55 dBFS) is never gated as silence.
    /// </summary>
    private const float SilencePeakCeiling = 0.002f;
    private const float SilencePeakRatio = 0.01f;
    private float _maxPeak;
    private readonly ParakeetRoomToneGate _roomTone = new();  // block levels of the stream: room tone is not worth an encoder pass

    /// <summary>
    /// Shortest encoder window from which tokens are committed. The first seconds of a
    /// session have no left context; the encoder normalises features over the window, so
    /// committing from a very short window mis-hears the first word (the preview still
    /// shows it immediately, revisable). A model that does not normalise asks for less
    /// (config.json, streaming_defaults.commit_warmup_seconds).
    /// </summary>
    private const int DefaultCommitWarmupSamples = 48 * DefaultSamplesPerFrame; // 3.84 s

    /// <summary>Default step: text shows within a third of a second of being spoken.</summary>
    public const double DefaultChunkSeconds = 0.32;

    /// <summary>Default right context for words inside an utterance.</summary>
    public const double DefaultRightContextSeconds = 1.0;

    /// <summary>Default audio prepended to every encoder window.</summary>
    public const double DefaultLeftContextSeconds = 5.0;

    /// <summary>Default right context before token-free audio is left behind.</summary>
    public const double DefaultSilenceContextSeconds = 2.0;

    /// <summary>Default right context for the first word of an utterance.</summary>
    public const double DefaultOnsetContextSeconds = 2.0;

    private readonly InferenceSession _preprocessor;   // nemo128.onnx
    private readonly InferenceSession _encoder;        // encoder-model.onnx
    private readonly InferenceSession _decoderJoint;   // decoder_joint-model.onnx

    private readonly Dictionary<int, string> _vocab = new();
    private readonly HashSet<int> _wordStartIds = new();

    /// <summary>
    /// The token "▁" of a vocabulary whose pieces do not carry the word mark themselves (GigaAM), else −1 (Parakeet: "▁the"). It is no text:
    /// it makes the next piece a word start, which is reported as <c>id + _vocabSize</c> (see <see cref="AsWordStart"/>).
    /// </summary>
    private readonly int _spaceToken = -1;
    private readonly int _vocabSize;
    private readonly int _blankIdx;
    private readonly int _maxTokensPerStep;

    // ── Streaming buffer ────────────────────────────────────────────────
    private readonly List<float> _audio = new();
    private long _trimmedSamples;   // samples dropped from the head of _audio (absolute offset of _audio[0])
    private int _committedSamples;  // committed boundary, relative to _audio[0] (frame-aligned)
    private int _examinedSamples;   // relative end of the frames decoded with full right context in the last step
    private int _steppedSamples;    // _audio.Count when the last step ran
    private readonly int _melDim;          // feature channels the preprocessor produces / the encoder takes
    private readonly int _encoderDim;      // encoder output channels
    private readonly bool _batchedJoint;   // the joint takes more than one frame per run
    private readonly int _frameSamples;    // audio samples per encoder output frame (decoder time step)
    private readonly int _alignSamples;    // grid (absolute samples) encoder windows start on; a multiple of _frameSamples
    private readonly int _chunkSamples;
    private readonly int _leftSamples;
    private readonly int _rightSamples;
    private readonly int _onsetSamples;
    private readonly int _commitWarmupSamples;
    private readonly int _silenceSamples;
    private readonly int _stopEouSamples;
    private readonly bool _previewEnabled;
    private readonly ParakeetEncoderCache? _encoderCache;   // activations of the left context (null: the graph re-encodes every window)
    private readonly bool _freshContextAfterPause;          // the encoder forgets what was said before a pause (config.json, fresh_context_after_pause)
    private readonly LanguageInput? _languageInput;         // the language the encoder is told (null: the graph has no such input)
    private readonly LogMelStream? _logMel;                 // features of the window, frame by frame (null: computed anew for every window)
    private readonly bool _remembersLanguage;               // the graph asks what the step before was (the hybrid's input heard_russian)
    private float _heardRussian;                            // 1 = Russian, -1 = another language, 0 = nothing yet
    private long? _forgetFrom;              // absolute sample in the pause behind which the encoder starts anew once somebody speaks up again
    private float _levelBeforePause;        // how loud the speech before that pause was
    private const string HeardRussianInput = "heard_russian";
    private const int SpeechLeadSamples = 8000;   // audio in front of the first loud 0.1 s of a sentence: a soft beginning
    private long _contextStart;             // absolute sample before which the encoder does not look: the last pause of a model that forgets
    private double _melSeconds, _encoderSeconds;   // parts of the last step (trace)
    private double _lastStepSeconds;    // compute time of the last encoder step (adaptive step rate)

    // ── Decoder state ───────────────────────────────────────────────────
    private DecoderState _state;                          // committed decoder state
    private DecoderState? _carriedState;                  // state before the last pause reset (onset fallback)
    private readonly List<int> _previewIds = new();       // revisable tokens for the uncommitted tail
    private List<int> _eouSplits = new();                 // committed-token indices that start a new utterance
    private int _lastTokenCount;
    private bool _disposed;

    // ── Delta output (IStreamingSpeechRecognizer) ──────────────────────
    // Committed tokens waiting for the word they belong to to finish (streaming output
    // must not commit half a word at a step boundary).
    private readonly List<int> _heldIds = new();
    private bool _emittedAnyText;

    // ── Utterance output (IUtteranceStreamingRecognizer) ───────────────
    private readonly StringBuilder _partial = new();      // committed, not yet finalized text since the last EoU
    private readonly StringBuilder _pendingFinal = new(); // utterances finalized during the current step

    // Token alignment (ITimedUtteranceRecognizer): positions in absolute samples of the stream.
    private List<TimedWordBuilder.RawToken> _stepTokens = new();     // committed tokens of the last step (parallel to its ids)
    private List<TimedWordBuilder.RawToken> _previewTokens = new();  // revisable tail (parallel to _previewIds)
    private DecoderState? _previewState;    // the decoder after the revisable tail
    private readonly List<TimedWordBuilder.RawToken> _partialTokens = new();      // parallel to _partial
    private readonly List<TimedWordBuilder.RawToken> _pendingFinalTokens = new(); // parallel to _pendingFinal
    private long _lastTokenStartSample = long.MinValue;  // start of the last committed token (energy refinement context)
    private readonly bool _refineTimings;
    private readonly int _tokenDelaySamples;                // how long after its sound the model emits a token (config.json, token_delay_seconds)

    /// <inheritdoc />
    public int SampleRate => 16000;

    /// <inheritdoc />
    public int ChunkSamples => 1600; // 100 ms at 16 kHz; callers may feed any batch size

    /// <inheritdoc />
    public double StopHistoryEouSeconds { get; }

    /// <inheritdoc />
    public int LastTokenCount => _lastTokenCount;

    /// <summary>Step / commit granularity in seconds (rounded to whole encoder frames).</summary>
    public double ChunkSeconds => _chunkSamples / 16000.0;

    /// <summary>Audio kept after a frame before it is committed, in seconds (rounded to whole frames).</summary>
    public double RightContextSeconds => _rightSamples / 16000.0;

    /// <summary>Audio prepended to each encoder window, in seconds (rounded to whole frames).</summary>
    public double LeftContextSeconds => _leftSamples / 16000.0;

    /// <summary>Future audio a token-free (silent) stretch needs before it is left behind, in seconds.</summary>
    public double SilenceContextSeconds => _silenceSamples / 16000.0;

    /// <summary>Future audio the first word of an utterance needs before it is committed, in seconds.</summary>
    public double OnsetContextSeconds => _onsetSamples / 16000.0;

    /// <summary>Audio a fresh session must accumulate before anything is committed (preview is not delayed), in seconds.</summary>
    public double CommitWarmupSeconds => _commitWarmupSamples / 16000.0;

    /// <summary>True when the uncommitted tail is decoded into revisable partial text on every step.</summary>
    public bool PreviewEnabled => _previewEnabled;

    /// <summary>Streaming steps that ran the encoder since the model was loaded (diagnostics: what the silence gate did not skip).</summary>
    public long EncoderRuns => Interlocked.Read(ref _encoderRuns);

    /// <summary>Streaming steps the silence gate skipped without running the encoder since the model was loaded.</summary>
    public long SilenceSkips => Interlocked.Read(ref _silenceSkips);

    /// <summary>Of <see cref="SilenceSkips"/>, the steps skipped by <see cref="ParakeetRoomToneGate"/> (the peak rule did not call them silent).</summary>
    public long RoomToneSkips => Interlocked.Read(ref _roomToneSkips);

    /// <summary>Seconds of audio the streaming encoder windows covered since the model was loaded (the encoder's work).</summary>
    public double EncodedSeconds => Interlocked.Read(ref _encodedSamples) / 16000.0;

    private long _encoderRuns;
    private long _silenceSkips;
    private long _roomToneSkips;
    private long _encodedSamples;

    /// <summary>
    /// Loads a quantization folder (fp32 / int8 / int4) of the exported model.
    /// The folder must contain encoder-model.onnx, decoder_joint-model.onnx,
    /// nemo128.onnx, vocab.txt and config.json (standard onnx-asr names, no
    /// quantization suffix — the folder itself selects the precision).
    /// </summary>
    /// <param name="modelDir">Path to the quantization folder (e.g. .../int8).</param>
    /// <param name="chunkSeconds">New audio that triggers a step; also the commit granularity. Null = what the model folder asks for, else <see cref="DefaultChunkSeconds"/>.</param>
    /// <param name="leftContextSeconds">Audio context prepended to each encoder window.</param>
    /// <param name="rightContextSeconds">Future audio a frame must have before it is committed.
    /// Larger = better accuracy at step boundaries, higher commit latency.</param>
    /// <param name="stopHistoryEouSeconds">Silence (seconds of consecutive blank frames)
    /// that closes an utterance for blank-based endpointing.</param>
    /// <param name="executionProvider">Requested provider: "cpu", "cuda" or "dml".
    /// Falls back to CPU when the requested provider is unavailable.</param>
    /// <param name="previewPartials">Decode the uncommitted tail into revisable partial
    /// text on every step (costs one extra decoder pass, the encoder pass is shared).</param>
    /// <param name="silenceContextSeconds">Future audio a stretch that produced no token
    /// needs before the committed boundary moves past it. Sentence onsets after a pause
    /// need more right context than words inside a sentence (see <see cref="Step"/>).</param>
    /// <param name="onsetContextSeconds">Future audio the first word of an utterance needs
    /// before it is committed; later words use <paramref name="rightContextSeconds"/>. Null = what the model folder asks for,
    /// else <see cref="DefaultOnsetContextSeconds"/>.</param>
    /// <param name="refineTimings">Snap the decoder's token / word times to the speech energy
    /// of the audio (<see cref="TokenTimingRefiner"/>); false = raw encoder-frame positions.</param>
    public ParakeetTdtRecognizer(
        string modelDir,
        double? chunkSeconds = null,
        double leftContextSeconds = DefaultLeftContextSeconds,
        double? rightContextSeconds = null,
        double stopHistoryEouSeconds = 0.8,
        string executionProvider = "cpu",
        bool previewPartials = true,
        double silenceContextSeconds = DefaultSilenceContextSeconds,
        double? onsetContextSeconds = null,
        bool refineTimings = true)
    {
        _refineTimings = refineTimings;
        var dir = Path.GetFullPath(modelDir);
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException($"Model directory not found: {dir}");

        var configPath = Path.Combine(dir, "config.json");
        if (IsCpuOnly(configPath) && !executionProvider.Equals("cpu", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  Warning: this model runs on the CPU only, not on '{executionProvider}': {dir}");
            executionProvider = "cpu";
        }

        var options = CreateSessionOptions(executionProvider);
        int cachedLeftFrames = LoadConfigInt(configPath, "cached_left_frames", 0);
        if (cachedLeftFrames > 0)
        {
            // The window of such an encoder grows from step to step, so a memory plan per window length is never used again, and with the
            // arena it is expensive: 757 instead of 352 MB for Parakeet Ultra INT4. The arena alone costs 10 to 30 MB and saves 5 to 11 %
            // of the time (no page faults for the large buffers of every step). The small graphs also see a new length all the time.
            options.EnableMemoryPattern = false;
        }

        _preprocessor = new InferenceSession(Path.Combine(dir, "nemo128.onnx"), options);
        if (cachedLeftFrames > 0)
            options.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;   // a warning per optional cache input otherwise
        _encoder = new InferenceSession(Path.Combine(dir, "encoder-model.onnx"), options);
        options.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING;
        options.IntraOpNumThreads = Math.Min(options.IntraOpNumThreads, DecoderThreads);
        _decoderJoint = new InferenceSession(Path.Combine(dir, "decoder_joint-model.onnx"), options);

        LoadVocab(Path.Combine(dir, "vocab.txt"));
        _vocabSize = _vocab.Count;
        _blankIdx = _vocab.First(kv => kv.Value == "<blk>").Key;
        if (_wordStartIds.Count == 1 && _vocab[_wordStartIds.First()] == " ")
        {
            _spaceToken = _wordStartIds.First();
            _wordStartIds.Clear();
            for (int id = 0; id < _vocabSize; id++)
            {
                if (id == _spaceToken || id == _blankIdx || !_vocab.TryGetValue(id, out var piece) || piece.Length == 0)
                    continue;
                _vocab[id + _vocabSize] = " " + piece;
                _wordStartIds.Add(id + _vocabSize);
            }
        }

        _maxTokensPerStep = LoadMaxTokensPerStep(configPath);

        // Encoder geometry. Parakeet: 128 mel in, 1024 wide, one frame per 1280 samples. Other trunks (hybrids built with
        // tools/converters/Alloy) say so: the preprocessor's and the encoder's output widths are read from the graphs, the frame
        // length and the grid windows must start on come from config.json (encoder_frame_samples, window_align_samples).
        _melDim = ReadDim(_preprocessor.OutputMetadata[_preprocessor.OutputNames[0]], 128);
        // A joint with a free time axis takes several frames in one run (the decoder-joint of a hybrid takes one).
        _batchedJoint = _decoderJoint.InputMetadata.TryGetValue("encoder_outputs", out var joint) && joint.Dimensions is [_, _, < 0];
        _encoderDim = ReadDim(_encoder.OutputMetadata[_encoder.OutputNames[0]], EncoderDim);
        _frameSamples = LoadConfigInt(configPath, "encoder_frame_samples", DefaultSamplesPerFrame);
        _alignSamples = LoadConfigInt(configPath, "window_align_samples", _frameSamples);
        if (_frameSamples <= 0 || _alignSamples < _frameSamples || _alignSamples % _frameSamples != 0)
            throw new InvalidDataException(
                $"config.json: window_align_samples ({_alignSamples}) must be a positive multiple of encoder_frame_samples ({_frameSamples}).");

        // Window boundaries are cut on whole encoder frames so committed frames line up
        // exactly from one step to the next (5 s = 62.5 frames would drift half a frame).
        _chunkSamples = ToFrameSamples(chunkSeconds ?? LoadConfigDouble(configPath, "streaming_defaults", "chunk_seconds") ?? DefaultChunkSeconds, minFrames: 1);
        _leftSamples = ToFrameSamples(leftContextSeconds, minFrames: 0);
        // null = what the model folder asks for in config.json ("streaming_defaults.right_context_seconds": the alloy models run best with 0.64 s), else 1.0 s.
        _rightSamples = ToFrameSamples(rightContextSeconds ?? LoadConfigDouble(configPath, "streaming_defaults", "right_context_seconds") ?? DefaultRightContextSeconds, minFrames: 0);
        _silenceSamples = Math.Max(_rightSamples, ToFrameSamples(silenceContextSeconds, minFrames: 0));
        _onsetSamples = Math.Max(_rightSamples, ToFrameSamples(onsetContextSeconds ?? LoadConfigDouble(configPath, "streaming_defaults", "onset_context_seconds") ?? DefaultOnsetContextSeconds, minFrames: 0));
        _commitWarmupSamples = LoadConfigDouble(configPath, "streaming_defaults", "commit_warmup_seconds") is { } warmup ? ToFrameSamples(warmup, minFrames: 0) : DefaultCommitWarmupSamples;
        _stopEouSamples = (int)(16000 * stopHistoryEouSeconds);
        _previewEnabled = previewPartials;
        StopHistoryEouSeconds = stopHistoryEouSeconds;
        _state = new DecoderState(_blankIdx);
        // A window that is encoded from nothing gets _leftSamples of context; a stream whose activations are kept looks further back.
        int coldFrames = _leftSamples / _alignSamples;
        _encoderCache = ParakeetEncoderCache.For(_encoder, coldFrames == 0 ? 0 : Math.Max(coldFrames, cachedLeftFrames));
        // Features that are not normalised go only to an encoder of the same export: it is the one that normalises them itself.
        if (_encoderCache is not null && _preprocessor.OutputMetadata.ContainsKey(LogMelOutput))
            _logMel = new LogMelStream(_melDim, RunLogMel);
        _languageInput = LanguageInput.For(_encoder, configPath);
        _remembersLanguage = _encoder.OverridableInitializerMetadata.ContainsKey(HeardRussianInput);
        _freshContextAfterPause = LoadConfigInt(configPath, "fresh_context_after_pause", 0) > 0;
        _tokenDelaySamples = (int)(Math.Clamp(LoadConfigDouble(configPath, "word_timing", "token_delay_seconds") ?? 0, 0, 1) * SampleRate);
    }

    /// <summary>The language the model is told to expect: <c>auto</c>, an ISO 639-1 code or several ("ru,en"); null when the model has no such input.</summary>
    public string? Language => _languageInput?.Code;

    /// <summary>
    /// Tells a model with a language input (GigaAM-Multilingual, the Alloy hybrid) which language to expect: <c>auto</c>, an ISO 639-1 or BCP-47 code or a
    /// Nemotron numeric id. Several, separated by commas, mean "one of these": the model still finds the language, but makes fewer errors
    /// than on <c>auto</c> (those it does not know are left out). False, and no change, when it knows none of them and for a model that
    /// takes no language (Parakeet).
    /// </summary>
    public bool TrySetLanguage(string language)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _languageInput?.TrySet(language) == true;
    }

    /// <summary>The folder says that its graphs were verified on the CPU provider only (config.json, <c>"execution_provider": "cpu"</c>).</summary>
    private static bool IsCpuOnly(string configPath)
    {
        if (!File.Exists(configPath))
            return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath));
            return doc.RootElement.TryGetProperty("execution_provider", out var provider) && provider.ValueKind == System.Text.Json.JsonValueKind.String
                && provider.GetString() == "cpu";
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private int ToFrameSamples(double seconds, int minFrames)
    {
        var frames = (int)Math.Round(seconds * 16000 / _alignSamples);
        return Math.Max(minFrames, frames) * _alignSamples;
    }

    // ------------------------------------------------------------------ //
    // IStreamingSpeechRecognizer (delta output)                           //
    // ------------------------------------------------------------------ //

    /// <inheritdoc />
    public string? ProcessAudio(float[] chunk)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _audio.AddRange(chunk);
        _roomTone.Append(chunk);

        var ids = Step(flush: false);
        // Trailing silence proves the held word is complete: release it now instead of
        // waiting for the next word (or Flush) to confirm the boundary.
        var pause = HasTrailingSilence();
        if (pause)
        {
            if (TakeClosingMark() is { } mark)
                ids.Add(mark);
            StartNewUtteranceState();
        }

        return DetokenizeCompleteWords(ids, flush: pause);
    }

    /// <inheritdoc />
    public string? Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return DetokenizeCompleteWords(Step(flush: true), flush: true);
    }

    /// <inheritdoc />
    public string? PartialText
    {
        get
        {
            if (_heldIds.Count == 0 && _previewIds.Count == 0)
                return "";

            var ids = new List<int>(_heldIds.Count + _previewIds.Count);
            ids.AddRange(_heldIds);
            ids.AddRange(_previewIds);
            return Detokenize(ids);
        }
    }

    // ------------------------------------------------------------------ //
    // IUtteranceStreamingRecognizer (partial / final output)              //
    // ------------------------------------------------------------------ //

    /// <inheritdoc />
    public StreamingResult ProcessUtterance(float[] chunk)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _audio.AddRange(chunk);
        _roomTone.Append(chunk);

        AppendUtterances(Step(flush: false));
        if (HasTrailingSilence())
        {
            if (TakeClosingMark() is { } mark && _partial.Length > 0)
            {
                _partial.Append(_vocab[mark]);
                long end = _partialTokens.Count > 0 ? _partialTokens[^1].EndSample : _state.LastEmitSample;
                _partialTokens.Add(new TimedWordBuilder.RawToken(mark, end, end));   // heard in the silence: it takes no time
            }

            FinalizeCurrentPartial();
            StartNewUtteranceState();
        }

        return TakeResult();
    }

    /// <inheritdoc />
    public StreamingResult FlushUtterance()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AppendUtterances(Step(flush: true));
        FinalizeCurrentPartial();
        return TakeResult();
    }

    /// <inheritdoc />
    public void ResetStreamingState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _audio.Clear();
        _trimmedSamples = 0;
        _contextStart = 0;
        _forgetFrom = null;
        _heardRussian = 0;
        _committedSamples = 0;
        _examinedSamples = 0;
        _steppedSamples = 0;
        _maxPeak = 0f;
        _roomTone.Reset();
        _lastStepSeconds = 0;
        _state = new DecoderState(_blankIdx);
        _carriedState = null;
        _previewIds.Clear();
        _eouSplits = new List<int>();
        _lastTokenCount = 0;
        _heldIds.Clear();
        _emittedAnyText = false;
        _partial.Clear();
        _pendingFinal.Clear();
        _stepTokens = new();
        _previewTokens = new();
        _partialTokens.Clear();
        _pendingFinalTokens.Clear();
        _lastTokenStartSample = long.MinValue;
        _encoderCache?.Clear();
        _logMel?.Clear();
    }

    /// <summary>
    /// Runs the encoder and decoder once on a silent window of the shortest commit window (3.84 s). A streaming chunk of
    /// silence would not reach the model: a step needs <see cref="ChunkSeconds"/> of new audio and the silence gate skips
    /// the encoder for it. <see cref="Transcribe"/> does not touch the streaming state, which is reset anyway.
    /// </summary>
    public void WarmUp()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = Transcribe(new float[DefaultCommitWarmupSamples]);
        ResetStreamingState();
    }

    /// <inheritdoc />
    public IReadOnlyList<WordTiming> TranscribeWords(float[] waveform)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var encodings = Encode(waveform);
        var state = new DecoderState(_blankIdx);
        var decoded = DecodeFrames(encodings, 0, encodings.Length, 0, state);
        return BuildWords(RefineTokens(decoded.Timed, waveform, 0, long.MinValue));
    }

    /// <summary>Snaps token positions to the speech energy of the audio they lie in (see <see cref="TokenTimingRefiner"/>).</summary>
    private List<TimedWordBuilder.RawToken> RefineTokens(
        List<TimedWordBuilder.RawToken> tokens, ReadOnlySpan<float> audio, long audioStartSample, long previousStart)
    {
        if (!_refineTimings || tokens.Count == 0)
            return tokens;
        if (_tokenDelaySamples > 0)
        {
            // Only the starts move: a late token says when its sound began, and by then the sound is about over. The next token ends it.
            var earlier = new List<TimedWordBuilder.RawToken>(tokens.Count);
            for (int i = 0; i < tokens.Count; i++)
            {
                long start = Math.Max(0, tokens[i].StartSample - _tokenDelaySamples);
                long next = i + 1 < tokens.Count ? tokens[i + 1].StartSample - _tokenDelaySamples : long.MaxValue;
                earlier.Add(tokens[i] with { StartSample = start, EndSample = Math.Max(start + 1, Math.Min(tokens[i].EndSample, next)) });
            }

            tokens = earlier;
        }
        return TokenTimingRefiner.Refine(tokens, id => _wordStartIds.Contains(id), audio, audioStartSample, previousStart);
    }

    private List<WordTiming> BuildWords(IReadOnlyList<TimedWordBuilder.RawToken> tokens) =>
        TimedWordBuilder.Build(tokens, SampleRate, id => _wordStartIds.Contains(id),
            id => _vocab.TryGetValue(id, out var piece) ? piece : "");

    /// <summary>Transcribe a complete 16 kHz mono float waveform (independent of the streaming state).</summary>
    public string Transcribe(float[] waveform)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var encodings = Encode(waveform);
        var state = new DecoderState(_blankIdx);
        var decoded = DecodeFrames(encodings, 0, encodings.Length, 0, state);
        return Detokenize(decoded.Tokens);
    }

    // ------------------------------------------------------------------ //
    // Streaming step                                                       //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Runs one streaming step when a chunk of new audio has arrived (always on flush).
    /// Encodes <c>[left | open region]</c> once and decodes the open region from a copy of
    /// the committed decoder state in two phases:
    /// <list type="number">
    ///   <item>frames with at least <c>rightContext</c> of audio after them — tokens
    ///   emitted here are committed;</item>
    ///   <item>the remaining tail — tokens emitted here are the revisable preview.</item>
    /// </list>
    /// The committed boundary moves only to the end of the last committed token, never
    /// through silence: greedy TDT predicts "blank, skip 4 frames" through a pause, and a
    /// sentence onset needs more right context than a word mid-sentence before the joint
    /// prefers it over blank. Frames that produced no token are decoded again on the
    /// next step with more context, until they are <c>silenceContext</c> old — then they
    /// are left behind to bound the encoder window. Returns the newly committed token
    /// ids and leaves their utterance splits in <see cref="_eouSplits"/>.
    /// </summary>
    private List<int> Step(bool flush)
    {
        var committed = new List<int>();
        _eouSplits = new List<int>();
        _stepTokens = new();
        _lastTokenCount = 0;

        // Adaptive step rate: never step more often than the previous step took to compute,
        // so a slow machine degrades to longer steps instead of falling behind real time.
        int minNewAudio = Math.Max(_chunkSamples, (int)(_lastStepSeconds * 1.25 * 16000));
        if (!flush && _audio.Count - _steppedSamples < minNewAudio)
            return committed;
        TrackPeak(_steppedSamples, _audio.Count - _steppedSamples);
        _steppedSamples = _audio.Count;

        int open = _audio.Count - _committedSamples;
        if (open <= 0)
        {
            _previewIds.Clear();
            _previewTokens = new();
            return committed;
        }

        if (_forgetFrom is not null && ForgetBeforeNextSentence())
            open = _audio.Count - _committedSamples;

        // The first word of an utterance (fresh decoder state) needs more right context
        // than the words after it before the joint reliably prefers it over blank.
        int right = _state.LastToken == _blankIdx ? _onsetSamples : _rightSamples;

        // Windows start on the encoder's alignment grid (absolute): a model whose trunk is coarser than its output frame needs it.
        // It reaches back as far as the encoder still knows the committed audio: those frames are attended to, not encoded again, their rows
        // of the encodings are empty and never decoded. The cache counts trunk frames (the window grid), the boundary may lie between two.
        long boundaryFrame = (_trimmedSamples + _committedSamples) / _alignSamples;
        int cachedFrames = _encoderCache?.Held(boundaryFrame) ?? 0;
        int windowStart = cachedFrames > 0
            ? (int)((boundaryFrame - cachedFrames) * _alignSamples - _trimmedSamples)
            : (int)Math.Max(Math.Max(0, _committedSamples - _leftSamples) / _alignSamples * _alignSamples, _contextStart - _trimmedSamples);
        int windowLength = _audio.Count - windowStart;

        // Phase-1 extent: everything but the trailing right context, on whole frames.
        // Nothing is committed from a window too short to have proper context.
        int examineSamples = flush
            ? open
            : windowLength < _commitWarmupSamples
                ? 0
                : Math.Max(0, open - right) / _frameSamples * _frameSamples;
        bool preview = _previewEnabled && !flush;
        bool examineGrew = _committedSamples + examineSamples > _examinedSamples;
        if (!flush && !examineGrew && !preview)
            return committed;
        if (!flush && !examineGrew && windowLength < MinPreviewSamples)
            return committed;

        // Silence gate: a near-silent or room-tone-only open region with nothing pending carries no
        // information, so account for it as blank without running the encoder.
        if (!flush && !IsPreviewSpeech())
        {
            var nearSilent = IsNearSilent(_committedSamples, open);
            if (nearSilent || IsRoomTone(_committedSamples, open))
            {
                SkipAsSilence(examineSamples, roomTone: !nearSilent);
                return committed;
            }
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        long windowStartAbs = _trimmedSamples + windowStart;
        int leftFrames = (_committedSamples - windowStart) / _frameSamples;
        // The energy that refines token times is looked up in the audio around them, however far back the encoder looks.
        int energyStart = Math.Max(windowStart, _committedSamples - _leftSamples);
        var energyAudio = CollectionsMarshal.AsSpan(_audio)[energyStart..];
        long energyStartAbs = _trimmedSamples + energyStart;
        Interlocked.Increment(ref _encoderRuns);
        Interlocked.Add(ref _encodedSamples, windowLength - cachedFrames * _alignSamples);
        using var pass = RunWindow(windowStart, boundaryFrame, cachedFrames);
        var encodings = pass.Encodings;
        int totalFrames = encodings.Length;
        int examineEnd = flush
            ? totalFrames
            : Math.Min(totalFrames, leftFrames + examineSamples / _frameSamples);

        var scratch = _state.Clone();
        int nextFrame = leftFrames;
        if (examineEnd > leftFrames)
        {
            var decoded = DecodeFrames(encodings, leftFrames, examineEnd, windowStartAbs, scratch);

            // Onset fallback: a pause may or may not have been a sentence boundary. When
            // the fresh state hears nothing in a region that does contain speech, the
            // state carried from before the pause gets the same frames — it often catches
            // an onset the fresh state scores just below blank.
            if (decoded.Tokens.Count == 0 && _carriedState is not null && _state.LastToken == _blankIdx
                && !IsNearSilent(_committedSamples, examineSamples))
            {
                var carried = _carriedState.Clone();
                var retry = DecodeFrames(encodings, leftFrames, examineEnd, windowStartAbs, carried);
                if (retry.Tokens.Count > 0)
                {
                    decoded = retry;
                    scratch = carried;
                }
            }

            committed = decoded.Tokens;
            _stepTokens = RefineTokens(decoded.Timed, energyAudio, energyStartAbs, _lastTokenStartSample);
            if (_stepTokens.Count > 0)
                _lastTokenStartSample = _stepTokens[^1].StartSample;
            _eouSplits = decoded.EouSplits;
            nextFrame = decoded.NextFrame;

            if (committed.Count > 0)
            {
                // Commit through the last token's own duration; what follows is re-decoded
                // next step from this state (a repeated frame after a token yields blank).
                _state = (decoded.BeforeSpace ?? scratch).Clone();
                _carriedState = null;
                // The boundary may run past the examined frontier when the last token's
                // duration does: those frames belong to that token, re-decoding them from
                // the post-token state can emit it again ("starve started").
                int boundary = Math.Min(totalFrames, decoded.LastTokenEnd);
                _committedSamples = windowStart + boundary * _frameSamples;
                examineEnd = Math.Max(examineEnd, boundary);
            }
            else if (examineEnd - leftFrames > _silenceSamples / _frameSamples)
            {
                // A long token-free stretch: keep only its most recent silenceContext open.
                _committedSamples = windowStart + (examineEnd - _silenceSamples / _frameSamples) * _frameSamples;
            }

            _examinedSamples = windowStart + examineEnd * _frameSamples;
        }

        if (flush)
        {
            _committedSamples = _audio.Count;
            _examinedSamples = _audio.Count;
        }

        _previewIds.Clear();
        _previewTokens = new();
        if (preview && nextFrame < totalFrames)
        {
            var tail = DecodeFrames(encodings, nextFrame, totalFrames, windowStartAbs, scratch);
            _previewIds.AddRange(tail.Tokens);
            _previewState = tail.BeforeSpace ?? scratch;
            _previewTokens = RefineTokens(tail.Timed, energyAudio, energyStartAbs, _lastTokenStartSample);
        }

        if (flush)
            _encoderCache?.Clear();   // the boundary is the end of the audio now, not a whole frame
        else
            _encoderCache?.Advance(pass.Read, windowStartAbs / _alignSamples, boundaryFrame,
                (_trimmedSamples + _committedSamples) / _alignSamples);

        // The last value of a frame of the hybrid says which of its branches it comes from: 1 = the Russian one. Silence says nothing about the language.
        if (_remembersLanguage && (committed.Count > 0 || IsPreviewSpeech()))
            _heardRussian = encodings[^1][^1] > 0.5f ? 1 : -1;

        _lastTokenCount = committed.Count;
        _lastStepSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
        if (TraceEnabled)
        {
            Console.Error.WriteLine(
                $"[parakeet] step flush={flush} audio={_trimmedSamples + _audio.Count} committed={_trimmedSamples + _committedSamples} " +
                $"examined={_trimmedSamples + _examinedSamples} window={windowStart}+{windowLength} frames={totalFrames} left={leftFrames} cached={cachedFrames} " +
                $"examineEnd={examineEnd} right={right / _frameSamples}f tokens={committed.Count} preview={_previewIds.Count} " +
                $"lastEmit={_state.LastEmitSample} ms={_lastStepSeconds * 1000:F0} mel={_melSeconds * 1000:F1} enc={_encoderSeconds * 1000:F0} " +
                $"private={System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 >> 20} managed={GC.GetTotalMemory(false) >> 20}");
        }

        TrimConsumedAudio();
        return committed;
    }

    private void TrackPeak(int start, int count)
    {
        if (count <= 0)
            return;
        var peak = Peak(CollectionsMarshal.AsSpan(_audio).Slice(start, count));
        if (peak > _maxPeak)
            _maxPeak = peak;
    }

    private bool IsNearSilent(int start, int count)
    {
        if (count <= 0)
            return true;
        var threshold = Math.Min(SilencePeakCeiling, _maxPeak * SilencePeakRatio);
        // "<=": a stream of exact zeros has no peak yet (threshold 0) and is silence, not sound.
        return Peak(CollectionsMarshal.AsSpan(_audio).Slice(start, count)) <= threshold;
    }

    /// <summary>
    /// True when the stretch holds nothing but the steady noise floor of the room (<see cref="ParakeetRoomToneGate"/>): the peak rule
    /// above never fires on a real microphone, whose room tone peaks over -54 dBFS.
    /// </summary>
    private bool IsRoomTone(int start, int count) =>
        count > 0 && _roomTone.IsQuiet(_trimmedSamples + start, _trimmedSamples + start + count);

    private static float Peak(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        foreach (var s in samples)
        {
            var a = Math.Abs(s);
            if (a > peak) peak = a;
        }
        return peak;
    }

    /// <summary>
    /// Account for a skipped (near-silent) step exactly as if its frames had been decoded
    /// and found blank: the examined frontier and the silence boundary advance, so
    /// endpointing and the encoder-window bound behave the same as on a decoded step.
    /// </summary>
    private void SkipAsSilence(int examineSamples, bool roomTone)
    {
        Interlocked.Increment(ref _silenceSkips);
        if (roomTone)
            Interlocked.Increment(ref _roomToneSkips);
        int examinedEnd = _committedSamples + examineSamples;
        if (examinedEnd > _examinedSamples)
            _examinedSamples = examinedEnd;

        if (examineSamples > _silenceSamples)
            _committedSamples = examinedEnd - _silenceSamples;

        if (TraceEnabled)
            Console.Error.WriteLine($"[parakeet] step skipped as {(roomTone ? "room tone" : "silence")}: audio={_trimmedSamples + _audio.Count} committed={_trimmedSamples + _committedSamples} examined={_trimmedSamples + _examinedSamples}");

        TrimConsumedAudio();
    }

    /// <summary>Per-step diagnostics on stderr when SPEECHLIB_PARAKEET_TRACE=1.</summary>
    private static readonly bool TraceEnabled =
        Environment.GetEnvironmentVariable("SPEECHLIB_PARAKEET_TRACE") == "1";

    /// <summary>
    /// Forget the prediction-network context once an utterance has ended in silence, so
    /// the next sentence is decoded the way NeMo decodes a segmented utterance: from a
    /// fresh state. Greedy TDT carried past a sentence-final token through a pause is
    /// biased towards blank at the next onset and can skip a whole sentence (offline
    /// decoding of a multi-sentence recording shows the same loss); a fresh state removes
    /// that bias while the encoder still sees the full audio left context. The last-emit
    /// position is kept so blank-gap endpointing keeps working.
    /// </summary>
    private void StartNewUtteranceState()
    {
        if (_state.LastToken == _blankIdx)
            return; // already fresh
        _carriedState = _state;
        _state = new DecoderState(_blankIdx) { LastEmitSample = _state.LastEmitSample };

        // A token without a duration (every token of an RNN-T head) leaves the boundary on the frame that emitted it. The state that would have
        // kept it from being emitted twice is gone, so the boundary has to pass that frame: otherwise the word is written again on every step.
        long wordEnd = _state.LastEmitSample + _frameSamples;
        if (_freshContextAfterPause)
        {
            // Half way between the last word and what proved that it was the last: nothing before is needed by the next sentence.
            wordEnd = (wordEnd + _stopEouSamples / 2) / _alignSamples * _alignSamples;
            _forgetFrom = wordEnd;
            _levelBeforePause = _roomTone.SpeechLevel();
        }

        _committedSamples = Math.Max(_committedSamples, (int)(Math.Min(wordEnd, _trimmedSamples + _audio.Count) - _trimmedSamples));
        _examinedSamples = Math.Max(_examinedSamples, _committedSamples);
    }

    /// <summary>
    /// A model that learned from single sentences misses the next one while it still sees a finished one. So its encoder forgets what was said before the
    /// pause, but only when somebody speaks up again about as loud as before. Until then it has to remember whom it listened to: without that it writes down
    /// people who talk in the background, and "Okay." into silence.
    /// </summary>
    /// <returns>True when the context was dropped: the window starts anew.</returns>
    private bool ForgetBeforeNextSentence()
    {
        if (_state.LastToken != _blankIdx)
        {
            _forgetFrom = null;   // it heard the next sentence all the same
            return false;
        }

        long from = Math.Max(_forgetFrom!.Value, _trimmedSamples + _committedSamples);
        if (_roomTone.FindSpeech(from, _trimmedSamples + _audio.Count, _levelBeforePause) is not { } speech)
            return false;

        _forgetFrom = null;
        _carriedState = null;     // with an encoder that has forgotten the words before the pause, the decoder that remembers them invents a continuation
        _contextStart = Math.Max(from, speech - SpeechLeadSamples) / _alignSamples * _alignSamples;
        _committedSamples = Math.Max(_committedSamples, (int)(_contextStart - _trimmedSamples));
        _examinedSamples = Math.Max(_examinedSamples, _committedSamples);
        _encoderCache?.Clear();
        return true;
    }

    /// <summary>The revisable tail holds words, not only marks: a model may close the sentence at the end of every window in a pause.</summary>
    private bool IsPreviewSpeech()
    {
        foreach (int id in _previewIds)
        {
            if (_vocab.TryGetValue(id, out var piece) && piece.Any(char.IsLetterOrDigit))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The mark that ends the sentence when the pause after it is the reason for it: with the pause as its right context the model puts it
    /// at the end of the window, where it would never be committed. Null when the tail holds none or the utterance has ended before.
    /// </summary>
    private int? TakeClosingMark()
    {
        if (_state.LastToken == _blankIdx || _previewIds.Count == 0)
            return null;
        int mark = _previewIds[0];
        _previewIds.Clear();
        _previewTokens = new();
        if (!_vocab.TryGetValue(mark, out var piece) || piece is not ("." or "?" or "!" or "…"))
            return null;
        if (_previewState is { } heard)
            _state = new DecoderState(heard.LastToken) { State1 = heard.State1, State2 = heard.State2, LastEmitSample = _state.LastEmitSample };   // it is not said again
        return mark;
    }

    /// <summary>
    /// True when the audio after the last committed token is silence longer than the
    /// end-of-utterance threshold. Evidence is either decoded blank frames with full right
    /// context (the preview tail is blank-biased and would end the utterance mid-sentence)
    /// or, for a fast decision in a quiet room, near-silent audio right up to now.
    /// A preview that did emit tokens vetoes both.
    /// </summary>
    private bool HasTrailingSilence()
    {
        if (_state.LastEmitSample < 0)
            return false;
        if (IsPreviewSpeech())
            return false;

        long lastEmit = _state.LastEmitSample;
        if (_trimmedSamples + _examinedSamples - lastEmit > _stopEouSamples)
            return true;

        // Audio since one frame after the last token is below the silence floor.
        long quietFrom = lastEmit + _frameSamples - _trimmedSamples;
        long quietLength = _audio.Count - quietFrom;
        return quietFrom >= 0
               && quietLength > _stopEouSamples
               && IsNearSilent((int)quietFrom, (int)quietLength);
    }

    /// <summary>
    /// Drop fully-consumed audio from the head of the buffer once it holds a left
    /// context more than a window can reach back. Prevents unbounded growth of _audio (and the
    /// window copies in every step) during long sessions. Absolute positions are kept
    /// in <see cref="_trimmedSamples"/> so blank-gap endpointing survives the trim.
    /// </summary>
    private void TrimConsumedAudio()
    {
        int reach = Math.Max(_leftSamples, (_encoderCache?.Capacity ?? 0) * _alignSamples);
        int removable = (_committedSamples - reach) / _alignSamples * _alignSamples;
        if (removable <= _leftSamples)
            return;

        _audio.RemoveRange(0, removable);
        _committedSamples -= removable;
        _examinedSamples -= removable;
        _steppedSamples -= removable;
        _trimmedSamples += removable;
    }

    // ------------------------------------------------------------------ //
    // Utterance segmentation                                               //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Splits a step's committed token ids at blank-detected end-of-utterance boundaries,
    /// appending continuation text to <see cref="_partial"/> and committing
    /// completed utterances to <see cref="_pendingFinal"/>.
    /// </summary>
    private void AppendUtterances(IReadOnlyList<int> ids)
    {
        if (ids.Count == 0) return;

        // A blank run may span the step boundary: if the first token of this
        // step already starts a new utterance, close the current partial first.
        if (_eouSplits.Count > 0 && _eouSplits[0] == 0)
            FinalizeCurrentPartial();

        int segmentStart = 0;
        int splitIndex = 0;
        while (segmentStart < ids.Count)
        {
            int boundary = splitIndex < _eouSplits.Count ? _eouSplits[splitIndex] : ids.Count;
            if (boundary <= segmentStart)
            {
                splitIndex++;
                continue;
            }

            if (segmentStart > 0)
                FinalizeCurrentPartial();

            AppendSegment(ids, segmentStart, boundary);
            segmentStart = boundary;
            if (boundary < ids.Count)
                splitIndex++;
        }
    }

    private void AppendSegment(IReadOnlyList<int> ids, int start, int end)
    {
        var segment = ids.Skip(start).Take(end - start).ToList();
        var text = Detokenize(segment);
        if (text.Length == 0) return;
        _partialTokens.AddRange(_stepTokens.GetRange(start, end - start));

        bool startsWord = _wordStartIds.Contains(segment[0]);
        bool needSpace = _partial.Length > 0 && startsWord;
        if (needSpace) _partial.Append(' ');
        _partial.Append(text);
    }

    /// <summary>Commits the current partial as a finalized utterance.</summary>
    private void FinalizeCurrentPartial()
    {
        if (_partial.Length == 0) return;
        if (_pendingFinal.Length > 0) _pendingFinal.Append(' ');
        _pendingFinal.Append(_partial);
        _partial.Clear();
        _pendingFinalTokens.AddRange(_partialTokens);
        _partialTokens.Clear();
    }

    private StreamingResult TakeResult()
    {
        var final = _pendingFinal.Length > 0 ? _pendingFinal.ToString() : null;
        var finalWords = final is null ? null : BuildWords(_pendingFinalTokens);
        _pendingFinal.Clear();
        _pendingFinalTokens.Clear();
        var partialTokens = new List<TimedWordBuilder.RawToken>(_partialTokens);
        partialTokens.AddRange(_previewTokens);
        return new StreamingResult(PartialWithPreview(), final)
        {
            Stable = _partial.ToString(),
            FinalWords = finalWords,
            PartialWords = BuildWords(partialTokens),
        };
    }

    /// <summary>The committed-but-unfinalized utterance text followed by the revisable preview.</summary>
    private string PartialWithPreview()
    {
        if (_previewIds.Count == 0)
            return _partial.ToString();

        var preview = Detokenize(_previewIds);
        if (preview.Length == 0)
            return _partial.ToString();
        if (_partial.Length == 0)
            return preview;

        // A preview that continues the last committed word joins it without a space.
        return _wordStartIds.Contains(_previewIds[0])
            ? _partial + " " + preview
            : _partial + preview;
    }

    // ------------------------------------------------------------------ //
    // Delta output                                                         //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Emits only the committed ids that form complete words and holds the trailing word
    /// back until a later step (trailing silence, or <see cref="Flush"/>) confirms it.
    /// </summary>
    /// <remarks>
    /// Step boundaries fall wherever the audio happens to be, so committing the raw
    /// detokenization split words in half: a trace showed "disappro" followed by
    /// "ved". Holding the growing word changes only *when* text appears, never the final
    /// transcript. An end-of-utterance split (a blank gap) proves everything before it is
    /// complete, so that part is released immediately.
    /// </remarks>
    private string? DetokenizeCompleteWords(IReadOnlyList<int> ids, bool flush)
    {
        int heldBefore = _heldIds.Count;
        _heldIds.AddRange(ids);

        int releaseEnd;
        if (flush)
        {
            releaseEnd = _heldIds.Count;
        }
        else
        {
            // Hold from the last word start onwards (that word may still be growing).
            // No word start at all means the held ids continue a word whose start was
            // already released, so there is nothing to protect.
            int lastWordStart = -1;
            for (int i = _heldIds.Count - 1; i >= 0; i--)
            {
                if (_wordStartIds.Contains(_heldIds[i]))
                {
                    lastWordStart = i;
                    break;
                }
            }

            releaseEnd = lastWordStart < 0 ? _heldIds.Count : lastWordStart;

            // An end-of-utterance split proves everything before it is complete.
            if (_eouSplits.Count > 0)
                releaseEnd = Math.Max(releaseEnd, heldBefore + _eouSplits[^1]);
        }

        if (releaseEnd <= 0)
            return null;

        var complete = _heldIds.GetRange(0, releaseEnd);
        _heldIds.RemoveRange(0, releaseEnd);
        return DetokenizeChunk(complete);
    }

    /// <summary>
    /// Detokenizes committed ids and decides whether they need a leading space
    /// when concatenated with the previous delta. A space is added only when the
    /// delta begins a NEW word (its first token carries the SentencePiece ▁
    /// marker) AND text was already emitted; continuation tokens and punctuation
    /// join the previous word without a space. This prevents both mid-word
    /// splits ("достаточ ный") and sentence run-ons ("три.Слышал").
    /// </summary>
    private string DetokenizeChunk(IReadOnlyList<int> ids)
    {
        if (ids.Count == 0) return "";

        var text = Detokenize(ids);
        if (text.Length == 0) return "";

        bool startsWord = _wordStartIds.Contains(ids[0]);
        bool first = !_emittedAnyText;
        _emittedAnyText = true;

        return ShouldPrefixSpace(startsWord, !first) ? " " + text : text;
    }

    /// <summary>True when a delta needs a leading space: it starts a new word and
    /// some text was already emitted (no leading space on the very first word).</summary>
    private static bool ShouldPrefixSpace(bool startsWord, bool alreadyEmitted)
        => startsWord && alreadyEmitted;

    // ------------------------------------------------------------------ //
    // Inference pipeline                                                  //
    // ------------------------------------------------------------------ //

    /// <summary>Persistent TDT decoder state plus the endpointing / duration bookkeeping tied to it.</summary>
    private sealed class DecoderState
    {
        public float[] State1 = new float[StateSize];
        public float[] State2 = new float[StateSize];
        public int LastToken;

        /// <summary>Absolute sample of the frame that emitted the last token; −1 before any token.</summary>
        public long LastEmitSample = -1;

        /// <summary>The last token was <see cref="_spaceToken"/>: the next piece starts a word.</summary>
        public bool PendingSpace;

        public DecoderState(int blankIdx) => LastToken = blankIdx;

        public DecoderState Clone() => new(LastToken)
        {
            State1 = (float[])State1.Clone(),
            State2 = (float[])State2.Clone(),
            LastEmitSample = LastEmitSample,
            PendingSpace = PendingSpace,
        };
    }

    /// <param name="Tokens">Emitted token ids.</param>
    /// <param name="EouSplits">Indices into <paramref name="Tokens"/> that start a new utterance.</param>
    /// <param name="LastTokenEnd">First frame after the last emitted token's duration (the frame
    /// the decoder moved to right after emitting it), or −1 when no token was emitted.</param>
    /// <param name="NextFrame">Frame the decoder would visit next (may exceed the decoded range).</param>
    /// <param name="Timed">The tokens with absolute sample positions (emitting frame to end of its duration).</param>
    /// <param name="BeforeSpace">The state after the last token when only a word mark followed it, else null: the mark is decoded again
    /// with the word it belongs to. A model likes to add one after a sentence, long before there is a next word.</param>
    private readonly record struct DecodeOutput(
        List<int> Tokens, List<int> EouSplits, int LastTokenEnd, int NextFrame,
        List<TimedWordBuilder.RawToken> Timed, DecoderState? BeforeSpace);

    private float[][] Encode(float[] waveform)
    {
        var (features, featuresLens) = RunPreprocessor(waveform);
        using var pass = RunEncoder(features, featuresLens, boundaryFrame: 0, cachedFrames: 0);
        return pass.Encodings;
    }

    /// <summary>
    /// Encodes the audio from <paramref name="windowStart"/> (relative to <see cref="_audio"/>) to its end. The first
    /// <paramref name="cachedFrames"/> trunk frames, which end at the absolute frame <paramref name="boundaryFrame"/>, are taken from
    /// <see cref="_encoderCache"/>.
    /// </summary>
    private EncoderPass RunWindow(int windowStart, long boundaryFrame, int cachedFrames)
    {
        var audio = CollectionsMarshal.AsSpan(_audio);
        if (_logMel is not null)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var window = _logMel.Window(audio, _trimmedSamples, _trimmedSamples + windowStart, out int frames);
            _melSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            var pass = RunEncoder(window, frames, boundaryFrame, cachedFrames);
            _encoderSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds - _melSeconds;
            return pass;
        }

        // 1) log-mel features: waveforms [1,N] -> features [1,128,T], features_lens [1]
        var (features, featuresLens) = RunPreprocessor(audio[windowStart..].ToArray());

        // 2) encoder: audio_signal [1,128,T] -> encodings [T_enc, 1024]
        return RunEncoder(features, featuresLens, boundaryFrame, cachedFrames);
    }

    /// <summary>One encoder run: its frames (a row per frame of the window) and, until disposed, everything the graph returned.</summary>
    private sealed class EncoderPass(float[][] encodings, IReadOnlyList<string> outputNames, IDisposableReadOnlyCollection<OrtValue> outputs) : IDisposable
    {
        public float[][] Encodings { get; } = encodings;

        /// <summary>Data and frame count of an output [layers, frames, width].</summary>
        public ReadOnlySpan<float> Read(string name, out int frames)
        {
            for (int i = 0; i < outputNames.Count; i++)
            {
                if (outputNames[i] != name)
                    continue;
                frames = (int)outputs[i].GetTensorTypeAndShape().Shape[1];
                return outputs[i].GetTensorDataAsSpan<float>();
            }

            throw new InvalidOperationException($"The encoder run has no output '{name}'.");
        }

        public void Dispose() => outputs.Dispose();
    }

    /// <summary>
    /// TDT greedy decode over encoder frames [startFrame, endFrame), advancing
    /// <paramref name="state"/> in place. <paramref name="windowStartSample"/> is the
    /// absolute position of frame 0 so blank gaps are measured across steps and trims.
    /// </summary>
    private DecodeOutput DecodeFrames(
        float[][] encodings, int startFrame, int endFrame, long windowStartSample, DecoderState state)
    {
        var tokens = new List<int>();
        var splits = new List<int>();
        var timed = new List<TimedWordBuilder.RawToken>();
        int lastTokenEnd = -1;
        DecoderState? beforeSpace = null;

        int t = startFrame;
        int emitted = 0;
        JointRun? run = null;   // the joint of the frames from runStart on with the current state; a new token makes it stale
        int runStart = 0;

        try
        {
            while (t < endFrame)
            {
                if (run is null || t >= runStart + run.Frames)
                {
                    run?.Dispose();
                    run = RunDecoderJoint(encodings, t, _batchedJoint ? Math.Min(endFrame - t, MaxJointFrames) : 1, state);
                    runStart = t;
                }

                var logits = run.Logits(t - runStart);

                // logits = [vocab (vocabSize)] + [duration (decoderDim - vocabSize)]
                int token = ArgMax(logits, 0, _vocabSize);
                int duration = ArgMax(logits, _vocabSize, logits.Length - _vocabSize);
                int emitFrame = t;

                if (TraceEnabled)
                {
                    int best = -1; float bestLogit = float.NegativeInfinity;
                    for (int i = 0; i < _vocabSize; i++)
                        if (i != _blankIdx && logits[i] > bestLogit) { bestLogit = logits[i]; best = i; }
                    Console.Error.WriteLine($"[parakeet]   t={t} token={token} dur={duration} blankLogit={logits[_blankIdx]:F2} best={best}('{(best >= 0 && _vocab.TryGetValue(best, out var bt) ? bt : "?")}')={bestLogit:F2} last={state.LastToken}");
                }

                bool isSpace = token == _spaceToken;
                int piece = token;
                if (token != _blankIdx)
                {
                    if (isSpace)
                    {
                        beforeSpace ??= state.Clone();
                    }
                    else
                    {
                        // Blank-based endpointing: the silence between two emitted tokens
                        // is the run of blank frames between them. A gap longer than
                        // _stopEouSamples marks the start of a new utterance.
                        long absSample = windowStartSample + (long)t * _frameSamples;
                        if (state.LastEmitSample >= 0 && absSample - state.LastEmitSample > _stopEouSamples)
                            splits.Add(tokens.Count);
                        state.LastEmitSample = absSample;

                        piece = AsWordStart(token, state);
                        tokens.Add(piece);
                        timed.Add(new TimedWordBuilder.RawToken(piece, 0, 0)); // positions filled below
                        beforeSpace = null;
                    }

                    state.PendingSpace = isSpace;
                    state.State1 = run.NextState1();
                    state.State2 = run.NextState2();
                    state.LastToken = token;
                    emitted++;
                    run.Dispose();
                    run = null;
                }

                if (duration > 0)
                {
                    t += duration;
                    emitted = 0;
                }
                else if (token == _blankIdx || emitted >= _maxTokensPerStep)
                {
                    // onnx-asr: advance only on blank or when the per-frame token cap is
                    // reached; a non-blank token with zero duration stays on the SAME frame
                    // (re-decoded with updated state) so co-located tokens are not dropped.
                    t += 1;
                    emitted = 0;
                }

                if (token != _blankIdx && !isSpace)
                {
                    lastTokenEnd = t;
                    // The frame that emitted the token up to the end of its duration (at least that frame).
                    timed[^1] = PositionToken(piece, windowStartSample, emitFrame, t, _frameSamples);
                }
            }
        }
        finally
        {
            run?.Dispose();
        }

        return new DecodeOutput(tokens, splits, lastTokenEnd, t, timed, beforeSpace);
    }

    /// <summary>
    /// The id under which a piece is reported by a model with separate word marks: the word-start form after a mark, and for the first piece
    /// of a fresh state, which the model writes without one; only a closing mark belongs to what was said before the pause.
    /// </summary>
    private int AsWordStart(int token, DecoderState state)
    {
        if (_spaceToken < 0 || !_wordStartIds.Contains(token + _vocabSize))
            return token;
        bool startsWord = state.PendingSpace
            || (state.LastToken == _blankIdx && _vocab[token][0] is var first && (!char.IsPunctuation(first) || "\"«„“(¿¡".Contains(first)));
        return startsWord ? token + _vocabSize : token;
    }

    /// <summary>
    /// Absolute sample positions of a token: from the start of the encoder frame that emitted it
    /// (<paramref name="emitFrame"/>, relative to the window that starts at <paramref name="windowStartSample"/>)
    /// to the frame the decoder moved to after its duration (<paramref name="nextFrame"/>), at least one frame long.
    /// </summary>
    internal static TimedWordBuilder.RawToken PositionToken(int token, long windowStartSample, int emitFrame, int nextFrame, int frameSamples = DefaultSamplesPerFrame) =>
        new(token,
            windowStartSample + (long)emitFrame * frameSamples,
            windowStartSample + (long)Math.Max(nextFrame, emitFrame + 1) * frameSamples);

    /// <summary>
    /// Threads of the decoder-joint: a run of a millisecond, about ten per step. More threads than this cost CPU time and give nothing
    /// (int8 joint, 20 logical cores: 1.05 ms with 4 threads, 1.04 with 8, 1.16 with 20).
    /// </summary>
    private const int DecoderThreads = 4;

    private static SessionOptions CreateSessionOptions(string executionProvider)
    {
        // The encoder re-encodes the whole left+uncommitted window on every step and is
        // compute-bound, so it uses every core. It used to be pinned to half the cores to
        // stop the heavy window from saturating the machine, but that was a symptom of
        // ONNX Runtime's worker spinning, which is now disabled (see OrtCpuTuning):
        // measured on 20 logical cores, streaming RTF improved from 0.074 at half the
        // cores to 0.067 at all of them, with an identical transcript.
        int threads = Math.Max(2, Environment.ProcessorCount);
        var options = new SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        OrtCpuTuning.DisableThreadSpinning(options);

        // Runtime provider selection with graceful CPU fallback. The provider
        // is picked from the libraries actually shipped.
        ExecutionProviderSelector.Apply(options, executionProvider);

        return options;
    }

    private (float[] features, long featuresLens) RunPreprocessor(float[] waveform)
    {
        var waveformTensor = new DenseTensor<float>(waveform, new[] { 1, waveform.Length });
        var lensTensor = new DenseTensor<long>(new[] { (long)waveform.Length }, new[] { 1 });

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("waveforms", waveformTensor),
            NamedOnnxValue.CreateFromTensor("waveforms_lens", lensTensor),
        };

        using var results = _preprocessor.Run(inputs);
        var features = results[0].AsTensor<float>();
        var featuresLens = results[1].AsTensor<long>();

        return (features.ToArray(), featuresLens[0]);
    }

    /// <summary>Optional output of the preprocessor: the features before their per-window normalisation. Its encoder normalises them itself.</summary>
    private const string LogMelOutput = "log_mel";

    /// <summary>Log-mel frames [channels, frames] of a piece of audio, not normalised.</summary>
    private float[] RunLogMel(float[] audio)
    {
        using var samples = OrtValue.CreateTensorValueFromMemory(audio, [1, audio.Length]);
        using var length = OrtValue.CreateTensorValueFromMemory(new[] { (long)audio.Length }, [1]);
        using var run = new RunOptions();
        using var results = _preprocessor.Run(run, ["waveforms", "waveforms_lens"], [samples, length], [LogMelOutput]);
        return results[0].GetTensorDataAsSpan<float>().ToArray();
    }

    private EncoderPass RunEncoder(Memory<float> features, long featuresLens, long boundaryFrame, int cachedFrames)
    {
        // nemo128 produced features [1, 128, T]
        int melFrames = features.Length / _melDim;
        var names = new List<string> { "audio_signal", "length" };
        var values = new List<OrtValue>();
        try
        {
            values.Add(OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, features, [1, _melDim, melFrames]));
            values.Add(OrtValue.CreateTensorValueFromMemory(new[] { featuresLens }, [1]));
            if (cachedFrames > 0)
                _encoderCache!.AddInputs(boundaryFrame, names, values);
            _languageInput?.Add(names, values);
            if (_heardRussian != 0)
            {
                names.Add(HeardRussianInput);
                values.Add(OrtValue.CreateTensorValueFromMemory(new[] { _heardRussian }, [1]));
            }

            using var run = new RunOptions();
            var outputs = _encoder.Run(run, names, values, _encoder.OutputNames);
            try
            {
                var encoded = outputs[0].GetTensorDataAsSpan<float>();        // [1, 1024, T_enc]
                int totalFrames = encoded.Length / _encoderDim;               // batch(1) * T_enc
                if (TraceEnabled)
                    Console.Error.WriteLine($"[parakeet] encoder mel={melFrames} featuresLens={featuresLens} encLen={outputs[1].GetTensorDataAsSpan<long>()[0]} frames={totalFrames} cached={cachedFrames}");

                // Transpose [1, 1024, T_enc] -> [T_enc, 1024] (row per frame; none for the frames that were decoded in an earlier step)
                int firstFrame = Math.Min(totalFrames, cachedFrames * (_alignSamples / _frameSamples));
                var encodings = new float[totalFrames][];
                for (int frame = 0; frame < totalFrames; frame++)
                    encodings[frame] = frame < firstFrame ? [] : new float[_encoderDim];
                for (int dim = 0; dim < _encoderDim; dim++)
                {
                    var channel = encoded.Slice(dim * totalFrames, totalFrames);
                    for (int frame = firstFrame; frame < channel.Length; frame++)
                        encodings[frame][dim] = channel[frame];
                }

                return new EncoderPass(encodings, _encoder.OutputNames, outputs);
            }
            catch
            {
                outputs.Dispose();
                throw;
            }
        }
        finally
        {
            foreach (var value in values)
                value.Dispose();
        }
    }

    /// <summary>Frames one joint run looks at at most: with the state unchanged, the frames after a blank cost almost nothing in the same run.</summary>
    private const int MaxJointFrames = 16;

    private static readonly string[] JointInputs = ["encoder_outputs", "targets", "target_length", "input_states_1", "input_states_2"];

    /// <summary>One run of the prediction network and the joint over consecutive frames.</summary>
    private sealed class JointRun(IDisposableReadOnlyCollection<OrtValue> outputs, int frames) : IDisposable
    {
        public int Frames { get; } = frames;

        /// <summary>Scores of a frame: [vocabulary | durations].</summary>
        public ReadOnlySpan<float> Logits(int frame)
        {
            var all = outputs[0].GetTensorDataAsSpan<float>();   // [1, frames, 1, vocab + durations]
            int width = all.Length / Frames;
            return all.Slice(frame * width, width);
        }

        public float[] NextState1() => outputs[2].GetTensorDataAsSpan<float>().ToArray();   // [2, 1, 640]

        public float[] NextState2() => outputs[3].GetTensorDataAsSpan<float>().ToArray();

        public void Dispose() => outputs.Dispose();
    }

    private JointRun RunDecoderJoint(float[][] encodings, int firstFrame, int frames, DecoderState state)
    {
        // encoder_outputs [1, 1024, frames]
        var input = encodings[firstFrame];
        if (frames > 1)
        {
            input = new float[_encoderDim * frames];
            for (int frame = 0; frame < frames; frame++)
            {
                var row = encodings[firstFrame + frame];
                for (int dim = 0, i = frame; dim < row.Length; dim++, i += frames)
                    input[i] = row[dim];
            }
        }

        using var encoder = OrtValue.CreateTensorValueFromMemory(input, [1, _encoderDim, frames]);
        using var target = OrtValue.CreateTensorValueFromMemory(new[] { state.LastToken }, [1, 1]);
        using var length = OrtValue.CreateTensorValueFromMemory(new[] { 1 }, [1]);
        using var state1 = OrtValue.CreateTensorValueFromMemory(state.State1, [2, 1, 640]);
        using var state2 = OrtValue.CreateTensorValueFromMemory(state.State2, [2, 1, 640]);
        using var run = new RunOptions();
        return new JointRun(_decoderJoint.Run(run, JointInputs, [encoder, target, length, state1, state2], _decoderJoint.OutputNames), frames);
    }

    /// <summary>
    /// The optional encoder input <c>language_vector</c> [1, slots]: the weights of the model's language embeddings, which add up to 1.
    /// Slot 0 = the model finds the language; several languages share the weight, as in the model's own code. The Alloy hybrid only reads which
    /// ones are above 0: without Ukrainian and Bulgarian among them it no longer asks whether Russian speech is one of the two.
    /// </summary>
    private sealed class LanguageInput(int slots, IReadOnlyList<string> languages, IReadOnlyDictionary<string, string> aliases)
    {
        private const string Name = "language_vector";
        private float[]? _vector;   // null = the default of the graph (auto)

        public string Code { get; private set; } = "auto";

        public static LanguageInput? For(InferenceSession encoder, string configPath)
        {
            if (!encoder.OverridableInitializerMetadata.TryGetValue(Name, out var input) || input.Dimensions is not [1, > 1 and var slots])
                return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath));
            var section = doc.RootElement.GetProperty("language");
            var languages = section.GetProperty("languages").EnumerateArray().Select(l => l.GetString()!).ToList();
            if (languages.Count >= slots)
                throw new InvalidDataException($"config.json names {languages.Count} languages, the encoder has {slots} slots (one of them for \"auto\").");
            var aliases = section.TryGetProperty("aliases", out var a) ? a.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!) : [];
            return new LanguageInput(slots, languages, aliases);
        }

        public bool TrySet(string language)
        {
            var known = new SortedDictionary<int, string>();
            foreach (var one in language.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (GigaAmLanguages.TrySlot(languages, aliases, one, out var code) is { } slot)
                    known[slot] = code;
            }

            if (known.Count == 0)
                return false;
            float[]? vector = null;
            if (!known.ContainsKey(0))
            {
                vector = new float[slots];
                foreach (int slot in known.Keys)
                    vector[slot] = 1f / known.Count;
            }

            // A new array each time: a run on another thread may still read the old one.
            (_vector, Code) = (vector, vector is null ? "auto" : string.Join(',', known.Values));
            return true;
        }

        public void Add(List<string> names, List<OrtValue> values)
        {
            if (_vector is not { } vector)
                return;
            names.Add(Name);
            values.Add(OrtValue.CreateTensorValueFromMemory(vector, [1, vector.Length]));
        }
    }

    // ------------------------------------------------------------------ //
    // Vocab / decoding                                                    //
    // ------------------------------------------------------------------ //

    private void LoadVocab(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            int sep = line.LastIndexOf(' ');
            if (sep <= 0) continue;
            if (!int.TryParse(line[(sep + 1)..], out int id)) continue;

            var raw = line[..sep];
            if (raw.StartsWith('▁'))
                _wordStartIds.Add(id);

            // Special tokens (<unk>, <pad>, <|nospeech|>, ...) carry no text; <blk> keeps its
            // name because the blank id is located by it.
            _vocab[id] = raw == "<blk>" || !(raw.StartsWith('<') && raw.EndsWith('>'))
                ? raw.Replace("▁", " ") // ▁ -> space
                : "";
        }
    }

    /// <summary>A number nested one level deep in config.json (<c>{"section": {"key": 0.64}}</c>), or null when absent or not a number.</summary>
    internal static double? LoadConfigDouble(string path, string section, string key)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty(section, out var sec) && sec.ValueKind == System.Text.Json.JsonValueKind.Object
                && sec.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetDouble(out double d) && d >= 0 && d <= 10)
                return d;
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    private static int LoadMaxTokensPerStep(string path) => LoadConfigInt(path, "max_tokens_per_step", 10);

    private static int LoadConfigInt(string path, string key, int fallback)
    {
        if (!File.Exists(path)) return fallback;
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.TryGetProperty(key, out var v) && v.TryGetInt32(out int n))
            return n;
        return fallback;
    }

    /// <summary>Channel count (axis 1) of a [batch, channels, time] graph output, or the fallback when the graph leaves it dynamic.</summary>
    internal static int ReadDim(NodeMetadata metadata, int fallback) =>
        metadata.Dimensions.Length >= 2 && metadata.Dimensions[1] > 0 ? metadata.Dimensions[1] : fallback;

    private string Detokenize(IReadOnlyList<int> ids)
    {
        var sb = new StringBuilder(ids.Count * 4);
        foreach (var id in ids)
            if (_vocab.TryGetValue(id, out var token))
                sb.Append(token);
        // Port of onnx-asr DECODE_SPACE_PATTERN: \A\s|\s\B|(\s)\b
        return DecodeSpacePattern.Replace(sb.ToString(), m => m.Groups[1].Success ? " " : "");
    }

    private static int ArgMax(ReadOnlySpan<float> values, int offset, int count)
    {
        int best = 0;
        float bestVal = float.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            float v = values[offset + i];
            if (v > bestVal)
            {
                bestVal = v;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// True when <paramref name="modelDir"/> contains a parakeet-tdt ONNX export
    /// (<c>config.json</c> with <c>model_type: "nemo-conformer-tdt"</c>), as
    /// opposed to a Nemotron export (<c>genai_config.json</c>).
    /// </summary>
    public static bool IsParakeetTdtModel(string modelDir)
    {
        if (string.IsNullOrWhiteSpace(modelDir)) return false;
        var config = Path.Combine(modelDir, "config.json");
        if (!File.Exists(config)) return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(config));
            return doc.RootElement.TryGetProperty("model_type", out var t)
                && t.GetString() == "nemo-conformer-tdt";
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _preprocessor.Dispose();
        _encoder.Dispose();
        _decoderJoint.Dispose();
    }
}
