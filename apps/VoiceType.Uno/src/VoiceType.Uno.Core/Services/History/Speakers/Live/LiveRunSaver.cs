using SpeechLib.Diarization;

namespace VoiceType.Uno.History;

/// <summary>A live run written to a recording.</summary>
/// <param name="RunId">The run (<c>r1</c> for a first run).</param>
/// <param name="LayerId">The layer of the version it labelled; null when the recording had no version to label.</param>
public sealed record SavedLiveRun(string RunId, string? LayerId);

/// <summary>
/// Stores the finished live diarization as a run with <c>source: "live"</c> plus the speaker layer of the live version
/// (design §10.7: "after Stop the live run is saved as r1 together with the layer for v1"). Reuses the manifest and layer code of
/// the offline job: the run file is the same document, the layer comes from <see cref="SpeakerLayerBuilder"/>.
/// </summary>
public static class LiveRunSaver
{
    /// <summary>The version a live run labels: the live recognition result, <c>v1</c>.</summary>
    public const string LiveVersion = "v1";

    /// <returns>The saved run, or null when the live run is not complete (paused, failed) or the recording is gone.</returns>
    public static SavedLiveRun? Save(
        RecordingStore store, string recordingId, LiveSpeakerOutcome outcome, DiarizerModelRef model, LiveDiarizerOptions options, AppInfo app)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);
        var result = outcome.Result;
        if (!outcome.IsComplete || store.Get(recordingId) is not { } entry)
            return null;

        var document = new DiarizationRunDocument
        {
            DurationSec = Math.Round(result.DurationSeconds, 2),
            Turns = result.Turns.Select(t => new RunTurn
            {
                Start = Math.Round(t.Start, 3),
                End = Math.Round(t.End, 3),
                Speaker = t.Speaker,
                OverlapSec = t.OverlapSeconds > 0 ? Math.Round(t.OverlapSeconds, 3) : null,
            }).ToList(),
            Probs = RunProbabilityCodec.Pack(result.Timeline),
        };
        var post = PostProcessingOptions.Default;
        var spec = new DiarizationRunInfo
        {
            Source = DiarizationSources.Live,
            Model = new DiarizationModelInfo
            {
                Upstream = DiarizationModelLocator.UpstreamRepo,
                Folder = model.FolderName,
                Title = model.Title,
                Precision = model.Precision,
                Family = "Sortformer",
            },
            Mode = result.Mode,
            Post = new DiarizationPostInfo
            {
                Threshold = post.Threshold,
                MinSpeechSec = post.MinTurnSeconds,
                MinSilenceSec = post.MergeGapSeconds,
                MaxSpeakers = DiarizationConfig.NumSpeakers,
            },
            Settings = JsonValues.Settings(
                ("executionProvider", result.ExecutionProvider ?? "Cpu"),
                ("threads", options.Threads),
                ("disableThreadSpinning", options.DisableThreadSpinning)),
            App = app,
            Stats = new DiarizationRunStats
            {
                OverlapSec = Math.Round(result.Turns.Sum(t => t.OverlapSeconds), 2),
                Rtf = result.DurationSeconds > 0 ? Math.Round(result.BusySeconds / result.DurationSeconds, 3) : null,
                ElapsedSec = Math.Round(result.BusySeconds, 1),
            },
        };
        var run = store.AddDiarizationRun(recordingId, spec, document);

        var versionId = entry.Manifest.FindVersion(LiveVersion) is not null ? LiveVersion : entry.Manifest.CurrentVersion;
        if (versionId is null)
            return new SavedLiveRun(run.Id, null);

        var built = SpeakerLayerBuilder.Build(store.LoadDiarizationRun(recordingId, run.Id), store.LoadTranscript(recordingId, versionId), versionId);
        var layer = store.SaveSpeakerLayer(recordingId, new SpeakerLayerInfo
        {
            Version = versionId,
            Run = run.Id,
            Assigner = SpeakerLayerBuilder.AssignerVersion,
            WordTiming = built.WordTiming,
        }, built.Document);
        return new SavedLiveRun(run.Id, layer.Id);
    }
}

/// <summary>What to queue after a recording that ran with live labels (or without) was saved.</summary>
public enum LiveFollowUp
{
    /// <summary>Nothing: the live run is the speaker detection of this recording.</summary>
    None,
    /// <summary>The ordinary rules: <see cref="SpeakerAutomation"/> (After Stop detection, Reprocess chain).</summary>
    Automation,
    /// <summary>The offline run, when idle (low priority): the labels are missing or partial, or the offline run is more exact.</summary>
    OfflineRun,
}

public static class LiveFollowUpPolicy
{
    /// <param name="liveOutcome">The live labels of the session, null when they were off.</param>
    /// <param name="liveRunSaved">The live run was stored as a run of the recording.</param>
    public static LiveFollowUp Decide(LiveSpeakerOutcome? liveOutcome, bool liveRunSaved, SpeakerSettings speakers, ReprocessSettings reprocess)
    {
        ArgumentNullException.ThrowIfNull(speakers);
        ArgumentNullException.ThrowIfNull(reprocess);
        if (liveOutcome is null)
            return LiveFollowUp.Automation;
        // The labels are partial or absent: the offline run adds them whatever the After Stop setting says.
        if (liveOutcome.NeedsOfflineRun || !liveRunSaved)
            return LiveFollowUp.OfflineRun;
        if (reprocess.AutoNew)
            return LiveFollowUp.Automation; // the chain has its own diarize step
        return speakers.RediarizeAfterLive ? LiveFollowUp.OfflineRun : LiveFollowUp.None;
    }
}
