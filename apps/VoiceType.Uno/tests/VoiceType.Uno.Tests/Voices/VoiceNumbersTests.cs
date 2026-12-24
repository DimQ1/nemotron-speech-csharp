using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Tests.History;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

/// <summary>
/// Unfamiliar people under a permanent number ("Voice 12"): the same number in every recording and live, one name for all recordings, two numbers of one person,
/// a new voice model, forgetting. A real recording store, a fake model and fake audio (a "voice" is an integer).
/// </summary>
public sealed class VoiceNumbersTests : IDisposable
{
    private readonly SpeakerFixtures _f = new();
    private readonly TempDirectory _queue = new();
    private readonly SpeakerModelProfile _profile = VoiceFakes.Profile();
    private readonly FakeVoiceEmbedderFactory _embedders;
    private readonly VoiceLibrarySettings _settings = new() { Enabled = true };
    private readonly VoiceLibrary _library;
    private readonly VoiceService _service;
    private readonly SpeakerService _speakers;
    private DateTimeOffset _now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private Func<string, Func<double, int>?> _voices = _ => null;

    public VoiceNumbersTests()
    {
        _library = new VoiceLibrary(now: () => _now);
        _embedders = new FakeVoiceEmbedderFactory(_profile);
        _service = new VoiceService(_library, _f.Store, _embedders, () => _settings, id => _voices(id) is { } v ? new FakeVoiceAudio(v) : null, () => _now);
        _speakers = new SpeakerService(_f.Store, new JobQueue(Path.Combine(_queue.Path, "jobs.json")), new NoDiarizer(), () => new HistorySettings(), voices: () => _service);
    }

    public void Dispose()
    {
        _f.Dispose();
        _queue.Dispose();
    }

    private sealed class NoDiarizer : IDiarizerFactory
    {
        public DiarizerModelRef? Find(string? preferredFolder = null) => null;
        public IJobDiarizer Create(DiarizerModelRef model, DiarizerRunOptions options) => throw new NotSupportedException();
    }

    /// <summary>A recording where channel 0 talks in the even 4 s segments and channel 1 in the odd ones.</summary>
    private (string Id, string Run, string P0, string P1) Recording(int voiceOf0, int voiceOf1, int segments = 6)
    {
        var id = _f.CreateRecording(segments);
        var run = _f.AddRun(id, segments * 4, SpeakerFixtures.Alternating(segments));
        _f.Label(id, run.Id);
        File.WriteAllBytes(Path.Combine(_f.Store.TryGetFolder(id)!, "audio.wav"), [0]);
        var before = _voices;
        _voices = rid => rid == id ? (t => (int)(t / 4) % 2 == 0 ? voiceOf0 : voiceOf1) : before(rid);
        var people = Manifest(id).Speakers!.People;
        return (id, run.Id, people[0].Id, people[1].Id);
    }

    private (string Id, string Run, string P0, string P1) Heard(int voiceOf0, int voiceOf1, int segments = 6)
    {
        var r = Recording(voiceOf0, voiceOf1, segments);
        _service.IdentifyRun(r.Id, r.Run);
        return r;
    }

    private RecordingManifest Manifest(string id) => _f.Store.Get(id)!.Manifest;
    private SpeakerPersonInfo Person(string recording, string person) => Manifest(recording).Speakers!.People.Single(p => p.Id == person);
    private string Shown(string recording, string person) => SpeakerDirectory.DisplayName(Manifest(recording).Speakers!, person);

    private static void Same(string[] expected, params string[] shown) => Assert.Equal(string.Join(" | ", expected), string.Join(" | ", shown));

    private void Rename(string recording, string person, string name)
    {
        _speakers.RenamePerson(recording, person, name);
        _speakers.VoiceWork.Wait(TimeSpan.FromSeconds(20));
    }

    // ── one number for one voice ──────────────────────────────────────────

