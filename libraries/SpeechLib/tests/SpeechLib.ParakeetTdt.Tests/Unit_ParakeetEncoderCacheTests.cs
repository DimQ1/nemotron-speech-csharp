using Microsoft.ML.OnnxRuntime;
using Xunit;

namespace SpeechLib.ParakeetTdt.Tests;

/// <summary>
/// The kept activations of the left context (<see cref="ParakeetEncoderCache"/>), with a fake encoder whose row for frame f is the
/// number f: what the cache hands to a step must be exactly the frames right before the committed boundary.
/// </summary>
public class Unit_ParakeetEncoderCacheTests
{
    private const int Capacity = 20;

    private static readonly Dictionary<string, int[]> Inputs = new()
    {
        ["cache_k00"] = [1, -1, 2],
        ["cache_g00"] = [1, 4, 2],
        ["top_cache_k20"] = [1, -1, 3],
        ["ru_cache_k0_00"] = [1, -1, 1],
    };

    private static readonly HashSet<string> Outputs = ["outputs", "new_k00", "new_g00", "top_new_k20", "ru_new_k0_00"];

    /// <summary>Rows [first, end) of the graph outputs, per group; an empty range is a branch that did not run.</summary>
    private static ParakeetEncoderCache.OutputReader Run(long end, long first, long? topFirst = null, long? ruFirst = null) =>
        (string name, out int frames) =>
        {
            long from = name.StartsWith("top_") ? topFirst ?? end : name.StartsWith("ru_") ? ruFirst ?? end : first;
            int width = name.StartsWith("top_") ? 3 : name.StartsWith("ru_") ? 1 : 2;
            frames = (int)(end - from);
            return Enumerable.Range(0, frames).SelectMany(f => Enumerable.Repeat((float)(from + f), width)).ToArray();
        };

    private static Dictionary<string, (long[] Shape, float[] Rows)> Held(ParakeetEncoderCache cache, long boundary)
    {
        var names = new List<string>();
        var values = new List<OrtValue>();
        cache.AddInputs(boundary, names, values);
        var held = names.Zip(values).ToDictionary(p => p.First, p =>
        {
            var shape = p.Second.GetTensorTypeAndShape().Shape;
            var data = p.Second.GetTensorDataAsSpan<float>().ToArray();
            int width = (int)shape[2];
            Assert.All(data.Chunk(width), row => Assert.All(row, v => Assert.Equal(row[0], v)));
            return (shape, data.Chunk(width).Select(row => row[0]).ToArray());
        });
        values.ForEach(v => v.Dispose());
        return held;
    }

    private static float[] Frames(long first, long end) => [.. Enumerable.Range(0, (int)(end - first)).Select(i => (float)(first + i))];

    private static ParakeetEncoderCache Create() => ParakeetEncoderCache.Create(Inputs, Outputs, Capacity)!;

    [Fact]
    public void Create_ShouldReturnNull_ForAGraphWithoutCacheInputs() =>
        Assert.Null(ParakeetEncoderCache.Create(new Dictionary<string, int[]> { ["scale"] = [1] }, Outputs, Capacity));

    [Fact]
    public void Create_ShouldReturnNull_WhenAnInputHasNoMatchingOutput() =>
        Assert.Null(ParakeetEncoderCache.Create(Inputs, new HashSet<string> { "outputs", "new_k00" }, Capacity));

    [Fact]
    public void Held_ShouldBeZero_BeforeTheFirstRun()
    {
        var cache = Create();
        Assert.Equal(0, cache.Held(0));
        Assert.Empty(Held(cache, 0));
    }

