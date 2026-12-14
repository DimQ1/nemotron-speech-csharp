using SpeechLib.Audio;
using Xunit;

namespace SpeechLib.Tests;

public sealed class Unit_VadSpeechRecognizerTests
{
    private sealed class FakeVad : IVadFilter
    {
        public bool Speech { get; set; }
        public float LastProbability { get; set; }
        public bool ResetCalled { get; private set; }

        public bool HasSpeech(ReadOnlySpan<float> samples) => Speech;

        public void Reset() => ResetCalled = true;

        public void Dispose() { }
    }

    private sealed class RecordingRecognizer : IStreamingSpeechRecognizer
    {
        public int SampleRate => 16000;
        public int ChunkSamples => 1600;
        public int LastTokenCount { get; private set; }
        public List<float[]> Received { get; } = new();
        public bool FlushCalled { get; private set; }
        public bool ResetCalled { get; private set; }
        public string? FlushResult { get; set; } = "tail";

        public string? ProcessAudio(float[] chunk)
        {
            Received.Add((float[])chunk.Clone());
            LastTokenCount += chunk.Length;
            return null;
        }

        public string? Flush()
        {
            FlushCalled = true;
            return FlushResult;
        }

        public void ResetStreamingState() => ResetCalled = true;

        public void Dispose() { }
    }

    [Fact]
    public void DisabledVad_PassesAudioThroughVerbatim()
    {
        var vad = new FakeVad { Speech = false };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad);
        rec.TrySetVad(false);

        var chunk = new float[1600];
        rec.ProcessAudio(chunk);

