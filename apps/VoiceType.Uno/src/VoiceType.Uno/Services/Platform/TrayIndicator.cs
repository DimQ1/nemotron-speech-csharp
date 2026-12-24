namespace VoiceType.Uno.Services.Platform;

/// <summary>
/// Tray/taskbar recording indicator (desktop heads: Services/Meetings); elsewhere <see cref="NullTrayIndicator"/>.
/// </summary>
public interface ITrayIndicator : IDisposable
{
    /// <summary>Raised when the user activates (clicks) the tray icon.</summary>
    event Action? Activated;

    /// <summary>Register the tray icon with the desktop environment.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Reflect recording state in the tray icon status/tooltip.</summary>
    void SetRecording(bool isRecording);
}

/// <summary>Null Object for platforms without a tray backend.</summary>
public sealed class NullTrayIndicator : ITrayIndicator
{
    public event Action? Activated { add { } remove { } }
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public void SetRecording(bool isRecording) { }
    public void Dispose() { }
}
