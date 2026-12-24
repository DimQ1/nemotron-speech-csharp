using Xunit;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Tests.Fakes;

namespace VoiceType.Uno.Tests.Meetings;

public class MeetingLogicTests
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero));
    private readonly MeetingSettings _settings = new() { Enabled = true };

    private MeetingDetector Detector() => new(() => _settings, _time);

    private static ProgramActivity A(string key, bool capture, bool play = false) => new(MeetingCatalog.ByKey(key)!, capture, play);

    private static MeetingActionKind[] Kinds(IReadOnlyList<MeetingAction> actions) => [.. actions.Select(a => a.Kind)];

    /// <summary>Holds one activity for some seconds, one tick a second.</summary>
    private List<MeetingActionKind> Hold(MeetingDetector detector, int seconds, params ProgramActivity[] programs)
    {
        var all = new List<MeetingActionKind>(Kinds(detector.Update(programs)));
        for (var i = 0; i < seconds; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            all.AddRange(Kinds(detector.Tick()));
        }
        return all;
    }

    private MeetingDetector Recording()
    {
        var detector = Detector();
        Hold(detector, 6, A("zoom", true));
        detector.Accept();
        return detector;
    }

    [Fact]
    public void MeetingProgram_IsCapturedAtOnceAndOfferedAfterFiveSeconds()
    {
        var detector = Detector();
        Assert.Equal([MeetingActionKind.StartCapture], Kinds(detector.Update([A("teams", true)])));
        Assert.Equal([MeetingActionKind.Offer], Hold(detector, 5, A("teams", true)));
        Assert.Equal([MeetingActionKind.WithdrawOffer, MeetingActionKind.StartRecording], Kinds(detector.Accept()));
    }

    [Fact]
    public void FalseStart_IsDiscarded()
    {
        var detector = Detector();
        Hold(detector, 2, A("zoom", true));
        Assert.Equal([MeetingActionKind.Discard], Hold(detector, 5, A("zoom", false)));
        Assert.Equal(MeetingStage.Idle, detector.Stage);
    }

    [Theory]
    [InlineData("telegram")]
    [InlineData("chrome")]
    public void VoiceMessageOrWebDictation_IsNeverOffered_AndIsGivenUp(string key)
    {
        var detector = Detector();
        var actions = Hold(detector, 200, A(key, true));
        Assert.Equal([MeetingActionKind.StartCapture, MeetingActionKind.Discard], actions);
    }

    [Fact]
    public void Browser_WithCaptureAndPlayback_IsOfferedAfterFifteenSeconds()
    {
        var detector = Detector();
        Assert.DoesNotContain(MeetingActionKind.Offer, Hold(detector, 14, A("chrome", true, true)));
        Assert.Contains(MeetingActionKind.Offer, Hold(detector, 2, A("chrome", true, true)));
    }

    [Fact]
    public void Auto_StartsWithoutAsking_AndOffIsIgnored()
    {
        _settings.Mode = "Auto";
        var detector = Detector();
        Assert.Equal([MeetingActionKind.StartCapture, MeetingActionKind.StartRecording], Hold(detector, 6, A("zoom", true)));

        Assert.Empty(Hold(Detector(), 30, A("discord", true, true))); // off until the user switches it on
        _settings.Enabled = false;
        Assert.Empty(Hold(Detector(), 30, A("zoom", true)));
    }

    [Fact]
    public void Declined_IsNotOfferedAgainUntilTheProgramWasSilentForAMinute()
    {
        var detector = Detector();
        Hold(detector, 6, A("zoom", true));
        Assert.Equal([MeetingActionKind.WithdrawOffer, MeetingActionKind.Discard], Kinds(detector.Decline()));
        Assert.Empty(Hold(detector, 300, A("zoom", true)));
        Assert.Empty(Hold(detector, 30, A("zoom", false)));
        Assert.Empty(Hold(detector, 30, A("zoom", true))); // 30 s of silence is not the end of the call
        Hold(detector, 62, A("zoom", false));
        Assert.Contains(MeetingActionKind.StartCapture, Hold(detector, 1, A("zoom", true)));
    }

    [Fact]
    public void UnansweredCallThatEnds_IsDiscarded()
    {
        var detector = Detector();
        Hold(detector, 6, A("zoom", true));
        Assert.Equal([MeetingActionKind.WithdrawOffer, MeetingActionKind.Discard], Hold(detector, 62, A("zoom", false)));
    }

    [Fact]
    public void Recording_StopsOnlyWhenBothDirectionsAreSilent()
    {
        var detector = Recording();
        Assert.DoesNotContain(MeetingActionKind.StopRecording, Hold(detector, 300, A("zoom", false, true))); // muted web call
        Assert.DoesNotContain(MeetingActionKind.StopRecording, Hold(detector, 59, A("zoom", false)));
        Assert.Contains(MeetingActionKind.StopRecording, Hold(detector, 2, A("zoom", false)));
    }

    [Fact]
    public void CaptureGoneButPlaybackGoesOn_AsksOnce()
    {
        var detector = Recording();
        var actions = Hold(detector, 1200, A("zoom", false, true));
        Assert.Single(actions, MeetingActionKind.AskStillThere);
        Assert.DoesNotContain(MeetingActionKind.StopRecording, actions);
    }

    [Fact]
    public void RecordingTheUserTookOver_IsNeverStopped()
    {
        var detector = Recording();
        detector.UserTookOver();
        Assert.Empty(Hold(detector, 600, A("zoom", false)));
    }

    [Fact]
    public void UserStop_SuppressesTheSameCall()
    {
        var detector = Recording();
        Hold(detector, 5, A("zoom", true));
        detector.RecordingEnded();
        Assert.Empty(Hold(detector, 120, A("zoom", true)));
    }

    [Fact]
    public void ManualRecording_BlocksTheFeature()
    {
        var detector = Detector();
        Hold(detector, 2, A("zoom", true));
        Assert.Equal([MeetingActionKind.Discard], Kinds(detector.SetBusy(true)));
        Assert.Empty(Hold(detector, 60, A("teams", true)));
        detector.SetBusy(false);
        Assert.Contains(MeetingActionKind.StartCapture, Hold(detector, 1, A("teams", true)));
    }

    [Fact]
    public void SecondCall_KeepsTheRecordingUntilBothEnded()
    {
        var detector = Recording();
        Hold(detector, 5, A("zoom", true), A("teams", true));
        Assert.DoesNotContain(MeetingActionKind.StopRecording, Hold(detector, 200, A("zoom", false), A("teams", true)));
        Assert.Contains(MeetingActionKind.StopRecording, Hold(detector, 61, A("zoom", false), A("teams", false)));
    }

    [Fact]
    public void Owner_IsFoundThroughTheParents_ButNotThroughAReusedProcessId()
    {
        var start = _time.GetUtcNow();
        var processes = new Dictionary<int, ProcessInfo>
        {
            [30] = new(30, 20, "msedgewebview2", start.AddSeconds(2)),
            [20] = new(20, 10, "msedgewebview2", start.AddSeconds(1)),
            [10] = new(10, 1, "ms-teams", start),
            [40] = new(40, 50, "helper", start),
            [50] = new(50, 1, "Zoom", start.AddSeconds(5)), // younger than its "child": not its parent
        };
        ProcessLookup lookup = id => processes.GetValueOrDefault(id);

        Assert.Equal("teams", ProcessOwnerResolver.Resolve(new AudioClient(30, "msedgewebview2", false, true), lookup)?.Key);
        Assert.Null(ProcessOwnerResolver.Resolve(new AudioClient(40, "helper", true, true), lookup));
        Assert.Equal("chrome", ProcessOwnerResolver.Resolve(new AudioClient(0, "com.google.Chrome.helper", true, true), lookup)?.Key);
    }

    [Fact]
    public void PreRoll_KeepsTheNewestAudio_AndEraseOverwritesIt()
    {
        var preRoll = new MeetingPreRoll(100, TimeSpan.FromSeconds(2));
        for (var i = 1; i <= 5; i++)
            preRoll.Add(Enumerable.Repeat(i / 100f, 100).ToArray());
        Assert.True(preRoll.Truncated);
        Assert.Equal(200, preRoll.Samples);

        var kept = preRoll.Take();
        Assert.Equal(0.04f, MeetingPreRoll.ToFloat(kept[0])[0], 3);
        Assert.Equal(0.05f, MeetingPreRoll.ToFloat(kept[1])[0], 3);
        preRoll.Add(new float[100]);
        Assert.Equal(0, preRoll.Samples); // closed

        var erased = new MeetingPreRoll(100);
        erased.Add([0.5f, 0.5f]);
        erased.Erase();
        Assert.Equal(0, erased.Samples);
        Assert.Empty(erased.Take());
    }

    // ── Another program while one is pending ────────────────────────────────

    [Fact]
    public void Candidate_DictatingBrowser_ShouldPassToAMeetingProgramWithoutANewCapture()
    {
        var detector = Detector();
        Assert.Equal([MeetingActionKind.StartCapture], Hold(detector, 20, A("chrome", true)));

        var kinds = Hold(detector, 6, A("chrome", true), A("zoom", true));

        Assert.Equal([MeetingActionKind.Offer], kinds); // no Discard, no StartCapture, no Trim: the browser still records
        Assert.Equal("zoom", detector.Program!.Key);
    }

    [Fact]
    public void Candidate_ReleasedProgram_ShouldKeepOnlyWhatFollowsTheNewOne()
    {
        var detector = Detector();
        Hold(detector, 20, A("chrome", true));

        var actions = detector.Update([A("zoom", true)]);

        var trim = Assert.Single(actions);
        Assert.Equal(MeetingActionKind.Trim, trim.Kind);
        Assert.Equal(TimeSpan.Zero, trim.Keep);
        Assert.Equal(MeetingStage.Candidate, detector.Stage);
        Assert.Equal("zoom", detector.Program!.Key);
    }

    [Fact]
    public void Candidate_QualifyingBrowser_ShouldNotBePassedOn()
    {
        var detector = Detector();
        Hold(detector, 3, A("chrome", true, true));

        detector.Update([A("chrome", true, true), A("zoom", true)]);

        Assert.Equal("chrome", detector.Program!.Key);
    }

    [Fact]
    public void Offer_ForABrowser_ShouldGiveWayToAMeetingProgramAfterItsOwnDelay()
    {
        var detector = Detector();
        Hold(detector, 16, A("chrome", true, true));
        Assert.Equal(MeetingStage.Offered, detector.Stage);

        Assert.Empty(Hold(detector, 4, A("chrome", true, true), A("zoom", true)));
        var kinds = Hold(detector, 3, A("chrome", true, true), A("zoom", true));

        Assert.Equal([MeetingActionKind.WithdrawOffer, MeetingActionKind.Offer], kinds);
        Assert.Equal("zoom", detector.Program!.Key);
        detector.Decline();
        Assert.Empty(Hold(detector, 30, A("chrome", true, true))); // the replaced offer does not come back
    }

    [Fact]
    public void Offer_ForAMeetingProgramInCall_ShouldStayWhenAnotherStarts()
    {
        var detector = Detector();
        Hold(detector, 6, A("teams", true));

        Assert.Empty(Hold(detector, 30, A("teams", true), A("zoom", true)));
        Assert.Equal("teams", detector.Program!.Key);
    }

    [Fact]
    public void Offer_ForAnEndedCall_ShouldPassToTheNextAndEraseTheOldSound()
    {
        var detector = Detector();
        Hold(detector, 6, A("teams", true));
        Hold(detector, 10);

        var actions = new List<MeetingAction>();
        for (var i = 0; i < 7; i++)
        {
            actions.AddRange(detector.Update([A("zoom", true)]));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal([MeetingActionKind.WithdrawOffer, MeetingActionKind.Trim, MeetingActionKind.Offer], Kinds(actions));
        Assert.InRange(actions[1].Keep.TotalSeconds, 5, 7);
    }
}
