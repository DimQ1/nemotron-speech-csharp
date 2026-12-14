using Xunit;
using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Tests.History.Live;

public class LiveSpeakerLabelerTests
{
    /// <summary>Probabilities for a script of (start, end, channel), 10 ms frames up to <paramref name="seconds"/>.</summary>
    private static SpeakerActivityTimeline Timeline(double seconds, params (double Start, double End, int Channel)[] script)
    {
        var rows = new float[(int)(seconds * 100) * SpeakerActivityTimeline.Speakers];
        for (var f = 0; f < (int)(seconds * 100); f++)
            foreach (var (s, e, c) in script)
                if (f / 100.0 >= s && f / 100.0 < e)
                    rows[f * SpeakerActivityTimeline.Speakers + c] = 0.9f;
        return SpeakerActivityTimeline.FromMatrix(rows);
    }

    private static TranscriptSegment Segment(int index, double start, double end, string text = "one two three four") => new()
    {
        Index = index, Start = start, End = end, Text = text,
        Words = TranscriptTimings.Distribute(TextTokens.SplitWords(text), start, end),
    };

    [Fact]
    public void Update_ShouldLeaveAPhraseUnlabelledUntilTheFrontierPassesItsEnd()
    {
        var labeler = new LiveSpeakerLabeler();
        var segments = new[] { Segment(0, 1.0, 3.0) };
        var timeline = Timeline(2.5, (0, 10, 0));

        var early = labeler.Update(segments, timeline, frontierSeconds: 2.5, final: false);
        Assert.Equal(-1, early[0].Channel);
        Assert.False(early[0].IsLabelled);

        timeline = Timeline(3.0, (0, 10, 0));
        var later = labeler.Update(segments, timeline, frontierSeconds: 3.0, final: false);
        Assert.Equal(0, later[0].Channel);
        Assert.Equal(1, later[0].Number);
        Assert.Equal(0, later[0].Color);
    }

    [Fact]
    public void Update_ShouldPickTheChannelWithTheLargestShareOfThePhrase()
    {
        var labeler = new LiveSpeakerLabeler();
        // 3 s phrase: speaker 2 for the first 0.5 s of its words' windows, speaker 5 for the rest.
        var timeline = Timeline(10, (0, 4.2, 2), (4.2, 10, 5));
        var lines = labeler.Update([Segment(0, 4.0, 7.0, "a b c d e f g h i j")], timeline, 10, final: false);
        Assert.Equal(5, lines[0].Channel);
    }

    [Fact]
    public void Update_ShouldNumberSpeakersInOrderOfFirstAppearanceAndKeepTheirColours()
    {
        var labeler = new LiveSpeakerLabeler();
        var timeline = Timeline(20, (0, 5, 3), (5, 10, 0), (10, 15, 3), (15, 20, 6));
        var segments = new[] { Segment(0, 0.5, 4.5), Segment(1, 5.5, 9.5), Segment(2, 10.5, 14.5), Segment(3, 15.5, 19.5) };

        var lines = labeler.Update(segments, timeline, 20, final: false);

        Assert.Equal([1, 2, 1, 3], lines.Select(l => l.Number));
        Assert.Equal([0, 1, 0, 2], lines.Select(l => l.Color));
        Assert.Equal([3, 0, 3, 6], lines.Select(l => l.Channel));
        Assert.Equal(3, labeler.SpeakerCount);
    }

    [Fact]
    public void Update_ShouldNumberSpeakersByTheirPlaceInTheArrivalOrderLikeTheStoredRun()
    {
        var labeler = new LiveSpeakerLabeler();
        // Channel 4 spoke first (a short remark nobody has a phrase for), channel 1 second: the first phrase is channel 1's, and it is
        // "Speaker 2", because that is what History will call the same person.
        var timeline = Timeline(10, (0, 1, 4), (1, 10, 1));

        var lines = labeler.Update([Segment(0, 3.0, 6.0)], timeline, 10, final: false, arrival: [4, 1]);

        Assert.Equal(1, lines[0].Channel);
        Assert.Equal(2, lines[0].Number);
        Assert.Equal(1, lines[0].Color);
    }

    [Fact]
    public void Update_ShouldUseTheNextFreeNumberForAChannelThatIsNotInTheArrivalOrderYet()
    {
        var labeler = new LiveSpeakerLabeler();
        var timeline = Timeline(20, (0, 10, 2), (10, 20, 6));
        var lines = labeler.Update([Segment(0, 1, 4), Segment(1, 11, 14)], timeline, 20, final: false, arrival: [2]);
        Assert.Equal([1, 2], lines.Select(l => l.Number));
    }

