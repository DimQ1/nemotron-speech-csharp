namespace SpeechLib.Audio;

/// <summary>
/// Universal Decorator that adds voice-activity gating to ANY
/// <see cref="IStreamingSpeechRecognizer"/> (Parakeet today, any future model).
/// When VAD is enabled, audio windows scored as silence are dropped before
/// reaching the inner recognizer — saving encoder CPU during pauses. A short
/// pre-speech buffer and trailing hangover keep word edges intact.
///
/// Speech forwarding is transparent: while speech is active the inner
/// recognizer receives the exact same stream it would without the wrapper.
/// </summary>
public sealed class VadSpeechRecognizer : IStreamingSpeechRecognizer, ILanguageConfigurable, ITranslationConfigurable, IRuntimeConfigurable
{
    private readonly IStreamingSpeechRecognizer _inner;
    private readonly IVadFilter _vad;
    private readonly List<float> _preSpeech = new();
    private readonly int _preSpeechSamples;
    private readonly int _hangoverWindows;
    private readonly bool _allowDisable;
    private readonly AutomaticGainControl? _gain;
    private bool _vadEnabled = true;
    private bool _inSpeech;
    private int _silenceWindows;
    private bool _disposed;
    private readonly int _hangoverMs;

    /// <param name="inner">The recognizer being gated.</param>
    /// <param name="vad">The voice-activity detector (owned by this wrapper).</param>
    /// <param name="preSpeechMs">Audio kept before speech onset to preserve the first phoneme.</param>
    /// <param name="hangoverMs">Silence tolerated after speech before gating again (keeps trailing words).</param>
    /// <param name="allowDisable">
    /// False for a recognizer that needs the gate to work (GigaAM-Multilingual stops emitting text after a pause inside one stream): the
    /// gate then is the segmentation, and <see cref="TrySetVad"/> refuses to turn it off.
    /// </param>
    /// <param name="gain">
    /// Gain control applied to the input before the detector and the recognizer see it (a quiet microphone or recording is raised toward
    /// speech level, loud audio is never changed). The detector scores a -45 dBFS recording as silence, so the gain has to come first.
    /// </param>
    public VadSpeechRecognizer(
        IStreamingSpeechRecognizer inner,
        IVadFilter vad,
        int preSpeechMs = 250,
        int hangoverMs = 600,
        bool allowDisable = true,
        AutomaticGainControl? gain = null)
    {
        _allowDisable = allowDisable;
        _gain = gain;
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _vad = vad ?? throw new ArgumentNullException(nameof(vad));
        _preSpeechSamples = inner.SampleRate * preSpeechMs / 1000;
        _hangoverWindows = Math.Max(1, hangoverMs / 32); // 32 ms per VAD window
        _hangoverMs = hangoverMs;
    }

    /// <summary>Silence after speech that closes an utterance, in seconds (the hangover).</summary>
    public double HangoverSeconds => _hangoverMs / 1000.0;

    /// <summary>
    /// True when the most recent <see cref="ProcessAudio"/> call closed an utterance: the silence after speech was long enough, the inner
    /// recognizer was flushed and reset, and the text that call returned is the end of that utterance. A wrapper that reports utterances
    /// (<see cref="GatedUtteranceRecognizer"/>) reads it; it is false after every other call, and after <see cref="Flush"/>.
    /// </summary>
    public bool LastCallClosedUtterance { get; private set; }

    /// <summary>The recognizer being gated.</summary>
    public IStreamingSpeechRecognizer Inner => _inner;

    /// <inheritdoc />
    public int SampleRate => _inner.SampleRate;

    /// <inheritdoc />
    public int ChunkSamples => _inner.ChunkSamples;

    /// <inheritdoc />
    public int LastTokenCount => _inner.LastTokenCount;

    /// <summary>True when VAD gating is active (false = passthrough).</summary>
    public bool VadEnabled => _vadEnabled;

    /// <inheritdoc />
    public string? ProcessAudio(float[] chunk)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LastCallClosedUtterance = false;

