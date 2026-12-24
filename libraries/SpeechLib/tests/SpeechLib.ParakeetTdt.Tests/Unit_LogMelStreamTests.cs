using Xunit;

namespace SpeechLib.ParakeetTdt.Tests;

/// <summary>
/// The features of a stream computed frame by frame (<see cref="LogMelStream"/>) must be those of all its audio computed at once:
/// a fake front end sums the samples a frame looks at, so a frame that was taken over too early or from the wrong place differs.
/// </summary>
public class Unit_LogMelStreamTests
{
    private const int Channels = 3;

    /// <summary>Same geometry as nemo128.onnx: a frame every 160 samples, 256 samples to either side and one more to the left (pre-emphasis).</summary>
    private static float[] Features(float[] audio)
    {
        int frames = audio.Length / LogMelStream.HopSamples + 1;
        var features = new float[Channels * frames];
        for (int frame = 0; frame < frames; frame++)
        {
            int centre = frame * LogMelStream.HopSamples;
            double sum = 0;
            for (int i = Math.Max(0, centre - 257); i < Math.Min(audio.Length, centre + 256); i++)
                sum += audio[i] * (1 + (i - centre + 257) % 7);
            for (int channel = 0; channel < Channels; channel++)
                features[channel * frames + frame] = (float)(sum * (channel + 1));
        }

        return features;
    }

    private static float[] Noise(int samples)
    {
        var random = new Random(5);
        return [.. Enumerable.Range(0, samples).Select(_ => (float)Math.Round(random.NextDouble() * 64))];   // whole numbers: exact sums
    }

    private static float[] Slice(float[] features, int firstFrame)
    {
        int frames = features.Length / Channels;
        return [.. Enumerable.Range(0, Channels).SelectMany(c => features.Skip(c * frames + firstFrame).Take(frames - firstFrame))];
    }

    [Fact]
    public void Window_ShouldEqualTheFeaturesOfTheWholeStream_AtEveryStep()
    {
        var audio = Noise(16000 * 6);
        var stream = new LogMelStream(Channels, Features);
        int windowStart = 0;
        for (int end = 6400; end <= audio.Length; end += 5123)   // not a multiple of the hop: the last frame is a different part of a hop every time
        {
            var heard = audio[..end];
            // The head of the audio is dropped like the recognizer does it, always on the window grid.
            int trimmed = windowStart / 2 / 1280 * 1280;
            var window = stream.Window(heard.AsSpan(trimmed), trimmed, windowStart, out int frames);
            Assert.Equal((end - windowStart) / 160 + 1, frames);
            Assert.Equal(Slice(Features(heard), windowStart / 160), window.ToArray());
            windowStart = Math.Max(0, (end - 32000) / 1280 * 1280);
        }
    }

    [Fact]
    public void Window_ShouldComputeOnlyTheNewFrames_WhenTheWindowContinues()
    {
        var audio = Noise(16000 * 4);
        var stream = new LogMelStream(Channels, Features);
        stream.Window(audio.AsSpan(0, 48000), 0, 0, out _);
        Assert.Equal(48000, stream.ComputedSamples);
        stream.Window(audio.AsSpan(0, 54400), 0, 1280, out _);
        Assert.InRange(stream.ComputedSamples, 6400, 6400 + 5 * 160);
    }

    [Theory]
    [InlineData(1280)]     // before the frames that are held
    [InlineData(57600)]    // after them: a pause was skipped
    public void Window_ShouldStartAnew_WhenItDoesNotContinueTheLastOne(int windowStart)
    {
        var audio = Noise(16000 * 5);
        var stream = new LogMelStream(Channels, Features);
        stream.Window(audio.AsSpan(0, 48000), 0, 12800, out _);
        var window = stream.Window(audio, 0, windowStart, out int frames);
        Assert.Equal((audio.Length - windowStart) / 160 + 1, frames);
        Assert.Equal(Slice(Features(audio), windowStart / 160), window.ToArray());
    }

    [Fact]
    public void Clear_ShouldForgetTheHeldFrames()
    {
        var first = Noise(32000);
        var second = first.Select(v => v + 1).ToArray();
        var stream = new LogMelStream(Channels, Features);
        stream.Window(first, 0, 0, out _);
        stream.Clear();
        Assert.Equal(Features(second), stream.Window(second, 0, 0, out _).ToArray());
    }
}
