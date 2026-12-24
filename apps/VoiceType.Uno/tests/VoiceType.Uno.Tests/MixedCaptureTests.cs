using SpeechLib;
using SpeechLib.Audio;
using VoiceType.Uno.Services.Audio;
using Xunit;

namespace VoiceType.Uno.Tests;

public class MixedCaptureTests
{
    private const int Block = 1024;

    [Fact]
    public void Run_ShouldPutBlocksOfTheSameMomentOnTopOfEachOther_WhenOneDeviceIsAlwaysLater()
    {
        const int Blocks = 6;
        var samples = Capture(
            Device(0.25f, Blocks, firstDelay: 0),
            Device(0.5f, Blocks, firstDelay: 45),
            until: Blocks * Block);

        Assert.Equal(Blocks * Block, samples.Count);
        Assert.All(samples, s => Assert.Equal(0.75f, s));
    }

    [Fact]
    public void Run_ShouldNotWaitForADeviceThatDeliversNothing()
    {
        var samples = Capture(Device(0.25f, 4, firstDelay: 0), Device(0.5f, 0, firstDelay: 0), until: 4 * Block);

        Assert.Equal(4 * Block, samples.Count);
        Assert.All(samples, s => Assert.Equal(0.25f, s));
    }

    [Fact]
    public void Run_ShouldFail_WhenADeviceFails()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            Capture(Device(0.25f, 100, 0), _ => throw new InvalidOperationException("gone"), until: int.MaxValue));
        Assert.Equal("gone", error.InnerException?.Message);
    }

    [Fact]
    public void Run_ShouldLeaveADeviceThatSleepsToItsReader()
    {
        // The call is over, the sound card sleeps and the read does not come back: freeing the stream now would end the process.
        var state = new CaptureState();
        var closed = new List<string>();
        int reading = 0;
        using var wakesUp = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        var awake = new CaptureReader("awake", () => { Thread.Sleep(10); return new float[160]; }, () => { lock (closed) closed.Add("awake"); });
        var asleep = new CaptureReader("asleep", () => { Interlocked.Increment(ref reading); wakesUp.Wait(); Interlocked.Decrement(ref reading); return new float[160]; }, () =>
        {
            lock (closed) closed.Add(Volatile.Read(ref reading) == 0 ? "asleep" : "asleep, under a read");
            released.Set();
        });
        using var signal = new ManualResetEventSlim();
        var run = Task.Run(() => MixedCapture.Run([awake, asleep], 16000, new ConcurrentQueueWrapper(), signal, state));
        // A reader that has not begun to read when capture stops closes its device at once, and rightly so.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reading) == 1, TimeSpan.FromSeconds(10)));
        state.Stop();

        Assert.True(run.Wait(TimeSpan.FromSeconds(10)));
        lock (closed) Assert.Equal(["awake"], closed);

        wakesUp.Set();
        Assert.True(released.Wait(TimeSpan.FromSeconds(10)));
        lock (closed) Assert.Equal(["awake", "asleep"], closed);
    }

    /// <summary>A block every 60 ms, then nothing until capture stops.</summary>
    private static Func<CaptureState, float[]> Device(float value, int blocks, int firstDelay)
    {
        var read = 0;
        return state =>
        {
            if (read == blocks)
            {
                while (state.IsRunning)
                    Thread.Sleep(5);
                return [];
            }
            Thread.Sleep(read++ == 0 ? firstDelay : 60);
            var block = new float[Block];
            Array.Fill(block, value);
            return block;
        };
    }

    private static List<float> Capture(Func<CaptureState, float[]> first, Func<CaptureState, float[]> second, int until)
    {
        var state = new CaptureState();
        var buffer = new ConcurrentQueueWrapper();
        using var signal = new ManualResetEventSlim();
        var samples = new List<float>();
        var run = Task.Run(() => MixedCapture.Run(
            [new("a", () => first(state), () => { }), new("b", () => second(state), () => { })], 16000, buffer, signal, state));
        var end = DateTime.UtcNow.AddSeconds(5);
        while (samples.Count < until && !run.IsCompleted && DateTime.UtcNow < end)
        {
            Thread.Sleep(10);
            while (buffer.TryDequeue(out var block))
                samples.AddRange(block);
        }
        state.Stop();
        run.GetAwaiter().GetResult();
        while (buffer.TryDequeue(out var block))
            samples.AddRange(block);
        return samples;
    }
}
