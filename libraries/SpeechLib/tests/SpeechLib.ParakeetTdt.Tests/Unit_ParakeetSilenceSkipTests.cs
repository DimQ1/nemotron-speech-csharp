using Xunit;

namespace SpeechLib.ParakeetTdt.Tests;

/// <summary>
/// What the streaming recognizer does with audio that holds nothing to recognize: it must not run the encoder over it. The graphs are
/// the few-KB toy model of <see cref="Unit_ParakeetGeometryTests"/> (they decode nothing meaningful; the counters are the test).
/// </summary>
public sealed class Unit_ParakeetSilenceSkipTests : IDisposable
{
    private const int Rate = 16000;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parakeet-skip-" + Guid.NewGuid().ToString("N"));

    private ParakeetTdtRecognizer Recognizer()
    {
        var dir = Path.Combine(_root, "toy");
        Directory.CreateDirectory(dir);
        var toy = Path.Combine(AppContext.BaseDirectory, "Fixtures", "toy-geometry");
        foreach (var f in new[] { "encoder-model.onnx", "decoder_joint-model.onnx", "nemo128.onnx", "vocab.txt" })
            File.Copy(Path.Combine(toy, f), Path.Combine(dir, f));
        File.WriteAllText(Path.Combine(dir, "config.json"),
            "{ \"model_type\": \"nemo-conformer-tdt\", \"features_size\": 2, \"max_tokens_per_step\": 10, \"encoder_frame_samples\": 640, \"window_align_samples\": 1280 }");
        return new ParakeetTdtRecognizer(dir);
    }

    private static void Feed(ParakeetTdtRecognizer recognizer, float[] audio)
    {
        // 100 ms batches, as live capture delivers them
        for (var i = 0; i + 1600 <= audio.Length; i += 1600)
            recognizer.ProcessUtterance(audio.AsSpan(i, 1600).ToArray());
    }

    private static float[] Noise(double seconds, double rmsDb, int seed = 1)
    {
        var rng = new Random(seed);
        var x = new float[(int)(seconds * Rate)];
        var amplitude = Math.Pow(10, rmsDb / 20) * Math.Sqrt(3);
        for (var i = 0; i < x.Length; i++)
            x[i] = (float)((rng.NextDouble() * 2 - 1) * amplitude);
        return x;
    }

    [Fact]
    public void DigitalSilence_ShouldNeverReachTheEncoder()
    {
        // exact zeros from the first sample: a loopback of a silent output, a muted source
        using var recognizer = Recognizer();
        Feed(recognizer, new float[60 * Rate]);
        Assert.Equal(0, recognizer.EncoderRuns);
        Assert.True(recognizer.SilenceSkips > 50);
    }

    [Fact]
    public void RoomTone_ShouldReachTheEncoderOnlyWhileTheFloorIsLearned()
    {
        // a microphone at rest: -55 dBFS RMS pink-ish noise has peaks over the old -54 dBFS rule
        using var recognizer = Recognizer();
        Feed(recognizer, Noise(60, -55));
        var learning = recognizer.EncoderRuns;
        Assert.True(recognizer.SilenceSkips > 3 * learning, $"skips {recognizer.SilenceSkips}, encoder runs {learning}");

        // ... and not at all once it is known
        Feed(recognizer, Noise(60, -55, seed: 2));
        Assert.Equal(learning, recognizer.EncoderRuns);
    }

    [Fact]
    public void Speech_ShouldReachTheEncoderAfterRoomTone()
    {
        using var recognizer = Recognizer();
        Feed(recognizer, Noise(30, -55));
        var before = recognizer.EncoderRuns;
        Feed(recognizer, Noise(10, -30, seed: 2));
        Assert.True(recognizer.EncoderRuns > before + 5, $"encoder runs {before} -> {recognizer.EncoderRuns}");
    }

    [Fact]
    public void LoudSteadyAudio_ShouldKeepTheEncoderRunning()
    {
        using var recognizer = Recognizer();
        Feed(recognizer, Noise(20, -25));
        Assert.True(recognizer.EncoderRuns > 20);
        Assert.Equal(0, recognizer.SilenceSkips);
    }

    [Fact]
    public void ResetStreamingState_ShouldForgetTheLearnedFloor()
    {
        using var recognizer = Recognizer();
        Feed(recognizer, Noise(30, -55));
        recognizer.ResetStreamingState();
        var before = recognizer.EncoderRuns;
        Feed(recognizer, Noise(2, -30, seed: 2)); // too short for a floor: judged by the old rule only
        Assert.True(recognizer.EncoderRuns > before);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
