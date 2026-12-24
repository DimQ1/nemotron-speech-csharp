using VoiceType.Uno.Mcp;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// What the MCP server (desktop heads, <c>Services/Mcp</c>) needs of the main screen beyond its public properties. Small and plain, so it
/// compiles in every head; Android and iOS simply never call it.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>How long the current recording has run (zero when idle).</summary>
    public TimeSpan SessionElapsed => _sessionOffset + _sessionClock.Elapsed;

    /// <summary>Id of the History recording the running session writes, or null (idle, or History is off for this session).</summary>
    public string? ActiveRecordingId => Volatile.Read(ref _historySession)?.RecordingId;

    /// <summary>
    /// Ends the running recording like the notification's Stop does: even while muted (the Record button would unmute first). Only the
    /// request is made here; <see cref="IsRecording"/> turns false when the capture has ended.
    /// </summary>
    public void StopRecordingFromRemote() => StopRecording();

    /// <summary>Brings the MCP server in line with the settings that were just applied (start, stop, or move to another port).</summary>
    private void ApplyMcpSettings(AppSettings applied)
    {
        if (App.Services.GetService<IMcpServerController>() is { } mcp)
            _ = mcp.ApplyAsync(applied.Mcp.Clone());
    }
}
