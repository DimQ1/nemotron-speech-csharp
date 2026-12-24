using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;
using VoiceType.Uno.Tests.History;
using VoiceType.Uno.Tests.Localization;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

/// <summary>The voices sheet (order, search, duplicates), the voice line of a speaker, the status texts, and what starts the upkeep.</summary>
[Collection(LanguageSwitchCollection.Name)]
public sealed class VoiceListTests : IDisposable
{
    private readonly string _language = Loc.Current.Code;
    private readonly SpeakerFixtures _f = new();
    private readonly TempDirectory _files = new();
    private readonly SpeakerModelProfile _profile = VoiceFakes.Profile();
    private readonly FakeVoiceEmbedderFactory _embedders;
    private readonly VoiceLibrarySettings _settings = new() { Enabled = true };
    private readonly VoiceLibrary _library;
    private readonly VoiceService _service;
    private readonly SpeakerService _speakers;
    private readonly Dictionary<string, Func<double, int>> _voices = [];
    private DateTimeOffset _now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    public VoiceListTests()
    {
        Loc.SetLanguage("en");
        _library = new VoiceLibrary(now: () => _now);
        _embedders = new FakeVoiceEmbedderFactory(_profile);
        _service = new VoiceService(
            _library, _f.Store, _embedders, () => _settings, id => _voices.TryGetValue(id, out var v) ? new FakeVoiceAudio(v) : null, () => _now);
        _speakers = new SpeakerService(
            _f.Store, new JobQueue(Path.Combine(_files.Path, "jobs.json")), new NoDiarizer(), () => new HistorySettings(), voices: () => _service);
    }

    public void Dispose()
    {
        Loc.SetLanguage(_language);
        _f.Dispose();
        _files.Dispose();
    }

    private sealed class NoDiarizer : IDiarizerFactory
    {
        public DiarizerModelRef? Find(string? preferredFolder = null) => null;
        public IJobDiarizer Create(DiarizerModelRef model, DiarizerRunOptions options) => throw new NotSupportedException();
    }

    /// <summary>A recording of two voices that take turns of 4 s, with the speakers looked up in the library.</summary>
    private (string Id, string P0, string P1) Heard(int voiceOf0, int voiceOf1)
    {
        var id = _f.CreateRecording(6);
        var run = _f.AddRun(id, 24, SpeakerFixtures.Alternating(6));
        _f.Label(id, run.Id);
        File.WriteAllBytes(Path.Combine(_f.Store.TryGetFolder(id)!, "audio.wav"), [0]);
        _voices[id] = t => (int)(t / 4) % 2 == 0 ? voiceOf0 : voiceOf1;
        _service.IdentifyRun(id, run.Id);
        var people = _f.Store.Get(id)!.Manifest.Speakers!.People;
        return (id, people[0].Id, people[1].Id);
    }

    private VoiceRowState Row(string recording, string person) => VoiceUi.DescribeAll(_service, _f.Store.Get(recording)!.Manifest)[person];

