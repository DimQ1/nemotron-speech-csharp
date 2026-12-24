using System.Text;
using System.Text.RegularExpressions;
using SpeechLib;
using SpeechLib.PostProcessing;
using SpeechLib.Providers;
using VoiceType.Uno.Services;
using Xunit;
using Xunit.Abstractions;

namespace VoiceType.Uno.Tests;

/// <summary>
/// GigaAM-Multilingual of the apps (what <see cref="RecognizerFactory"/> builds: the model over a cached window, or the chunked export
/// behind its pause gate; GIGAAM_MODEL_DIR chooses the folder) on sentences that
/// follow each other after pauses, through the live pipeline and the typing into another app. The model starts every utterance from a
/// fresh state and writes no leading blank, so the sentences were glued (<c>"house.The municipality"</c>) while the plain concatenation
/// of the gate's text was used. Skipped without a GigaAM-Multilingual folder or the Common Voice test clips.
/// </summary>
public sealed class E2E_GigaAmPauseTests(ITestOutputHelper output)
{
    private static readonly Regex GluedSentences = new(@"[.!?]\p{Lu}", RegexOptions.Compiled);

    private static readonly PostProcessingChain PartialPostProcessing =
        new PostProcessingChain().Add(new LanguageTagStripper());

    private static readonly PostProcessingChain FinalPostProcessing =
        new PostProcessingChain().Add(new LanguageTagStripper()).Add(new WhitespaceNormalizer());

    private static IStreamingSpeechRecognizer NewRecognizer(string language) => RecognizerFactory.Create(new RecognizerFactoryOptions
    {
        ModelPath = NemotronAssets.GigaAmModelFolder ?? "",
        ExecutionProvider = "cpu",
        Language = language,
    });

    /// <summary>Four clips with pauses of 3, 1.5 and 2.5 s of room tone in between.</summary>
    private static float[] Conversation(string language) => NemotronAssets.Concat(
        NemotronAssets.LoadClip($"cv17/{language}/0001.wav"), NemotronAssets.RoomTone(3, 1),
        NemotronAssets.LoadClip($"cv17/{language}/0002.wav"), NemotronAssets.RoomTone(1.5, 2),
        NemotronAssets.LoadClip($"cv17/{language}/0006.wav"), NemotronAssets.RoomTone(2.5, 3),
        NemotronAssets.LoadClip($"cv17/{language}/0010.wav"));

    private sealed record Run(string Committed, string Typed, List<string> Commits);

    /// <summary>The live loop of the app on the audio in capture-sized batches: pipeline, stable text, typing, the flush at Stop.</summary>
    private static Run LiveRun(string language, float[] audio)
    {
        using var recognizer = NewRecognizer(language);
        var pipeline = RecognitionPipelineFactory.Create(recognizer);
        var feed = new LiveTextFeed();
        var typed = new StringBuilder();
        var commits = new List<string>();
        string? last = null;
        pipeline.Reset();
        recognizer.ResetStreamingState();

        void Raise()
        {
            var text = PartialPostProcessing.Execute(pipeline.StableText);
            if (text.Length == 0 || text == last)
                return;
            last = text;
            typed.Append(feed.Next(text, canType: true));
        }

        for (var i = 0; i < audio.Length; i += 3200)
        {
            var step = pipeline.Process(audio[i..Math.Min(audio.Length, i + 3200)]);
            if (step.IsUtteranceCommit)
                commits.Add(step.Committed!);
            Raise();
        }
        var flushed = pipeline.Flush();
        if (flushed.IsUtteranceCommit)
            commits.Add(flushed.Committed!);
        Raise();
        typed.Append(feed.Next(FinalPostProcessing.Execute(pipeline.CommittedText), canType: true));
        return new Run(FinalPostProcessing.Execute(pipeline.CommittedText), typed.ToString(), commits);
    }

    [GigaAmE2EFact]
    public void English_SentencesAfterPausesAreSeparateUtterancesJoinedWithASpace()
    {
        var run = LiveRun("en", Conversation("en"));
        output.WriteLine(run.Committed);
        output.WriteLine(run.Typed);

        Assert.Equal(4, run.Commits.Count);
        Assert.DoesNotMatch(GluedSentences, run.Committed);
        Assert.Equal(run.Committed, run.Typed);
        Assert.All(run.Commits, c => Assert.True(char.IsUpper(c.TrimStart()[0]), $"'{c}' does not start with a capital letter"));
    }

    [GigaAmE2EFact]
    public void Russian_SentencesAfterPausesAreSeparateUtterancesJoinedWithASpace()
    {
        var run = LiveRun("ru", Conversation("ru"));
        output.WriteLine(run.Committed);
        output.WriteLine(run.Typed);

        Assert.Equal(4, run.Commits.Count);
        Assert.DoesNotMatch(GluedSentences, run.Committed);
        Assert.Equal(run.Committed, run.Typed);
    }

    [GigaAmE2EFact]
    public void PlainConcatenationOfTheGateTextAlsoKeepsASpaceBetweenUtterances()
    {
        using var recognizer = NewRecognizer("en");
        var audio = Conversation("en");
        recognizer.ResetStreamingState();
        var text = new StringBuilder();
        for (var i = 0; i < audio.Length; i += 3200)
            text.Append(recognizer.ProcessAudio(audio[i..Math.Min(audio.Length, i + 3200)]));
        text.Append(recognizer.Flush());

        Assert.DoesNotMatch(GluedSentences, text.ToString());
    }
}
