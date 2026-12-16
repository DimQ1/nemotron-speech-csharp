namespace VoiceType.Uno.Mcp;

/// <summary>The live recording as the main screen has it right now.</summary>
/// <param name="RecordingId">The History recording being written (null when History is off for this session or nothing records).</param>
/// <param name="StatusText">The main screen's status line (a start failure or a model problem is read from here).</param>
public sealed record McpRecordingSnapshot(
    bool IsRecording, bool IsMuted, bool IsModelLoading, bool IsModelDownloading, bool IsModelReady, TimeSpan Elapsed,
    string? AudioSource, string? Model, string? RecordingId, string LiveText, string StatusText);

/// <summary>
/// Start, stop and observe the live recording of the main screen, supplied by the app (the view model lives on the UI thread, so every member
/// hops there). Starting and stopping are the same actions as the Record button and the hotkey.
/// </summary>
public interface IMcpRecordingControl
{
    Task<McpRecordingSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);

    /// <summary>Starts recording like the Record button, waiting for a model that is still loading; the snapshot after the attempt.</summary>
    Task<McpRecordingSnapshot> StartAsync(CancellationToken cancellationToken);

    /// <summary>Stops like the Record button and waits until the recording has ended; the snapshot taken just BEFORE the stop (it names the recording).</summary>
    Task<McpRecordingSnapshot> StopAsync(CancellationToken cancellationToken);
}

/// <summary>The recording-control tools: formatting and the rules (start while recording and stop while idle are no-ops, not errors).</summary>
public sealed class McpRecordingTools
{
    /// <summary>The most of the live text one call returns (the end of it: that is what is new).</summary>
    public const int MaxLiveCharacters = 20_000;

    private readonly IMcpRecordingControl _control;

    public McpRecordingTools(IMcpRecordingControl control) =>
        _control = control ?? throw new ArgumentNullException(nameof(control));

    public async Task<string> StatusAsync(CancellationToken cancellationToken = default) =>
        McpJson.Serialize(Describe(await _control.GetSnapshotAsync(cancellationToken).ConfigureAwait(false), note: null));

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        var before = await _control.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (before.IsRecording)
            return McpJson.Serialize(Describe(before, "Already recording; nothing changed."));
        if (before.IsModelDownloading)
            throw new McpToolException("The speech model is still downloading; try again when it has finished (see status).");

        var after = await _control.StartAsync(cancellationToken).ConfigureAwait(false);
        if (!after.IsRecording)
        {
            var why = string.IsNullOrWhiteSpace(after.StatusText) ? "the speech model is not ready" : after.StatusText;
            throw new McpToolException($"Recording did not start: {why}");
        }
        return McpJson.Serialize(Describe(after, "Recording started."));
    }

    public async Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        var before = await _control.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (!before.IsRecording)
            return McpJson.Serialize(Describe(before, "Not recording; nothing changed."));

        var named = await _control.StopAsync(cancellationToken).ConfigureAwait(false);
        var after = await _control.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (after.IsRecording)
            throw new McpToolException("The recording did not stop in time; check the app.");

        // The snapshot before the stop names the recording that is now being saved to History.
        var note = named.RecordingId is { } id
            ? $"Recording stopped. It is saved to History as recording {id} (the transcript is final within a few seconds)."
            : "Recording stopped. History is off for this session, so nothing was saved.";
        return McpJson.Serialize(Describe(after with { RecordingId = named.RecordingId, Elapsed = named.Elapsed }, note));
    }

    /// <summary>The text of the transcript field: what has been recognized so far (the last <paramref name="lastCharacters"/> characters).</summary>
    public async Task<string> LiveTextAsync(int lastCharacters = MaxLiveCharacters, CancellationToken cancellationToken = default)
    {
        lastCharacters = lastCharacters <= 0 ? MaxLiveCharacters : Math.Min(lastCharacters, MaxLiveCharacters);
        var snapshot = await _control.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var text = snapshot.LiveText ?? "";
        if (text.Length > lastCharacters)
            text = text[^lastCharacters..];
        return McpJson.Serialize(new McpLiveText(snapshot.IsRecording, text, text.Length));
    }

    private static McpRecordingStatus Describe(McpRecordingSnapshot s, string? note)
    {
        var state = s.IsRecording ? (s.IsMuted ? "recording (muted)" : "recording")
            : s.IsModelDownloading ? "downloading the speech model"
            : s.IsModelLoading ? "loading the speech model"
            : s.IsModelReady ? "idle" : "idle (speech model not loaded yet)";
        return new McpRecordingStatus(
            s.IsRecording, s.IsMuted, s.IsModelReady, state, Math.Round(s.Elapsed.TotalSeconds, 1), s.AudioSource, s.Model, s.RecordingId,
            note ?? (s.IsRecording ? null : string.IsNullOrWhiteSpace(s.StatusText) ? null : s.StatusText));
    }
}
