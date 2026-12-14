using System.Text;

namespace SpeechLib.Audio;

/// <summary>
/// Gives a recognizer behind a <see cref="VadSpeechRecognizer"/> the utterance view the apps expect
/// (<see cref="IUtteranceStreamingRecognizer"/>): the pause that makes the gate flush and reset the inner recognizer ends an utterance,
/// its text is reported as a <see cref="StreamingResult.Final"/>, and the next one starts a new sentence of the transcript.
/// </summary>
/// <remarks>
/// <para>Why it exists. A recognizer that needs the gate as its segmentation (GigaAM-Multilingual stops emitting text after a pause inside
/// one stream) writes every utterance from a fresh state: the text of the second one starts with no leading blank, so a consumer that
/// concatenates the plain <see cref="ProcessAudio"/> text of the gate glues the sentences together (<c>"... his house.The municipality"</c>).
/// Here the boundary is known, so the apps join the Finals with <see cref="UtteranceText"/> (a space after the closing mark of the
/// previous sentence) like for every other utterance recognizer, and the plain <see cref="ProcessAudio"/> text of a later utterance
/// starts with a blank for consumers that still concatenate.</para>
/// <para>The inner text of a step is final (a transducer does not revise), so the open utterance is <see cref="StreamingResult.Partial"/>
/// and, all of it, <see cref="StreamingResult.Stable"/>: what is typed live is never taken back. The gate (and its hangover) is
/// unchanged: audio and timing are what the plain gate gives.</para>
/// </remarks>
public sealed class GatedUtteranceRecognizer : IUtteranceStreamingRecognizer, ILanguageConfigurable, ITranslationConfigurable, IRuntimeConfigurable
{
    private readonly VadSpeechRecognizer _gate;
    private readonly bool _ownsInner;
    private readonly StringBuilder _open = new();
    private bool _separate;          // an earlier utterance of this stream had text: the next one starts with a blank in the plain output
    private bool _disposed;

    /// <param name="gate">The gate around the recognizer; this class takes it over (disposes it).</param>
    /// <param name="ownsInner">Also dispose the recognizer behind the gate (the gate itself never does).</param>
    public GatedUtteranceRecognizer(VadSpeechRecognizer gate, bool ownsInner = true)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _ownsInner = ownsInner;
    }

    /// <summary>The recognizer behind the gate.</summary>
    public IStreamingSpeechRecognizer Inner => _gate.Inner;

    /// <summary>The gate.</summary>
    public VadSpeechRecognizer Gate => _gate;

    public int SampleRate => _gate.SampleRate;

    public int ChunkSamples => _gate.ChunkSamples;

    public int LastTokenCount => _gate.LastTokenCount;

    /// <summary>The silence after speech that closes an utterance (the gate's hangover); the History timing reads it as the commit lag.</summary>
    public double StopHistoryEouSeconds => _gate.HangoverSeconds;

    /// <summary>Null: the text of the open utterance is only reported through <see cref="ProcessUtterance"/>.</summary>
    public string? PartialText => null;

    /// <summary>Plain streaming: the text this chunk added; a later utterance starts with a blank.</summary>
    public string? ProcessAudio(float[] chunk)
    {
        var step = Step(chunk, flush: false);
        return step.Delta;
    }

    public string? Flush() => Step(null, flush: true).Delta;

    public StreamingResult ProcessUtterance(float[] chunk) => Step(chunk, flush: false).Result;

    public StreamingResult FlushUtterance() => Step(null, flush: true).Result;

    public void ResetStreamingState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _open.Clear();
        _separate = false;
        _gate.ResetStreamingState();
    }

    /// <summary>Warms up the recognizer behind the gate (the gate would hold the silent chunk back) and starts a clean stream.</summary>
    public void WarmUp()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _gate.WarmUp();
        _open.Clear();
        _separate = false;
    }

    public bool TrySetLanguage(string language) => _gate.TrySetLanguage(language);

    public bool TrySetTranslation(bool enabled, string targetLanguage) => _gate.TrySetTranslation(enabled, targetLanguage);

    public bool TrySetVad(bool enabled) => _gate.TrySetVad(enabled);

    public bool TrySetSearchOptions(int numBeams, double repetitionPenalty) => _gate.TrySetSearchOptions(numBeams, repetitionPenalty);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _gate.Dispose();
        if (_ownsInner)
            _gate.Inner.Dispose();
    }

    private (string? Delta, StreamingResult Result) Step(float[]? chunk, bool flush)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string? text;
        bool closed;
        if (flush)
        {
            text = _gate.Flush();
            closed = true;               // the end of the stream ends the utterance
        }
        else
        {
            text = _gate.ProcessAudio(chunk ?? throw new ArgumentNullException(nameof(chunk)));
            closed = _gate.LastCallClosedUtterance;
        }

        string? delta = null;
        if (!string.IsNullOrEmpty(text))
        {
            // Plain consumers concatenate: the first text of a later utterance gets the blank a fresh stream does not write.
            var leading = _open.Length == 0 && _separate && !char.IsWhiteSpace(text[0]) ? " " : "";
            delta = leading + text;
            _open.Append(delta);
        }

        var utterance = _open.ToString().Trim();
        if (!closed)
        {
            // Everything the model said is final: the open utterance is both the partial and the stable text.
            var open = _open.ToString().TrimStart().TrimEnd();
            return (delta, new StreamingResult(open, null) { Stable = open });
        }

        _open.Clear();
        if (utterance.Length == 0)
            return (delta, new StreamingResult("", null) { Stable = "" });
        _separate = true;
        return (delta, new StreamingResult("", utterance) { Stable = "" });
    }
}
