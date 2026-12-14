using Xunit;
using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Tests.History.Live;

public class LiveRunSaverTests
{
    private static readonly AppInfo App = new() { Name = "VoiceType.Uno", Version = "2.0", Platform = "win-x64" };

    /// <summary>A finished live run over the fixture recording (six 4 s segments: speaker 0 on even ones, 1 on odd ones).</summary>
    private static LiveSpeakerOutcome Outcome(LiveStageState state = LiveStageState.Completed, double duration = 24)
    {
        var turns = SpeakerFixtures.Alternating(6);
        var rows = turns.Select(t => new RunTurn { Start = t.Start, End = t.End, Speaker = t.Speaker }).ToList();
        var result = new LiveDiarizationResult(
            state,
            turns.Select(t => new SpeakerTurn(t.Start, t.End, t.Speaker)).ToList(),
            RunProbabilityCodec.FromTurns(rows, duration),
            duration, BusySeconds: 4.8,
            new DiarizationModeInfo { Preset = "ncpp_v3_streaming", LatencySec = 1.12, SpkcacheLen = 264, FifoLen = 80, ChunkLen = 13, RightContext = 1, UpdatePeriod = 40 },
            "Cpu", state == LiveStageState.Paused ? 3.1 : null, MaxLagSeconds: 0.4, null);
        return new LiveSpeakerOutcome(result, []);
    }

    [Fact]
    public void Save_ShouldWriteRunR1AsLiveAndALayerForV1()
    {
        using var fx = new SpeakerFixtures();
        var id = fx.CreateRecording();

        var saved = LiveRunSaver.Save(fx.Store, id, Outcome(), LiveTestModel.Ref, new LiveDiarizerOptions(), App);

        Assert.NotNull(saved);
        Assert.Equal("r1", saved!.RunId);
        Assert.NotNull(saved.LayerId);
        var manifest = fx.Store.Get(id)!.Manifest;
        var run = Assert.Single(manifest.DiarizationRuns);
        Assert.Equal(DiarizationSources.Live, run.Source);
        Assert.Equal("diarization/r1.json", run.File);
        Assert.Equal("ncpp_v3_streaming", run.Mode!.Preset);
        Assert.Equal("nemotron-3-diarization-onnx-int8", run.Model!.Folder);
        Assert.Equal("Sortformer", run.Model.Family);
        Assert.Equal("VoiceType.Uno", run.App!.Name);
        Assert.Equal(2, run.Stats!.Speakers);
        Assert.Equal(0.2, run.Stats.Rtf!.Value, 3);
        Assert.Null(run.Stats.FellBehindAtSec);
        Assert.True(run.Settings!["disableThreadSpinning"].GetBoolean());
        Assert.Equal(4, run.Settings["threads"].GetInt32());

        var layer = Assert.Single(manifest.SpeakerLayers);
        Assert.Equal("v1", layer.Version);
        Assert.Equal("r1", layer.Run);
        Assert.Equal(layer.Id, manifest.CurrentSpeakers["v1"]);
    }

    [Fact]
    public void Save_ShouldLabelTheSegmentsFromTheLiveRunAndRegisterThePeople()
    {
        using var fx = new SpeakerFixtures();
        var id = fx.CreateRecording();

        var saved = LiveRunSaver.Save(fx.Store, id, Outcome(), LiveTestModel.Ref, new LiveDiarizerOptions(), App)!;

        var layer = fx.Store.LoadSpeakerLayer(id, saved.LayerId!);
        Assert.Equal([0, 1, 0, 1, 0, 1], layer.Segments.Select(s => s.Speaker));
        var directory = fx.Store.Get(id)!.Manifest.Speakers!;
        Assert.Equal(2, directory.People.Count);
        Assert.Equal(2, directory.Map["r1"].Count);
    }

    [Fact]
    public void Save_ShouldKeepTheRunFileReadableForAnOfflineRunLater()
    {
        using var fx = new SpeakerFixtures();
        var id = fx.CreateRecording();
        LiveRunSaver.Save(fx.Store, id, Outcome(), LiveTestModel.Ref, new LiveDiarizerOptions(), App);

        // The offline run (r2) after Stop: names carry over from r1 by shared speech time.
        fx.AddRun(id, 24, SpeakerFixtures.Alternating(6));
        var manifest = fx.Store.Get(id)!.Manifest;

        Assert.Equal(["r1", "r2"], manifest.DiarizationRuns.Select(r => r.Id));
        Assert.Equal(2, manifest.Speakers!.People.Count);   // not four: the channels were matched
        Assert.Equal(manifest.Speakers.Map["r1"]["0"], manifest.Speakers.Map["r2"]["0"]);
    }

