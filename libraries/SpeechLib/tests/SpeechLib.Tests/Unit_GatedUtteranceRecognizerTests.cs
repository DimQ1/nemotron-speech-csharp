using SpeechLib.Audio;
using Xunit;

namespace SpeechLib.Tests;

/// <summary>
/// The pause gate of GigaAM as an utterance recognizer: every pause ends an utterance and the sentences of a stream are joined with a
/// space (a recognizer started from a fresh state after each pause writes no leading blank, so plain concatenation glued them).
/// </summary>
public sealed class Unit_GatedUtteranceRecognizerTests
{
    private const int Chunk = 1600;     // 100 ms = 3 detector windows

    private sealed class ScriptedVad : IVadFilter
    {
        private readonly Queue<bool> _speech;
        public ScriptedVad(params bool[] speech) => _speech = new Queue<bool>(speech);
        public float LastProbability => 0;
        public bool HasSpeech(ReadOnlySpan<float> samples) => _speech.Count > 0 && _speech.Dequeue();
        public void Reset() { }
        public void Dispose() { }
    }

    /// <summary>The text of the n-th chunk it is fed; like a fresh GigaAM stream, the first text of a stream has no leading blank.</summary>
    private sealed class ScriptedInner(params string?[] texts) : IStreamingSpeechRecognizer
    {
        private readonly Queue<string?> _texts = new(texts);
        public int SampleRate => 16000;
        public int ChunkSamples => Chunk;
        /// <summary>The tails the next flushes return, one per flush (null when the script ran out).</summary>
        public Queue<string?> Tails { get; } = new();
        public string? FlushText { set => Tails.Enqueue(value); }
        public int Resets { get; private set; }
        public bool Disposed { get; private set; }
        public string? ProcessAudio(float[] chunk) => _texts.Count > 0 ? _texts.Dequeue() : null;
        public string? Flush() => Tails.Count > 0 ? Tails.Dequeue() : null;
        public void ResetStreamingState() => Resets++;
        public void Dispose() => Disposed = true;
    }

    private static GatedUtteranceRecognizer Make(ScriptedInner inner, ScriptedVad vad, int hangoverMs = 100) =>
        new(new VadSpeechRecognizer(inner, vad, preSpeechMs: 0, hangoverMs: hangoverMs, allowDisable: false));

    private static readonly float[] Audio = new float[Chunk];

    [Fact]
    public void ProcessUtterance_ReportsEachPauseAsAFinalAndJoinsThemWithASpace()
    {
        // speech, speech, pause (ends utterance 1 and flushes "house."), speech, pause (ends utterance 2)
        var inner = new ScriptedInner("We lit the lantern", " and walked over to his house", "The municipality consists of many islands.") { FlushText = "." };
        using var rec = Make(inner, new ScriptedVad(true, true, false, true, false));
        var finals = new List<string>();
        var transcript = "";

        foreach (var _ in new[] { 0, 1, 2, 3, 4 })
        {
            var result = rec.ProcessUtterance(Audio);
            if (result.Final is not null)
            {
                finals.Add(result.Final);
                transcript = UtteranceText.Join(transcript, result.Final, result.FinalContinuesPrevious);
            }
        }

        Assert.Equal(["We lit the lantern and walked over to his house.", "The municipality consists of many islands."], finals);
        Assert.Equal("We lit the lantern and walked over to his house. The municipality consists of many islands.", transcript);
    }

    [Fact]
    public void ProcessUtterance_TheOpenUtteranceIsPartialAndStableAndOnlyGrows()
    {
        var inner = new ScriptedInner("We lit", " the lantern", " and");
        using var rec = Make(inner, new ScriptedVad(true, true, true));

        var first = rec.ProcessUtterance(Audio);
        var second = rec.ProcessUtterance(Audio);
        var third = rec.ProcessUtterance(Audio);

        Assert.Equal(("We lit", "We lit"), (first.Partial, first.Stable));
        Assert.Equal(("We lit the lantern", "We lit the lantern"), (second.Partial, second.Stable));
        Assert.StartsWith(second.Stable!, third.Stable!);
        Assert.Equal("We lit the lantern and", third.Partial);
        Assert.All(new[] { first, second, third }, r => Assert.Null(r.Final));
    }

    [Fact]
    public void ProcessAudio_ASecondUtteranceStartsWithABlankForConsumersThatConcatenate()
    {
        var inner = new ScriptedInner("We lit the lantern.", "The studio did not devote any marketing effort.");
        using var rec = Make(inner, new ScriptedVad(true, false, true));

        var plain = (rec.ProcessAudio(Audio) ?? "") + (rec.ProcessAudio(Audio) ?? "") + (rec.ProcessAudio(Audio) ?? "") + (rec.Flush() ?? "");

        Assert.Equal("We lit the lantern. The studio did not devote any marketing effort.", plain);
    }

    [Fact]
    public void FlushUtterance_EndsTheOpenUtteranceWithItsTail()
    {
        var inner = new ScriptedInner("Where did you") { FlushText = " come from?" };
        using var rec = Make(inner, new ScriptedVad(true));

        Assert.Null(rec.ProcessUtterance(Audio).Final);
        var last = rec.FlushUtterance();

        Assert.Equal("Where did you come from?", last.Final);
        Assert.Equal("", last.Partial);
    }

    [Fact]
    public void ProcessUtterance_APauseAfterNoiseWithoutTextGivesNoFinal()
    {
        var inner = new ScriptedInner((string?)null);
        using var rec = Make(inner, new ScriptedVad(true, false));

        Assert.Null(rec.ProcessUtterance(Audio).Final);
        Assert.Null(rec.ProcessUtterance(Audio).Final);
        Assert.Equal(1, inner.Resets);                 // the pause still reset the recognizer behind the gate
    }

    [Fact]
    public void ResetStreamingState_StartsANewTranscriptWithoutALeadingBlank()
    {
        var inner = new ScriptedInner("One.", "Two.");
        using var rec = Make(inner, new ScriptedVad(true, false, true));
        rec.ProcessAudio(Audio);
        rec.ProcessAudio(Audio);

        rec.ResetStreamingState();
        var next = rec.ProcessAudio(Audio);

        Assert.Equal("Two.", next);
    }

    [Fact]
    public void StopHistoryEouSeconds_IsTheHangoverOfTheGate()
    {
        using var rec = Make(new ScriptedInner(), new ScriptedVad(), hangoverMs: 600);

        Assert.Equal(0.6, rec.StopHistoryEouSeconds, 3);
        Assert.False(rec.TrySetVad(false));            // the gate is the segmentation: it cannot be turned off
    }

    [Fact]
    public void Dispose_ReleasesTheRecognizerBehindTheGate()
    {
        var inner = new ScriptedInner();
        var rec = Make(inner, new ScriptedVad());

        rec.Dispose();

        Assert.True(inner.Disposed);
    }
}