    [Fact]
    public void AnUnfamiliarVoice_ShouldGetANumber_AndTheSameOneInTheNextRecording()
    {
        var a = Heard(0, 1);
        Same(["Voice 1", "Voice 2"], Shown(a.Id, a.P0), Shown(a.Id, a.P1));
        Assert.True(Person(a.Id, a.P0).VoiceAuto);

        var b = Heard(5, 1);      // somebody new and the second person of the first recording
        Assert.Equal("Voice 3", Shown(b.Id, b.P0));
        Assert.Equal("Voice 2", Shown(b.Id, b.P1));
        Assert.Equal(3, _library.Count);
        Assert.Equal(3, _library.UnknownCount);
        Assert.Equal(2, _library.People.Single(p => p.Number == 2).Vectors.Count);   // the voice learned from the second recording
        Assert.Contains("Voice 2", SpeakerLabels.GivenNames(Manifest(b.Id)));          // "Voice 2" can be searched for
    }

    [Fact]
    public void TheSameRecordingAgain_ShouldKeepTheNumbersAndNotCountTwice()
    {
        var a = Heard(0, 1);
        _service.IdentifyRun(a.Id, a.Run);
        Assert.Equal("Voice 1", Shown(a.Id, a.P0));
        Assert.Equal(2, _library.Count);
        Assert.All(_library.People, p => Assert.Single(p.Vectors));
    }

    [Fact]
    public void TooLittleSpeech_ShouldGiveNoNewNumber_ButAKnownVoiceIsStillRecognised()
    {
        var shortOne = Heard(0, 1, segments: 2);     // 4 s each
        Assert.Equal("Speaker 1", Shown(shortOne.Id, shortOne.P0));
        Assert.Equal(0, _library.Count);

        Heard(0, 1);
        var later = Heard(0, 9, segments: 2);
        Assert.Equal("Voice 1", Shown(later.Id, later.P0));
        Assert.Equal("Speaker 2", Shown(later.Id, later.P1));
    }

    [Fact]
    public void SwitchedOff_ShouldRememberNobody()
    {
        _settings.RememberUnknown = false;
        var a = Heard(0, 1);
        Assert.Equal("Speaker 1", Shown(a.Id, a.P0));
        Assert.Equal(0, _library.Count);

        _settings.RememberUnknown = true;
        _settings.Enabled = false;
        var b = Heard(0, 1);
        Assert.Equal("Speaker 1", Shown(b.Id, b.P0));
        Assert.Equal(0, _library.Count);
    }

    [Fact]
    public void OnePersonSplitIntoTwoSpeakers_ShouldGetOneNumberOnly()
    {
        var a = Heard(0, 0);
        Assert.Equal("Voice 1", Shown(a.Id, a.P0));
        Assert.Equal("Speaker 2", Shown(a.Id, a.P1));
        Assert.Equal(1, _library.Count);
    }

    [Fact]
    public void ANumber_ShouldNeverBeGivenToAnybodyElse()
    {
        Heard(0, 1);
        _service.Forget(_library.People.Single(p => p.Number == 2).Id);
        var b = Heard(7, 8);
        Assert.Equal("Voice 3", Shown(b.Id, b.P0));
    }

    [Fact]
    public void AWrongLiveNumber_ShouldBeReplacedByTheDetectionAfterTheRecording()
    {
        var a = Heard(0, 1);
        var one = _library.People.Single(p => p.Number == 1);
        var b = Recording(1, 6);
        _service.ApplyLiveNames(b.Id, b.Run, [new LiveVoiceResult(0, one.Id, VoiceMatchState.Named, 0.6, 8), new LiveVoiceResult(1, one.Id, VoiceMatchState.Suggested, 0.5, 8)]);
        Assert.Equal("Voice 1", Shown(b.Id, b.P0));
        Assert.Null(Manifest(b.Id).Speakers!.VoiceSuggestions);     // "maybe Voice 1?" is never asked

        _service.IdentifyRun(b.Id, b.Run);
        Assert.Equal("Voice 2", Shown(b.Id, b.P0));
        Assert.Equal("Voice 3", Shown(b.Id, b.P1));
        Assert.Equal("Voice 1", Shown(a.Id, a.P0));
    }

    // ── a name for a number ───────────────────────────────────────────────

