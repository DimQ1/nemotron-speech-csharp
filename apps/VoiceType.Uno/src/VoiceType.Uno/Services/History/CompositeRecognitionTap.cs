using SpeechLib.Models;

namespace VoiceType.Uno.Services;

/// <summary>
/// Several observers of one decode loop (History's audio tee and the live speaker labels). Every observer is called in order; one
/// that throws is dropped for the rest of the session and reported once, the others carry on. (<see cref="RecognitionService"/> drops
/// a tap that throws, which for one combined tap would silence the labels because of History or the other way round.)
/// </summary>
public sealed class CompositeRecognitionTap : IRecognitionTap
{
    private readonly IRecognitionTap?[] _taps;
    private readonly Action<IRecognitionTap, Exception> _failed;

    public CompositeRecognitionTap(IEnumerable<IRecognitionTap> taps, Action<IRecognitionTap, Exception> failed)
    {
        _taps = taps.ToArray();
        _failed = failed;
    }

    private void Each(Action<IRecognitionTap> call)
    {
        for (var i = 0; i < _taps.Length; i++)
        {
            var tap = _taps[i];
            if (tap is null)
                continue;
            try
            {
                call(tap);
            }
            catch (Exception ex)
            {
                _taps[i] = null;
                _failed(tap, ex);
            }
        }
    }

    public void OnAudio(float[] batch) => Each(t => t.OnAudio(batch));

    public void OnMuted(int samples) => Each(t => t.OnMuted(samples));

    public void OnAudioLost(long samples) => Each(t => t.OnAudioLost(samples));

    public void OnStep(int samples, string? tail, string? committed) => Each(t => t.OnStep(samples, tail, committed));

    public void OnStep(int samples, string? tail, string? committed, IReadOnlyList<WordTiming>? committedWords) =>
        Each(t => t.OnStep(samples, tail, committed, committedWords));

    public void OnStep(int samples, string? tail, string? committed, IReadOnlyList<WordTiming>? committedWords, bool committedContinuesPrevious) =>
        Each(t => t.OnStep(samples, tail, committed, committedWords, committedContinuesPrevious));

    public void OnFlush(string? committed) => Each(t => t.OnFlush(committed));

    public void OnFlush(string? committed, IReadOnlyList<WordTiming>? committedWords) => Each(t => t.OnFlush(committed, committedWords));

    public void OnFlush(string? committed, IReadOnlyList<WordTiming>? committedWords, bool committedContinuesPrevious) =>
        Each(t => t.OnFlush(committed, committedWords, committedContinuesPrevious));

    public void OnSourceChanged(string source) => Each(t => t.OnSourceChanged(source));
}

/// <summary><see cref="IRecognitionTap"/> over the live speaker labels: the batches and committed text of the decode loop.</summary>
public sealed class LiveSpeakerTap(VoiceType.Uno.History.LiveSpeakerSession session) : IRecognitionTap
{
    public void OnAudio(float[] batch) => session.OnAudio(batch);

    public void OnMuted(int samples)
    {
        // Muted audio is neither in the file nor in the diarizer: the timeline of both skips it.
    }

    public void OnStep(int samples, string? tail, string? committed) => session.OnStep(samples, tail, committed, null, false);

    public void OnStep(int samples, string? tail, string? committed, IReadOnlyList<WordTiming>? committedWords) =>
        session.OnStep(samples, tail, committed, committedWords, false);

    public void OnStep(int samples, string? tail, string? committed, IReadOnlyList<WordTiming>? committedWords, bool committedContinuesPrevious) =>
        session.OnStep(samples, tail, committed, committedWords, committedContinuesPrevious);

    public void OnFlush(string? committed) => session.OnFlush(committed, null, false);

    public void OnFlush(string? committed, IReadOnlyList<WordTiming>? committedWords) => session.OnFlush(committed, committedWords, false);

    public void OnFlush(string? committed, IReadOnlyList<WordTiming>? committedWords, bool committedContinuesPrevious) =>
        session.OnFlush(committed, committedWords, committedContinuesPrevious);
}
