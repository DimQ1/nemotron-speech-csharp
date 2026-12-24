namespace VoiceType.Uno.Meetings;

/// <summary>
/// The sound of a call that may or may not be recorded, kept in memory only (design voicetype-uno-meetings §6.1): 16-bit
/// mono, bounded, the oldest audio given up first. It either goes to a recording (<see cref="Take"/>) or is overwritten with
/// zeros and dropped (<see cref="Erase"/>); nothing of it is ever written to disk from here. Thread safe.
/// </summary>
public sealed class MeetingPreRoll
{
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromMinutes(15);

    private readonly Lock _gate = new();
    private readonly Queue<short[]> _chunks = new();
    private readonly long _limit;
    private readonly int _sampleRate;
    private long _samples;
    private bool _closed;

    public MeetingPreRoll(int sampleRate, TimeSpan? limit = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        _sampleRate = sampleRate;
        _limit = (long)((limit ?? DefaultLimit).TotalSeconds * sampleRate);
    }

    public long Samples
    {
        get { lock (_gate) return _samples; }
    }

    public TimeSpan Duration => TimeSpan.FromSeconds(Samples / (double)_sampleRate);

    /// <summary>True once audio was given up because of the limit.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Appends a batch (ignored after <see cref="Erase"/> or <see cref="Take"/>).</summary>
    public void Add(float[] batch)
    {
        var chunk = new short[batch.Length];
        for (var i = 0; i < batch.Length; i++)
            chunk[i] = (short)Math.Clamp(MathF.Round(batch[i] * 32768f), short.MinValue, short.MaxValue);

        lock (_gate)
        {
            if (_closed || chunk.Length == 0)
                return;
            _chunks.Enqueue(chunk);
            _samples += chunk.Length;
            while (_samples > _limit && _chunks.Count > 1)
            {
                var old = _chunks.Dequeue();
                _samples -= old.Length;
                Array.Clear(old);
                Truncated = true;
            }
        }
    }

    /// <summary>Overwrites with zeros and drops what is older than the last <paramref name="keep"/> (whole batches).</summary>
    public void KeepLast(TimeSpan keep)
    {
        var limit = (long)(Math.Max(0, keep.TotalSeconds) * _sampleRate);
        lock (_gate)
        {
            while (_chunks.Count > 0 && _samples - _chunks.Peek().Length >= limit)
            {
                var old = _chunks.Dequeue();
                _samples -= old.Length;
                Array.Clear(old);
            }
        }
    }

    /// <summary>Overwrites the kept sound with zeros and drops it.</summary>
    public void Erase()
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var chunk in _chunks)
                Array.Clear(chunk);
            _chunks.Clear();
            _samples = 0;
        }
    }

    /// <summary>Hands the kept sound over, oldest first; the buffer is empty and closed afterwards.</summary>
    public IReadOnlyList<short[]> Take()
    {
        lock (_gate)
        {
            _closed = true;
            var chunks = _chunks.ToArray();
            _chunks.Clear();
            _samples = 0;
            return chunks;
        }
    }

    public static float[] ToFloat(short[] chunk)
    {
        var result = new float[chunk.Length];
        for (var i = 0; i < chunk.Length; i++)
            result[i] = chunk[i] / 32768f;
        return result;
    }
}