    private VoicePerson Named(string name, int voice) => _library.AddPerson(name, [VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(voice), 45)]);

    private VoicePerson Unknown(int voice)
    {
        _now += TimeSpan.FromMinutes(1);
        return _library.AddUnknown([VoiceFakes.Stored(_profile.Space, VoiceFakes.Vector(voice))])!;
    }

    private static string Titles(IEnumerable<VoiceListItem> items) => string.Join(" | ", items.Select(i => i.Title));

    private static VoiceListItem Item(string title, int? number = null, int minute = 0) =>
        new(title, title, number is null, number, 30, null, DateTimeOffset.UnixEpoch.AddMinutes(minute));

    // ── the voice line of a speaker ───────────────────────────────────────

    [Fact]
    public void Row_ShouldSayThatTheNumberStays_UntilTheVoiceHasAName()
    {
        var a = Heard(0, 1);
        Assert.Equal(new VoiceRowState(VoiceRowKind.Numbered, "Voice 1"), Row(a.Id, a.P0));
        Assert.Equal(new VoiceRowState(VoiceRowKind.Numbered, "Voice 2"), VoiceUi.Describe(_service, _f.Store.Get(a.Id)!.Manifest, a.P1));

        _library.Forget(_library.People.Single(p => p.Number == 2).Id);   // the number is only a label now
        Assert.Equal(VoiceRowKind.Hidden, Row(a.Id, a.P1).Kind);

        _settings.Enabled = false;
        Assert.Empty(VoiceUi.DescribeAll(_service, _f.Store.Get(a.Id)!.Manifest));
        Assert.Empty(VoiceUi.DescribeAll(null, null));
    }

    [Fact]
    public void Row_ShouldAskTheQuestionBeforeShowingTheNumber()
    {
        var a = Heard(0, 1);
        var anna = Named("Anna", 9);
        _f.Store.Update(a.Id, m => m.Speakers!.VoiceSuggestions = [new VoiceSuggestionInfo { Person = a.P0, Voice = anna.Id, Name = "Anna" }]);
        Assert.Equal(new VoiceRowState(VoiceRowKind.Suggested, "Anna"), Row(a.Id, a.P0));
        Assert.Equal(VoiceRowKind.Numbered, Row(a.Id, a.P1).Kind);
    }

    [Fact]
    public void ANameTypedInTheSheet_ShouldEndWithAChangeOfTheRecording_ThatShowsTheVoiceAsRemembered()
    {
        var a = Heard(0, 1);
        var last = VoiceRowKind.Hidden;
        _speakers.Changed += id => last = id == a.Id ? Row(a.Id, a.P0).Kind : last;   // the sheet draws the rows again on every change

        _speakers.RenamePerson(a.Id, a.P0, "Anna");
        Assert.True(_speakers.VoiceWork.Wait(TimeSpan.FromSeconds(20)));

        Assert.Equal(VoiceRowKind.Remembered, last);
    }

    // ── the list ──────────────────────────────────────────────────────────

    [Fact]
    public void Load_ShouldListNamesFirst_ThenTheNumbersHeardLast()
    {
        Heard(0, 1);                                          // Voice 1, Voice 2
        Named("maria", 9);
        Named("Boris", 10);
        _now += TimeSpan.FromDays(1);
        var third = Unknown(11);                              // Voice 3, a day later, in no recording

        var data = VoiceList.Load(_service);

        Assert.Equal("Boris | maria | Voice 3 | Voice 1 | Voice 2", Titles(data.Items));
        Assert.Equal(5, data.Status.Usable);
        Assert.Equal(3, data.Status.Unknown);
        var one = data.Items.Single(i => i.Number == 1);
        Assert.Equal(1, one.Heard!.Recordings);
        Assert.StartsWith(VoiceUi.PersonLine(_library.People.Single(p => p.Number == 1), _profile.Space) + " · 1 recording, last on ", one.Line);
        Assert.Equal("Give a name", one.RenameText);
        Assert.Equal("Name for Voice 1", one.RenameName);
        Assert.Equal("Forget the voice of Voice 1", one.ForgetName);
        var named = data.Items[0];
        Assert.Equal("Rename", named.RenameText);
        Assert.Equal("45 s of speech", named.Line);           // in no recording: nothing is said about recordings
        Assert.Null(data.Items.Single(i => i.Id == third.Id).Heard);
    }

    [Fact]
    public void Load_ShouldMarkPeopleOfAnotherModel_AndBeEmptyWithoutAModel()
    {
        Named("Anna", 0);
        _embedders.Profile = VoiceFakes.Profile("other-model");
        Assert.Equal(Loc.T("Voices.Person.OtherModel"), Assert.Single(VoiceList.Load(_service).Items).Line);

        _embedders.Profile = null;
        var data = VoiceList.Load(_service);
        Assert.Empty(data.Items);
        Assert.True(data.Status.ModelMissing);
    }

    [Theory]
    [InlineData("", "Anna Müller | Boris | Voice 120 | Voice 12 | Voice 3")]
    [InlineData("   ", "Anna Müller | Boris | Voice 120 | Voice 12 | Voice 3")]
    [InlineData("MULL", "Anna Müller")]
    [InlineData("müller anna", "Anna Müller")]
    [InlineData("12", "Voice 12 | Voice 120")]                // the number that was typed comes first
    [InlineData("voice 12", "Voice 12 | Voice 120")]
    [InlineData("voice", "Voice 120 | Voice 12 | Voice 3")]
    [InlineData("4", "")]
    public void Search_ShouldFindNamesAndNumbers(string query, string expected)
    {
        var items = VoiceList.Sort([Item("Voice 3", 3, 1), Item("Boris"), Item("Voice 12", 12, 2), Item("Voice 120", 120, 3), Item("Anna Müller")]);
        Assert.Equal(expected, Titles(VoiceList.Search(items, query)));
    }

    [Fact]
    public void Search_ShouldBeQuickInALargeLibrary()
    {
        var items = VoiceList.Sort(Enumerable.Range(1, 50_000).Select(n => Item("Voice " + n, n, n)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("Voice 4711", VoiceList.Search(items, "4711")[0].Title);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
    }

    [Fact]
    public void FindDuplicate_ShouldKeepTheName_ThenTheOlderNumber()
    {
        Assert.Null(VoiceList.FindDuplicate(_service));
        var older = Unknown(0);
        var newer = Unknown(0);
        var pair = VoiceList.FindDuplicate(_service)!.Value;
        Assert.Equal((older.Id, newer.Id), (pair.Keep.Id, pair.Drop.Id));

        _library.MarkNotSame(older.Id, newer.Id);
        Assert.Null(VoiceList.FindDuplicate(_service));

        var number = Unknown(5);
        var anna = Named("Anna", 5);
        pair = VoiceList.FindDuplicate(_service)!.Value;
        Assert.Equal((anna.Id, number.Id), (pair.Keep.Id, pair.Drop.Id));
        Assert.Equal("Anna / Voice 3", VoiceUi.DisplayName(pair.Keep) + " / " + VoiceUi.DisplayName(pair.Drop));
    }

    // ── status of Settings ────────────────────────────────────────────────

    [Fact]
    public void StatusLine_ShouldCountNamesAndNumbersApart_ForTheModelInUse()
    {
        Named("Anna", 0);
        Assert.Equal("People remembered: 1.", VoiceUi.StatusLine(_service.Status));

        Unknown(1);
        Unknown(2);
        Assert.Equal("People remembered: 1. Without a name: 2.", VoiceUi.StatusLine(_service.Status));

        _embedders.Profile = VoiceFakes.Profile("other-model");
        Assert.Equal("People remembered: 0. Not usable with this model: 3.", VoiceUi.StatusLine(_service.Status));
    }

    [Fact]
    public void StatusNote_ShouldShowTheProgress_ThenWhomTheNewModelMissed()
    {
        var status = new VoiceStatus(true, _profile, 5, 3, 2, false, true);
        Assert.Equal("Computing the voices for the new voice model: 1 of 5…", VoiceUi.StatusNote(status, new VoiceRecomputeState(1, 5), waiting: true));
        Assert.Equal("", VoiceUi.StatusNote(status, null, waiting: true));
        Assert.Equal(Loc.T("Voices.Settings.NeedReenrolHint"), VoiceUi.StatusNote(status, null, waiting: false));
        Assert.Equal("", VoiceUi.StatusNote(status with { NeedReenrol = 0 }, null, waiting: false));
        Assert.Equal("", VoiceUi.StatusNote(status with { Enabled = false }, null, waiting: false));
    }

    // ── what starts the upkeep ────────────────────────────────────────────

    [Fact]
    public async Task Upkeep_ShouldLookAgainOnlyWhenTheLibraryOrTheModelChanged()
    {
        using var upkeep = new VoiceUpkeep(() => _service, () => false, TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        upkeep.PokeIfChanged();
        upkeep.Start();
        await RoundsAsync(upkeep, 1);
        await Task.Delay(50);
        var before = upkeep.Rounds;

        for (var i = 0; i < 20; i++)
            upkeep.PokeIfChanged();                          // a download reports its progress
        await Task.Delay(50);
        Assert.Equal(before, upkeep.Rounds);

        _embedders.Profile = VoiceFakes.Profile("other-model");
        upkeep.PokeIfChanged();
        await RoundsAsync(upkeep, before + 1);

        _settings.Enabled = false;
        upkeep.PokeIfChanged();
        await RoundsAsync(upkeep, before + 2);
    }

    private static async Task RoundsAsync(VoiceUpkeep upkeep, int rounds)
    {
        for (var i = 0; i < 500 && upkeep.Rounds < rounds; i++)
            await Task.Delay(10);
        Assert.True(upkeep.Rounds >= rounds, $"{upkeep.Rounds} of {rounds} rounds");
    }

    [Fact]
    public async Task SettingsStore_ShouldReportEveryChange_AndSurviveAFailingSubscriber()
    {
        var store = new SettingsStore(new SettingsService(Path.Combine(_files.Path, "settings.json")));
        var seen = new List<string>();
        store.Changed += () =>
        {
            seen.Add(store.Current.Language);
            throw new InvalidOperationException("a subscriber fails");
        };
        await store.MutateAsync(s => s.Language = "ru");
        var next = store.Snapshot();
        next.Language = "de";
        await store.ReplaceAsync(next);
        Assert.Equal(["ru", "de"], seen);
    }
}
