using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoiceType.Uno.Mcp;

/// <summary>An error a tool reports to the client as a tool error (the model reads the message and can react); never a crash.</summary>
public sealed class McpToolException(string message) : Exception(message);

// What the tools return as JSON text. Plain records: the model reads the property names, so they are written for it
// (camelCase, seconds as numbers, dates as ISO 8601 with offset).

public sealed record McpVersionInfo(
    string Id, string Kind, string CreatedAt, bool IsCurrent, string? Model, string? Language, int? Words, bool HasSpeakers, string? ParentVersion);

public sealed record McpRecordingInfo(
    string Id, string Title, string StartedAt, double DurationSeconds, string Duration, string State,
    IReadOnlyList<string> Languages, string? CurrentVersion, IReadOnlyList<McpVersionInfo> Versions,
    IReadOnlyList<string> TranslationLanguages, int SpeakerCount, bool HasAudio, string? Excerpt, string? ImportedFrom = null);

public sealed record McpRecordingList(int Total, int Offset, int Limit, IReadOnlyList<McpRecordingInfo> Recordings);

public sealed record McpSearchSegment(int Index, double StartSeconds, string Time, string Text, string? Speaker);

public sealed record McpSearchHit(
    string Id, string Title, string StartedAt, IReadOnlyList<string> MatchedIn, McpSearchSegment? Segment);

public sealed record McpSearchResult(string Query, int Total, int Returned, IReadOnlyList<McpSearchHit> Hits);

public sealed record McpSpeakerInfo(string Id, string Name, bool HasOwnName, double TalkSeconds, double TalkPercent, int Turns);

public sealed record McpSpeakerList(string RecordingId, string VersionId, bool HasSpeakerLayer, IReadOnlyList<McpSpeakerInfo> Speakers, string? Note);

public sealed record McpRecordingStatus(
    bool IsRecording, bool IsMuted, bool ModelReady, string State, double ElapsedSeconds, string? AudioSource, string? Model,
    string? RecordingId, string? Note);

public sealed record McpLiveText(bool IsRecording, string Text, int Characters);

public sealed record McpImportedFile(string Path, string RecordingId, string Title, double DurationSeconds, IReadOnlyList<string> JobIds);

public sealed record McpImportRejected(string Path, string Error);

public sealed record McpImportResult(
    string Mode, string? BatchId, IReadOnlyList<McpImportedFile> Imported, IReadOnlyList<McpImportRejected> Failed, string Note);

/// <summary>One queue job of an imported recording (<c>step</c>: recognize, detect speakers, analyze, summarize).</summary>
public sealed record McpImportJob(string JobId, string Step, string State, double Percent, string? Error);

/// <param name="State">waiting | recognizing | detecting speakers | analyzing | summarizing | paused | done | failed | cancelled | not recognized</param>
/// <param name="Percent">Progress of the step that runs now (0-100); 100 when done.</param>
public sealed record McpImportEntry(
    string RecordingId, string Title, string? FileName, string State, double Percent, string? Error, string? BatchId,
    IReadOnlyList<McpImportJob> Jobs, int? Words, double DurationSeconds);

public sealed record McpImportStatus(
    bool ImportRunning, string? ImportProgress, int Unfinished, IReadOnlyList<McpImportEntry> Recordings, string? Note);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(McpRecordingList))]
[JsonSerializable(typeof(McpSearchResult))]
[JsonSerializable(typeof(McpSpeakerList))]
[JsonSerializable(typeof(McpRecordingStatus))]
[JsonSerializable(typeof(McpLiveText))]
[JsonSerializable(typeof(McpImportResult))]
[JsonSerializable(typeof(McpImportStatus))]
internal sealed partial class McpJsonContext : JsonSerializerContext;

internal static class McpJson
{
    public static string Serialize(McpRecordingList value) => JsonSerializer.Serialize(value, McpJsonContext.Default.McpRecordingList);

    public static string Serialize(McpSearchResult value) => JsonSerializer.Serialize(value, McpJsonContext.Default.McpSearchResult);

    public static string Serialize(McpSpeakerList value) => JsonSerializer.Serialize(value, McpJsonContext.Default.McpSpeakerList);

    public static string Serialize(McpRecordingStatus value) => JsonSerializer.Serialize(value, McpJsonContext.Default.McpRecordingStatus);

    public static string Serialize(McpLiveText value) => JsonSerializer.Serialize(value, McpJsonContext.Default.McpLiveText);

    public static string Serialize(McpImportResult value) => JsonSerializer.Serialize(value, McpJsonContext.Default.McpImportResult);

    public static string Serialize(McpImportStatus value) => JsonSerializer.Serialize(value, McpJsonContext.Default.McpImportStatus);

}
