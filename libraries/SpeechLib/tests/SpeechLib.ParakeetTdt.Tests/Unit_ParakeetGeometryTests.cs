using Microsoft.ML.OnnxRuntime;
using SpeechLib.ParakeetTdt;
using Xunit;

namespace SpeechLib.ParakeetTdt.Tests;

/// <summary>
/// The recognizer is not tied to Parakeet's geometry (128 mel, 1024 wide, 1280 samples per frame): a hybrid trunk can have 192 feature
/// channels, a 320-wide output at 640 samples per frame and need windows that start on a 1280 grid. These tests drive a few-KB toy
/// model of that shape (tools/converters/Alloy/scripts/make_toy_geometry_model.py): it says 'a','b','a',... once per 640-sample frame
/// whose loudness is above a threshold, so the token count and the word times show whether frames were counted in the right unit.
/// </summary>
public sealed class Unit_ParakeetGeometryTests
{
    private const int Rate = 16000;
    private const int Frame = 640;

    private static string ToyDir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "toy-geometry");

    /// <summary>Silence, then a 440 Hz tone (amplitude 0.5), then silence.</summary>
    private static float[] Tone(double silenceBefore, double toneSeconds, double silenceAfter)
    {
        var samples = new float[(int)((silenceBefore + toneSeconds + silenceAfter) * Rate)];
        int from = (int)(silenceBefore * Rate), to = from + (int)(toneSeconds * Rate);
        for (int i = from; i < to; i++)
            samples[i] = 0.5f * (float)Math.Sin(2 * Math.PI * 440 * i / Rate);
        return samples;
    }

    private static int Letters(string? text) => text?.Count(char.IsLetter) ?? 0;

    [Fact]
    public void ReadDim_ShouldTakeTheChannelAxisOrTheFallback()
    {
        using var session = new InferenceSession(Path.Combine(ToyDir, "encoder-model.onnx"));
        var meta = session.OutputMetadata[session.OutputNames[0]];
        Assert.Equal(3, ParakeetTdtRecognizer.ReadDim(meta, 1024));
        using var pre = new InferenceSession(Path.Combine(ToyDir, "nemo128.onnx"));
        Assert.Equal(2, ParakeetTdtRecognizer.ReadDim(pre.OutputMetadata[pre.OutputNames[0]], 128));
    }

    [Fact]
    public void PositionToken_ShouldUseTheFrameSizeItIsGiven()
    {
        var t = ParakeetTdtRecognizer.PositionToken(1, 2560, emitFrame: 3, nextFrame: 5, frameSamples: Frame);
        Assert.Equal(2560L + 3 * Frame, t.StartSample);
        Assert.Equal(2560L + 5 * Frame, t.EndSample);
    }

    [Fact]
    public void TranscribeWords_ShouldPlaceTokensOnTheModelsOwnFrameGrid()
    {
        using var recognizer = new ParakeetTdtRecognizer(ToyDir, refineTimings: false);
        var words = recognizer.TranscribeWords(Tone(1.0, 1.28, 1.0));

        // 'a' starts a word, the following 'b' continues it: one word "ab" per two loud frames, 1.28 s = 32 frames = 16 words.
        Assert.InRange(words.Count, 15, 17);
        Assert.InRange(words[0].StartSeconds, 0.95, 1.05);              // the tone starts at 1.0 s = frame 25 of 640 samples
        Assert.Equal(2.0 * Frame / Rate, words[0].EndSeconds - words[0].StartSeconds, 6);   // two frames per word
        Assert.InRange(words[^1].EndSeconds, 2.2, 2.35);
        Assert.InRange(Letters(recognizer.Transcribe(Tone(1.0, 1.28, 1.0))), 30, 34);
    }

    [Fact]
    public void Streaming_ShouldHearTheSameBurstAsTheOfflinePass()
    {
        using var recognizer = new ParakeetTdtRecognizer(ToyDir, refineTimings: false);
        var audio = Tone(1.0, 1.28, 1.0);
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < audio.Length; i += 1600)
        {
            var chunk = audio.AsSpan(i, Math.Min(1600, audio.Length - i)).ToArray();
            var r = recognizer.ProcessUtterance(chunk);
            if (r.Final is { Length: > 0 } f) text.Append(f);
        }
        if (recognizer.FlushUtterance().Final is { Length: > 0 } last) text.Append(last);

        Assert.InRange(Letters(text.ToString()), 28, 36);               // one letter per loud frame, a frame is 640 samples
    }

    [Fact]
    public void Streaming_ShouldKeepEveryWindowOnTheAlignmentGridAcrossATrim()
    {
        // 20 s: long enough for the buffer trim to run several times; bursts well apart so each one is committed on its own.
        using var recognizer = new ParakeetTdtRecognizer(ToyDir, refineTimings: false);
        var audio = new float[20 * Rate];
        foreach (var start in new[] { 2.0, 8.0, 14.0 })
        {
            var burst = Tone(0, 1.28, 0);
            Array.Copy(burst, 0, audio, (int)(start * Rate), burst.Length);
        }

        var text = new System.Text.StringBuilder();
        for (int i = 0; i < audio.Length; i += 1600)
        {
            var r = recognizer.ProcessUtterance(audio.AsSpan(i, Math.Min(1600, audio.Length - i)).ToArray());
            if (r.Final is { Length: > 0 } f) text.Append(f);
        }
        if (recognizer.FlushUtterance().Final is { Length: > 0 } last) text.Append(last);

        // 3 bursts x 32 frames; a burst edge may gain or lose a frame, never a whole burst.
        Assert.InRange(Letters(text.ToString()), 3 * 28, 3 * 36);
    }
}
