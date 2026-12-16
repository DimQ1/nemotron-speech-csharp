using System.Text.Json;
using VoiceType.Uno.History;
using VoiceType.Uno.Mcp;
using VoiceType.Uno.Tests.History;
using Xunit;

namespace VoiceType.Uno.Tests.Mcp;

public class McpHistoryToolsTests : IDisposable
{
    private readonly SpeakerFixtures _f = new();
    private readonly FakeRemover _remover = new();
    private readonly HashSet<string> _hidden = [];
    private readonly FakeSpeakerService _speakers;

    public McpHistoryToolsTests() => _speakers = new FakeSpeakerService(_f.Store);

    public void Dispose() => _f.Dispose();

    private McpHistoryTools Tools(bool withSpeakers = true) =>
        new(_f.Store, withSpeakers ? _speakers : null, _remover, _hidden.Contains);

    private sealed class FakeRemover : IMcpRecordingRemover
    {
        public List<string> Removed { get; } = [];
        public int UndoSeconds { get; set; } = 8;

        public Task<McpRemoval> RemoveAsync(string recordingId, CancellationToken cancellationToken)
        {
            Removed.Add(recordingId);
            return Task.FromResult(new McpRemoval(UndoSeconds));
        }
    }

    /// <summary>The real layer reader over the store; only what the tools call is implemented.</summary>
    private sealed class FakeSpeakerService(RecordingStore store) : ISpeakerService
    {
        public bool IsModelAvailable => true;
        public string ModelStatus => "fake";
        public List<(string Recording, string Person, string Name)> Renames { get; } = [];

        public SpeakerLayerView? GetLayer(string recordingId, string versionId)
        {
            var manifest = store.Get(recordingId)?.Manifest;
            var info = manifest?.CurrentSpeakerLayer(versionId);
            if (manifest is null || info is null)
                return null;
            var run = store.LoadDiarizationRun(recordingId, info.Run);
            return SpeakerViews.Build(manifest, info, store.LoadSpeakerLayer(recordingId, info.Id), run);
        }

        public string? EnqueueDiarize(string recordingId, string versionId, bool runNow) => null;

        public void RenamePerson(string recordingId, string personId, string name)
        {
            Renames.Add((recordingId, personId, name));
            store.RenamePerson(recordingId, personId, name);
        }

        public void SetPersonColor(string recordingId, string personId, int color) { }
        public void MergePeople(string recordingId, string intoPersonId, string fromPersonId) { }
        public void SplitPerson(string recordingId, string personId) { }
        public event Action<string>? Changed { add { } remove { } }
    }

