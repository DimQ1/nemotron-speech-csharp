using SpeechLib.Audio;
using Xunit;

namespace SpeechLib.Tests;

public sealed class Unit_ConcurrentQueueWrapperTests
{
    [Fact]
    public void Enqueue_PreservesFifoOrder()
    {
        var queue = new ConcurrentQueueWrapper(maxQueuedSamples: 4);
        queue.Enqueue([1f]);
        queue.Enqueue([2f]);

        Assert.True(queue.TryDequeue(out var first));
        Assert.True(queue.TryDequeue(out var second));
        Assert.False(queue.TryDequeue(out _));
        Assert.Equal(1f, first[0]);
        Assert.Equal(2f, second[0]);
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void Enqueue_WhenFullDropsOldestAndCounts()
    {
        var queue = new ConcurrentQueueWrapper(maxQueuedSamples: 4);
        queue.Enqueue([1f, 1f]);
        queue.Enqueue([2f, 2f]);
        queue.Enqueue([3f, 3f]);

        Assert.Equal(1, queue.DroppedBatches);
        Assert.Equal(2, queue.DroppedSamples);
        Assert.Equal(2, queue.Count);
        Assert.Equal(4, queue.QueuedSamples);
        Assert.True(queue.TryDequeue(out var oldest));
        Assert.Equal(2f, oldest[0]);
        Assert.Equal(2, queue.QueuedSamples);
    }

    [Fact]
    public void Enqueue_ShouldBoundByAudioLengthNotByBatchCount()
    {
        // Many small batches (10 ms each at 16 kHz) far beyond the old 64-batch limit: nothing is lost under the bound.
        var queue = new ConcurrentQueueWrapper();
        for (var i = 0; i < 6000; i++)
            queue.Enqueue(new float[160]);

        Assert.Equal(0, queue.DroppedSamples);
        Assert.Equal(6000, queue.Count);
        Assert.Equal(960_000, queue.QueuedSamples);                          // a minute of backlog, all kept
        Assert.Equal(16_000L * 600, queue.MaxQueuedSamples);
    }

    [Fact]
    public void Enqueue_ShouldKeepTheNewestBatchEvenWhenItAloneExceedsTheBound()
    {
        var queue = new ConcurrentQueueWrapper(maxQueuedSamples: 2);
        queue.Enqueue([1f]);
        queue.Enqueue([5f, 5f, 5f]);

        Assert.Equal(1, queue.DroppedSamples);
        Assert.True(queue.TryDequeue(out var kept));
        Assert.Equal(5f, kept[0]);
        Assert.True(queue.IsEmpty);
        Assert.Equal(0, queue.QueuedSamples);
    }

    [Fact]
    public void Enqueue_IgnoresEmptyBatches()
    {
        var queue = new ConcurrentQueueWrapper();

        Assert.False(queue.Enqueue(Array.Empty<float>()));
        Assert.True(queue.IsEmpty);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void Constructor_RejectsNonPositiveCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrentQueueWrapper(0));
    }
}
