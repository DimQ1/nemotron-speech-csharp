using SpeechLib.Diarization;
using SpeechLib.Models;
using VoiceType.Uno.History;
using Xunit;

namespace VoiceType.Uno.Tests.History.Live;

/// <summary>Speaker changes and overlap inside a phrase (phase 1b): the splitter on word labels and the labeler on a real timeline.</summary>
public class LiveTurnSplitTests
{
    private static SpeakerActivityTimeline Timeline(double seconds, params (double Start, double End, int Channel)[] script)
    {
        var rows = new float[(int)(seconds * 100) * SpeakerActivityTimeline.Speakers];
        for (var f = 0; f < (int)(seconds * 100); f++)
            foreach (var (s, e, c) in script)
                if (f / 100.0 >= s && f / 100.0 < e)
                    rows[f * SpeakerActivityTimeline.Speakers + c] = 0.9f;
        return SpeakerActivityTimeline.FromMatrix(rows);
    }

    private static TranscriptSegment Segment(int index, double start, double end, string text) => new()
    {
        Index = index, Start = start, End = end, Text = text,
        Words = TranscriptTimings.Distribute(TextTokens.SplitWords(text), start, end),
    };

    /// <summary>Ten words, 0.3 s each, from 4.0 s to 7.0 s.</summary>
    private static TranscriptSegment Ten(int index = 0, double start = 4.0) =>
        Segment(index, start, start + 3.0, "w1 w2 w3 w4 w5 w6 w7 w8 w9 w10");

    // ── the splitter on labels ─────────────────────────────────────────────────

    private static (IReadOnlyList<WordTiming> Words, WordSpeaker[] Labels) Words(params (int Channel, int Other)[] perWord)
    {
        var words = new List<WordTiming>();
        var labels = new List<WordSpeaker>();
        for (var i = 0; i < perWord.Length; i++)
        {
            words.Add(new WordTiming { Word = "w" + i, StartSeconds = i * 0.3, EndSeconds = i * 0.3 + 0.3 });
            labels.Add(new WordSpeaker(perWord[i].Channel, 0.9f, perWord[i].Other, perWord[i].Other >= 0 ? 0.8f : 0f, false, false));
        }
        return (words, labels.ToArray());
    }

    private static (int Channel, int Other)[] Run(int channel, int count, int other = -1) =>
        Enumerable.Repeat((channel, other), count).ToArray();

    [Fact]
    public void Split_ShouldStartANewStretchWhereTheSpeakerChangesAndHolds()
    {
        var (words, labels) = Words([.. Run(1, 6), .. Run(2, 4)]);
        var parts = LiveTurnSplitter.Split(words, labels);
        Assert.Equal([(0, 6, 1), (6, 4, 2)], parts.Select(p => (p.FirstWord, p.WordCount, p.Channel)));
    }

    [Fact]
    public void Split_ShouldNotCutOutAShortBackchannelInsideASentence()
    {
        // "mhm" of speaker 2 lasts two words (0.6 s) in the middle of speaker 1's phrase.
        var (words, labels) = Words([.. Run(1, 4), .. Run(2, 2), .. Run(1, 4)]);
        var part = Assert.Single(LiveTurnSplitter.Split(words, labels));
        Assert.Equal(1, part.Channel);
        Assert.Equal(10, part.WordCount);
    }

    [Fact]
    public void Split_ShouldKeepAChangeThatHoldsForTheMinimumDuration()
    {
        // Three words = 0.9 s of speaker 2: a real turn at the default 0.8 s.
        var (words, labels) = Words([.. Run(1, 4), .. Run(2, 3), .. Run(1, 3)]);
        Assert.Equal([1, 2, 1], LiveTurnSplitter.Split(words, labels).Select(p => p.Channel));
    }

    [Fact]
    public void Split_ShouldJoinAOneWordFlickerAtTheStartToTheFollowingSpeaker()
    {
        var (words, labels) = Words([.. Run(2, 1), .. Run(1, 9)]);
        var part = Assert.Single(LiveTurnSplitter.Split(words, labels));
        Assert.Equal(1, part.Channel);
    }

    [Fact]
    public void Split_ShouldShowTwoSpeakersAtOnceWhenTheOverlapHoldsAndLowerChannelFirst()
    {
        // Words 5..9 (1.5 s): speaker 2 is active as well. The top speaker of those words is 2, the second 1.
        var (words, labels) = Words([.. Run(1, 5), .. Run(2, 5, other: 1)]);
        var parts = LiveTurnSplitter.Split(words, labels);
        Assert.Equal(2, parts.Count);
        Assert.Equal((1, -1), (parts[0].Channel, parts[0].OtherChannel));
        Assert.Equal((1, 2), (parts[1].Channel, parts[1].OtherChannel));
        Assert.True(parts[1].HasOverlap);
    }