    [Fact]
    public void ANameTypedOnce_ShouldAppearInEveryRecordingOfTheVoice_AndLater()
    {
        var a = Heard(0, 1);
        var b = Heard(2, 0);
        Rename(b.Id, b.P1, "Anna");

        Assert.Equal("Anna", Shown(b.Id, b.P1));
        Assert.Null(Person(b.Id, b.P1).VoiceAuto);                 // the user typed it here
        Assert.Equal("Anna", Shown(a.Id, a.P0));
        Assert.True(Person(a.Id, a.P0).VoiceAuto);
        Assert.Null(Person(a.Id, a.P0).VoiceNumber);
        Assert.Equal("Voice 2", Shown(a.Id, a.P1));
        var c = Heard(9, 0);
        Assert.Equal("Anna", Shown(c.Id, c.P1));
        Assert.Equal(VoiceRowKind.Remembered, VoiceUi.Describe(_service, Manifest(b.Id), b.P1).Kind);
    }

    [Fact]
    public void CorrectingTheNameWhereItWasTyped_ShouldCorrectItEverywhere_ElsewhereOnlyThere()
    {
        var a = Heard(0, 1);
        var b = Heard(0, 2);
        Rename(b.Id, b.P0, "Ana");
        Rename(b.Id, b.P0, "Anna");
        Same(["Anna", "Anna"], Shown(a.Id, a.P0), Shown(b.Id, b.P0));
        Assert.Equal("Anna", _library.People.Single(p => p.IsNamed).Name);

        Rename(a.Id, a.P0, "Maria");                                 // "this is not Anna": only this recording
        Same(["Maria", "Anna"], Shown(a.Id, a.P0), Shown(b.Id, b.P0));
        Assert.Equal("Anna", _library.People.Single(p => p.IsNamed).Name);
    }

    [Fact]
    public void AKnownNameForANumber_ShouldJoinTheTwo_UnlessTheVoicesAreClearlyDifferent()
    {
        var anna = _library.AddPerson("Anna", [VoiceFakes.Stored(_profile.Space, VoiceFakes.AtCosine(0, 0.5), 15)]);   // too far to be recognised, near enough to be her
        var a = Heard(0, 1);
        var b = Heard(0, 2);
        Rename(a.Id, a.P0, "anna");
        Assert.Equal("Anna", Shown(b.Id, b.P0));
        Assert.Equal(3, _library.Find(anna.Id)!.Vectors.Count);
        Assert.DoesNotContain(_library.People, p => p.Number == 1);

        Rename(a.Id, a.P1, "Mark");
        var c = Heard(5, 6);
        Rename(c.Id, c.P0, "Mark");                                   // another Mark
        Assert.Equal("Mark", Shown(c.Id, c.P0));
        Assert.Single(_library.People, p => p.Name == "Mark");
        Assert.Contains(_library.People, p => p.Id == Person(c.Id, c.P0).VoiceId && !p.IsNamed);
    }

    [Fact]
    public void ANameThatStandsInTheSameRecording_ShouldLeaveTheNumberThere()
    {
        var a = Heard(0, 1);
        _f.Store.RenamePerson(a.Id, a.P1, "Anna");                    // typed while the library did not listen
        var b = Heard(0, 2);
        Rename(b.Id, b.P0, "Anna");
        Assert.Equal("Voice 1", Shown(a.Id, a.P0));                    // never two Annas in one recording
        Assert.Equal("Anna", Shown(b.Id, b.P0));
    }

    [Fact]
    public void RenameVoice_ShouldRenameEverywhereAndRefuseATakenName()
    {
        var a = Heard(0, 1);
        var (one, two) = (_library.People.Single(p => p.Number == 1).Id, _library.People.Single(p => p.Number == 2).Id);
        Assert.Equal(VoiceNameOutcome.Named, _service.RenameVoice(one, "Anna"));
        Assert.Equal(VoiceNameOutcome.Named, _service.RenameVoice(one, "Anna K."));
        Assert.Equal("Anna K.", Shown(a.Id, a.P0));
        Assert.Equal(VoiceNameOutcome.Taken, _service.RenameVoice(two, "anna k."));
        Assert.Equal("Voice 2", Shown(a.Id, a.P1));
        Assert.Equal(VoiceNameOutcome.Failed, _service.RenameVoice(two, "  "));
    }

