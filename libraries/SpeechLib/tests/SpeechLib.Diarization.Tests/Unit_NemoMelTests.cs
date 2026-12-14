using System.Numerics;

namespace SpeechLib.Diarization.Tests;

/// <summary>The NeMo mel front end of TitaNet and the real FFT both front ends share.</summary>
public sealed class Unit_NemoMelTests
{
    private static float[] Tone(double hz, double seconds, float amplitude = 0.3f)
    {
        var a = new float[(int)(seconds * 16000)];
        for (int i = 0; i < a.Length; i++) a[i] = amplitude * (float)Math.Sin(2 * Math.PI * hz * i / 16000.0);
        return a;
    }

    [Fact]
    public void Fft512_ShouldMatchANaiveDft()
    {
        var rnd = new Random(7);
        var frame = new float[512];
        for (int i = 0; i < 400; i++) frame[i] = (float)(rnd.NextDouble() - 0.5);
        var power = new float[Fft512.Bins];
        new Fft512().Power(frame, power);
        for (int k = 0; k < Fft512.Bins; k += 7)
        {
            Complex x = 0;
            for (int n = 0; n < 512; n++) x += frame[n] * Complex.FromPolarCoordinates(1, -2 * Math.PI * k * n / 512);
            double expected = x.Real * x.Real + x.Imaginary * x.Imaginary;
            Assert.True(Math.Abs(expected - power[k]) <= 1e-4 * Math.Max(1, expected), $"bin {k}: {power[k]} vs {expected}");
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(159, 0)]
    [InlineData(160, 1)]
    [InlineData(16000, 100)]
    [InlineData(48000, 300)]
    [InlineData(114080, 713)]
    public void FrameCount_ShouldBeFlooredSamplesOver160(int samples, int frames) =>
        Assert.Equal(frames, NemoMelFrontEnd.FrameCount(samples));

    [Fact]
    public void SlaneyFilterbank_ShouldMatchTheSavedLibrosaMatrix()
    {
        // Spot values of titanet_mel_filterbank_80x257.npy (librosa.filters.mel(sr=16000, n_fft=512, n_mels=80, fmax=8000, htk=False, norm="slaney")).
        var fb = NemoMelFrontEnd.SlaneyFilterbank(80, 512, 16000, 0, 8000);
        Assert.Equal(0.022534560412168503, fb[0, 1], 7);
        Assert.Equal(0.008637710474431515, fb[0, 2], 7);
        Assert.Equal(0.016160259023308754, fb[38, 51], 7);
        Assert.Equal(0.0007947937701828778, fb[62, 124], 7);
        Assert.Equal(0.0017895310884341598, fb[74, 199], 7);
        Assert.Equal(0.0003505930071696639, fb[79, 255], 7);
        double sum = 0; int nonZero = 0;
        foreach (var w in fb) { sum += w; if (w > 0) nonZero++; }
        Assert.Equal(2.558260679244995, sum, 4);
        Assert.Equal(500, nonZero);
    }

    [Fact]
    public void Compute_ShouldGiveNormalisedChannelsFirstFeatures()
    {
        var f = new NemoMelFrontEnd().Compute([.. Tone(300, 0.5), .. Tone(3000, 0.5)], out int frames);
        Assert.Equal(100, frames);
        Assert.Equal(80 * 100, f.Length);
        for (int b = 0; b < 80; b++)
        {
            var row = f.AsSpan(b * frames, frames);
            double mean = 0; foreach (var v in row) mean += v; mean /= frames;
            double var = 0; foreach (var v in row) var += (v - mean) * (v - mean);
            Assert.True(Math.Abs(mean) < 1e-4, $"bin {b} mean {mean}");
            Assert.Equal(1.0, Math.Sqrt(var / (frames - 1)), 3);
        }
        // Early frames hold the 300 Hz tone: low bands above their mean, high bands below; late frames the opposite.
        float Band(int t, int from, int to) => Enumerable.Range(from, to - from).Average(b => f[b * frames + t]);
        Assert.True(Band(10, 0, 12) > Band(10, 60, 80));
        Assert.True(Band(90, 60, 80) > Band(90, 0, 12));
    }

    [Fact]
    public void Compute_ShouldReturnNothingForLessThanTwoFrames()
    {
        var f = new NemoMelFrontEnd().Compute(new float[319], out int frames);
        Assert.Empty(f);
        Assert.Equal(0, frames);
    }

    [Fact]
    public void Embedder_ShouldRunTitaNetModelsThroughTheNemoFrontEnd()
    {
        var folder = Path.Combine(Path.GetTempPath(), "spk-nemo-" + Guid.NewGuid().ToString("N"), "titanet-small-onnx");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "model.onnx"), [1]);
            Assert.True(SpeakerEmbeddingModelLocator.TryValidate(folder, out var d, out _));
            var engine = new FakeNemoEngine();
            using var e = new SpeakerEmbedder(d, engine);
            var v = e.Embed(Tone(440, 1.0));
            Assert.NotNull(v);
            Assert.Equal(100, engine.Frames);
            Assert.Equal(80 * 100, engine.FeatureLength);   // channels-first 80 x frames
            Assert.Equal("titanet-small@1", e.Profile.Space);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, true);
        }
    }

    private sealed class FakeNemoEngine : ISpeakerEmbeddingEngine
    {
        public int Frames, FeatureLength;
        public float[] Run(float[] features, int frames)
        {
            Frames = frames;
            FeatureLength = features.Length;
            return Enumerable.Range(0, 192).Select(i => 1f + i).ToArray();
        }
        public void Dispose() { }
    }
}