        if (_gain is not null)
            chunk = _gain.Process(chunk);

        if (!_vadEnabled)
            return _inner.ProcessAudio(chunk);

        if (_vad.HasSpeech(chunk))
        {
            _silenceWindows = 0;

            if (!_inSpeech)
            {
                // Speech onset: flush the pre-speech ring so the first word is intact.
                _inSpeech = true;
                if (_preSpeech.Count > 0)
                {
                    // The pre-roll can complete a step of the inner recognizer: its text belongs in front of this chunk's.
                    var early = _inner.ProcessAudio(_preSpeech.ToArray());
                    var now = _inner.ProcessAudio(chunk);
                    return string.IsNullOrEmpty(early) ? now : early + now;
                }
            }
            return _inner.ProcessAudio(chunk);
        }

        // Silence in this batch.
        if (_inSpeech)
        {
            int windows = Math.Max(1, chunk.Length / SileroVadFilter.HopSamples);
            _silenceWindows += windows;
            if (_silenceWindows < _hangoverWindows)
                return _inner.ProcessAudio(chunk); // hangover: keep trailing words

            // Long enough silence: close the utterance. Flush the inner
            // recognizer so the buffered tail (last words) is emitted now,
            // then reset its streaming state for a clean next utterance.
            _inSpeech = false;
            _silenceWindows = 0;
            _preSpeech.Clear();
            _vad.Reset();
            var tail = _inner.Flush();
            _inner.ResetStreamingState();
            LastCallClosedUtterance = true;
            return tail;
        }

        // Between utterances: keep a short ring so the next onset has context.
        AppendRing(_preSpeech, chunk, _preSpeechSamples);
        return null;
    }

    /// <inheritdoc />
    public string? Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LastCallClosedUtterance = false;
        // Passthrough: forward the flush so the tail is never lost.
        if (!_vadEnabled)
            return _inner.Flush();

        // Gating: only forward if we were mid-utterance (audio reached the inner).
        return _inSpeech ? _inner.Flush() : null;
    }

    /// <inheritdoc />
    public void ResetStreamingState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _inSpeech = false;
        _silenceWindows = 0;
        LastCallClosedUtterance = false;
        _preSpeech.Clear();
        // A new stream starts the detector afresh: the recurrent state left by the end of the previous stream made Silero score the
        // first words of the next recording as silence (clips that began right after another one were dropped whole).
        _vad.Reset();
        _inner.ResetStreamingState();
    }

    /// <summary>Warms up the inner recognizer directly: the gate would hold a chunk of silence back from it.</summary>
    public void WarmUp()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _inner.WarmUp();
        ResetStreamingState();
    }

    // ---- IRuntimeConfigurable ----

    /// <inheritdoc />
    public bool TrySetVad(bool enabled)
    {
        if (!_allowDisable && !enabled) return false;
        if (_vadEnabled == enabled) return true;
        _vadEnabled = enabled;

        // Re-entering passthrough or gating: reset streaming state for a clean cut.
        _inSpeech = false;
        _silenceWindows = 0;
        _preSpeech.Clear();
        _vad.Reset();
        return true;
    }

    /// <inheritdoc />
    public bool TrySetSearchOptions(int numBeams, double repetitionPenalty) =>
        (_inner as IRuntimeConfigurable)?.TrySetSearchOptions(numBeams, repetitionPenalty) == true;

    public bool TrySetLanguage(string language) =>
        (_inner as ILanguageConfigurable)?.TrySetLanguage(language) == true;

    public bool TrySetTranslation(bool enabled, string targetLanguage) =>
        (_inner as ITranslationConfigurable)?.TrySetTranslation(enabled, targetLanguage) == true;

    private static void AppendRing(List<float> ring, float[] chunk, int capacity)
    {
        if (capacity <= 0) return;
        ring.AddRange(chunk);
        int excess = ring.Count - capacity;
        if (excess > 0)
            ring.RemoveRange(0, excess);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vad.Dispose();
        // Do NOT dispose _inner: ownership stays with the caller (RecognitionService).
    }
}