    [Fact]
    public void Suggestion_ShouldStandNextToTheNumber_AndTheAnswerDecides()
    {
        var anna = _library.AddPerson("Anna", [VoiceFakes.Stored(_profile.Space, VoiceFakes.AtCosine(0, 0.54), 15)]);
        var a = Heard(0, 12);
        var b = Heard(0, 11);
        Assert.Equal("Voice 1", Shown(a.Id, a.P0));
        Assert.Equal("Anna", Assert.Single(Manifest(a.Id).Speakers!.VoiceSuggestions!).Name);

        Assert.True(_service.ConfirmSuggestion(a.Id, a.P0));
        Same(["Anna", "Anna"], Shown(a.Id, a.P0), Shown(b.Id, b.P0));     // Voice 1 was Anna all the time
        Assert.DoesNotContain(_library.People, p => p.Number == 1);
        Assert.Equal(anna.Id, Person(b.Id, b.P0).VoiceId);
    }

    [Fact]
    public void RejectedSuggestion_ShouldNeverJoinTheTwo()
    {
        var anna = _library.AddPerson("Anna", [VoiceFakes.Stored(_profile.Space, VoiceFakes.AtCosine(0, 0.54), 15)]);
        var a = Heard(0, 12);
        _service.RejectSuggestion(a.Id, a.P0);
        Assert.Null(Manifest(a.Id).Speakers!.VoiceSuggestions);
        Assert.True(_library.IsNotSame(anna.Id, Person(a.Id, a.P0).VoiceId!));
        Assert.Equal("Voice 1", Shown(a.Id, a.P0));
    }

    // ── two numbers, one person ───────────────────────────────────────────

    [Fact]
    public void NumbersThatGrowAlike_ShouldBecomeTheOlderOne_ButNotTwoWhoTalkTogether()
    {
        // Voice 0 was remembered twice (the first time badly); the next recording shows that both are one person.
        var bad = _library.AddUnknown([VoiceFakes.Stored(_profile.Space, VoiceFakes.AtCosine(0, 0.5), 15)])!;
        var a = Recording(3, 4);
        _f.Store.Update(a.Id, m => (m.Speakers!.People[0].VoiceId, m.Speakers.People[0].VoiceNumber, m.Speakers.People[0].VoiceAuto) = (bad.Id, bad.Number, true));
        var b = Heard(0, 1);
        Assert.Equal("Voice 2", Shown(b.Id, b.P0));
        _library.AddVectors(bad.Id, [VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(0), 60)]);
        var c = Heard(9, 10);                                          // any recording: the library is put in order after it

        Assert.Equal("Voice 1", Shown(b.Id, b.P0));
        Assert.Equal(bad.Id, Person(b.Id, b.P0).VoiceId);
        Assert.DoesNotContain(_library.People, p => p.Number == 2);
        Same(["Voice 4", "Voice 5"], Shown(c.Id, c.P0), Shown(c.Id, c.P1));

