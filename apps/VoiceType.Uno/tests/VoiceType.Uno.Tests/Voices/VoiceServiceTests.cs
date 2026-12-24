using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Tests.History;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

/// <summary>
/// The voice library service over a real recording store, with a fake model and fake audio (a "voice" is an integer). Only people with names here; the numbers
/// of unfamiliar people are in <see cref="VoiceNumbersTests"/>.
/// </summary>
public sealed class VoiceServiceTests : IDisposable
{
    private readonly SpeakerFixtures _f = new();
    private readonly SpeakerModelProfile _profile = VoiceFakes.Profile();
    private readonly FakeVoiceEmbedderFactory _embedders;
    private readonly VoiceLibrary _library = new();
    private readonly VoiceLibrarySettings _settings = new() { Enabled = true, RememberUnknown = false };
    private readonly VoiceService _service;
    private Func<string, Func<double, int>?> _voices = _ => null;

    public VoiceServiceTests()
    {
        _embedders = new FakeVoiceEmbedderFactory(_profile);
        _service = new VoiceService(_library, _f.Store, _embedders, () => _settings, id => _voices(id) is { } v ? new FakeVoiceAudio(v) : null);
    }

    public void Dispose() => _f.Dispose();

    private string Space => _profile.Space;

    /// <summary>A recording of 24 s where channel 0 talks in segments 0, 2, 4 and channel 1 in segments 1, 3, 5 (12 s each).</summary>
    private (string Id, string P0, string P1) Recording(int voiceOf0, int voiceOf1, bool withAudioFile = true, int segments = 6)
    {
        var id = _f.CreateRecording(segments);
        var run = _f.AddRun(id, segments * 4, SpeakerFixtures.Alternating(segments));
        _f.Label(id, run.Id);
        if (withAudioFile)
            File.WriteAllBytes(Path.Combine(_f.Store.TryGetFolder(id)!, "audio.wav"), [0]);
        _voices = rid => rid == id ? (t => (int)(t / 4) % 2 == 0 ? voiceOf0 : voiceOf1) : _voices(rid);
        var people = _f.Store.Get(id)!.Manifest.Speakers!.People;
        return (id, people[0].Id, people[1].Id);
    }

    private SpeakerPersonInfo Person(string recording, string person) =>
        _f.Store.Get(recording)!.Manifest.Speakers!.People.Single(p => p.Id == person);

    private void Name(string recording, string person, string name) => _f.Store.RenamePerson(recording, person, name);

    [Fact]
    public void PrepareEnrol_ShouldNeedTheSwitchOn()
    {
        var (id, p0, _) = Recording(0, 1);
        Name(id, p0, "Anna");
        _settings.Enabled = false;
        Assert.Equal(VoiceEnrolStatus.VoicesOff, _service.PrepareEnrol(id, p0).Status);
        Assert.Equal(0, _embedders.Created);   // nothing is computed while off
        Assert.False(_service.IsEnabled);
    }

    [Fact]
    public void PrepareEnrol_ShouldSayWhenNoModelOrNoAudioOrTooLittleSpeech()
    {
        var (id, p0, _) = Recording(0, 1);
        Name(id, p0, "Anna");
        _embedders.Profile = null;
        Assert.Equal(VoiceEnrolStatus.NoModel, _service.PrepareEnrol(id, p0).Status);
        _embedders.Profile = _profile;

        var (noAudio, q0, _) = Recording(0, 1, withAudioFile: false);
        Name(noAudio, q0, "Anna");
        Assert.Equal(VoiceEnrolStatus.NoAudio, _service.PrepareEnrol(noAudio, q0).Status);

        var (shortId, s0, _) = Recording(0, 1, segments: 2); // 4 s each
        Name(shortId, s0, "Anna");
        var shortPrep = _service.PrepareEnrol(shortId, s0);
        Assert.Equal(VoiceEnrolStatus.NotEnoughSpeech, shortPrep.Status);
        Assert.InRange(shortPrep.SpeechSeconds, 3.5, 4.1);
    }

