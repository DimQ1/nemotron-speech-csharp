namespace VoiceType.Uno.Services;

/// <summary>
/// Per-session observer of the decode loop (History: audio tee and segment timing).
/// All calls arrive on the decode thread, in order; the service's <c>Stopped</c> event
/// is raised after the last one.
/// </summary>
public interface IRecognitionTap
{
    /// <summary>A batch about to be recognized (recognizer sample rate, mono).</summary>
    void OnAudio(float[] batch);

    /// <summary>A batch of <paramref name="samples"/> dropped because capture is muted.</summary>
    void OnMuted(int samples);

    /// <summary>
    /// <paramref name="samples"/> of captured audio that were never recognized: recognition fell so far behind that the
    /// capture queue gave them up. Like muted audio they are not in the file, but the time passed; the default records them
    /// as a muted stretch so the timeline stays continuous.
    /// </summary>
    void OnAudioLost(long samples) => OnMuted((int)Math.Min(samples, int.MaxValue));

    /// <summary>The batch was recognized: its uncommitted tail and the raw text it committed.</summary>
    void OnStep(int samples, string? tail, string? committed);

    /// <summary>The stream was flushed at the end of the session.</summary>
    void OnFlush(string? committed);

    /// <summary>
    /// <see cref="OnStep(int, string?, string?)"/> with the decoder's word timings of the committed
    /// text (recognizers that provide them, seconds on the session's sample timeline); null otherwise.
    /// </summary>
    void OnStep(int samples, string? tail, string? committed, IReadOnlyList<SpeechLib.Models.WordTiming>? committedWords) =>
        OnStep(samples, tail, committed);

    /// <summary><see cref="OnFlush(string?)"/> with the decoder's word timings of the committed text.</summary>
    void OnFlush(string? committed, IReadOnlyList<SpeechLib.Models.WordTiming>? committedWords) => OnFlush(committed);

    /// <summary>
    /// <see cref="OnStep(int, string?, string?, IReadOnlyList{SpeechLib.Models.WordTiming}?)"/> that also says whether the committed text
    /// starts with the rest of the previous utterance's last word (<see cref="SpeechLib.StreamingResult.FinalContinuesPrevious"/>).
    /// </summary>
    void OnStep(int samples, string? tail, string? committed, IReadOnlyList<SpeechLib.Models.WordTiming>? committedWords,
        bool committedContinuesPrevious) =>
        OnStep(samples, tail, committed, committedWords);

    /// <summary><see cref="OnFlush(string?, IReadOnlyList{SpeechLib.Models.WordTiming}?)"/> with the same flag.</summary>
    void OnFlush(string? committed, IReadOnlyList<SpeechLib.Models.WordTiming>? committedWords, bool committedContinuesPrevious) =>
        OnFlush(committed, committedWords);

    /// <summary>
    /// The audio source changed while recording (<c>Mic</c>, <c>Loopback</c> or <c>Mix</c>): everything delivered after
    /// this call comes from <paramref name="source"/>. In order with <see cref="OnAudio"/>.
    /// </summary>
    void OnSourceChanged(string source) { }
}
