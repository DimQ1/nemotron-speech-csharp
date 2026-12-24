namespace VoiceType.Uno.Meetings;

/// <summary>One program's audio stream as the system reports it: a capture or a playback stream of one process.</summary>
/// <param name="ProcessId">The process that owns the stream (0 when unknown).</param>
/// <param name="Name">Executable name without extension (Windows), bundle id (macOS), binary or application id (Linux).</param>
/// <param name="IsCapture">A microphone stream (false: playback).</param>
/// <param name="IsActive">The stream is running.</param>
public sealed record AudioClient(int ProcessId, string Name, bool IsCapture, bool IsActive);

/// <summary>
/// Reports which processes have audio streams, as whole snapshots (a lost event corrects itself with the next one). An
/// implementation only reads the audio system's state: it never opens a capture or playback stream.
/// </summary>
public interface IAudioActivitySource : IAsyncDisposable
{
    /// <summary>A new snapshot; raised on any thread.</summary>
    event Action<IReadOnlyList<AudioClient>>? Changed;

    Task StartAsync(CancellationToken cancellationToken = default);
}