    [Fact]
    public void PrepareEnrol_ShouldUseSpeechOverAllTurnsAndStoreNothing()
    {
        var (id, p0, _) = Recording(0, 1);
        Name(id, p0, "Anna");
        var prep = _service.PrepareEnrol(id, p0);
        Assert.Equal(VoiceEnrolStatus.Ready, prep.Status);
        Assert.InRange(prep.SpeechSeconds, 11.5, 12.1);
        Assert.Equal(12, prep.Probe!.Seconds, 1);
        Assert.Equal(4, prep.Probe.Windows);              // 12 s in windows of 3 s
        Assert.Equal(Space, prep.Space);
        Assert.Equal(0, _library.Count);                  // nothing stored before the user decides
        Assert.True(VoiceMath.Cosine(prep.Probe.Centroid, VoiceFakes.Vector(0)) > 0.99);
    }

    [Fact]
    public void CommitEnrol_ShouldCreateAPersonAndLinkTheSpeaker()
    {
        var (id, p0, _) = Recording(0, 1);
        Name(id, p0, "Anna");
        var result = _service.CommitEnrol(_service.PrepareEnrol(id, p0), VoiceEnrolDecision.Proceed);

        Assert.Equal(VoiceEnrolOutcome.Remembered, result.Outcome);
        var anna = Assert.Single(_library.People);
        Assert.Equal("Anna", anna.Name);
        var vector = Assert.Single(anna.Vectors);
        Assert.Equal(Space, vector.Space);
        Assert.Equal(id, vector.Source);
        Assert.Equal(anna.Id, Person(id, p0).VoiceId);
    }

    [Fact]
    public void CommitEnrol_ShouldAddASecondRecordingsVectorToTheSamePerson()
    {
        var (a, a0, _) = Recording(0, 1);
        Name(a, a0, "Anna");
        _service.CommitEnrol(_service.PrepareEnrol(a, a0), VoiceEnrolDecision.Proceed);
        var (b, b0, _) = Recording(0, 2);
        Name(b, b0, "anna");
        var prep = _service.PrepareEnrol(b, b0);
        Assert.Empty(prep.Issues);
        _service.CommitEnrol(prep, VoiceEnrolDecision.Proceed);

        var anna = Assert.Single(_library.People);
        Assert.Equal(2, anna.Vectors.Count);
        Assert.Equal(24, VoiceLibrary.SecondsOf(anna, Space), 0);
    }

    [Fact]
    public void Duplicate_SameVoiceUnderAnotherName_ShouldAskAndMerge()
    {
        var (a, a0, _) = Recording(0, 1);
        Name(a, a0, "Anna");
        _service.CommitEnrol(_service.PrepareEnrol(a, a0), VoiceEnrolDecision.Proceed);

        var (b, b0, _) = Recording(0, 2);
        Name(b, b0, "Annie");
        var prep = _service.PrepareEnrol(b, b0);
        var issue = Assert.Single(prep.Issues);
        Assert.Equal(VoiceIssueKind.SameVoiceOtherName, issue.Kind);
        Assert.Equal("Anna", issue.Other.Name);

        var result = _service.CommitEnrol(prep, VoiceEnrolDecision.MergeIntoOther);
        Assert.Equal(VoiceEnrolOutcome.Remembered, result.Outcome);
        Assert.Single(_library.People);
        Assert.Equal("Anna", Person(b, b0).Name);          // the speaker takes the library name
        Assert.Equal(2, _library.People[0].Vectors.Count);
    }

    [Fact]
    public void Duplicate_DifferentPerson_ShouldCreateAnotherPersonAndRememberTheAnswer()
    {
        var (a, a0, _) = Recording(0, 1);
        Name(a, a0, "Anna");
        _service.CommitEnrol(_service.PrepareEnrol(a, a0), VoiceEnrolDecision.Proceed);
        var (b, b0, _) = Recording(0, 2);
        Name(b, b0, "Annie");

        _service.CommitEnrol(_service.PrepareEnrol(b, b0), VoiceEnrolDecision.Proceed);
        Assert.Equal(2, _library.Count);
        var anna = _library.FindByName("Anna")!;
        var annie = _library.FindByName("Annie")!;
        Assert.True(_library.IsNotSame(anna.Id, annie.Id));
        // asked once: a third recording of Annie's voice does not raise the question about Anna again
        var (c, c0, _) = Recording(0, 3);
        Name(c, c0, "Annie");
        Assert.DoesNotContain(_service.PrepareEnrol(c, c0).Issues, i => i.Kind == VoiceIssueKind.SameVoiceOtherName);
    }