    /// <summary>Four segments: Anna (p1) on even, Mark (p2) on odd ones; named.</summary>
    private string Labelled(bool named = true)
    {
        var id = _f.CreateRecording(segments: 4, decoder: true);
        var run = _f.AddRun(id, 16, SpeakerFixtures.Alternating(4));
        _f.Label(id, run.Id);
        if (named)
        {
            _f.Store.RenamePerson(id, "p1", "Anna");
            _f.Store.RenamePerson(id, "p2", "Mark");
        }
        return id;
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    // ── list ────────────────────────────────────────────────────────────

    [Fact]
    public void ListRecordings_ShouldPageNewestFirstWithTotals()
    {
        var older = _f.CreateRecording(segments: 2);
        var newer = _f.CreateRecording(segments: 2);
        _f.Store.Update(newer, m => m.StartedAt = m.StartedAt.AddHours(1));

        var first = Json(Tools().ListRecordings(offset: 0, limit: 1));
        var second = Json(Tools().ListRecordings(offset: 1, limit: 1));

        Assert.Equal(2, first.GetProperty("total").GetInt32());
        Assert.Equal(newer, first.GetProperty("recordings")[0].GetProperty("id").GetString());
        Assert.Equal(older, second.GetProperty("recordings")[0].GetProperty("id").GetString());
        Assert.Equal(1, second.GetProperty("offset").GetInt32());
    }

    [Fact]
    public void ListRecordings_ShouldDescribeTitleDurationVersionsAndLanguages()
    {
        var id = _f.CreateRecording(segments: 3);
        _f.Store.Rename(id, "Weekly sync");

        var recording = Json(Tools().ListRecordings()).GetProperty("recordings")[0];

        Assert.Equal(id, recording.GetProperty("id").GetString());
        Assert.Equal("Weekly sync", recording.GetProperty("title").GetString());
        Assert.Equal(12, recording.GetProperty("durationSeconds").GetDouble());
        Assert.Equal("0:12", recording.GetProperty("duration").GetString());
        Assert.Equal("v1", recording.GetProperty("currentVersion").GetString());
        Assert.Equal("en", recording.GetProperty("languages")[0].GetString());
        var version = recording.GetProperty("versions")[0];
        Assert.Equal("v1", version.GetProperty("id").GetString());
        Assert.Equal("live", version.GetProperty("kind").GetString());
        Assert.True(version.GetProperty("isCurrent").GetBoolean());
    }

    [Fact]
    public void ListRecordings_ShouldCountTheSpeakersOfTheCurrentVersion()
    {
        Labelled();

        var recording = Json(Tools().ListRecordings()).GetProperty("recordings")[0];

        Assert.Equal(2, recording.GetProperty("speakerCount").GetInt32());
        Assert.True(recording.GetProperty("versions")[0].GetProperty("hasSpeakers").GetBoolean());
    }

    [Fact]
    public void ListRecordings_ShouldClampThePageSizeAndTheOffset()
    {
        _f.CreateRecording(segments: 1);

        var result = Json(Tools().ListRecordings(offset: -5, limit: 100_000));

        Assert.Equal(0, result.GetProperty("offset").GetInt32());
        Assert.Equal(McpHistoryTools.MaxPageSize, result.GetProperty("limit").GetInt32());
        Assert.Equal(McpHistoryTools.DefaultPageSize, Json(Tools().ListRecordings(limit: 0)).GetProperty("limit").GetInt32());
    }

    [Fact]
    public void ListRecordings_ShouldHideARecordingWaitingForItsDelete()
    {
        var gone = _f.CreateRecording(segments: 1);
        var kept = _f.CreateRecording(segments: 1);
        _hidden.Add(gone);

        var result = Json(Tools().ListRecordings());

        Assert.Equal(1, result.GetProperty("total").GetInt32());
        Assert.Equal(kept, result.GetProperty("recordings")[0].GetProperty("id").GetString());
    }

    // ── search ──────────────────────────────────────────────────────────

    [Fact]
    public void SearchRecordings_ShouldFindTextTitleAndSpeakerWithTheMatchingLine()
    {
        var id = Labelled();

        var byText = Json(Tools().SearchRecordings("w2x3"));
        var bySpeaker = Json(Tools().SearchRecordings("anna"));

        Assert.Equal(1, byText.GetProperty("total").GetInt32());
        var hit = byText.GetProperty("hits")[0];
        Assert.Equal(id, hit.GetProperty("id").GetString());
        Assert.Equal("transcript", hit.GetProperty("matchedIn")[0].GetString());
        Assert.Equal(2, hit.GetProperty("segment").GetProperty("index").GetInt32());
        Assert.Equal("00:08", hit.GetProperty("segment").GetProperty("time").GetString()[3..]);
        Assert.Equal("Anna", hit.GetProperty("segment").GetProperty("speaker").GetString());
        Assert.Equal(1, bySpeaker.GetProperty("total").GetInt32());
        Assert.Equal(0, Json(Tools().SearchRecordings("nothing like this")).GetProperty("total").GetInt32());
    }

    [Fact]
    public void SearchRecordings_ShouldRefuseAnEmptyQueryAndSkipHiddenRecordings()
    {
        var id = _f.CreateRecording(segments: 2);

        var error = Assert.Throws<McpToolException>(() => Tools().SearchRecordings("  "));
        Assert.Contains("query", error.Message);

        _hidden.Add(id);
        Assert.Equal(0, Json(Tools().SearchRecordings("w0x0")).GetProperty("total").GetInt32());
    }

    // ── transcript ──────────────────────────────────────────────────────

    [Fact]
    public void GetTranscript_ShouldGiveTimestampedLinesWithSpeakerNames()
    {
        var id = Labelled();

        var text = Tools().GetTranscript(id);

        Assert.Contains("Recording " + id, text);
        Assert.Contains("version v1 (live)", text);
        Assert.Contains("Speakers: Anna, Mark", text);
        Assert.Contains("[00:00:00] Anna: w0x0 w0x1", text);
        Assert.Contains("[00:00:04] Mark: w1x0", text);
    }

    [Fact]
    public void GetTranscript_ShouldLeaveOutNamesAndTimestampsWhenAsked()
    {
        var id = Labelled();

        var plain = Tools().GetTranscript(id, includeTimestamps: false, includeSpeakers: false);

        Assert.DoesNotContain("[00:", plain);
        Assert.DoesNotContain("Anna", plain);
        Assert.Contains("w0x0 w0x1", plain);
        var named = Tools().GetTranscript(id, includeTimestamps: false);
        Assert.Contains("Anna: w0x0", named);
        Assert.DoesNotContain("[00:", named);
    }

    [Fact]
    public void GetTranscript_ShouldReadAnyVersion()
    {
        var id = Labelled();
        var edit = _f.Store.SaveEdit(id, "v1", new[] { "completely different words", "two", "three", "four" });
        _f.Store.SetCurrentVersion(id, "v1");

        var v1 = Tools().GetTranscript(id);
        var v2 = Tools().GetTranscript(id, versionId: edit.Id);

        Assert.Contains("w0x0", v1);
        Assert.Contains("completely different words", v2);
        Assert.Contains($"version {edit.Id} (edited)", v2);
        var error = Assert.Throws<McpToolException>(() => Tools().GetTranscript(id, versionId: "v9"));
        Assert.Contains("v1", error.Message);
    }

    [Fact]
    public void GetTranscript_ShouldAddTheTranslationUnderEachLine()
    {
        var id = _f.CreateRecording(segments: 2);
        var info = new TranslationInfo { SourceVersion = "v1", TargetLanguage = "ru", Status = TranslationStatuses.Complete };
        var document = new TranslationDocument
        {
            SourceVersion = "v1", TargetLanguage = "ru",
            Segments = [new TranslationSegment { Index = 0, Text = "привет мир" }, new TranslationSegment { Index = 1, Text = "пока" }],
        };
        _f.Store.SaveTranslation(id, info, document);

        var withoutTranslation = Tools().GetTranscript(id);
        var withTranslation = Tools().GetTranscript(id, includeTranslation: true);
        var byLanguage = Tools().GetTranscript(id, translationLanguage: "RU");

        Assert.DoesNotContain("привет", withoutTranslation);
        Assert.Contains("привет мир", withTranslation);
        Assert.Contains("Translation: ru", withTranslation);
        Assert.Contains("привет мир", byLanguage);
        var error = Assert.Throws<McpToolException>(() => Tools().GetTranscript(id, translationLanguage: "de"));
        Assert.Contains("Available: ru", error.Message);
    }

    [Fact]
    public void GetTranscript_ShouldSayWhenThereIsNoTranslation()
    {
        var id = _f.CreateRecording(segments: 1);

        var error = Assert.Throws<McpToolException>(() => Tools().GetTranscript(id, includeTranslation: true));

        Assert.Contains("no translation", error.Message);
    }

    [Fact]
    public void GetTranscript_ShouldWindowByTime()
    {
        var id = _f.CreateRecording(segments: 6);

        var window = Tools().GetTranscript(id, fromSeconds: 8, toSeconds: 16);

        Assert.DoesNotContain("w1x0", window);
        Assert.Contains("w2x0", window);
        Assert.Contains("w3x0", window);
        Assert.DoesNotContain("w4x0", window);
    }

    [Fact]
    public void GetTranscript_ShouldCutAVeryLongTranscriptWithANoteHowToContinue()
    {
        var id = _f.CreateRecording(segments: 1);
        var doc = new TranscriptDocument();
        for (var i = 0; i < 3000; i++)
            doc.Segments.Add(new TranscriptSegment { Index = i, Start = i * 5, End = i * 5 + 4, Text = new string('a', 60) + " " + i });
        doc.Text = TranscriptDocument.JoinSegments(doc.Segments);
        var version = _f.Store.AddVersion(id, HistoryFixtures.LiveSpec(), doc);

        var text = Tools().GetTranscript(id, versionId: version.Id);

        Assert.True(text.Length < McpHistoryTools.MaxTranscriptCharacters + 600);
        Assert.Contains("Transcript cut", text);
        Assert.Contains("fromSeconds=", text);
    }

    [Fact]
    public void GetTranscript_ShouldRefuseAnUnknownOrMalformedId()
    {
        _f.CreateRecording(segments: 1);

        foreach (var bad in new[] { "", "  ", "zzzzzz", "..", "*", "a/b", "abc*", "../x" })
        {
            var error = Assert.Throws<McpToolException>(() => Tools().GetTranscript(bad));
            Assert.Contains("recording", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void GetTranscript_ShouldRefuseAHiddenRecording()
    {
        var id = _f.CreateRecording(segments: 1);
        _hidden.Add(id);

        Assert.Throws<McpToolException>(() => Tools().GetTranscript(id));
    }

    // ── speakers ────────────────────────────────────────────────────────

    [Fact]
    public void ListSpeakers_ShouldGiveNamesAndTalkTime()
    {
        var id = Labelled();

        var result = Json(Tools().ListSpeakers(id));

        Assert.True(result.GetProperty("hasSpeakerLayer").GetBoolean());
        var speakers = result.GetProperty("speakers").EnumerateArray().ToList();
        Assert.Equal(new[] { "Anna", "Mark" }, speakers.Select(s => s.GetProperty("name").GetString()).Order().ToArray());
        Assert.All(speakers, s => Assert.True(s.GetProperty("hasOwnName").GetBoolean()));
        Assert.Equal(8, speakers[0].GetProperty("talkSeconds").GetDouble());
        Assert.Equal(50, speakers[0].GetProperty("talkPercent").GetDouble());
    }

    [Fact]
    public void ListSpeakers_ShouldExplainAMissingLayer()
    {
        var id = _f.CreateRecording(segments: 1);

        var result = Json(Tools().ListSpeakers(id));

        Assert.False(result.GetProperty("hasSpeakerLayer").GetBoolean());
        Assert.Empty(result.GetProperty("speakers").EnumerateArray());
        Assert.Contains("speaker", result.GetProperty("note").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no speaker service", Json(Tools(withSpeakers: false).ListSpeakers(id)).GetProperty("note").GetString());
    }

    [Fact]
    public void ListSpeakers_ShouldMarkDefaultNamesAsNotOwn()
    {
        var id = Labelled(named: false);

        var speakers = Json(Tools().ListSpeakers(id)).GetProperty("speakers").EnumerateArray().ToList();

        Assert.All(speakers, s => Assert.False(s.GetProperty("hasOwnName").GetBoolean()));
        Assert.All(speakers, s => Assert.StartsWith("Speaker", s.GetProperty("name").GetString()));
    }

    // ── rename ──────────────────────────────────────────────────────────

    [Fact]
    public void RenameRecording_ShouldSetTheTitle()
    {
        var id = _f.CreateRecording(segments: 1);

        var message = Tools().RenameRecording(id, "  Board meeting ");

        Assert.Contains("Board meeting", message);
        Assert.Equal("Board meeting", _f.Store.Get(id)!.Manifest.EffectiveTitle);
    }

    [Fact]
    public void RenameRecording_ShouldRefuseEmptyAndRecordingOnes()
    {
        var id = _f.CreateRecording(segments: 1);
        Assert.Throws<McpToolException>(() => Tools().RenameRecording(id, " "));
        Assert.Throws<McpToolException>(() => Tools().RenameRecording(id, new string('x', 201)));
        Assert.Throws<McpToolException>(() => Tools().RenameRecording("nope00", "x"));

        _f.Store.Update(id, m => m.State = RecordingStates.Recording);
        var error = Assert.Throws<McpToolException>(() => Tools().RenameRecording(id, "x"));
        Assert.Contains("still being recorded", error.Message);
    }

    [Fact]
    public void RenameSpeaker_ShouldRenameByIdOrByCurrentName()
    {
        var id = Labelled(named: false);

        Tools().RenameSpeaker(id, "p1", "Anna");
        Tools().RenameSpeaker(id, "anna", "Anna K.");

        Assert.Equal(new[] { "p1:Anna", "p1:Anna K." }, _speakers.Renames.Select(r => r.Person + ":" + r.Name).ToArray());
        Assert.Equal("Anna K.", _f.Store.Get(id)!.Manifest.Speakers!.People.Single(p => p.Id == "p1").Name);
    }

    [Fact]
    public void RenameSpeaker_ShouldRefuseANameAnotherSpeakerHas()
    {
        var id = Labelled();

        var error = Assert.Throws<McpToolException>(() => Tools().RenameSpeaker(id, "p2", "  anna "));

        Assert.Contains("already called \"Anna\"", error.Message);
        Assert.Contains("merge", error.Message);
        Assert.Empty(_speakers.Renames.Where(r => r.Person == "p2" && r.Name.Contains("anna", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("Mark", _f.Store.Get(id)!.Manifest.Speakers!.People.Single(p => p.Id == "p2").Name);
    }

    [Fact]
    public void RenameSpeaker_ShouldAllowKeepingTheOwnName()
    {
        var id = Labelled();

        Tools().RenameSpeaker(id, "p1", "ANNA");

        Assert.Equal("ANNA", _f.Store.Get(id)!.Manifest.Speakers!.People.Single(p => p.Id == "p1").Name);
    }

    [Fact]
    public void RenameSpeaker_ShouldExplainUnknownSpeakersLayersAndEmptyNames()
    {
        var id = Labelled();
        var plain = _f.CreateRecording(segments: 1);

        Assert.Contains("No speaker 'p9'", Assert.Throws<McpToolException>(() => Tools().RenameSpeaker(id, "p9", "X")).Message);
        Assert.Contains("no speaker layer", Assert.Throws<McpToolException>(() => Tools().RenameSpeaker(plain, "p1", "X")).Message);
        Assert.Throws<McpToolException>(() => Tools().RenameSpeaker(id, "p1", " "));
        Assert.Throws<McpToolException>(() => Tools().RenameSpeaker(id, "p1", new string('x', McpHistoryTools.MaxNameLength + 1)));
        Assert.Throws<McpToolException>(() => Tools().RenameSpeaker(id, " ", "X"));
        Assert.Contains("no speaker service", Assert.Throws<McpToolException>(() => Tools(withSpeakers: false).RenameSpeaker(id, "p1", "X")).Message);
    }

    // ── delete ──────────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteRecording_ShouldGoThroughTheRemoverAndMentionTheUndoWindow()
    {
        var id = _f.CreateRecording(segments: 1);
        _f.Store.Rename(id, "Old call");

        var message = await Tools().DeleteRecordingAsync(id);

        Assert.Equal([id], _remover.Removed);
        Assert.Contains("Old call", message);
        Assert.Contains("undo it for 8 seconds", message);
        _remover.UndoSeconds = 0;
        Assert.DoesNotContain("undo", await Tools().DeleteRecordingAsync(id));
    }

    [Fact]
    public async Task DeleteRecording_ShouldRefuseUnknownHiddenAndStillRecordingOnes()
    {
        var id = _f.CreateRecording(segments: 1);
        await Assert.ThrowsAsync<McpToolException>(() => Tools().DeleteRecordingAsync("nope00"));

        _f.Store.Update(id, m => m.State = RecordingStates.Recording);
        var error = await Assert.ThrowsAsync<McpToolException>(() => Tools().DeleteRecordingAsync(id));
        Assert.Contains("stop the recording", error.Message);

        _f.Store.Update(id, m => m.State = RecordingStates.Complete);
        _hidden.Add(id);
        await Assert.ThrowsAsync<McpToolException>(() => Tools().DeleteRecordingAsync(id));
        Assert.Empty(_remover.Removed);
    }
}
