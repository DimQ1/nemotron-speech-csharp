using VoiceType.Uno.History;
using Xunit;

namespace VoiceType.Uno.Tests.History;

public class TranscriptCopyTests
{
    private static TranscriptDocument Transcript() => HistoryFixtures.Transcript(
        (0, 2, "Hello there."), (2, 4, "How are you?"), (4, 6, "Fine, thanks."), (6, 8, "  "), (65, 66, "Who said that?"), (66, 67, "Me."));

    private static readonly Dictionary<int, string> Names = new()
    {
        [0] = "Anna", [1] = "Anna", [2] = "Boris", [5] = "Anna",
    };

    [Fact]
    public void Format_Text_ShouldJoinSegmentsAsOnScreen()
    {
        Assert.Equal("Hello there. How are you? Fine, thanks. Who said that? Me.",
            TranscriptCopy.Format(Transcript(), TranscriptCopyFormat.Text, Names));
    }

    [Fact]
    public void Format_Speakers_ShouldMakeOneParagraphPerTurn()
    {
        const string expected =
            "Anna: Hello there. How are you?\n\n" +
            "Boris: Fine, thanks.\n\n" +
            "Who said that?\n\n" +
            "Anna: Me.";

        Assert.Equal(expected, TranscriptCopy.Format(Transcript(), TranscriptCopyFormat.Speakers, Names));
    }

    [Fact]
    public void Format_Speakers_ShouldFallBackToTextWithoutNames()
    {
        Assert.Equal(TranscriptCopy.Format(Transcript(), TranscriptCopyFormat.Text),
            TranscriptCopy.Format(Transcript(), TranscriptCopyFormat.Speakers, new Dictionary<int, string>()));
    }

    [Fact]
    public void Format_Times_ShouldPrefixTimeAndSpeakerPerSegment()
    {
        const string expected =
            "[00:00:00] Anna: Hello there.\n" +
            "[00:00:02] Anna: How are you?\n" +
            "[00:00:04] Boris: Fine, thanks.\n" +
            "[00:01:05] Who said that?\n" +
            "[00:01:06] Anna: Me.";

        Assert.Equal(expected, TranscriptCopy.Format(Transcript(), TranscriptCopyFormat.Times, Names));
    }

    [Fact]
    public void Format_Translation_ShouldPutTheTranslatedLineUnderEachSegment()
    {
        var translation = new TranslationDocument
        {
            Segments = [new TranslationSegment { Index = 0, Text = "Привет." }, new TranslationSegment { Index = 2, Text = "Хорошо, спасибо." }],
        };
        var transcript = HistoryFixtures.Transcript((0, 2, "Hello there."), (2, 4, "Thanks."), (4, 6, "Fine, thanks."));
        var names = new Dictionary<int, string> { [0] = "Anna", [2] = "Boris" };

        const string expected =
            "[00:00:00] Anna: Hello there.\n" +
            "           Привет.\n" +
            "\n" +
            "[00:00:02] Thanks.\n" +
            "\n" +
            "[00:00:04] Boris: Fine, thanks.\n" +
            "           Хорошо, спасибо.";

        Assert.Equal(expected, TranscriptCopy.Format(transcript, TranscriptCopyFormat.Translation, names, translation));
    }

    [Fact]
    public void Available_ShouldOfferSpeakersAndTranslationOnlyWhenTheyExist()
    {
        Assert.Equal([TranscriptCopyFormat.Text, TranscriptCopyFormat.Times], TranscriptCopy.Available(false, false));
        Assert.Equal(
            [TranscriptCopyFormat.Text, TranscriptCopyFormat.Speakers, TranscriptCopyFormat.Times, TranscriptCopyFormat.Translation],
            TranscriptCopy.Available(true, true));
    }
}
