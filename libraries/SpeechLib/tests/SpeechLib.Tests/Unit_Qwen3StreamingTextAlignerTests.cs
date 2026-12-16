using SpeechLib.Qwen3;
using Xunit;

namespace SpeechLib.Tests;

/// <summary>
/// Pins the Qwen3 streaming commit policy. The default accurate policy waits for a
/// second decode to agree with the first one; the opt-in <c>emitFirstBlock</c> policy
/// shows text at the first block boundary instead, which measured +3.5 pp WER on
/// CV17 because the append-only transcript cannot retract a wrong first hypothesis.
/// </summary>
public sealed class Unit_Qwen3StreamingTextAlignerTests
{
    [Fact]
    public void Push_FirstGrowingBlockWithholdsTextByDefault()
    {
        var aligner = new Qwen3StreamingTextAligner();

        Assert.Null(aligner.Push("one two three four", windowShifted: false));
        Assert.Equal("one two", aligner.Push("one two three four five", windowShifted: false));
    }

    [Fact]
    public void Push_FirstGrowingBlockEmitsImmediatelyWhenOptedIn()
    {
        var aligner = new Qwen3StreamingTextAligner(emitFirstBlock: true);

        // A 6-second clip produced no text until the final flush before this option.
        Assert.Equal("one two", aligner.Push("one two three four", windowShifted: false));
    }
    [Fact]
    public void Push_CommitsOnlyWordsBeforeConfirmedOverlap()
    {
        var aligner = new Qwen3StreamingTextAligner();

        Assert.Null(aligner.Push("one two three four"));
        Assert.Equal("one two", aligner.Push("three four five six"));
        Assert.Equal(" three four five six", aligner.Flush());
    }

    [Fact]
    public void Push_HoldsBoundaryWordsWhenTheModelChangesOverlap()
    {
        var aligner = new Qwen3StreamingTextAligner();

        Assert.Null(aligner.Push("alpha beta gamma delta"));
        Assert.Equal("alpha beta", aligner.Push("gamma changed epsilon"));
        Assert.Equal(" gamma changed epsilon", aligner.Flush());
    }

    [Fact]
    public void Push_SlidingOverlapWithOneRevisedWord_ShouldNotCommitRepeatedText()
    {
        var aligner = new Qwen3StreamingTextAligner();

        Assert.Null(aligner.Push("начало старого окна выглядит так будто бы модель слишком перегружена сейчас"));
        Assert.Equal("начало старого окна", aligner.Push(
            "выглядит так будто бы модель слишком перегружена сейчас"));
        Assert.Null(aligner.Push(
            "выглядит так будто бы модель немного перегружена сейчас"));
        var tail = aligner.Flush();
        Assert.NotNull(tail);
        Assert.Equal(" выглядит так будто бы модель немного перегружена сейчас", tail.ToLowerInvariant());
    }

    [Fact]
    public void Push_SlidingWindowThatReplaysCommittedText_ShouldSuppressTheLoop()
    {
        var aligner = new Qwen3StreamingTextAligner();

        Assert.Null(aligner.Push("prefix one two three four five six seven eight"));
        Assert.Equal("prefix", aligner.Push("one two three four five six seven eight extra"));
        Assert.Equal(
            " one two three four five six seven",
            aligner.Push("totally unrelated current window words now"));
        Assert.Equal(
            " totally unrelated current window",
            aligner.Push("one two three four five six seven eight extra"));

        Assert.Null(aligner.Push("fresh unrelated trailing audio in this window"));
    }

    [Fact]
    public void Push_SlidingWindowThatReplaysRevisedCommittedText_ShouldSuppressTheLoop()
    {
        var aligner = new Qwen3StreamingTextAligner();

        Assert.Null(aligner.Push("prefix one two three four five six seven eight nine ten extra"));
        Assert.Equal("prefix", aligner.Push("one two three four five six seven eight nine ten extra"));
        Assert.Equal(
            " one two three four five six seven eight nine",
            aligner.Push("x y z q r t"));
        Assert.Equal(" x y z q", aligner.Push(
            "one two three four five changed seven eight nine ten extra"));

        Assert.Null(aligner.Push("fresh unrelated trailing audio is currently in this window"));
    }

    [Fact]
    public void Flush_AfterOneWordRevisionInRepeatedPhrase_ShouldSuppressCommittedPrefix()
    {
        var aligner = new Qwen3StreamingTextAligner();

        aligner.Push("start lead words here now");
        aligner.Push("выглядит так как будто бы модель немного перегружена и ждать слишком долго для того чтобы");
        aligner.Push("fresh totally unrelated content here now today");
        aligner.Push("выглядит так как будто бы модель немного перегружена и ожидает слишком долго для того чтобы");
        Assert.Null(aligner.Push("completely new tail audio from a different sentence"));

        var tail = aligner.Flush();
        Assert.NotNull(tail);
        Assert.Equal(
            " completely new tail audio from a different sentence",
            tail.ToLowerInvariant());
    }

    [Fact]
    public void Flush_RevisedRussianPhraseAlreadyCommitted_ShouldKeepOnlyNewSuffix()
    {
        var aligner = new Qwen3StreamingTextAligner();

        aligner.Push("start lead words here now");
        aligner.Push("выглядит так как будто бы модель немного перегружена и ждать слишком долго для того чтобы");
        aligner.Push("fresh totally unrelated content here now today");
        aligner.Push("модель немного перегружена и ожидает слишком долго для того чтобы");
        var tail = aligner.Flush();
        Assert.NotNull(tail);
        Assert.Equal(" того чтобы", tail);
    }

    [Fact]
    public void Push_GrowingWindowCommitsStablePrefixWithoutDuplicatingIt()
    {
        var aligner = new Qwen3StreamingTextAligner();

        Assert.Null(aligner.Push("one two", windowShifted: false));
        Assert.Null(aligner.Push("one two three four", windowShifted: false));
        Assert.Equal("one two", aligner.Push("one two three four five", windowShifted: false));
        Assert.Equal(" three four five", aligner.Flush());
    }

    [Fact]
    public void Push_TransitionsFromGrowingToShiftedWindow()
    {
        var aligner = new Qwen3StreamingTextAligner();

        Assert.Null(aligner.Push("one two three four", windowShifted: false));
        Assert.Equal("one two", aligner.Push("one two three four five", windowShifted: false));
        Assert.Null(aligner.Push("three four five six", windowShifted: true));
        Assert.Equal(" three four five six", aligner.Flush());
    }

    [Fact]
    public void Reset_DiscardsPendingWindow()
    {
        var aligner = new Qwen3StreamingTextAligner();

        aligner.Push("old text");
        aligner.Reset();

        Assert.Null(aligner.Flush());
    }
}