        // Alike, but both talk in one recording: two people.
        var (x, y) = (_library.People.Single(p => p.Number == 4), _library.People.Single(p => p.Number == 5));
        _library.AddVectors(x.Id, [VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(10), 60)]);
        Heard(11, 12);
        Assert.Contains(_library.People, p => p.Id == x.Id);
        Assert.Contains(_library.People, p => p.Id == y.Id);
    }

    [Fact]
    public void MergingTwoSpeakers_ShouldJoinTheirNumbers_AndSplitGivesTheNumberBackToItsOwner()
    {
        _library.AddUnknown([VoiceFakes.Stored(_profile.Space, VoiceFakes.AtCosine(0, 0.55, otherAxis: 1), 15)]);
        var a = Heard(5, 0);
        var second = Person(a.Id, a.P1);
        Assert.Equal(3, second.VoiceNumber);
        _f.Store.Update(a.Id, m => (m.Speakers!.People[0].VoiceId, m.Speakers.People[0].VoiceNumber) = (_library.People.Single(p => p.Number == 1).Id, 1));

        _speakers.MergePeople(a.Id, a.P1, a.P0);
        _speakers.VoiceWork.Wait(TimeSpan.FromSeconds(20));
        Assert.Equal("Voice 1", Shown(a.Id, a.P1));                    // the older number
        Assert.DoesNotContain(_library.People, p => p.Number == 3);

        _speakers.SplitPerson(a.Id, a.P1);
        Assert.Equal("Voice 1", Shown(a.Id, a.P0));                    // it was theirs before the merge
        Assert.Null(Person(a.Id, a.P1).VoiceId);
    }

    [Fact]
    public void ASpeakerWithoutANumber_ShouldTakeOverTheOneOfTheMergedSpeaker_AndGiveItBack()
    {
        var a = Heard(0, 0);                                           // P1 = the same voice, no number
        _speakers.MergePeople(a.Id, a.P1, a.P0);
        _speakers.VoiceWork.Wait(TimeSpan.FromSeconds(20));
        Assert.Equal("Voice 1", Shown(a.Id, a.P1));
        _speakers.SplitPerson(a.Id, a.P1);
        Same(["Voice 1", "Speaker 2"], Shown(a.Id, a.P0), Shown(a.Id, a.P1));
    }

    // ── another voice model ───────────────────────────────────────────────

    [Fact]
    public void ANewVoiceModel_ShouldRecomputeNamesAndNumbersFromTheRecordings()
    {
        var a = Heard(0, 1);
        Rename(a.Id, a.P0, "Anna");
        var other = VoiceFakes.Profile("other-model");
        _embedders.Profile = other;
        Assert.True(_service.NeedsRecompute);
        var states = new List<VoiceRecomputeState?>();
        _service.RecomputeChanged += () => states.Add(_service.Recompute);

        var report = _service.Reenrol();
        Assert.Equal((2, 2, 0, 0), (report.People, report.Recordings, report.NoAudio, report.Failed));
        Assert.False(_service.NeedsRecompute);
        Assert.All(_library.People, p => Assert.Contains(p.Vectors, v => v.Space == other.Space));
        Assert.Equal([new VoiceRecomputeState(0, 2), new VoiceRecomputeState(1, 2), new VoiceRecomputeState(2, 2), null], states);

        var b = Heard(1, 0);
        Same(["Voice 2", "Anna"], Shown(b.Id, b.P0), Shown(b.Id, b.P1));
    }

    [Fact]
    public void WithoutAudio_TheOldModelShouldRecogniseThePerson_WhoThenGetsAVectorOfTheNewOne()
    {
        var a = Heard(0, 1);
        File.Delete(Path.Combine(_f.Store.TryGetFolder(a.Id)!, "audio.wav"));
        var other = VoiceFakes.Profile("other-model");
        _embedders.Others.Add(_profile);
        _embedders.Profile = other;
        var report = _service.Reenrol();
        Assert.Equal((0, 2), (report.People, report.NoAudio));
        Assert.False(_service.NeedsRecompute);                          // tried in vain: not again before the next start
        Assert.Equal(2, _service.Status.NeedReenrol);

        var b = Heard(0, 7);
        Same(["Voice 1", "Voice 3"], Shown(b.Id, b.P0), Shown(b.Id, b.P1));
        Assert.Contains(_library.People.Single(p => p.Number == 1).Vectors, v => v.Space == other.Space);
        Assert.Equal(1, _service.Status.NeedReenrol);
    }

    [Fact]
    public void Recompute_ShouldUseAFewRecordings_AndStopWhenAskedTo()
    {
        for (var i = 0; i < 6; i++)
            Heard(0, i + 1);
        _embedders.Profile = VoiceFakes.Profile("other-model");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => _service.Reenrol(cancellationToken: stop.Token));
        Assert.Null(_service.Recompute);
        Assert.True(_service.NeedsRecompute);

        _service.Reenrol();
        var one = _library.People.Single(p => p.Number == 1);
        Assert.Equal(VoiceService.MaxRecomputeRecordings, one.Vectors.Count(v => v.Space == "other-model@1"));
        Assert.Equal(6, one.Vectors.Count(v => v.Space == _profile.Space));   // switching back needs no work
    }

    [Fact]
    public async Task Upkeep_ShouldRecomputeAfterAModelChange_ButNotWhileRecording()
    {
        Heard(0, 1);
        var recording = true;
        using var upkeep = new VoiceUpkeep(() => _service, () => recording, TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        _embedders.Profile = VoiceFakes.Profile("other-model");
        upkeep.Start();
        await Task.Delay(100);
        Assert.True(_service.NeedsRecompute);

        recording = false;
        upkeep.Poke();
        for (var i = 0; i < 500 && upkeep.Rounds == 0; i++)
            await Task.Delay(10);
        Assert.False(_service.NeedsRecompute);
        Assert.Equal(0, _service.Status.NeedReenrol);
    }

    // ── forgetting ────────────────────────────────────────────────────────

    [Fact]
    public void ForgetAndDeleteAll_ShouldTakeTheNumbersOutOfTheRecordings()
    {
        var a = Heard(0, 1);
        _service.Forget(Person(a.Id, a.P0).VoiceId!);
        Same(["Speaker 1", "Voice 2"], Shown(a.Id, a.P0), Shown(a.Id, a.P1));
        _service.DeleteAll();
        Assert.Equal("Speaker 2", Shown(a.Id, a.P1));
        Assert.Equal(0, _library.Count);
    }

    [Fact]
    public void Prune_ShouldKeepEveryVoiceThatHasARecording()
    {
        _now = DateTimeOffset.UtcNow;
        var a = Heard(0, 1);
        Rename(a.Id, a.P1, "Anna");
        _now += TimeSpan.FromDays(2000);
        Assert.Equal(0, _service.Prune());
        Assert.Equal("Voice 1", Shown(a.Id, a.P0));

        _f.Store.DeleteRecording(a.Id);
        Assert.Equal(1, _service.Prune());
        Assert.Equal("Anna", Assert.Single(_library.People).Name);     // a name is never dropped
    }

    [Fact]
    public void Prune_ShouldForgetAVoiceWithoutRecordingsAfterNinetyDays_HoweverManyThereAre()
    {
        for (var i = 0; i < 1000; i++)
            _library.AddUnknown([VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(i % 16, 0.5, i))]);
        _now += TimeSpan.FromDays(89);
        Assert.Equal(0, _service.Prune());
        Assert.Equal(1000, _library.Count);
        _now += TimeSpan.FromDays(2);
        Assert.Equal(1000, _service.Prune());
    }

    [Fact]
    public void HeardIn_ShouldCountTheRecordingsOfAVoice()
    {
        var a = Heard(0, 1);
        Heard(0, 2);
        var heard = _service.HeardIn();
        Assert.Equal(2, heard[Person(a.Id, a.P0).VoiceId!].Recordings);
        Assert.Equal(1, heard[Person(a.Id, a.P1).VoiceId!].Recordings);
    }

    // ── live ──────────────────────────────────────────────────────────────

    [Fact]
    public void Live_ANumberShouldBeShownWhenItIsSure_AndNeverAsAQuestion()
    {
        var one = _library.AddUnknown([VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(0))])!;
        var namer = new LiveVoiceNamer(_library.People, _profile);
        namer.OnWindow(0, VoiceFakes.Vector(0), 3);
        Assert.Null(namer.NameOf(0));                                     // one agreeing window: still "Speaker 1"
        namer.OnWindow(0, VoiceFakes.Vector(0), 3);
        Assert.Equal(new LiveSpeakerLabel("Voice 1", false), namer.NameOf(0));
        namer.OnWindow(1, VoiceFakes.Vector(0), 3);
        namer.OnWindow(1, VoiceFakes.Vector(0), 3);
        Assert.Null(namer.NameOf(1));                                     // one number for one channel
        Assert.Equal(one.Id, Assert.Single(namer.Results()).VoiceId);
    }

    [Fact]
    public void Library_ShouldKeepNumbersAcrossAReload()
    {
        using var dir = new TempDirectory();
        var file = VoiceLibrary.FileIn(dir.Path);
        var library = new VoiceLibrary(file);
        library.AddUnknown([VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(0))]);
        var two = library.AddUnknown([VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(1))])!;
        library.Forget(two.Id);

        var again = new VoiceLibrary(file);
        Assert.Equal(1, Assert.Single(again.People).Number);
        Assert.False(again.People[0].IsNamed);
        Assert.Equal(3, again.AddUnknown([VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(2))])!.Number);
        Assert.Null(again.AddUnknown([new VoiceVector { Space = "x", Data = [1, 2, 3] }]));
    }
}
