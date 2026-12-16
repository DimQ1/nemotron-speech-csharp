using System.Globalization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Mcp;

/// <summary>
/// <c>import_audio_files</c> and <c>import_status</c>: the menu's "Import audio files" for an MCP client. Same path rules as <c>transcribe_file</c>
/// (absolute local path, no network or device paths: <see cref="McpFileTranscriber.ValidatePath"/>), then the same <see cref="AudioImportCoordinator"/>
/// as the menu, so the files become ordinary History recordings queued for recognition through the job queue, visible on the Queue page too.
/// </summary>
public sealed class McpImportTools
{
    /// <summary>Most files in one call (each is decoded one after another before the call returns).</summary>
    public const int MaxFilesPerCall = 50;

    /// <summary>Without ids, <c>import_status</c> lists imports that are unfinished, failed or newer than this.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromHours(2);

    private readonly AudioImportCoordinator _coordinator;
    private readonly JobQueue _queue;
    private readonly RecordingStore _store;
    private readonly TimeProvider _time;

    public McpImportTools(AudioImportCoordinator coordinator, JobQueue queue, RecordingStore store, TimeProvider? time = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The mode argument: null / empty / <c>default</c> = the History setting.</summary>
    public static AudioImportMode? ParseMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return null;
        return mode.Trim().ToLowerInvariant() switch
        {
            "default" or "setting" or "settings" => null,
            "sequential" or "one_by_one" or "one-by-one" or "separate" => AudioImportMode.Sequential,
            "batch" => AudioImportMode.Batch,
            _ => throw new McpToolException($"mode '{mode}' is not known. Use 'sequential' (one job per file), 'batch' (one batch for all files) or leave it out for the app's setting."),
        };
    }

    public async Task<string> ImportAsync(IReadOnlyList<string>? paths, string? mode, string? language, CancellationToken cancellationToken = default)
    {
        if (paths is null || paths.Count == 0)
            throw new McpToolException("paths is required: a list of absolute paths of audio files on this computer.");
        if (paths.Count > MaxFilesPerCall)
            throw new McpToolException($"At most {MaxFilesPerCall} files per call (got {paths.Count}); split the list.");
        var wanted = ParseMode(mode);

        var accepted = new List<ImportCandidate>();
        var rejected = new List<McpImportRejected>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var path in paths)
        {
            try
            {
                var full = McpFileTranscriber.ValidatePath(path);
                if (seen.Add(full))
                    accepted.Add(new ImportCandidate(full));
            }
            catch (McpToolException ex)
            {
                rejected.Add(new McpImportRejected(path ?? "", ex.Message));
            }
        }
        if (accepted.Count == 0)
            throw new McpToolException("Nothing to import: " + string.Join(" ", rejected.Select(r => $"{r.Path}: {r.Error}")));

        AudioImportResult result;
        try
        {
            result = await _coordinator.ImportAsync(accepted, wanted, language, cancellationToken).ConfigureAwait(false);
        }
        catch (AudioImportException ex)
        {
            throw new McpToolException(ex.Message);
        }

