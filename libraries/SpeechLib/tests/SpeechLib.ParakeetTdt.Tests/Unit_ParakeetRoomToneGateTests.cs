using Xunit;

namespace SpeechLib.ParakeetTdt.Tests;

/// <summary>
/// <see cref="ParakeetRoomToneGate"/>: room tone (a steady noise floor at -50 to -60 dBFS, digital silence) is quiet, anything that
/// rises well over it is not. The signals are synthetic: noise at a given RMS, and "speech" as bursts of noise 20 dB over the floor.
/// </summary>
public sealed class Unit_ParakeetRoomToneGateTests
{
    private const int Rate = 16000;

    private static float[] Noise(double seconds, double rmsDb, int seed = 1)
    {
        var rng = new Random(seed);
        var x = new float[(int)(seconds * Rate)];
        var amplitude = Math.Pow(10, rmsDb / 20) * Math.Sqrt(3); // uniform noise: RMS = peak / sqrt(3)
        for (var i = 0; i < x.Length; i++)
            x[i] = (float)((rng.NextDouble() * 2 - 1) * amplitude);
        return x;
    }

    private static ParakeetRoomToneGate Fed(params float[][] parts)
    {
        var gate = new ParakeetRoomToneGate();
        foreach (var part in parts)
        {
            // in uneven pieces, as a live stream arrives
            for (var i = 0; i < part.Length; i += 1234)
                gate.Append(part.AsSpan(i, Math.Min(1234, part.Length - i)));
        }
        return gate;
    }

    [Theory]
    [InlineData(-50)]
    [InlineData(-55)]
    [InlineData(-60)]
    public void IsQuiet_ShouldBeTrueForSteadyRoomTone(double rmsDb)
    {
        var gate = Fed(Noise(20, rmsDb));
        Assert.True(gate.IsQuiet(10 * Rate, 20 * Rate - ParakeetRoomToneGate.BlockSamples));
    }

    [Fact]
    public void IsQuiet_ShouldBeTrueForDigitalSilence()
    {
        var gate = Fed(new float[10 * Rate]);
        Assert.True(gate.IsQuiet(0, 9 * Rate));
    }

    [Fact]
    public void IsQuiet_ShouldNotJudgeBeforeTheFloorIsKnown()
    {
        var gate = Fed(Noise(2, -55));
        Assert.Null(gate.Floor());
        Assert.False(gate.IsQuiet(0, Rate));
    }

    [Fact]
    public void IsQuiet_ShouldBeFalseOverSpeechAndTrueBeforeIt()
    {
        // 10 s of room tone, then 2 s that are 20 dB louder, then room tone again
        var gate = Fed(Noise(10, -55), Noise(2, -35, seed: 2), Noise(5, -55, seed: 3));
        Assert.True(gate.IsQuiet(5 * Rate, 10 * Rate));
        Assert.False(gate.IsQuiet(9 * Rate, 11 * Rate));
        Assert.False(gate.IsQuiet(5 * Rate, 17 * Rate));
        Assert.True(gate.IsQuiet(12 * Rate + ParakeetRoomToneGate.BlockSamples, 16 * Rate));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(20)]
    public void IsQuiet_ShouldNotCallASoundOverTheMarginQuiet(double dbOverFloor)
    {
        var gate = Fed(Noise(10, -58), Noise(0.5, -58 + dbOverFloor, seed: 2), Noise(2, -58, seed: 3));
        Assert.False(gate.IsQuiet(9 * Rate, 11 * Rate));
    }

    [Fact]
    public void IsQuiet_ShouldFindTheFloorInPausesBetweenWords()
    {
        // 30 s with a word (0.6 s at -30 dBFS) in every 1.5 s, room tone at -56 dBFS between: the floor is the room tone
        var parts = new List<float[]>();
        for (var i = 0; i < 20; i++)
        {
            parts.Add(Noise(0.9, -56, seed: 10 + i));
            parts.Add(Noise(0.6, -30, seed: 40 + i));
        }
        var gate = Fed(parts.ToArray());
        Assert.InRange(20 * Math.Log10(gate.Floor()!.Value), -58, -54);
        Assert.False(gate.IsQuiet(25 * Rate, 28 * Rate));
    }

    [Fact]
    public void IsQuiet_ShouldNotJudgeLoudSteadyAudio()
    {
        // not room tone: the floor is above the ceiling, so the encoder keeps running
        var gate = Fed(Noise(20, -30));
        Assert.False(gate.IsQuiet(10 * Rate, 19 * Rate));
    }

    [Fact]
    public void IsQuiet_ShouldFollowAFloorThatRises()
    {
        // a fan starts: 10 dB over the old floor counts as sound until the floor has moved, then it is room tone again
        var gate = Fed(Noise(40, -58), Noise(20, -48, seed: 2));
        Assert.False(gate.IsQuiet(41 * Rate, 45 * Rate));
        var settled = Fed(Noise(40, -58), Noise(120, -48, seed: 2));
        Assert.True(settled.IsQuiet(150 * Rate, 158 * Rate));
    }

    [Fact]
    public void IsQuiet_ShouldNotJudgeAStretchThatLeftTheHistory()
    {
        var gate = Fed(Noise(200, -55));
        Assert.False(gate.IsQuiet(0, 5 * Rate));
        Assert.True(gate.IsQuiet(190 * Rate, 195 * Rate));
    }

    [Fact]
    public void IsQuiet_ShouldTreatAnEmptyStretchAsQuietAndAnIncompleteBlockAsUnknown()
    {
        var gate = Fed(Noise(10.05, -55)); // 50 ms of the last block are still to come
        Assert.True(gate.IsQuiet(5, 5));
        Assert.False(gate.IsQuiet(10 * Rate + 10, 10 * Rate + 800));
    }

    [Fact]
    public void Reset_ShouldForgetTheStream()
    {
        var gate = Fed(Noise(10, -55));
        gate.Reset();
        Assert.Equal(0, gate.Samples);
        Assert.Null(gate.Floor());
        Assert.False(gate.IsQuiet(0, 5 * Rate));
    }

    [Fact]
    public void Append_ShouldIgnoreNonFiniteSamples()
    {
        var gate = new ParakeetRoomToneGate();
        gate.Append(Enumerable.Repeat(float.NaN, 40 * ParakeetRoomToneGate.BlockSamples).ToArray());
        Assert.True(gate.IsQuiet(0, 39 * ParakeetRoomToneGate.BlockSamples));
    }
}