        Assert.Single(inner.Received);
        Assert.Equal(1600, inner.Received[0].Length);
    }

    [Fact]
    public void EnabledVad_DropsSilenceBeforeSpeech()
    {
        var vad = new FakeVad { Speech = false };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad);

        rec.ProcessAudio(new float[1600]);

        Assert.Empty(inner.Received); // silence not forwarded
    }

    [Fact]
    public void EnabledVad_ForwardsSpeech()
    {
        var vad = new FakeVad { Speech = true };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad);

        rec.ProcessAudio(new float[1600]);

        Assert.Single(inner.Received);
    }

    [Fact]
    public void SpeechOnset_FlushesPreSpeechRing()
    {
        var vad = new FakeVad { Speech = false };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad, preSpeechMs: 250, hangoverMs: 600);

        // 100ms of silence (kept as pre-speech ring).
        rec.ProcessAudio(new float[1600]);
        Assert.Empty(inner.Received);

        // Speech onset: the ring (1600 samples) + the new chunk are forwarded.
        vad.Speech = true;
        rec.ProcessAudio(new float[1600]);

        Assert.Equal(2, inner.Received.Count);
        Assert.Equal(1600, inner.Received[0].Length); // pre-speech ring
        Assert.Equal(1600, inner.Received[1].Length); // current chunk
    }

    [Fact]
    public void ShortSilenceDuringSpeech_KeptAsHangover()
    {
        var vad = new FakeVad { Speech = true };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad, hangoverMs: 600);

        rec.ProcessAudio(new float[1600]); // speech
        Assert.Single(inner.Received);

        vad.Speech = false;
        rec.ProcessAudio(new float[1600]); // brief silence within hangover

        Assert.Equal(2, inner.Received.Count); // still forwarded
    }

    [Fact]
    public void LongSilence_EndsUtteranceAndResetsVad()
    {
        var vad = new FakeVad { Speech = true };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad, hangoverMs: 0); // no hangover

        rec.ProcessAudio(new float[1600]); // speech
        Assert.Single(inner.Received);

        vad.Speech = false;
        var tail = rec.ProcessAudio(new float[1600]); // silence ends utterance

        Assert.Single(inner.Received); // silence not forwarded
        Assert.True(vad.ResetCalled);  // VAD state reset for next utterance
        Assert.Equal("tail", tail);    // buffered tail is flushed
    }

    [Fact]
    public void ResetStreamingState_ResetsTheDetectorToo()
    {
        // The recurrent state of the detector must not leak from the end of one stream into the start of the next.
        var vad = new FakeVad { Speech = true };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad);

        rec.ProcessAudio(new float[1600]);
        Assert.False(vad.ResetCalled);

        rec.ResetStreamingState();

        Assert.True(vad.ResetCalled);
        Assert.True(inner.ResetCalled);
    }

    [Fact]
    public void LongSilence_FlushesInnerAndResetsStreamingState()
    {
        var vad = new FakeVad { Speech = true };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad, hangoverMs: 0);

        rec.ProcessAudio(new float[1600]); // speech
        vad.Speech = false;
        rec.ProcessAudio(new float[1600]); // silence -> close utterance

        Assert.True(inner.FlushCalled);      // tail collected
        Assert.True(inner.ResetCalled);      // fresh state for next utterance
    }

    [Fact]
    public void Flush_DisabledVad_DelegatesToInner()
    {
        var vad = new FakeVad { Speech = false };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad);
        rec.TrySetVad(false);

        var result = rec.Flush();

        Assert.True(inner.FlushCalled);
        Assert.Equal("tail", result);
    }

    [Fact]
    public void Flush_EnabledVadWithoutSpeech_DoesNotDelegate()
    {
        var vad = new FakeVad { Speech = false };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad);

        var result = rec.Flush();

        Assert.False(inner.FlushCalled);
        Assert.Null(result);
    }

    [Fact]
    public void TrySetSearchOptions_DelegatesWhenInnerSupportsIt()
    {
        var vad = new FakeVad();
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad);

        // RecordingRecognizer does not implement IRuntimeConfigurable -> false.
        Assert.False(rec.TrySetSearchOptions(5, 1.0));
    }

    [Fact]
    public void LockedGate_RefusesToBeDisabledAndKeepsSegmenting()
    {
        var vad = new FakeVad { Speech = false };
        var inner = new RecordingRecognizer();
        using var rec = new VadSpeechRecognizer(inner, vad, allowDisable: false);

        Assert.False(rec.TrySetVad(false));
        Assert.True(rec.VadEnabled);
        rec.ProcessAudio(new float[1600]);

        Assert.Empty(inner.Received);   // silence still never reaches the recognizer
        Assert.True(rec.TrySetVad(true));
        Assert.Same(inner, rec.Inner);
    }

    [Fact]
    public void UnlockedGate_CanStillBeDisabled()
    {
        using var rec = new VadSpeechRecognizer(new RecordingRecognizer(), new FakeVad());

        Assert.True(rec.TrySetVad(false));
        Assert.False(rec.VadEnabled);
    }

    private sealed class TextRecognizer(params string?[] texts) : IStreamingSpeechRecognizer
    {
        private readonly Queue<string?> _texts = new(texts);
        public int SampleRate => 16000;
        public int ChunkSamples => 1600;
        public string? ProcessAudio(float[] chunk) => _texts.Count > 0 ? _texts.Dequeue() : null;
        public string? Flush() => null;
        public void Dispose() { }
    }

    [Fact]
    public void SpeechOnset_KeepsTheTextTheSpeechRingProduced()
    {
        // The ring can complete a step of the inner recognizer; its text must not be dropped in front of the chunk's.
        var vad = new FakeVad { Speech = false };
        using var rec = new VadSpeechRecognizer(new TextRecognizer("We", " lit"), vad, preSpeechMs: 250);
        rec.ProcessAudio(new float[1600]);

        vad.Speech = true;

        Assert.Equal("We lit", rec.ProcessAudio(new float[1600]));
    }

    [Fact]
    public void LastCallClosedUtterance_IsTrueOnlyForTheCallThatEndedOne()
    {
        var vad = new FakeVad { Speech = true };
        using var rec = new VadSpeechRecognizer(new RecordingRecognizer(), vad, hangoverMs: 0);

        rec.ProcessAudio(new float[1600]);
        Assert.False(rec.LastCallClosedUtterance);

        vad.Speech = false;
        rec.ProcessAudio(new float[1600]);
        Assert.True(rec.LastCallClosedUtterance);

        rec.ProcessAudio(new float[1600]);              // between utterances
        Assert.False(rec.LastCallClosedUtterance);
    }
}