        var imported = result.Imported
            .Select(f => new McpImportedFile(f.Path, f.RecordingId, f.Title, f.DurationSeconds, f.JobIds))
            .ToList();
        var failed = rejected.Concat(result.Failed.Select(f => new McpImportRejected(f.Path, f.Reason))).ToList();
        var note = imported.Count == 0
            ? "No file could be imported; see failed."
            : $"{imported.Count} file(s) saved to History as recordings and queued for recognition ({(result.Mode == AudioImportMode.Batch ? "one batch" : "one job chain per file")}). "
              + "They are recognized one after another in the background; call import_status to follow the progress, get_transcript when a recording is done.";
        return McpJson.Serialize(new McpImportResult(
            result.Mode == AudioImportMode.Batch ? "batch" : "sequential", result.BatchId, imported, failed, note));
    }

    /// <summary>Where the imported recordings are: waiting, running (which step, how far), done, failed with the reason.</summary>
    /// <param name="recordingIds">Null or empty = imports that are unfinished, failed, or less than two hours old.</param>
    public string Status(IReadOnlyList<string>? recordingIds)
    {
        var jobs = _queue.Jobs;
        var now = _time.GetUtcNow();
        var entries = new List<(DateTimeOffset ImportedAt, McpImportEntry Entry)>();
        var wanted = recordingIds is { Count: > 0 };

        IEnumerable<RecordingEntry> candidates;
        if (wanted)
        {
            candidates = recordingIds!.Distinct(StringComparer.Ordinal).Select(id => _store.Get(id.Trim())
                ?? throw new McpToolException($"Recording '{id}' was not found. Use list_recordings to see the ids."));
        }
        else
        {
            candidates = _store.LoadAll().Recordings.Where(e => e.Manifest.Import is not null);
        }

        foreach (var entry in candidates)
        {
            var manifest = entry.Manifest;
            if (manifest.Import is null)
                throw new McpToolException($"Recording {manifest.Id} was not imported from a file (it is a live recording); import_status only covers imports.");
            var own = jobs.Where(j => j.RecordingId == manifest.Id).ToList();
            var described = Describe(manifest, own);
            if (!wanted)
            {
                var recent = now - manifest.Import.ImportedAt <= RecentWindow;
                var open = described.State is not ("done" or "cancelled");
                if (!recent && !open)
                    continue;
            }
            entries.Add((manifest.Import.ImportedAt, described));
        }

        var snapshot = _coordinator.Snapshot;
        string? progress = snapshot.Progress is { } p
            ? string.Create(CultureInfo.InvariantCulture, $"{(p.Stage == ImportStage.Saving ? "saving" : "reading")} file {p.Index} of {p.Total}: {p.FileName}")
            : null;
        var unfinished = entries.Count(e => e.Entry.State is not ("done" or "cancelled" or "failed" or "not recognized"));
        var note = entries.Count == 0 ? "No imported recordings to report." : null;
        return McpJson.Serialize(new McpImportStatus(snapshot.IsRunning, progress, unfinished, entries.OrderByDescending(e => e.ImportedAt).Select(e => e.Entry).ToList(), note));
    }

    internal static McpImportEntry Describe(RecordingManifest manifest, IReadOnlyList<HistoryJob> jobs)
    {
        var rows = jobs.Select(j => new McpImportJob(j.Id, StepOf(j.Kind), StateOf(j), Math.Round(j.Progress * 100, 1), j.Error)).ToList();
        var running = jobs.FirstOrDefault(j => j.State == JobState.Running);
        var failed = jobs.FirstOrDefault(j => j.State == JobState.Failed);
        var unfinished = jobs.Where(j => !j.IsFinished).ToList();

        string state;
        double percent;
        string? error = null;
        if (running is not null)
        {
            state = RunningText(running.Kind);
            percent = Math.Round(running.Progress * 100, 1);
        }
        else if (failed is not null)
        {
            state = "failed";
            percent = Math.Round(failed.Progress * 100, 1);
            error = failed.Error;
        }
        else if (unfinished.Count > 0)
        {
            var paused = unfinished.All(j => j.State == JobState.Paused);
            state = paused ? "paused" : "waiting";
            percent = Math.Round(unfinished[0].Progress * 100, 1);
        }
        else if (manifest.Versions.Count > 0)
        {
            state = "done";
            percent = 100;
        }
        else
        {
            state = jobs.Count > 0 && jobs.All(j => j.State == JobState.Cancelled) ? "cancelled" : "not recognized";
            percent = 0;
        }

        var batchId = jobs.Select(j => j.BatchId).FirstOrDefault(b => b is not null);
        return new McpImportEntry(
            manifest.Id, manifest.EffectiveTitle, manifest.Import?.FileName, state, percent, error, batchId, rows,
            manifest.Current?.Stats?.Words, Math.Round(HistoryUiFormat.DurationSeconds(manifest), 1));
    }

    private static string StepOf(HistoryJobKind kind) => kind switch
    {
        HistoryJobKind.Rerecognize => "recognize",
        HistoryJobKind.Diarize => "detect speakers",
        HistoryJobKind.Analyze => "analyze",
        HistoryJobKind.Summarize => "summarize",
        HistoryJobKind.AutoTitle => "title",
        HistoryJobKind.Translate => "translate",
        _ => "unknown",
    };

    private static string RunningText(HistoryJobKind kind) => kind switch
    {
        HistoryJobKind.Rerecognize => "recognizing",
        HistoryJobKind.Diarize => "detecting speakers",
        HistoryJobKind.Analyze => "analyzing",
        HistoryJobKind.Summarize => "summarizing",
        _ => "working",
    };

    private static string StateOf(HistoryJob job) => job.State switch
    {
        JobState.Queued or JobState.Waiting => "waiting",
        JobState.Running => "running",
        JobState.Paused => "paused",
        JobState.Completed => "done",
        JobState.Failed => "failed",
        JobState.Cancelled => "cancelled",
        _ => "unknown",
    };
}
