using SpeechLib.Nemotron;
using Xunit;

namespace SpeechLib.Nemotron.Tests;

/// <summary>The WebGPU scheduler (runs of all WebGPU sessions go through it one at a time, the ASR encoder first), the shared gate modes and the counted crash marker. No GPU.</summary>
public sealed class Unit_WebGpuSchedulerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sched-marker-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(null, "Serialized")]
    [InlineData("", "Serialized")]
    [InlineData("nonsense", "Serialized")]
    [InlineData("exclusive", "Exclusive")]
    [InlineData("EXCLUSIVE", "Exclusive")]
    [InlineData("serial", "Serialized")]
    [InlineData("Serialized", "Serialized")]
    [InlineData("free", "Unsynchronized")]
    public void ParseSharing_ShouldKnowTheThreeModes(string? value, string expected) =>
        Assert.Equal(expected, WebGpuScheduler.ParseSharing(value).ToString());

    [Fact]
    public void Run_ShouldNeverOverlapTwoWebGpuCalls_WhenSerialized()
    {
        var scheduler = new WebGpuScheduler(WebGpuSharing.Serialized);
        int inside = 0, maxInside = 0;
        var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
        {
            for (int k = 0; k < 50; k++)
            {
                scheduler.Run(i % 2 == 0 ? WebGpuPriority.Primary : WebGpuPriority.Secondary, true, () =>
                {
                    int now = Interlocked.Increment(ref inside);
                    InterlockedMax(ref maxInside, now);
                    Thread.SpinWait(200);
                    Interlocked.Decrement(ref inside);
                });
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        Assert.Equal(1, maxInside);
        Assert.Equal(400, scheduler.Stats.Calls);
    }

    [Fact]
    public void Run_ShouldNotLockCpuCalls_OrTheOtherModes()
    {
        var serial = new WebGpuScheduler(WebGpuSharing.Serialized);
        int result = serial.Run(WebGpuPriority.Secondary, onWebGpu: false, () => 42);
        Assert.Equal(42, result);
        Assert.Equal(0, serial.Stats.Calls);

        foreach (var mode in new[] { WebGpuSharing.Exclusive, WebGpuSharing.Unsynchronized })
        {
            var s = new WebGpuScheduler(mode);
            Assert.Equal(7, s.Run(WebGpuPriority.Primary, true, () => 7));
            Assert.Equal(0, s.Stats.Calls);
        }
    }

    [Fact]
    public void Run_ShouldLetAWaitingPrimaryGoBeforeEveryWaitingSecondary()
    {
        var scheduler = new WebGpuScheduler(WebGpuSharing.Serialized);
        var order = new List<string>();
        using var holding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = new Thread(() => scheduler.Run(WebGpuPriority.Secondary, true, () => { holding.Set(); release.Wait(); }));
        first.Start();
        holding.Wait();

        // Three secondary calls queue up, then one primary: the primary must run first.
        var waiters = new List<Thread>();
        for (int i = 0; i < 3; i++)
        {
            int n = i;
            var t = new Thread(() => scheduler.Run(WebGpuPriority.Secondary, true, () => { lock (order) order.Add("secondary" + n); }));
            t.Start();
            waiters.Add(t);
        }
        Thread.Sleep(100);
        var primary = new Thread(() => scheduler.Run(WebGpuPriority.Primary, true, () => { lock (order) order.Add("primary"); }));
        primary.Start();
        Thread.Sleep(100);
        release.Set();
        first.Join();
        primary.Join();
        waiters.ForEach(t => t.Join());

        Assert.Equal("primary", order[0]);
        Assert.Equal(4, order.Count);
    }

    [Fact]
    public void Run_ShouldReleaseTheLock_WhenTheWorkThrows()
    {
        var scheduler = new WebGpuScheduler(WebGpuSharing.Serialized);
        Assert.Throws<InvalidOperationException>(() => scheduler.Run<int>(WebGpuPriority.Primary, true, () => throw new InvalidOperationException()));
        Assert.Equal(5, scheduler.Run(WebGpuPriority.Secondary, true, () => 5));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
            if (value <= seen) return;
        } while (Interlocked.CompareExchange(ref target, value, seen) != seen);
    }

    // ── the gate in the shared modes ────────────────────────────────────────────────────────────

    [Fact]
    public void Gate_Serialized_ShouldLetAnAsrEncoderAndSecondaryUsersCoexist_ButOnlyOneEncoder()
    {
        var gate = new WebGpuProcessGate(WebGpuSharing.Serialized);
        gate.DeclarePrimaryInterest();

        var asr = gate.TryAcquire(out _);
        var diarizer = gate.TryAcquireSecondary(out var r1);
        var embedder = gate.TryAcquireSecondary(out var r2);
        var secondAsr = gate.TryAcquire(out var r3);

        Assert.NotNull(asr);
        Assert.NotNull(diarizer);
        Assert.NotNull(embedder);
        Assert.Null(r1);
        Assert.Null(r2);
        Assert.Null(secondAsr);
        Assert.Contains("already uses WebGPU", r3);
        asr!.Dispose();
        Assert.NotNull(gate.TryAcquire(out _));
        GC.KeepAlive(diarizer);
        GC.KeepAlive(embedder);
    }

    [Fact]
    public void Gate_Serialized_ShouldStillCloseForEveryoneAfterAFailure()
    {
        var gate = new WebGpuProcessGate(WebGpuSharing.Serialized);
        gate.ReportFailure("EP_FAIL");
        Assert.Null(gate.TryAcquire(out var a));
        Assert.Null(gate.TryAcquireSecondary(out var b));
        Assert.Contains("EP_FAIL", a);
        Assert.Contains("EP_FAIL", b);
    }

    [Fact]
    public void Gate_Exclusive_ShouldGiveTheReasonOfWhoHoldsIt()
    {
        var gate = new WebGpuProcessGate();
        var diarizer = gate.TryAcquireSecondary(out _);
        Assert.Null(gate.TryAcquireSecondary(out var secondSecondary));
        Assert.Contains("one at a time", secondSecondary);
        Assert.Null(gate.TryAcquire(out var asr));
        Assert.Contains("speaker model", asr);
        diarizer!.Dispose();

        var encoder = gate.TryAcquire(out _);
        Assert.Null(gate.TryAcquireSecondary(out var refusal));
        Assert.Contains("keeps priority", refusal);
        GC.KeepAlive(encoder);
    }

    // ── the crash marker with several users ─────────────────────────────────────────────────────

    [Fact]
    public void Marker_ShouldStayUntilTheLastUserDisarms()
    {
        var marker = new WebGpuCrashMarker(_folder);
        marker.Arm();   // the ASR encoder
        marker.Arm();   // the diarizer
        marker.Disarm();
        Assert.Single(Directory.GetFiles(_folder, "active-*.marker"));
        marker.Disarm();
        Assert.Empty(Directory.GetFiles(_folder, "active-*.marker"));
        marker.Disarm();   // one too many: nothing happens
    }
}
