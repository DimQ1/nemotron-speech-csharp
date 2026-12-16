using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace VoiceType.Uno.Mcp;

/// <summary>
/// The tools the MCP server offers (attribute shell over the Core tool classes, which hold the logic and the tests). A
/// <see cref="McpToolException"/> from the Core becomes a tool error with its message; anything unexpected becomes a generic tool error, never a
/// crash of the app. Every tool's annotations say what it does to the user's data: read-only, destructive, idempotent.
/// </summary>
[McpServerToolType]
internal sealed class VoiceTypeMcpTools(McpHistoryTools history, McpRecordingTools recording, McpFileTranscriber transcriber, McpImportTools import)
{
    // ── Read History ─────────────────────────────────────────────────────────

    [McpServerTool(Name = "list_recordings", Title = "List recordings", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the recordings in VoiceType's History, newest first, one page at a time. Each entry has the id, title, start time, duration, "
        + "languages, versions of the transcript (live, re-recognized, edited), translation languages and speaker count. Use the id with the other tools.")]
    public Task<string> ListRecordings(
        [Description("How many recordings to skip (for the next page). Default 0.")] int offset = 0,
        [Description("Page size, 1-100. Default 20.")] int limit = McpHistoryTools.DefaultPageSize) =>
        Run(() => history.ListRecordings(offset, limit));