    [Fact]
    public void Split_ShouldIgnoreAnOverlapThatLastsLessThanTheMinimum()
    {
        // Two words (0.6 s) of a second voice: below the 1 s overlap minimum, the phrase stays speaker 1's.
        var (words, labels) = Words([.. Run(1, 4), .. Run(1, 2, other: 2), .. Run(1, 4)]);
        var part = Assert.Single(LiveTurnSplitter.Split(words, labels));
        Assert.Equal((1, -1), (part.Channel, part.OtherChannel));
    }

    [Fact]
    public void Split_ShouldLabelNothingWhenNobodyWasNamed()
    {
        var (words, labels) = Words([.. Run(-1, 5)]);
        var part = Assert.Single(LiveTurnSplitter.Split(words, labels));
        Assert.Equal(-1, part.Channel);
    }

    [Fact]
    public void Split_ShouldHonourOtherMinimumDurations()
    {
        var (words, labels) = Words([.. Run(1, 6), .. Run(2, 2), .. Run(1, 2)]);
        Assert.Single(LiveTurnSplitter.Split(words, labels));
        Assert.Equal(3, LiveTurnSplitter.Split(words, labels, new LiveTurnOptions { MinTurnSeconds = 0.5 }).Count);
    }

    // ── the labeler on a timeline ──────────────────────────────────────────────

    [Fact]
    public void Update_ShouldCutAPhraseWhereTheSpeakerChangesInTheMiddleOfASentence()
    {
        var labeler = new LiveSpeakerLabeler();
        // Speaker 3 until 5.8 s (words 1..6), speaker 0 after (words 7..10).
        var lines = labeler.Update([Ten()], Timeline(8, (0, 5.8, 3), (5.8, 8, 0)), 8, final: false);

        Assert.Equal(2, lines.Count);
        Assert.Equal(["w1 w2 w3 w4 w5 w6", "w7 w8 w9 w10"], lines.Select(l => l.Text));
        Assert.Equal([3, 0], lines.Select(l => l.Channel));
        Assert.Equal([1, 2], lines.Select(l => l.Number));
        Assert.Equal(4.0, lines[0].Start);
        Assert.InRange(lines[1].Start, 5.4, 6.2);   // the second turn starts at its first word (times of the words are estimated by length)
        Assert.Equal(lines[1].Start, lines[0].End, 3);
        Assert.Equal(2, labeler.SpeakerCount);
    }

    [Fact]
    public void Update_ShouldKeepAShortBackchannelInsideTheSurroundingTurn()
    {
        var labeler = new LiveSpeakerLabeler();
        // Speaker 2 chips in for two words (the 5th and 6th, 5.14 to 5.71 s) while speaker 1 talks.
        var lines = labeler.Update([Ten()], Timeline(8, (0, 5.15, 1), (5.15, 5.7, 2), (5.7, 8, 1)), 8, final: false);
        var line = Assert.Single(lines);
        Assert.Equal(1, line.Channel);
        Assert.Equal(1, labeler.SpeakerCount);
    }

    [Fact]
    public void Update_ShouldShowBothSpeakersWhenTheyTalkAtOnce()
    {
        var labeler = new LiveSpeakerLabeler();
        // Speaker 1 alone for 1.5 s, then speaker 1 and speaker 4 together for the rest (1.5 s).
        var lines = labeler.Update([Ten()], Timeline(8, (0, 8, 1), (5.5, 8, 4)), 8, final: false);

        Assert.Equal(2, lines.Count);
        Assert.False(lines[0].HasOverlap);
        Assert.True(lines[1].HasOverlap);
        Assert.Equal((1, 4), (lines[1].Channel, lines[1].OtherChannel));
        Assert.Equal((1, 2), (lines[1].Number, lines[1].OtherNumber));
    }

    [Fact]
    public void Update_ShouldPutTheLowerNumberFirstInAPair()
    {
        var labeler = new LiveSpeakerLabeler();
        // Channel 6 spoke first (Speaker 1), channel 2 second (Speaker 2): the pair reads "6 + 2" by number, not by channel.
        var lines = labeler.Update([Ten()], Timeline(8, (0, 8, 6), (0, 8, 2)), 8, final: false, arrival: [6, 2]);
        var line = Assert.Single(lines);
        Assert.Equal((6, 2), (line.Channel, line.OtherChannel));
        Assert.Equal((1, 2), (line.Number, line.OtherNumber));
    }

    [Fact]
    public void Update_ShouldSettleLateWithoutChangingWhatWasDecidedBefore()
    {
        var labeler = new LiveSpeakerLabeler();
        var timeline = Timeline(20, (0, 5.8, 3), (5.8, 12, 0), (12, 20, 3));
        var first = Ten(0, 4.0);
        var second = Ten(1, 12.5);

        // The diarizer has covered only the first phrase: the second is pending.
        var early = labeler.Update([first, second], timeline, frontierSeconds: 8, final: false);
        Assert.Equal(3, early.Count);
        Assert.All(early.Where(l => l.Index == 0), l => Assert.True(l.IsDecided));
        Assert.False(early[2].IsLabelled);
        Assert.False(early[2].IsDecided);

        // The frontier moves on: the pending phrase gets its labels; the first phrase's lines are exactly the same.
        var late = labeler.Update([first, second], timeline, frontierSeconds: 20, final: false);
        Assert.Equal(early.Take(2), late.Take(2));
        Assert.Equal(3, late[2].Channel);
    }