    [Fact]
    public void Duplicate_SameNameDifferentVoice_ShouldAsk()
    {
        var (a, a0, _) = Recording(0, 1);
        Name(a, a0, "Anna");
        _service.CommitEnrol(_service.PrepareEnrol(a, a0), VoiceEnrolDecision.Proceed);
        var (b, b0, _) = Recording(5, 6);
        Name(b, b0, "Anna");
        var prep = _service.PrepareEnrol(b, b0);
        Assert.Equal(VoiceIssueKind.SameNameDifferentVoice, Assert.Single(prep.Issues).Kind);

        // "same person, add this voice"
        _service.CommitEnrol(prep, VoiceEnrolDecision.Proceed);
        Assert.Equal(2, Assert.Single(_library.People).Vectors.Count);
    }

    [Fact]
    public void MergeIntoOther_ShouldRefuseWhenAnotherSpeakerOfTheRecordingHasThatName()
    {
        var (a, a0, _) = Recording(0, 1);
        Name(a, a0, "Anna");
        _service.CommitEnrol(_service.PrepareEnrol(a, a0), VoiceEnrolDecision.Proceed);

        var (b, b0, b1) = Recording(0, 2);
        Name(b, b1, "Anna");          // the other speaker of this recording is already Anna (rule c)
        Name(b, b0, "Annie");
        var result = _service.CommitEnrol(_service.PrepareEnrol(b, b0), VoiceEnrolDecision.MergeIntoOther);
        Assert.Equal(VoiceEnrolOutcome.NameTakenInRecording, result.Outcome);
        Assert.Equal("Annie", Person(b, b0).Name);
        Assert.Single(_library.People);
        Assert.Single(_library.People[0].Vectors);
    }

    private void Remember(string name, int voice)
    {
        var (id, p0, _) = Recording(voice, voice + 8);
        Name(id, p0, name);
        var prep = _service.PrepareEnrol(id, p0);
        _service.CommitEnrol(prep, VoiceEnrolDecision.Proceed);
    }

    [Fact]
    public void IdentifyRun_ShouldNameKnownVoicesAndLeaveStrangersAlone()
    {
        Remember("Anna", 0);
        Remember("Mark", 1);
        var (id, p0, p1) = Recording(0, 12);    // Anna and a stranger
        var run = _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id;

        var matches = _service.IdentifyRun(id, run);

        Assert.Equal(2, matches.Count);
        Assert.Equal("Anna", Person(id, p0).Name);
        Assert.True(Person(id, p0).VoiceAuto);
        Assert.NotNull(Person(id, p0).VoiceId);
        Assert.Null(Person(id, p1).Name);               // "Speaker 2" stays
        Assert.Null(_f.Store.Get(id)!.Manifest.Speakers!.VoiceSuggestions);
    }

    [Fact]
    public void IdentifyRun_ShouldNeverRenameAPersonWhoAlreadyHasAName()
    {
        Remember("Anna", 0);
        var (id, p0, _) = Recording(0, 12);
        Name(id, p0, "Boss");
        var matches = _service.IdentifyRun(id, _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id);
        Assert.DoesNotContain(matches, m => m.Key == p0);   // a named speaker is not even looked at
        Assert.Equal("Boss", Person(id, p0).Name);
        Assert.Null(Person(id, p0).VoiceId);
    }

    [Fact]
    public void IdentifyRun_ShouldGiveEachNameToOneSpeakerOnly()
    {
        Remember("Anna", 0);
        var (id, p0, p1) = Recording(0, 0);     // both channels carry Anna's voice
        _service.IdentifyRun(id, _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id);
        var named = new[] { Person(id, p0), Person(id, p1) }.Where(p => p.Name == "Anna").ToList();
        Assert.Single(named);
    }

    [Theory]
    [InlineData("auto", "ru-RU", "ru")]      // detected wins
    [InlineData("en", null, "en")]
    [InlineData("auto", "auto", null)]
    [InlineData("auto", null, null)]
    [InlineData(null, "EN", "en")]
    public void LanguageOf_ShouldPreferTheDetectedLanguageAndIgnoreAuto(string? requested, string? detected, string? expected)
    {
        var manifest = new RecordingManifest { CurrentVersion = "v1" };
        manifest.Versions.Add(new TranscriptVersion { Id = "v1", Language = new LanguageInfo { Requested = requested, Detected = detected } });
        Assert.Equal(expected, VoiceService.LanguageOf(manifest));
        Assert.Null(VoiceService.LanguageOf(new RecordingManifest()));
    }

