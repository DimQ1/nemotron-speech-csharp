#if DEBUG
using VoiceType.Uno.Meetings;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>
/// DEBUG test hook: <c>VOICETYPE_MEETING_FAKE=&lt;seconds&gt;</c> replaces the watcher with a pretended Zoom call that starts
/// after two seconds and lasts that long. The call only happens when the capture really is the file of
/// <c>VOICETYPE_FILE_AUDIO</c>: that hook falls back to the real devices when its file is missing, and a test must never
/// open them. Without the file nothing is watched at all.
/// </summary>
internal sealed class DebugMeetingSource(int seconds) : IAudioActivitySource
{
    private readonly CancellationTokenSource _stop = new();

    public static int? Requested =>
        int.TryParse(Environment.GetEnvironmentVariable("VOICETYPE_MEETING_FAKE"), out var s) && s > 0 ? s : null;

    /// <summary>The length of the pretended call for this capture: 0 (no call) unless it reads the file.</summary>
    public static int SecondsFor(SpeechLib.IAudioSourceFactory capture, int requested) =>
        capture is Audio.DebugFileAudioSourceFactory ? requested : 0;

    public event Action<IReadOnlyList<AudioClient>>? Changed;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _ = Task.Run(async () =>
        {
            if (seconds <= 0)
                return;
            try
            {
                await Task.Delay(2000, _stop.Token);
                Changed?.Invoke([new AudioClient(1, "Zoom", true, true), new AudioClient(1, "Zoom", false, true)]);
                await Task.Delay(seconds * 1000, _stop.Token);
                Changed?.Invoke([]);
            }
            catch (OperationCanceledException)
            {
            }
        }, cancellationToken);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        return ValueTask.CompletedTask;
    }
}
#endif
