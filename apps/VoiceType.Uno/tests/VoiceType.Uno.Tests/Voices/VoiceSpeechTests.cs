using Xunit;
using SpeechLib.Diarization;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Tests.Voices;

public sealed class VoiceSpeechTests
{
    private static SpeakerActivityTimeline Timeline(params (double Start, double End, int Speaker)[] turns) =>
        VoiceType.Uno.History.RunProbabilityCodec.FromTurns(
            turns.Select(t => new VoiceType.Uno.History.RunTurn { Start = t.Start, End = t.End, Speaker = t.Speaker }).ToList(),
            turns.Max(t => t.End));

    [Fact]
    public void ExclusiveRanges_ShouldTakeOnlyFramesWhereOnlyThePersonSpeaks()
    {
        var timeline = Timeline((0, 10, 0), (6, 8, 1), (12, 20, 1));
        var ranges = VoiceSpeech.ExclusiveRanges(timeline, [0]);
        Assert.Equal(2, ranges.Count);
        Assert.Equal(0, ranges[0].Start, 1);
        Assert.Equal(6, ranges[0].End, 1);
        Assert.Equal(8, ranges[1].Start, 1);
        Assert.Equal(10, ranges[1].End, 1);
    }

    [Fact]
    public void ExclusiveRanges_ShouldUseTheUnionOfAMergedPersonsChannels()
    {
        var timeline = Timeline((0, 5, 0), (5, 9, 2), (9, 12, 1));
        var ranges = VoiceSpeech.ExclusiveRanges(timeline, [0, 2]);
        Assert.Equal(9, VoiceSpeech.Total(ranges), 1);
        Assert.Single(ranges); // 0 and 2 touch: one range
    }

    [Fact]
    public void ExclusiveRanges_ShouldBridgeShortGapsAndDropStubs()
    {
        var timeline = Timeline((0, 3, 0), (3.1, 6, 0), (7, 7.2, 0));
        var ranges = VoiceSpeech.ExclusiveRanges(timeline, [0]);
        Assert.Single(ranges);            // the 0.1 s gap is bridged, the 0.2 s stub is dropped
        Assert.Equal(6, ranges[0].End, 1);
    }

    [Fact]
    public void Windows_ShouldCutThreeSecondWindowsAcrossRanges()
    {
        var windows = VoiceSpeech.Windows([new SpeechRange(0, 2), new SpeechRange(10, 14.5)], 60);
        Assert.Equal(2, windows.Count);             // 2 + 4.5 s = 6.5 s: two windows and a stub of 0.5 s that is dropped
        Assert.Equal(3, windows[0].Seconds, 6);
        Assert.Equal(2, windows[0].Pieces.Count);   // 2 s of the first range + 1 s of the second
        Assert.Equal(3, windows[1].Seconds, 6);
    }

    [Fact]
    public void Windows_ShouldDropAFinalWindowShorterThanTheMinimum()
    {
        var windows = VoiceSpeech.Windows([new SpeechRange(0, 6.5)], 60);
        Assert.Equal(2, windows.Count);
        Assert.All(windows, w => Assert.Equal(3, w.Seconds, 6));
    }

    [Fact]
    public void Windows_ShouldSpreadOverTheWholeRecordingWhenThereIsMoreSpeechThanTheBudget()
    {
        var windows = VoiceSpeech.Windows([new SpeechRange(0, 600)], 60);
        Assert.Equal(20, windows.Count);
        Assert.True(windows[0].Pieces[0].Start < 20);
        Assert.True(windows[^1].Pieces[0].Start > 550);
        Assert.True(windows.Zip(windows.Skip(1)).All(p => p.Second.Pieces[0].Start > p.First.Pieces[0].Start));
    }
}