    [Fact]
    public void IdentifyRun_ShouldMakeASuggestionBetweenTheThresholds()
    {
        // The library person's vector sits at cosine 0.5 to the voice: between suggest (0.50) and accept (0.56) at L = 20 for 12 s?
        var accept = _profile.Thresholds.Accept(20, 12);
        var suggest = _profile.Thresholds.Suggest(20, 12);
        _library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.AtCosine(0, (accept + suggest) / 2))]);
        var (id, p0, _) = Recording(0, 12);
        _service.IdentifyRun(id, _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id);

        Assert.Null(Person(id, p0).Name);
        var s = Assert.Single(_f.Store.Get(id)!.Manifest.Speakers!.VoiceSuggestions!);
        Assert.Equal(p0, s.Person);
        Assert.Equal("Anna", s.Name);
    }

    [Fact]
    public void ConfirmSuggestion_ShouldNameTheSpeakerAndImproveTheLibrary()
    {
        _library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.AtCosine(0, 0.54), 15)]);
        var (id, p0, _) = Recording(0, 12);
        _service.IdentifyRun(id, _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id);

        Assert.True(_service.ConfirmSuggestion(id, p0));
        Assert.Equal("Anna", Person(id, p0).Name);
        Assert.Null(Person(id, p0).VoiceAuto);
        Assert.Null(_f.Store.Get(id)!.Manifest.Speakers!.VoiceSuggestions);
        Assert.Equal(2, _library.People[0].Vectors.Count);    // the confirmed voice joined (12 s >= 10 s)
        Assert.False(_service.ConfirmSuggestion(id, p0));       // nothing left to confirm
    }

    [Fact]
    public void ConfirmSuggestion_ShouldStillNameTheSpeakerWhenTheAudioIsGone()
    {
        _library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.AtCosine(0, 0.54), 15)]);
        var (id, p0, _) = Recording(0, 12);
        _service.IdentifyRun(id, _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id);
        File.Delete(Path.Combine(_f.Store.TryGetFolder(id)!, "audio.wav"));

        Assert.True(_service.ConfirmSuggestion(id, p0));
        Assert.Equal("Anna", Person(id, p0).Name);
        Assert.Single(_library.People[0].Vectors);
    }

    [Fact]
    public void RejectSuggestion_ShouldRemoveIt()
    {
        _library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.AtCosine(0, 0.54), 15)]);
        var (id, p0, _) = Recording(0, 12);
        _service.IdentifyRun(id, _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id);
        _service.RejectSuggestion(id, p0);
        Assert.Null(_f.Store.Get(id)!.Manifest.Speakers!.VoiceSuggestions);
        Assert.Null(Person(id, p0).Name);
    }

    [Fact]
    public void IdentifyRun_ShouldDoNothingWhileOff()
    {
        Remember("Anna", 0);
        var (id, p0, _) = Recording(0, 12);
        _settings.Enabled = false;
        var created = _embedders.Created;
        Assert.Empty(_service.IdentifyRun(id, _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id));
        Assert.Equal(created, _embedders.Created);
        Assert.Null(Person(id, p0).Name);
    }

    [Fact]
    public void Forget_ShouldDeleteVectorsAndUnlinkRecordingsButKeepTypedNames()
    {
        Remember("Anna", 0);
        var (id, p0, _) = Recording(0, 12);
        var run = _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id;
        _service.IdentifyRun(id, run);                       // named by voice
        Assert.Equal("Anna", Person(id, p0).Name);
        var typed = _f.Store.Get(_f.Store.LoadAll().Recordings.First(e => e.Id != id).Id)!;
        var typedPerson = typed.Manifest.Speakers!.People[0];
        Assert.NotNull(typedPerson.VoiceId);

        Assert.True(_service.Forget(_library.FindByName("Anna")!.Id));

        Assert.Equal(0, _library.Count);
        Assert.Null(Person(id, p0).VoiceId);
        Assert.Null(Person(id, p0).Name);                    // the voice gave this name: gone with it
        var after = _f.Store.Get(typed.Id)!.Manifest.Speakers!.People[0];
        Assert.Equal("Anna", after.Name);                    // the user typed this one: stays
        Assert.Null(after.VoiceId);
    }

    [Fact]
    public void DeleteAll_ShouldEmptyTheLibraryAndEveryLink()
    {
        Remember("Anna", 0);
        Remember("Mark", 1);
        Assert.Equal(2, _service.DeleteAll());
        Assert.Equal(0, _library.Count);
        foreach (var e in _f.Store.LoadAll().Recordings)
            Assert.All(e.Manifest.Speakers!.People, p => Assert.Null(p.VoiceId));
    }

    [Fact]
    public void Status_ShouldReportTheModelSwitch_AndReenrolRestoresThePeople()
    {
        var (id, p0, _) = Recording(0, 1);
        Name(id, p0, "Anna");
        _service.CommitEnrol(_service.PrepareEnrol(id, p0), VoiceEnrolDecision.Proceed);
        Assert.Equal(1, _service.Status.Usable);
        Assert.Equal(0, _service.Status.NeedReenrol);

        // switch to another model: the old vectors are unusable (never mixed), the person needs a new enrolment
        var other = VoiceFakes.Profile("other-model");
        _embedders.Profile = other;
        Assert.Equal(0, _service.Status.Usable);
        Assert.Equal(1, _service.Status.NeedReenrol);
        Assert.Equal(VoiceMatchState.Unknown,
            VoiceMatcher.Identify([new VoiceProbe("k", VoiceFakes.Vector(0), 10, 3)], _library.People, other).Single().State);

        var report = _service.Reenrol();
        Assert.Equal(1, report.People);
        Assert.Equal(1, report.Recordings);
        Assert.Equal(1, _service.Status.Usable);
        Assert.Equal(0, _service.Status.NeedReenrol);
        Assert.Equal(2, _library.People[0].Vectors.Count);     // both spaces side by side
        Assert.Equal(new[] { Space, other.Space }, _library.Spaces().Order().ToArray().Order());
    }

    [Fact]
    public void Reenrol_ShouldReportRecordingsWhoseAudioIsGone()
    {
        var (id, p0, _) = Recording(0, 1);
        Name(id, p0, "Anna");
        _service.CommitEnrol(_service.PrepareEnrol(id, p0), VoiceEnrolDecision.Proceed);
        _embedders.Profile = VoiceFakes.Profile("other-model");
        File.Delete(Path.Combine(_f.Store.TryGetFolder(id)!, "audio.wav"));

        var report = _service.Reenrol();
        Assert.Equal(0, report.People);
        Assert.Equal(1, report.NoAudio);
        Assert.Equal(1, _service.Status.NeedReenrol);
    }

    [Fact]
    public void Status_ShouldSayWhenThresholdsAreUnmeasuredOrTheModelIsMissing()
    {
        _embedders.Profile = new SpeakerModelProfile("t", 1, "t", "t", 16, SpeechLib.Diarization.SpeakerFeatureKind.NemoMel,
            SpeechLib.Diarization.SpeakerThresholdRule.Unmeasured);
        Assert.False(_service.Status.ThresholdsMeasured);
        _embedders.Profile = null;
        Assert.True(_service.Status.ModelMissing);
    }

    [Fact]
    public void SpeakerNaming_ShouldFindADuplicateNameInOneRecording()
    {
        var (id, p0, p1) = Recording(0, 1);
        Name(id, p0, "Anna");
        var manifest = _f.Store.Get(id)!.Manifest;
        Assert.Equal(p0, SpeakerNaming.FindConflict(manifest, p1, " ANNA ")!.Id);
        Assert.Null(SpeakerNaming.FindConflict(manifest, p0, "Anna"));   // its own name is no conflict
        Assert.Null(SpeakerNaming.FindConflict(manifest, p1, "Mark"));
        Assert.Equal(new[] { "Anna" }, SpeakerNaming.NamesInUse(manifest).ToArray());
    }

    [Fact]
    public void ApplyLiveNames_ShouldNameChannelsOfTheSavedLiveRun()
    {
        Remember("Anna", 0);
        var anna = _library.FindByName("Anna")!;
        var (id, p0, p1) = Recording(0, 12);
        var run = _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id;

        _service.ApplyLiveNames(id, run, [new LiveVoiceResult(0, anna.Id, VoiceMatchState.Named, 0.8, 12)]);
        Assert.Equal("Anna", Person(id, p0).Name);
        Assert.True(Person(id, p0).VoiceAuto);
        Assert.Null(Person(id, p1).Name);
    }

    [Fact]
    public void IdentifyRun_ShouldKeepTheSameNameAndPersonWhenTheOfflineRunCouldNotCarryThePersonOver()
    {
        Remember("Anna", 0);
        var anna = _library.FindByName("Anna")!;
        // Truth: Anna (voice 0) talks 0-4, 8-12, 16-20; a stranger (voice 12) 4-8, 12-16, 20-24.
        var id = _f.CreateRecording(6);
        File.WriteAllBytes(Path.Combine(_f.Store.TryGetFolder(id)!, "audio.wav"), [0]);
        var previous = _voices;
        _voices = rid => rid == id ? (t => (int)(t / 4) % 2 == 0 ? 0 : 12) : previous(rid);

        // r1 (live) is two seconds late: channel 0 = 2-6, 10-14, 18-22 and the live namer called it Anna.
        var r1 = _f.AddRun(id, 24, (0, 2, 1), (2, 6, 0), (6, 10, 1), (10, 14, 0), (14, 18, 1), (18, 22, 0), (22, 24, 1)).Id;
        var people = _f.Store.Get(id)!.Manifest.Speakers!.People.Select(p => p.Id).ToList();
        _service.ApplyLiveNames(id, r1, [new LiveVoiceResult(0, anna.Id, VoiceMatchState.Named, 0.8, 12)]);
        var annaPerson = _f.Store.Get(id)!.Manifest.Speakers!.People.Single(p => p.Name == "Anna");

        // r2 (offline) is exact; the matcher shares only 50 % of the speech with r1 (below its 60 %), so nobody is carried over.
        var r2 = _f.AddRun(id, 24, SpeakerFixtures.Alternating(6)).Id;
        var before = _f.Store.Get(id)!.Manifest.Speakers!;
        Assert.DoesNotContain(annaPerson.Id, before.Map[r2].Values);
        Assert.Equal(2, before.People.Count - people.Count);

        _service.IdentifyRun(id, r2);

        var after = _f.Store.Get(id)!.Manifest.Speakers!;
        Assert.Single(after.People, p => p.Name == "Anna");                       // never two people called Anna
        Assert.Contains(annaPerson.Id, after.Map[r2].Values);                      // she is in the offline run, as the SAME person
        Assert.Equal(annaPerson.Number, after.People.Single(p => p.Id == annaPerson.Id).Number);
        Assert.Equal(people.Count + 1, after.People.Count);                        // the fresh duplicate of Anna was dropped
    }

    [Fact]
    public void VoiceUi_ShouldDescribeEachStateOfASpeakerRow()
    {
        var (id, p0, p1) = Recording(0, 1);
        VoiceRowState Row(string person) => VoiceUi.Describe(_service, _f.Store.Get(id)!.Manifest, person);

        Assert.Equal(VoiceRowKind.Hidden, Row(p0).Kind);                 // no name yet
        Name(id, p0, "Anna");
        Assert.Equal(VoiceRowKind.CanRemember, Row(p0).Kind);
        _service.CommitEnrol(_service.PrepareEnrol(id, p0), VoiceEnrolDecision.Proceed);
        Assert.Equal(new VoiceRowState(VoiceRowKind.Remembered, "Anna"), Row(p0));

        Name(id, p0, "Annie");                                            // renamed: the link no longer counts
        Assert.Equal(VoiceRowKind.CanRemember, Row(p0).Kind);

        _settings.Enabled = false;
        Assert.Equal(VoiceRowKind.Hidden, Row(p0).Kind);                 // opt-in: nothing while off
        _settings.Enabled = true;

        _f.Store.Update(id, m => m.Speakers!.VoiceSuggestions = [new VoiceSuggestionInfo { Person = p1, Voice = _library.People[0].Id, Name = "Anna" }]);
        Assert.Equal(new VoiceRowState(VoiceRowKind.Suggested, "Anna"), Row(p1));
    }

    [Fact]
    public void VoiceUi_ShouldMarkRecognisedByVoiceAndUnusableAfterAModelSwitch()
    {
        Remember("Anna", 0);
        var (id, p0, _) = Recording(0, 12);
        _service.IdentifyRun(id, _f.Store.Get(id)!.Manifest.DiarizationRuns[0].Id);
        Assert.Equal(VoiceRowKind.Recognised, VoiceUi.Describe(_service, _f.Store.Get(id)!.Manifest, p0).Kind);

        _embedders.Profile = VoiceFakes.Profile("other-model");            // vectors of the old model are unusable
        Assert.Equal(VoiceRowKind.CanRemember, VoiceUi.Describe(_service, _f.Store.Get(id)!.Manifest, p0).Kind);
        Assert.Contains("add again", VoiceUi.PersonLine(_library.People[0], "other-model@1"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Not usable", VoiceUi.StatusLine(_service.Status));
    }
}