    [McpServerTool(Name = "search_recordings", Title = "Search recordings", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds recordings whose title, current transcript, translations or speaker names contain every word of the query (case, accents and "
        + "punctuation are ignored). Returns the matching recordings newest first, with the first matching line and its time.")]
    public Task<string> SearchRecordings(
        [Description("Words to look for.")] string query,
        [Description("Most hits to return, 1-100. Default 20.")] int limit = McpHistoryTools.DefaultPageSize) =>
        Run(() => history.SearchRecordings(query, limit));

    [McpServerTool(Name = "get_transcript", Title = "Get a transcript", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the transcript of a recording as text, one line per segment: [hh:mm:ss] Speaker: text. Any version can be read (default: the "
        + "current one); speaker names appear when the version has a speaker layer; the translation, if any, follows each line. "
        + "Very long transcripts are cut with a note telling how to continue (fromSeconds).")]
    public Task<string> GetTranscript(
        [Description("Recording id from list_recordings or search_recordings.")] string recordingId,
        [Description("Transcript version id (v1, v2, ...). Default: the current version.")] string? versionId = null,
        [Description("Put [hh:mm:ss] in front of each line. Default true.")] bool includeTimestamps = true,
        [Description("Put the speaker's name in front of each line when the version has speakers. Default true.")] bool includeSpeakers = true,
        [Description("Add the translation under each line (the best available one, or the language named below). Default false.")] bool includeTranslation = false,
        [Description("Language code of the translation to add (ru, de, ...). Setting it implies includeTranslation.")] string? translationLanguage = null,
        [Description("Only segments that end after this many seconds. Default 0.")] double fromSeconds = 0,
        [Description("Only segments that start before this many seconds. Default: to the end.")] double? toSeconds = null) =>
        Run(() => history.GetTranscript(recordingId, versionId, includeTimestamps, includeSpeakers, includeTranslation, translationLanguage, fromSeconds, toSeconds));

    [McpServerTool(Name = "list_speakers", Title = "List speakers of a recording", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the speakers of a recording version: id, name (\"Speaker N\" until someone names them), talk time, share and number of turns. "
        + "Empty with a note when the version has no speaker layer yet.")]
    public Task<string> ListSpeakers(
        [Description("Recording id.")] string recordingId,
        [Description("Transcript version id. Default: the current version.")] string? versionId = null) =>
        Run(() => history.ListSpeakers(recordingId, versionId));

    // ── Transcribe a file ────────────────────────────────────────────────────

    [McpServerTool(Name = "transcribe_file", Title = "Transcribe an audio file", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Transcribes an audio file that is on this computer with the speech model currently selected in VoiceType and returns the text "
        + "right away. The file is only read; nothing is saved to History (use import_audio_files to keep the file as a History recording). "
        + "WAV works everywhere (Ogg Opus too); MP3, M4A and FLAC work on Windows. Can take a while for a long file "
        + "(about the length of the audio divided by 5 to 20, depending on the model) and reports progress. One file at a time.")]
    public async Task<string> TranscribeFile(
        [Description("Absolute path of the audio file on this computer.")] string path,
        [Description("Language code (en, ru, de, ...) or auto. Default auto.")] string language = "auto",
        [Description("Label who speaks (Speaker 1, Speaker 2, ...) if the speaker-detection model is installed. Default false.")] bool speakers = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // One notification per 2 percent (the recognizer reports every chunk, hundreds of times for a long file).
        var lastReported = -1.0;
        var relay = progress is null
            ? null
            : new Progress<double>(f =>
            {
                if (f < 1 && f - lastReported < 0.02)
                    return;
                lastReported = f;
                progress.Report(new ProgressNotificationValue
                {
                    Progress = (float)Math.Round(f * 100, 1),
                    Total = 100,
                    Message = f < 0.85 || !speakers ? "Recognizing speech" : "Detecting speakers",
                });
            });
        return await Run(() => transcriber.TranscribeAsync(path, language, speakers, relay, cancellationToken));
    }

    // ── Import audio files into History ──────────────────────────────────────

    [McpServerTool(Name = "import_audio_files", Title = "Import audio files into History", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Imports audio files that are on this computer into VoiceType's History, exactly like Menu > Import audio files: every file is "
        + "re-encoded into the app's own audio format (the original is only read, never changed or referenced), becomes a History recording "
        + "titled by its file name, and is queued for recognition with the selected speech model; speaker detection and chat preparation follow "
        + "as the app's settings say. Returns the new recording ids and job ids at once; the recognition runs in the background, one file after "
        + "another: follow it with import_status, read the text with get_transcript. Unlike transcribe_file this saves to History and does not "
        + "return the text. Importing the same file twice makes two recordings. WAV works everywhere (Ogg Opus too); MP3, M4A, FLAC and WMA work on Windows.")]
    public Task<string> ImportAudioFiles(
        [Description("Absolute paths of the audio files on this computer (at most 50). Network and device paths are refused.")] string[] paths,
        [Description("'sequential' = one job (one Queue card) per file, queued as each file is saved; 'batch' = all files one batch (one Queue card) "
            + "that is paused or cancelled as a whole. Default: the app's setting (Settings > History > Import).")] string? mode = null,
        [Description("Recognition language code (en, ru, de, ...) or auto. Default: the app's language setting.")] string? language = null,
        CancellationToken cancellationToken = default) =>
        Run(() => import.ImportAsync(paths, mode, language, cancellationToken));

    [McpServerTool(Name = "import_status", Title = "Status of imported recordings", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Shows how the recordings made by import_audio_files (or the menu's Import audio files) are doing: waiting, recognizing (with percent), "
        + "detecting speakers, done, or failed with the reason. Without ids it lists imports that are unfinished, failed or less than two hours old.")]
    public Task<string> ImportStatus(
        [Description("Recording ids returned by import_audio_files. Default: the recent and unfinished imports.")] string[]? recordingIds = null) =>
        Run(() => import.Status(recordingIds));

    // ── Change History ───────────────────────────────────────────────────────

    [McpServerTool(Name = "rename_recording", Title = "Rename a recording", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Sets the title of a recording (what the History list shows). Replaces a title the user or the auto-titler gave.")]
    public Task<string> RenameRecording(
        [Description("Recording id.")] string recordingId,
        [Description("The new title.")] string title) =>
        Run(() => history.RenameRecording(recordingId, title));

    [McpServerTool(Name = "rename_speaker", Title = "Rename a speaker", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Gives a speaker of a recording a name, e.g. \"Anna\". Two speakers of one recording cannot have the same name: if the name is taken "
        + "the tool returns an error and changes nothing.")]
    public Task<string> RenameSpeaker(
        [Description("Recording id.")] string recordingId,
        [Description("The speaker's id from list_speakers, or its current name.")] string speaker,
        [Description("The new name.")] string newName,
        [Description("Transcript version whose speaker layer to use. Default: the current version.")] string? versionId = null) =>
        Run(() => history.RenameSpeaker(recordingId, speaker, newName, versionId));

    [McpServerTool(Name = "delete_recording", Title = "Delete a recording", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Deletes a recording from History: its text, versions, translations and audio. The user can undo it in the app for a few seconds; "
        + "after that it is gone for good. Ask the user before calling this.")]
    public Task<string> DeleteRecording(
        [Description("Recording id.")] string recordingId,
        CancellationToken cancellationToken = default) =>
        Run(() => history.DeleteRecordingAsync(recordingId, cancellationToken));

    // ── Control recording ────────────────────────────────────────────────────

    [McpServerTool(Name = "start_recording", Title = "Start recording", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Starts a live recording from the audio source chosen in VoiceType (microphone, system audio or both), exactly like pressing Record. "
        + "Does nothing if it is already recording. The recording is saved to History when stopped.")]
    public Task<string> StartRecording(CancellationToken cancellationToken = default) => Run(() => recording.StartAsync(cancellationToken));

    [McpServerTool(Name = "stop_recording", Title = "Stop recording", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Stops the live recording. Returns the id of the History recording it was saved as. Does nothing if nothing is recording.")]
    public Task<string> StopRecording(CancellationToken cancellationToken = default) => Run(() => recording.StopAsync(cancellationToken));

    [McpServerTool(Name = "recording_status", Title = "Recording status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Whether VoiceType is recording now, for how long, with which model and audio source, and the id of the History recording being written.")]
    public Task<string> RecordingStatus(CancellationToken cancellationToken = default) => Run(() => recording.StatusAsync(cancellationToken));

    [McpServerTool(Name = "get_live_text", Title = "Get the live transcript", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the text recognized so far in the current (or last) recording, as the main screen shows it. Call it repeatedly while "
        + "recording to follow along.")]
    public Task<string> GetLiveText(
        [Description("Return only the last this many characters. Default and maximum 20000.")] int lastCharacters = McpRecordingTools.MaxLiveCharacters,
        CancellationToken cancellationToken = default) =>
        Run(() => recording.LiveTextAsync(lastCharacters, cancellationToken));

    // ── Error mapping ────────────────────────────────────────────────────────

    private static Task<string> Run(Func<string> work) => Run(() => Task.FromResult(work()));

    private static async Task<string> Run(Func<Task<string>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (McpToolException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not McpException)
        {
            // The message is useful to the model and holds no secret: paths and the exception text of our own services.
            throw new McpException($"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
