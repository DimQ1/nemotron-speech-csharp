using System.Runtime.CompilerServices;
using SpeechLib.Diarization;
using SpeechLib.Models;
using SpeechLib;
using SpeechLib.Translation;
using VoiceType.Uno.History;
using Xunit;

namespace VoiceType.Uno.Tests.History.Live;

/// <summary>The live translation by speaker turns (phase 1b): routing, mapping to the transcript's turns, parity with the plain path.</summary>
public class LiveTurnTranslationTests
{
    private static LiveSpeakerTurn Turn(long key, int channel, string text, bool pending = false, double start = 0) =>
        new(channel, channel < 0 ? 0 : channel + 1, channel < 0 ? -1 : channel, start, text, pending, key);

    private static LiveSpeakerSnapshot Snapshot(LiveLabelState state, string preview = "", params LiveSpeakerTurn[] turns) =>
        new(state, turns, preview, turns.Count(t => t.IsLabelled));

    private sealed class RecordingFeed : ITranslationFeed
    {
        public List<string> Plain { get; } = [];
        public List<IReadOnlyList<TranslationTurn>> Turns { get; } = [];

        public void Feed(string fullText) => Plain.Add(fullText);

        public void FeedTurns(IReadOnlyList<TranslationTurn> turns) => Turns.Add(turns);
    }

    private static LiveTranslationRouter Router(RecordingFeed feed, bool enabled = true, bool manual = false, bool injecting = false) =>
        new(feed, () => enabled, () => manual, () => injecting);

    // ── routing: parity with the plain path ───────────────────────────────────

    [Fact]
    public void Router_ShouldFeedPlainTextWhenLabelsAreOff()
    {
        var feed = NewFeed();
        var router = Router(feed);
        router.OnSnapshot(LiveSpeakerSnapshot.Empty);
        router.OnText("hello there");
        router.OnText("hello there friend");

        Assert.Equal(["hello there", "hello there friend"], feed.Plain);
        Assert.Empty(feed.Turns);
        Assert.False(router.UsesTurns);
    }

    private static RecordingFeed NewFeed() => new();

    [Fact]
    public void Router_ShouldFeedPlainTextDuringManualInputEvenWithLabelsOn()
    {
        var feed = NewFeed();
        var router = Router(feed, manual: true);
        router.OnSnapshot(Snapshot(LiveLabelState.Active, "", Turn(1, 0, "Hello.")));
        router.OnText("typed text");

        Assert.Equal(["typed text"], feed.Plain);
        Assert.Empty(feed.Turns);
    }

    [Fact]
    public void Router_ShouldFeedPlainTextWhileTextIsTypedIntoAnotherApp()
    {
        var feed = NewFeed();
        var router = Router(feed, injecting: true);
        router.OnSnapshot(Snapshot(LiveLabelState.Active, "", Turn(1, 0, "Hello.")));
        router.OnText("dictated text");

        Assert.Equal(["dictated text"], feed.Plain);
        Assert.Empty(feed.Turns);
    }

    [Fact]
    public void Router_ShouldNotFeedAnythingWhileTranslationIsOff()
    {
        var feed = NewFeed();
        var router = Router(feed, enabled: false);
        router.OnSnapshot(Snapshot(LiveLabelState.Active, "", Turn(1, 0, "Hello.")));
        router.OnText("hello");

        Assert.Empty(feed.Plain);
        Assert.Empty(feed.Turns);
    }

    [Fact]
    public void Router_ShouldFollowTheTurnsWhileTheTranscriptCardShowsThem()
    {
        var feed = NewFeed();
        var router = Router(feed);
        router.OnSnapshot(Snapshot(LiveLabelState.Active, "and then", Turn(1, 0, "Hello."), Turn(2, 1, "Hi there.")));
        router.OnText("Hello. Hi there. and then");

        Assert.Empty(feed.Plain);                    // the coordinator's text is not what the translation follows now
        var turns = Assert.Single(feed.Turns);
        Assert.Equal([1L, 2L, LiveTurnTranslation.PendingKey], turns.Select(t => t.Key));
        Assert.True(router.UsesTurns);
    }

    [Fact]
    public void Router_ShouldKeepGoingWhenLabelsPauseAndSettleTheUnlabelledText()
    {
        var feed = NewFeed();
        var router = Router(feed);
        // Paused: the phrases after the pause have no label and will never get one while recording; they are not pending.
        router.OnSnapshot(Snapshot(LiveLabelState.Paused, "", Turn(1, 0, "Hello."), Turn(5, -1, "More words after the pause.")));

        var turns = Assert.Single(feed.Turns);
        Assert.All(turns, t => Assert.True(t.IsSettled));
        Assert.Equal(2, turns.Count);
    }

    [Fact]
    public void Router_ShouldGoBackToPlainTextWhenManualInputStartsAndFeedTurnsAgainAfterwards()
    {
        var feed = NewFeed();
        var manual = false;
        var router = new LiveTranslationRouter(feed, () => true, () => manual, () => false);
        router.OnSnapshot(Snapshot(LiveLabelState.Active, "", Turn(1, 0, "Hello.")));
        Assert.Single(feed.Turns);

        manual = true;
        router.Refresh();
        router.OnText("hello typed");
        Assert.Single(feed.Turns);
        Assert.Equal(["hello typed"], feed.Plain);

        manual = false;
        router.Refresh();
        Assert.Equal(2, feed.Turns.Count);
    }

    // ── what turns the translation gets ───────────────────────────────────────

