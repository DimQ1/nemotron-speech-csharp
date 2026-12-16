using System.Globalization;
using System.Text;
using System.Text.Json;
using VoiceType.Uno.History;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Mcp;

/// <summary>What <see cref="IMcpRecordingRemover.RemoveAsync"/> did.</summary>
/// <param name="UndoSeconds">How long the app keeps the recording restorable (its Undo window); 0 = gone at once.</param>
public sealed record McpRemoval(int UndoSeconds);

/// <summary>
/// Deletes a recording the way the app does (the History delete path: the folder, and the recording as a source of chats), supplied
/// by the app because it needs the UI thread and the chat store.
/// </summary>
public interface IMcpRecordingRemover
{
    Task<McpRemoval> RemoveAsync(string recordingId, CancellationToken cancellationToken);
}

/// <summary>
/// The History tools of the MCP server: list, search, read a transcript, list and rename speakers, rename and delete a recording. Pure
/// logic over <see cref="RecordingStore"/> (the same store the History screens use) and <see cref="ISpeakerService"/>, so it is tested
/// without ASP.NET or a UI. Every failure the model can fix is an <see cref="McpToolException"/> with a clear message.
/// </summary>
public sealed class McpHistoryTools
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// <summary>A transcript longer than this is cut (with a note how to continue): a client has to hold the result in a model's context.</summary>
    public const int MaxTranscriptCharacters = 120_000;

    public const int MaxNameLength = 80;

    private readonly RecordingStore _store;
    private readonly ISpeakerService? _speakers;
    private readonly IMcpRecordingRemover _remover;
    private readonly Func<string, bool> _isHidden;

    /// <param name="speakers">Null when the app has no speaker service (the speaker tools then say so).</param>
    /// <param name="isHidden">True for a recording waiting for its delete to commit (hidden from the History list too).</param>
    public McpHistoryTools(
        RecordingStore store, ISpeakerService? speakers, IMcpRecordingRemover remover, Func<string, bool>? isHidden = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _speakers = speakers;
        _remover = remover ?? throw new ArgumentNullException(nameof(remover));
        _isHidden = isHidden ?? (_ => false);
    }

    // ── Read ────────────────────────────────────────────────────────────────

    /// <summary>One page of recordings, newest first.</summary>
    public string ListRecordings(int offset = 0, int limit = DefaultPageSize)
    {
        offset = Math.Max(0, offset);
        limit = limit <= 0 ? DefaultPageSize : Math.Min(limit, MaxPageSize);

        var all = LoadVisible();
        var page = all.Skip(offset).Take(limit).Select(e => Describe(e.Manifest)).ToList();
        return McpJson.Serialize(new McpRecordingList(all.Count, offset, limit, page));
    }

    /// <summary>Recordings whose title, current transcript, translations or speaker names contain every word of <paramref name="query"/>.</summary>
    public string SearchRecordings(string query, int limit = DefaultPageSize)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new McpToolException("query must not be empty. Use list_recordings to browse without a search.");
        limit = limit <= 0 ? DefaultPageSize : Math.Min(limit, MaxPageSize);

        var documents = HistorySearch.BuildIndex(_store).Where(d => !_isHidden(d.RecordingId)).ToList();
        var hits = HistorySearch.Search(documents, query);
        var result = hits.Take(limit).Select(h => new McpSearchHit(
            h.Document.RecordingId,
            h.Document.Title,
            Iso(h.Document.StartedAt),
            MatchedFields(h.MatchedIn),
            h.Segment is null
                ? null
                : new McpSearchSegment(h.Segment.Index, Round(h.Segment.Start), TranscriptExport.FormatClock(h.Segment.Start), h.Segment.Text.Trim(), h.Segment.Speaker)))
            .ToList();
        return McpJson.Serialize(new McpSearchResult(query.Trim(), hits.Count, result.Count, result));
    }

    /// <summary>
    /// The transcript of a version as text: <c>[hh:mm:ss] Anna: text</c> per segment (timestamps and names optional), the translation under
    /// each line when asked, a header with the recording and version.
    /// </summary>
    /// <param name="versionId">Null = the current version.</param>
    /// <param name="translationLanguage">A language code (<c>ru</c>); null or empty = the translation <see cref="HistoryUiExport.PickTranslation"/> offers.</param>
    public string GetTranscript(
        string recordingId, string? versionId = null, bool includeTimestamps = true, bool includeSpeakers = true,
        bool includeTranslation = false, string? translationLanguage = null, double fromSeconds = 0, double? toSeconds = null)
    {
        var entry = RequireRecording(recordingId);
        var manifest = entry.Manifest;
        var version = RequireVersion(manifest, versionId);
        var transcript = LoadTranscript(manifest.Id, version.Id);

        var layer = includeSpeakers ? _speakers?.GetLayer(manifest.Id, version.Id) : null;
        var speakerNames = SpeakerExportOptions.From(layer, includeNames: true);

        TranslationDocument? translation = null;
        TranslationInfo? translationInfo = null;
        if (includeTranslation || !string.IsNullOrWhiteSpace(translationLanguage))
        {
            translationInfo = PickTranslation(manifest, version.Id, translationLanguage);
            if (translationInfo is null)
            {
                throw new McpToolException(string.IsNullOrWhiteSpace(translationLanguage)
                    ? $"Version {version.Id} of recording {manifest.Id} has no translation."
                    : $"Version {version.Id} of recording {manifest.Id} has no translation into '{translationLanguage}'. Available: {AvailableTranslations(manifest, version.Id)}.");
            }
            translation = LoadTranslation(manifest.Id, translationInfo.Id);
        }

        var window = Window(transcript, fromSeconds, toSeconds);
        var names = speakerNames.IncludeNames ? speakerNames.NameBySegment : null;

        var body = includeTimestamps
            ? TranscriptExport.ToText(window, translation, names)
            : PlainText(window, translation, names);

        var header = new StringBuilder();
        header.Append("# ").Append(manifest.EffectiveTitle).Append('\n');
        header.Append("Recording ").Append(manifest.Id).Append(" · ")
              .Append(manifest.StartedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" · ")
              .Append(HistoryUiFormat.Duration(HistoryUiFormat.DurationSeconds(manifest))).Append(" · version ").Append(version.Id)
              .Append(" (").Append(version.Kind).Append(')');
        if (HistoryUiFormat.ShortModel(version.Model) is { Length: > 0 } model)
            header.Append(" · ").Append(model);
        header.Append('\n');
        if (layer is not null && speakerNames.IncludeNames)
            header.Append("Speakers: ").Append(string.Join(", ", layer.People.Select(p => p.Name))).Append('\n');
        if (translationInfo is not null)
            header.Append("Translation: ").Append(translationInfo.TargetLanguage).Append('\n');
        header.Append('\n');

        var text = body;
        if (text.Length > MaxTranscriptCharacters)
        {
            var cut = text.LastIndexOf('\n', MaxTranscriptCharacters);
            text = text[..(cut > 0 ? cut : MaxTranscriptCharacters)];
            var lastSegment = window.Segments.LastOrDefault(s => text.Contains(TranscriptExport.FormatClock(s.Start), StringComparison.Ordinal));
            var resume = lastSegment is null ? "a later" : Round(lastSegment.End).ToString(CultureInfo.InvariantCulture);
            text += $"\n[Transcript cut after {MaxTranscriptCharacters:N0} characters. Call again with fromSeconds={resume} to continue.]\n";
        }
        else if (text.Length == 0)
        {
            text = fromSeconds <= 0 && toSeconds is null ? "[This transcript has no text.]\n" : "[No text in this time range.]\n";
        }
        return header + text;
    }

    /// <summary>The people of a version: id, name, talk time. Without a speaker layer the list is empty with a note how to get one.</summary>
    public string ListSpeakers(string recordingId, string? versionId = null)
    {
        var entry = RequireRecording(recordingId);
        var version = RequireVersion(entry.Manifest, versionId);
        var layer = _speakers?.GetLayer(entry.Manifest.Id, version.Id);
        if (layer is null)
        {
            var note = _speakers is null
                ? "This app has no speaker service."
                : !_speakers.IsModelAvailable
                    ? "Version has no speaker layer and the speaker-detection model is not installed (Models > Speakers in the app)."
                    : "This version has no speaker layer yet: run speaker detection on the recording in the app (History > Speakers).";
            return McpJson.Serialize(new McpSpeakerList(entry.Manifest.Id, version.Id, false, [], note));
        }

        var stats = layer.Stats.ToDictionary(s => s.PersonId, StringComparer.Ordinal);
        var directory = entry.Manifest.Speakers?.People.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var people = layer.People.Select(p =>
        {
            stats.TryGetValue(p.Id, out var stat);
            var hasName = directory is not null && directory.TryGetValue(p.Id, out var info) && !string.IsNullOrWhiteSpace(info.Name);
            return new McpSpeakerInfo(p.Id, p.Name, hasName, stat?.TalkSeconds ?? 0, stat?.Percent ?? 0, stat?.Turns ?? 0);
        }).OrderByDescending(p => p.TalkSeconds).ToList();
        return McpJson.Serialize(new McpSpeakerList(entry.Manifest.Id, version.Id, true, people, null));
    }

    // ── Change ──────────────────────────────────────────────────────────────

    /// <summary>Sets the title of a recording (what the History list shows). Returns the new title.</summary>
    public string RenameRecording(string recordingId, string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new McpToolException("title must not be empty.");
        title = title.Trim();
        if (title.Length > 200)
            throw new McpToolException("title is too long (200 characters at most).");
        var entry = RequireRecording(recordingId);
        if (entry.Manifest.State == RecordingStates.Recording)
            throw new McpToolException($"Recording {entry.Manifest.Id} is still being recorded; rename it after stopping.");

        var manifest = _store.Rename(entry.Manifest.Id, title);
        return $"Recording {manifest.Id} is now titled \"{manifest.EffectiveTitle}\".";
    }

    /// <summary>
    /// Renames a speaker of the current speaker layer of a version. <paramref name="speaker"/> is the speaker id from list_speakers or its
    /// current name. Two speakers of one recording never share a name: a clash is an error (merge them in the app instead).
    /// </summary>
    public string RenameSpeaker(string recordingId, string speaker, string newName, string? versionId = null)
    {
        if (string.IsNullOrWhiteSpace(newName))
            throw new McpToolException("newName must not be empty.");
        newName = newName.Trim();
        if (newName.Length > MaxNameLength)
            throw new McpToolException($"newName is too long ({MaxNameLength} characters at most).");
        if (_speakers is null)
            throw new McpToolException("This app has no speaker service.");
        if (string.IsNullOrWhiteSpace(speaker))
            throw new McpToolException("speaker must be a speaker id or name from list_speakers.");

        var entry = RequireRecording(recordingId);
        if (entry.Manifest.State == RecordingStates.Recording)
            throw new McpToolException($"Recording {entry.Manifest.Id} is still being recorded; rename speakers after stopping.");
        var version = RequireVersion(entry.Manifest, versionId);
        var layer = _speakers.GetLayer(entry.Manifest.Id, version.Id)
            ?? throw new McpToolException($"Version {version.Id} of recording {entry.Manifest.Id} has no speaker layer. Use list_speakers to see why.");

        var person = FindPerson(layer, speaker);
        if (SpeakerNaming.FindConflict(layer, person.Id, newName) is { } other)
        {
            throw new McpToolException(
                $"Another speaker of this recording is already called \"{other.Name}\" (id {other.Id}). Choose a different name; "
                + "to join two speakers, merge them in the app (History > Speakers).");
        }

        _speakers.RenamePerson(entry.Manifest.Id, person.Id, newName);
        return $"Speaker {person.Id} (\"{person.Name}\") of recording {entry.Manifest.Id} is now called \"{newName}\".";
    }

    /// <summary>Deletes a recording through the app's History delete (with its Undo window when the app offers one).</summary>
    public async Task<string> DeleteRecordingAsync(string recordingId, CancellationToken cancellationToken = default)
    {
        var entry = RequireRecording(recordingId);
        if (entry.Manifest.State == RecordingStates.Recording)
            throw new McpToolException($"Recording {entry.Manifest.Id} is still being recorded; stop the recording first.");

        var title = entry.Manifest.EffectiveTitle;
        McpRemoval removal;
        try
        {
            removal = await _remover.RemoveAsync(entry.Manifest.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            throw new McpToolException($"Recording {entry.Manifest.Id} could not be deleted: {ex.Message}");
        }

        return removal.UndoSeconds > 0
            ? $"Recording {entry.Manifest.Id} (\"{title}\") is deleted. The user can still undo it for {removal.UndoSeconds} seconds with Undo in the app's History."
            : $"Recording {entry.Manifest.Id} (\"{title}\") is deleted.";
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private List<RecordingEntry> LoadVisible() =>
        _store.LoadAll().Recordings.Where(e => !_isHidden(e.Id)).ToList(); // LoadAll sorts newest first

    private RecordingEntry RequireRecording(string recordingId)
    {
        if (string.IsNullOrWhiteSpace(recordingId))
            throw new McpToolException("recordingId is required (an id from list_recordings).");
        var id = recordingId.Trim();
        // The store looks a folder up by pattern from the id: only ids as the store makes them (hex) go in, never wildcards or paths.
        var entry = id.Length is > 0 and <= 32 && id.All(char.IsAsciiLetterOrDigit) && !_isHidden(id) ? _store.Get(id) : null;
        return entry ?? throw new McpToolException($"No recording with id '{recordingId}'. Use list_recordings or search_recordings to find ids.");
    }

    private static TranscriptVersion RequireVersion(RecordingManifest manifest, string? versionId)
    {
        if (string.IsNullOrWhiteSpace(versionId))
        {
            return manifest.Current
                ?? throw new McpToolException(manifest.Import is not null
                    ? $"Recording {manifest.Id} was imported from {manifest.Import.FileName} and has no transcript yet: it is waiting for recognition (see import_status)."
                    : $"Recording {manifest.Id} has no transcript version yet ({manifest.State}).");
        }
        return manifest.FindVersion(versionId.Trim())
            ?? throw new McpToolException(
                $"Recording {manifest.Id} has no version '{versionId}'. Versions: {string.Join(", ", manifest.Versions.Select(v => v.Id))}.");
    }

    private TranscriptDocument LoadTranscript(string recordingId, string versionId)
    {
        try
        {
            return _store.LoadTranscript(recordingId, versionId);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException)
        {
            throw new McpToolException($"The transcript {versionId} of recording {recordingId} could not be read: {ex.Message}");
        }
    }

    private TranslationDocument LoadTranslation(string recordingId, string translationId)
    {
        try
        {
            return _store.LoadTranslation(recordingId, translationId);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException)
        {
            throw new McpToolException($"The translation {translationId} of recording {recordingId} could not be read: {ex.Message}");
        }
    }

    private static TranslationInfo? PickTranslation(RecordingManifest manifest, string versionId, string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return HistoryUiExport.PickTranslation(manifest, versionId);
        return manifest.Translations
            .Where(t => t.SourceVersion == versionId && t.Status != TranslationStatuses.Failed
                        && string.Equals(t.TargetLanguage, language.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Status == TranslationStatuses.Complete ? 0 : 1)
            .ThenByDescending(t => t.CreatedAt)
            .FirstOrDefault();
    }

    private static string AvailableTranslations(RecordingManifest manifest, string versionId)
    {
        var languages = manifest.Translations
            .Where(t => t.SourceVersion == versionId && t.Status != TranslationStatuses.Failed)
            .Select(t => t.TargetLanguage).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return languages.Count == 0 ? "none" : string.Join(", ", languages);
    }

    private static SpeakerPerson FindPerson(SpeakerLayerView layer, string speaker)
    {
        var key = speaker.Trim();
        var byId = layer.People.FirstOrDefault(p => string.Equals(p.Id, key, StringComparison.Ordinal));
        if (byId is not null)
            return byId;
        var normalized = VoiceMath.NormalizeName(key);
        var byName = layer.People.Where(p => VoiceMath.NormalizeName(p.Name) == normalized).ToList();
        if (byName.Count == 1)
            return byName[0];
        var known = string.Join(", ", layer.People.Select(p => $"{p.Id} (\"{p.Name}\")"));
        throw new McpToolException(byName.Count > 1
            ? $"More than one speaker is called \"{speaker}\": use an id from list_speakers ({known})."
            : $"No speaker '{speaker}' in this version. Speakers: {known}.");
    }

    private static TranscriptDocument Window(TranscriptDocument transcript, double from, double? to)
    {
        if (from <= 0 && to is null)
            return transcript;
        var copy = new TranscriptDocument { Schema = transcript.Schema, Version = transcript.Version, Segments = [] };
        copy.Segments.AddRange(transcript.Segments.Where(s => s.End >= from && (to is null || s.Start < to)));
        copy.Text = TranscriptDocument.JoinSegments(copy.Segments);
        return copy;
    }

    /// <summary>The text of the segments, one per line, <c>Anna: text</c>; the translation on the next line.</summary>
    private static string PlainText(TranscriptDocument transcript, TranslationDocument? translation, IReadOnlyDictionary<int, string>? names)
    {
        var sb = new StringBuilder();
        foreach (var segment in transcript.Segments.Where(s => !string.IsNullOrWhiteSpace(s.Text)))
        {
            if (names is not null && names.TryGetValue(segment.Index, out var name) && !string.IsNullOrWhiteSpace(name))
                sb.Append(name.Trim()).Append(": ");
            sb.Append(segment.Text.Trim()).Append('\n');
            if (translation?.TextFor(segment.Index)?.Trim() is { Length: > 0 } translated)
                sb.Append("  ").Append(translated).Append('\n');
        }
        return sb.ToString();
    }

    private static McpRecordingInfo Describe(RecordingManifest manifest)
    {
        var current = manifest.Current;
        var languages = new[] { current?.Language?.Detected, current?.Language?.Requested }
            .Where(l => !string.IsNullOrWhiteSpace(l) && l != "auto").Select(l => l!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var versions = manifest.Versions.Select(v => new McpVersionInfo(
            v.Id, v.Kind, Iso(v.CreatedAt), v.Id == manifest.CurrentVersion,
            HistoryUiFormat.ShortModel(v.Model) is { Length: > 0 } model ? model : null,
            v.Language?.Detected ?? v.Language?.Requested,
            v.Stats?.Words, manifest.CurrentSpeakerLayer(v.Id) is not null, v.Parent)).ToList();
        var duration = HistoryUiFormat.DurationSeconds(manifest);
        var layer = current is null ? null : manifest.CurrentSpeakerLayer(current.Id);
        var speakerCount = layer is not null && manifest.Speakers is not null && manifest.Speakers.Map.TryGetValue(layer.Run, out var map)
            ? map.Values.Distinct(StringComparer.Ordinal).Count()
            : 0;
        return new McpRecordingInfo(
            manifest.Id, manifest.EffectiveTitle, Iso(manifest.StartedAt), Round(duration), HistoryUiFormat.Duration(duration), manifest.State,
            languages, manifest.CurrentVersion, versions,
            manifest.Translations.Where(t => t.Status != TranslationStatuses.Failed).Select(t => t.TargetLanguage)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            speakerCount, manifest.HasAudio, current?.Excerpt, manifest.Import?.FileName);
    }

    private static IReadOnlyList<string> MatchedFields(SearchField fields)
    {
        var result = new List<string>();
        if (fields.HasFlag(SearchField.Title)) result.Add("title");
        if (fields.HasFlag(SearchField.Transcript)) result.Add("transcript");
        if (fields.HasFlag(SearchField.Translation)) result.Add("translation");
        if (fields.HasFlag(SearchField.Chat)) result.Add("chat");
        if (fields.HasFlag(SearchField.Speaker)) result.Add("speaker");
        return result;
    }

    private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private static double Round(double seconds) => Math.Round(seconds, 2);
}