    [Fact]
    public void Advance_ShouldKeepTheFramesBeforeTheBoundary_OverManySteps()
    {
        var cache = Create();
        long boundary = 0, end = 12;
        // Steps of different sizes, also none; more than the slack of the buffers, so the rows move to the front of them several times.
        for (int step = 0; step < 200; step++)
        {
            int held = cache.Held(boundary);
            Assert.Equal((int)Math.Min(boundary, Capacity), held);
            long next = boundary + step % 6;
            cache.Advance(Run(end, boundary, boundary), boundary - held, boundary, next);
            boundary = next;
            end = boundary + 12;

            if (boundary == 0)
                continue;
            var rows = Held(cache, boundary);
            long first = Math.Max(0, boundary - Capacity);
            Assert.Equal(Frames(first, boundary), rows["cache_k00"].Rows);
            Assert.Equal(Frames(first, boundary), rows["top_cache_k20"].Rows);
            Assert.Equal(new long[] { 1, boundary - first, 2 }, rows["cache_k00"].Shape);
            // The convolution always gets four rows: zeros before the start of the stream.
            Assert.Equal(new long[] { 1, 4, 2 }, rows["cache_g00"].Shape);
            Assert.Equal(Enumerable.Range(0, 4).Select(i => (float)Math.Max(0, boundary - 4 + i)), rows["cache_g00"].Rows);
        }
    }

    [Fact]
    public void Held_ShouldBeZero_WhenTheBoundaryMovedWithoutARun()
    {
        var cache = Create();
        cache.Advance(Run(30, 0), windowStartFrame: 0, previousBoundaryFrame: 0, boundaryFrame: 18);
        Assert.Equal(18, cache.Held(18));
        Assert.Equal(0, cache.Held(25));   // a pause was skipped

        // The next window is encoded from its start: only its rows are kept, the old ones are gone.
        cache.Advance(Run(40, 22), windowStartFrame: 22, previousBoundaryFrame: 25, boundaryFrame: 28);
        Assert.Equal(Frames(22, 28), Held(cache, 28)["cache_k00"].Rows);
        Assert.Equal(new float[] { 24, 25, 26, 27 }, Held(cache, 28)["cache_g00"].Rows);
    }

    [Fact]
    public void Advance_ShouldPadTheConvolution_AfterAFreshStart()
    {
        var cache = Create();
        cache.Advance(Run(30, 0), 0, 0, 18);
        cache.Advance(Run(40, 22), windowStartFrame: 22, previousBoundaryFrame: 25, boundaryFrame: 24);
        Assert.Equal(new float[] { 0, 0, 22, 23 }, Held(cache, 24)["cache_g00"].Rows);
    }

    [Fact]
    public void Advance_ShouldEmptyTheBranchThatDidNotRun_AndStartItAgainWithTheRowsItComputes()
    {
        var cache = Create();
        cache.Advance(Run(20, 0, topFirst: 0), 0, 0, 8);
        Assert.Equal(["cache_g00", "cache_k00", "top_cache_k20"], Held(cache, 8).Keys.Order(StringComparer.Ordinal));

        cache.Advance(Run(24, 8, ruFirst: 5), 0, 8, 12);   // the other branch, from three frames before the boundary
        var rows = Held(cache, 12);
        Assert.False(rows.ContainsKey("top_cache_k20"));
        Assert.Equal(Frames(5, 12), rows["ru_cache_k0_00"].Rows);
        Assert.Equal(Frames(0, 12), rows["cache_k00"].Rows);

        cache.Advance(Run(28, 12, ruFirst: 12), 0, 12, 15);
        Assert.Equal(Frames(5, 15), Held(cache, 15)["ru_cache_k0_00"].Rows);
    }

    [Fact]
    public void Advance_ShouldDropABranch_WhoseRowsDoNotContinueTheHeldOnes()
    {
        var cache = Create();
        cache.Advance(Run(20, 0, ruFirst: 0), 0, 0, 8);
        cache.Advance(Run(24, 8, ruFirst: 9), 0, 8, 12);   // one frame short
        Assert.False(Held(cache, 12).ContainsKey("ru_cache_k0_00"));
        Assert.Equal(12, cache.Held(12));
    }

    [Fact]
    public void Clear_ShouldForgetEverything()
    {
        var cache = Create();
        cache.Advance(Run(20, 0, topFirst: 0), 0, 0, 8);
        cache.Clear();
        Assert.Equal(0, cache.Held(8));
        Assert.Empty(Held(cache, 8));
    }
}