    [Fact]
    public void Update_ShouldNeverRecutADecidedPhraseWhenTheTimelineGrows()
    {
        var labeler = new LiveSpeakerLabeler();
        var segment = Ten();
        var first = labeler.Update([segment], Timeline(8, (0, 5.8, 3), (5.8, 8, 0)), 8, final: false);
        // A different picture of the same seconds changes nothing: decided once.
        var second = labeler.Update([segment], Timeline(10, (0, 10, 5)), 10, final: false);
        Assert.Equal(first, second);
    }

    [Fact]
    public void Update_ShouldAddAClosingMarkThatMovesIntoThePhraseToItsLastStretch()
    {
        var labeler = new LiveSpeakerLabeler();
        var segment = Ten();
        var timeline = Timeline(8, (0, 5.8, 3), (5.8, 8, 0));
        labeler.Update([segment], timeline, 8, final: false);

        segment.Text = "w1 w2 w3 w4 w5 w6 w7 w8 w9 w10 w11"; // one more word at the end
        var lines = labeler.Update([segment], timeline, 8, final: false);
        Assert.Equal(["w1 w2 w3 w4 w5 w6", "w7 w8 w9 w10 w11"], lines.Select(l => l.Text));
    }

    [Fact]
    public void Update_ShouldLetAPhraseNobodySpokeInTakeTheSpeakerOfThePreviousOneLikeTheSavedLayer()
    {
        var labeler = new LiveSpeakerLabeler();
        // The last word of a recording is flushed after the audio ended: no speaker is active over it.
        var tail = Segment(1, 12.0, 12.5, "point.");
        var lines = labeler.Update([Ten(), tail], Timeline(14, (0, 8, 2)), 14, final: false);
        Assert.Equal(2, lines.Count);
        Assert.Equal(2, lines[1].Channel);
        Assert.Equal(1, lines[1].Number);
    }

    [Fact]
    public void Update_ShouldNumberAChannelThatOnlyAppearsInsideAPhraseByTheArrivalOrder()
    {
        var labeler = new LiveSpeakerLabeler();
        // Channel 5 spoke first in the recording (Speaker 1) but has no phrase of its own; channel 2 is Speaker 2.
        var lines = labeler.Update([Ten()], Timeline(8, (0, 5.8, 2), (5.8, 8, 5)), 8, final: false, arrival: [5, 2]);
        Assert.Equal([2, 1], lines.Select(l => l.Number));
    }

    // ── turns ──────────────────────────────────────────────────────────────────

    [Fact]
    public void Turns_ShouldGiveEveryStretchItsOwnHeaderAndKeepKeysStableWhileTheTranscriptGrows()
    {
        var labeler = new LiveSpeakerLabeler();
        var timeline = Timeline(30, (0, 5.8, 3), (5.8, 12, 0), (12, 30, 3));
        var one = labeler.Update([Ten(0, 4.0)], timeline, 30, final: false);
        var turnsOne = LiveSpeakerTurns.Build(one, 0, waiting: true);
        Assert.Equal([1, 2], turnsOne.Select(t => t.Number));

        var two = labeler.Update([Ten(0, 4.0), Ten(1, 12.5)], timeline, 30, final: false);
        var turnsTwo = LiveSpeakerTurns.Build(two, 0, waiting: true);
        Assert.Equal([1, 2, 1], turnsTwo.Select(t => t.Number));
        Assert.Equal(turnsOne.Select(t => t.Key), turnsTwo.Take(2).Select(t => t.Key));
        Assert.Equal(turnsTwo.Count, turnsTwo.Select(t => t.Key).Distinct().Count());
    }

    [Fact]
    public void Turns_ShouldMergeConsecutiveLinesOfTheSameSpeakerPairButNotAPairWithASingleSpeaker()
    {
        var lines = new[]
        {
            new LiveSpeakerLine(0, 1, 2, "a", 1, 1, 0),
            new LiveSpeakerLine(0, 2, 3, "b", 1, 1, 0, 2, 2, 1),
            new LiveSpeakerLine(1, 3, 4, "c", 1, 1, 0, 2, 2, 1),
            new LiveSpeakerLine(1, 4, 5, "d", 2, 2, 1),
        };
        var turns = LiveSpeakerTurns.Build(lines, 0, waiting: false);
        Assert.Equal(3, turns.Count);
        Assert.Equal("b c", turns[1].Text);
        Assert.True(turns[1].HasOverlap);
        Assert.Equal((2, 1), (turns[1].OtherNumber, turns[1].OtherColor));
    }
}