    [Fact]
    public void Update_ShouldNeverTakeALabelBack()
    {
        var labeler = new LiveSpeakerLabeler();
        var segments = new[] { Segment(0, 0.5, 2.5) };
        var first = labeler.Update(segments, Timeline(3, (0, 3, 4)), 3, final: false);
        // A later (different) timeline for the same phrase does not change a decided label.
        var second = labeler.Update(segments, Timeline(6, (0, 6, 1)), 6, final: false);
        Assert.Equal(first[0].Channel, second[0].Channel);
    }

    [Fact]
    public void Update_ShouldLabelEverythingOnFinalEvenPastTheFrontier()
    {
        var labeler = new LiveSpeakerLabeler();
        var lines = labeler.Update([Segment(0, 1.0, 3.0)], Timeline(3.0, (0, 3.0, 1)), frontierSeconds: 0.5, final: true);
        Assert.Equal(1, lines[0].Channel);
    }

    [Fact]
    public void Update_ShouldLabelNothingWithoutATimeline()
    {
        var labeler = new LiveSpeakerLabeler();
        var lines = labeler.Update([Segment(0, 0, 1)], timeline: null, 100, final: true);
        Assert.Equal(-1, lines[0].Channel);
    }

    [Fact]
    public void Update_ShouldMarkAPhraseOverSilenceAsUnknownForGood()
    {
        var labeler = new LiveSpeakerLabeler();
        var lines = labeler.Update([Segment(0, 1.0, 2.0)], Timeline(3, (5, 6, 0)), 3, final: false);
        Assert.Equal(-1, lines[0].Channel);
        Assert.Equal(0, labeler.SpeakerCount);
    }

    [Fact]
    public void Update_ShouldReadTheCurrentTextOfAPhraseEveryTime()
    {
        var labeler = new LiveSpeakerLabeler();
        var segment = Segment(0, 0.5, 2.0, "hello");
        Assert.Equal("hello", labeler.Update([segment], Timeline(3, (0, 3, 0)), 3, false)[0].Text);
        segment.Text = "hello."; // a closing mark moved into the previous phrase
        Assert.Equal("hello.", labeler.Update([segment], Timeline(3, (0, 3, 0)), 3, false)[0].Text);
    }

    // ── turns ──────────────────────────────────────────────────────────────────

    private static LiveSpeakerLine L(int index, double start, int channel, string text) =>
        new(index, start, start + 1, text, channel, channel < 0 ? 0 : channel + 1, channel < 0 ? -1 : channel);

    [Fact]
    public void Turns_ShouldGroupConsecutivePhrasesOfOneSpeakerUnderOneHeader()
    {
        var turns = LiveSpeakerTurns.Build(
            [L(0, 3, 0, "Hello."), L(1, 5, 0, "How are you?"), L(2, 9, 1, "Fine."), L(3, 12, 0, "Good.")], 0, waiting: true);

        Assert.Equal(3, turns.Count);
        Assert.Equal("Hello. How are you?", turns[0].Text);
        Assert.Equal(1, turns[0].Number);
        Assert.Equal("00:03", turns[0].Stamp);
        Assert.Equal(2, turns[1].Number);
        Assert.Equal(1, turns[2].Number);
        Assert.Equal("00:12", turns[2].Stamp);
    }

    [Fact]
    public void Turns_ShouldShowUnlabelledPhrasesAsPendingOnlyWhileTheDiarizerRuns()
    {
        var lines = new[] { L(0, 1, 0, "A."), L(1, 4, -1, "B."), L(2, 6, -1, "C.") };

        var waiting = LiveSpeakerTurns.Build(lines, 0, waiting: true);
        Assert.Equal(2, waiting.Count);
        Assert.True(waiting[1].IsPending);
        Assert.Equal("B. C.", waiting[1].Text);

        var paused = LiveSpeakerTurns.Build(lines, 0, waiting: false);
        Assert.False(paused[1].IsPending);
        Assert.False(paused[1].IsLabelled);
    }

    [Fact]
    public void Turns_ShouldSkipPhrasesClearedFromTheViewAndEmptyOnes()
    {
        var turns = LiveSpeakerTurns.Build([L(0, 1, 0, "Old."), L(1, 3, 1, "  "), L(2, 5, 1, "New.")], firstVisibleIndex: 1, waiting: false);
        var turn = Assert.Single(turns);
        Assert.Equal("New.", turn.Text);
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(65.9, "01:05")]
    [InlineData(3599, "59:59")]
    [InlineData(3723, "1:02:03")]
    [InlineData(-4, "00:00")]
    public void Stamp_ShouldFormatMinutesAndSeconds(double seconds, string expected) =>
        Assert.Equal(expected, LiveSpeakerTurn.FormatStamp(seconds));

    [Fact]
    public void ColorOf_ShouldFollowTheArrivalNumberAndWrapAfterEight()
    {
        Assert.Equal(0, LiveSpeakerLabeler.ColorOf(1));
        Assert.Equal(7, LiveSpeakerLabeler.ColorOf(8));
        Assert.Equal(0, LiveSpeakerLabeler.ColorOf(9));
    }
}