    [Theory]
    [InlineData(LiveStageState.Paused)]
    [InlineData(LiveStageState.Failed)]
    public void Save_ShouldWriteNothingForAnIncompleteRun(LiveStageState state)
    {
        using var fx = new SpeakerFixtures();
        var id = fx.CreateRecording();

        Assert.Null(LiveRunSaver.Save(fx.Store, id, Outcome(state), LiveTestModel.Ref, new LiveDiarizerOptions(), App));

        var manifest = fx.Store.Get(id)!.Manifest;
        Assert.Empty(manifest.DiarizationRuns);
        Assert.Empty(manifest.SpeakerLayers);
    }

    [Fact]
    public void Save_ShouldReturnNullWhenTheRecordingWasDeleted()
    {
        using var fx = new SpeakerFixtures();
        Assert.Null(LiveRunSaver.Save(fx.Store, "does-not-exist", Outcome(), LiveTestModel.Ref, new LiveDiarizerOptions(), App));
    }

    // ── what is queued after Stop ───────────────────────────────────────────────

    private static readonly SpeakerSettings Speakers = new();
    private static readonly ReprocessSettings Reprocess = new();

    [Fact]
    public void FollowUp_ShouldUseTheOrdinaryRulesWithoutLiveLabels() =>
        Assert.Equal(LiveFollowUp.Automation, LiveFollowUpPolicy.Decide(null, false, Speakers, Reprocess));

    [Theory]
    [InlineData(LiveStageState.Paused)]
    [InlineData(LiveStageState.Failed)]
    public void FollowUp_ShouldQueueTheOfflineRunWhenTheLabelsFellBehindOrFailed(LiveStageState state)
    {
        // Whatever "After Stop" says: the user asked for labels and got none (or half).
        var off = new SpeakerSettings { AutoAfterStop = SpeakerAutoMode.Off };
        Assert.Equal(LiveFollowUp.OfflineRun, LiveFollowUpPolicy.Decide(Outcome(state), liveRunSaved: false, off, Reprocess));
    }

    [Fact]
    public void FollowUp_ShouldQueueTheOfflineRunAfterAGoodLiveRunByDefault() =>
        Assert.Equal(LiveFollowUp.OfflineRun, LiveFollowUpPolicy.Decide(Outcome(), true, Speakers, Reprocess));

    [Fact]
    public void FollowUp_ShouldDoNothingMoreWhenOfflineAfterLiveIsOff() =>
        Assert.Equal(LiveFollowUp.None, LiveFollowUpPolicy.Decide(Outcome(), true, new SpeakerSettings { RediarizeAfterLive = false }, Reprocess));

    [Fact]
    public void FollowUp_ShouldLeaveItToTheReprocessChainWhenAutoNewIsOn() =>
        Assert.Equal(LiveFollowUp.Automation, LiveFollowUpPolicy.Decide(Outcome(), true, Speakers, new ReprocessSettings { AutoNew = true }));

    [Fact]
    public void FollowUp_ShouldQueueTheOfflineRunWhenAGoodLiveRunCouldNotBeStored() =>
        Assert.Equal(LiveFollowUp.OfflineRun, LiveFollowUpPolicy.Decide(Outcome(), liveRunSaved: false, new SpeakerSettings { RediarizeAfterLive = false }, Reprocess));

    // ── the setting ─────────────────────────────────────────────────────────────

    [Fact]
    public void LiveLabels_ShouldBeOffByDefaultAndRoundTripThroughSettings()
    {
        var s = new SpeakerSettings();
        Assert.False(s.LiveLabels);
        Assert.True(s.RediarizeAfterLive);
        s.LiveLabels = true;
        Assert.True(s.Clone().LiveLabels);
    }

    [Theory]
    [InlineData(true, false, true, false)]   // on, desktop, model installed -> active
    [InlineData(true, true, true, true)]     // phone: not offered
    [InlineData(true, false, false, true)]   // no model
    [InlineData(false, false, true, true)]   // switch off
    public void LiveLabelsActive_ShouldNeedTheSwitchADesktopAndTheModel(bool on, bool phone, bool model, bool inactive)
    {
        var s = new SpeakerSettings { LiveLabels = on };
        Assert.Equal(!inactive, s.LiveLabelsActive(phone, model));
    }
}