    [Fact]
    public void ToInput_ShouldMergePendingPhrasesAndThePreviewIntoOneUnsettledTurn()
    {
        var snapshot = Snapshot(LiveLabelState.Active, "preview words",
            Turn(1, 0, "Settled one."), Turn(2, 1, "Settled two."), Turn(3, -1, "Not covered yet.", pending: true));

        var input = LiveTurnTranslation.ToInput(snapshot);

        Assert.Equal(3, input.Count);
        Assert.True(input[0].IsSettled);
        Assert.True(input[1].IsSettled);
        Assert.False(input[2].IsSettled);
        Assert.Equal(LiveTurnTranslation.PendingKey, input[2].Key);
        Assert.Equal("Not covered yet. preview words", input[2].Text);
    }

    [Fact]
    public void ToView_ShouldReuseTheTranscriptsHeadersAndNumbersWithTheTranslatedText()
    {
        var snapshot = Snapshot(LiveLabelState.Active, "draft source",
            Turn(10, 2, "Hello.", start: 3), Turn(20, 0, "Hi.", start: 9), Turn(30, 1, "Not yet.", start: 12));

        var view = LiveTurnTranslation.ToView(snapshot,
            [new TranslatedTurn(10, "Привет."), new TranslatedTurn(20, "Здравствуйте."), new TranslatedTurn(LiveTurnTranslation.PendingKey, "черновик")]);

        Assert.Equal(["Привет.", "Здравствуйте."], view.Turns.Select(t => t.Text));          // no row for a turn without a translation yet
        Assert.Equal(snapshot.Turns.Take(2).Select(t => (t.Number, t.Color, t.Stamp)), view.Turns.Select(t => (t.Number, t.Color, t.Stamp)));
        Assert.Equal("черновик", view.Preview);
        Assert.Equal(snapshot.State, view.State);
        Assert.Equal(snapshot.SpeakerCount, view.SpeakerCount);
    }

    [Fact]
    public void ToView_ShouldDropTranslationsOfTurnsThatAreNotShownAnyMore()
    {
        var view = LiveTurnTranslation.ToView(
            Snapshot(LiveLabelState.Active, "", Turn(20, 0, "Kept.")),
            [new TranslatedTurn(10, "cleared"), new TranslatedTurn(20, "kept")]);
        Assert.Equal(["kept"], view.Turns.Select(t => t.Text));
    }

    // ── end to end: segments -> labels -> turns -> translation -> the card ────

    private sealed class UpperTranslator : ITextTranslator
    {
        public List<TranslationRequest> Requests { get; } = [];

        public Task<string?> TranslateAsync(string text, string targetLang, string? sourceLang = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(text.ToUpperInvariant());

        public async IAsyncEnumerable<string> TranslateStreamAsync(TranslationRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (Requests)
                Requests.Add(request);
            await Task.Yield();
            yield return request.Text.ToUpperInvariant();
        }

        public void Dispose() { }
    }

    private static SpeakerActivityTimeline Timeline(double seconds, params (double Start, double End, int Channel)[] script)
    {
        var rows = new float[(int)(seconds * 100) * SpeakerActivityTimeline.Speakers];
        for (var f = 0; f < (int)(seconds * 100); f++)
            foreach (var (s, e, c) in script)
                if (f / 100.0 >= s && f / 100.0 < e)
                    rows[f * SpeakerActivityTimeline.Speakers + c] = 0.9f;
        return SpeakerActivityTimeline.FromMatrix(rows);
    }

    [Fact]
    public async Task EndToEnd_ShouldTranslateEachSpeakersPartOfASplitSentenceUnderItsOwnHeader()
    {
        // One phrase, two speakers: "we should leave now" (speaker A) + "okay see you later" (speaker B), no punctuation, a change mid-way.
        var text = "we should leave now okay see you later";
        var segment = new TranscriptSegment
        {
            Index = 0, Start = 1.0, End = 5.0, Text = text,
            Words = TranscriptTimings.Distribute(TextTokens.SplitWords(text), 1.0, 5.0),
        };
        var labeler = new LiveSpeakerLabeler();
        var timeline = Timeline(10, (0, 3.0, 0), (3.0, 10, 1));
        var lines = labeler.Update([segment], timeline, 10, final: true);
        var snapshot = new LiveSpeakerSnapshot(LiveLabelState.Active, LiveSpeakerTurns.Build(lines, 0, waiting: false), "", labeler.SpeakerCount);
        Assert.Equal(2, snapshot.Turns.Count);

        var translator = new UpperTranslator();
        var session = new LiveTranslationSession(_ => Task.FromResult<ITextTranslator>(translator), new LiveTranslationOptions { DraftDebounceMs = 5 })
        {
            TargetLanguage = "Russian",
        };
        IReadOnlyList<TranslatedTurn> translated = [];
        session.TurnsChanged += t => translated = t;
        await using (session)
        {
            var input = LiveTurnTranslation.ToInput(snapshot);
            session.FeedTurns(input);
            session.FeedTurns([.. input.Take(1), input[1] with { Text = input[1].Text + " " }]); // the next feed (a changed signature confirms the sentences)
            await session.FlushAsync();
        }

        var view = LiveTurnTranslation.ToView(snapshot, translated);
        Assert.Equal(2, view.Turns.Count);
        Assert.Equal(snapshot.Turns[0].Number, view.Turns[0].Number);
        Assert.Equal(snapshot.Turns[1].Number, view.Turns[1].Number);
        // The sentence is cut at the speaker change: each side is translated on its own.
        Assert.All(translator.Requests, r => Assert.False(r.Text.Contains("now") && r.Text.Contains("okay")));
        Assert.Equal(snapshot.Turns[0].Text.ToUpperInvariant(), view.Turns[0].Text);
        Assert.Equal(snapshot.Turns[1].Text.ToUpperInvariant(), view.Turns[1].Text);
    }
}
