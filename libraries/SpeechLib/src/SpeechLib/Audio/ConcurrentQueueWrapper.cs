using System.Collections.Concurrent;

namespace SpeechLib.Audio;

/// <summary>
/// Thin wrapper around ConcurrentQueue that accepts float[] batches.
/// Avoids per-sample atomic operations (was ~16000/sec, now ~10/sec).
/// </summary>
/// <remarks>
/// The queue holds the audio the recognizer has not taken yet. It is bounded by audio length, not by a number of batches
/// (sources deliver 10 to 100 ms per batch, so a batch count is no measure of time). The bound is a guard against a
/// consumer that has died, not a working limit: a recognizer that falls behind for a while (the first run, a model
/// decision over two branches, a slow phone) catches up from the queue and nothing is lost. Only beyond the bound are the
/// oldest batches given up, and every lost sample is counted in <see cref="DroppedSamples"/> so the consumer can say so.
/// </remarks>
public sealed class ConcurrentQueueWrapper
{
    /// <summary>The default bound: ten minutes at 16 kHz (9.6 million samples, about 38 MB).</summary>
    public const long DefaultMaxQueuedSamples = 16_000L * 60 * 10;

    private readonly ConcurrentQueue<float[]> _queue = new();
    private readonly long _maxQueuedSamples;
    private int _count;
    private long _queuedSamples;
    private long _droppedBatches;
    private long _droppedSamples;

    /// <param name="maxQueuedSamples">
    /// Samples kept while the consumer catches up; beyond it the oldest batches are dropped. The newest batch is always kept.
    /// </param>
    public ConcurrentQueueWrapper(long maxQueuedSamples = DefaultMaxQueuedSamples)
    {
        if (maxQueuedSamples <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxQueuedSamples));

        _maxQueuedSamples = maxQueuedSamples;
    }

    /// <summary>Maximum number of samples retained while the consumer catches up.</summary>
    public long MaxQueuedSamples => _maxQueuedSamples;

    /// <summary>Current approximate number of queued batches.</summary>
    public int Count => Math.Max(0, Volatile.Read(ref _count));

    /// <summary>Current approximate number of queued samples: how far the consumer is behind the source.</summary>
    public long QueuedSamples => Math.Max(0, Interlocked.Read(ref _queuedSamples));

    /// <summary>Number of batches discarded because the queue was full.</summary>
    public long DroppedBatches => Interlocked.Read(ref _droppedBatches);

    /// <summary>Number of samples discarded because the queue was full (audio that was never recognized).</summary>
    public long DroppedSamples => Interlocked.Read(ref _droppedSamples);

    /// <summary>
    /// Enqueue a batch without blocking the capture callback. Beyond <see cref="MaxQueuedSamples"/> the oldest
    /// batches are discarded (and counted) to keep memory bounded; the batch just added is kept.
    /// </summary>
    public bool Enqueue(float[] batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Length == 0)
            return false;

        _queue.Enqueue(batch);
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _queuedSamples, batch.Length);

        while (Interlocked.Read(ref _queuedSamples) > _maxQueuedSamples && Volatile.Read(ref _count) > 1 &&
               TryDequeueCore(out var dropped))
        {
            Interlocked.Increment(ref _droppedBatches);
            Interlocked.Add(ref _droppedSamples, dropped.Length);
        }

        return true;
    }

    public bool TryDequeue(out float[] batch) => TryDequeueCore(out batch);

    public bool IsEmpty => _queue.IsEmpty;

    private bool TryDequeueCore(out float[] batch)
    {
        if (!_queue.TryDequeue(out batch!))
            return false;

        Interlocked.Decrement(ref _count);
        Interlocked.Add(ref _queuedSamples, -batch.Length);
        return true;
    }
}
