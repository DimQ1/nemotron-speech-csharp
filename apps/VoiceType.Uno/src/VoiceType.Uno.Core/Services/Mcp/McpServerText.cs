namespace VoiceType.Uno.Mcp;

/// <summary>
/// What the MCP server tells a client about VoiceType when it connects. A model reads it before it picks a tool, so it says what the
/// app is, which tool answers which request and what cannot be done. English on purpose, like the tool descriptions. Every client pays
/// for it in every conversation: keep it short. The long version is docs/voicetype.md.
/// </summary>
public static class McpServerText
{
    public const string AboutUrl = "https://github.com/DimQ1/nemotron-speech-csharp/blob/master/docs/voicetype.md";

    public const string Instructions =
        """
        VoiceType is a free, offline speech-to-text app that is running on the user's computer. It types speech into other programs, records and transcribes the microphone and the system audio (meetings, calls, videos), and keeps every recording in its History with timestamps, speakers and translations. Recognition runs on this computer; nothing is sent to a cloud service by VoiceType.

        Which tool for what:
        - A question about a past meeting, call or dictation: search_recordings (or list_recordings, newest first), then get_transcript. A long transcript is cut and says from which second to continue. list_speakers shows who spoke and for how long.
        - An audio file on this computer: transcribe_file returns the text and saves nothing; import_audio_files adds files to History and import_status follows the recognition. Both take absolute local paths, not URLs or network paths.
        - A live recording: start_recording, get_live_text, recording_status, stop_recording. It uses the audio source and the speech model selected in the app. Start a recording only when the user asked for it, because it captures the microphone or everything the computer plays.
        - rename_recording, rename_speaker and delete_recording change the user's data: ask first. A deletion can be undone in the app for a few seconds only.

        Good to know: speakers are called "Speaker 1", "Speaker 2" until the user names them. Recognition makes mistakes, mostly in names, numbers and rare terms, so say when a quote may be inexact. Choosing or downloading models, translation, summaries and settings are done by the user in the app, not through these tools.

        Features, platforms, speech models, privacy and common questions:
        """ + " " + AboutUrl;
}
