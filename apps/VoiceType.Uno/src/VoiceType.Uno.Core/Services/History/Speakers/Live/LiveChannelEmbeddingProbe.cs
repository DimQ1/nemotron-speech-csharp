using System.Diagnostics;
using SpeechLib.Diarization;

namespace VoiceType.Uno.History;

/// <summary>What the probe measured.</summary>
/// <param name="Embeddings">Vectors computed.</param>
/// <param name="BusySeconds">Time spent inside the embedder.</param>
/// <param name="Skipped">Ticks dropped because the previous one was still running.</param>
public sealed record LiveEmbeddingProbeStats(int Embeddings, double BusySeconds, int Skipped, IReadOnlyDictionary<int, double> LastSeconds);

/// <summary>
/// INTERNAL measurement of phase 3 (live names), never on for users: once per second of diarization frontier, for each channel that
/// spoke alone for at least a second, embeds up to <see cref="WindowSeconds"/> of that channel's exclusive speech (audio kept in
/// memory only, a ring of <see cref="RingSeconds"/>) on a worker task. Nothing is matched to anybody and nothing is stored.
/// </summary>
public sealed class LiveChannelEmbeddingProbe : IDisposable
{
    public const double WindowSeconds = 3;
    public const double MinSpeechSeconds = 1;

    /// <summary>
    /// New exclusive speech a channel needs since its last embedding before it is embedded again. Without it the speech of a turn
    /// that ended stayed inside the look-back ring and was embedded again every second for up to 15 s (and entered the voice namer as
    /// a duplicate window): the embedder ran in the silence after every turn.
    /// </summary>
    public const double MinFreshSeconds = 0.3;
    public const double RingSeconds = 16;
    public const double IntervalSeconds = 1;
    private const int N = SpeakerActivityTimeline.Speakers;
    private const float Active = 0.5f;

    private readonly IChannelEmbedder _embedder;
    private readonly int _rate;
    private readonly float[] _ring;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, double> _lastSeconds = [];
    private readonly long[] _collectedUpTo = new long[SpeakerActivityTimeline.Speakers];
    private long _written;
    private double _lastTick;
    private int _running;
    private int _embeddings;
    private int _skipped;
    private long _busyTicks;
    private bool _disposed;

    public LiveChannelEmbeddingProbe(IChannelEmbedder embedder, int sampleRate = DiarizationConfig.SampleRate)
    {
        _embedder = embedder;
        _rate = sampleRate;
        _ring = new float[(int)(RingSeconds * sampleRate)];
    }

    public LiveEmbeddingProbeStats Stats
    {
        get
        {
            lock (_gate)
                return new LiveEmbeddingProbeStats(
                    _embeddings, new TimeSpan(Interlocked.Read(ref _busyTicks)).TotalSeconds, _skipped, new Dictionary<int, double>(_lastSeconds));
        }
    }

    /// <summary>
    /// Asked before a round: the new exclusive speech (seconds) a channel needs before it is embedded again; null = <see cref="MinFreshSeconds"/>. The voice namer
    /// sets it (<c>LiveVoiceNamer.FreshSecondsNeeded</c>): a channel whose name is settled is only checked from time to time, which is most of the cost.
    /// </summary>
    public Func<int, double>? FreshSecondsNeeded { get; init; }

    /// <summary>A round of embedding is running on its worker task.</summary>
    internal bool IsBusy => Volatile.Read(ref _running) != 0;

    /// <summary>
    /// A channel's window was embedded (worker task): the channel, the vector, and the seconds of NEW exclusive speech of that channel
    /// since the previous round. The voice namer (phase 3) listens; nothing else does.
    /// </summary>
    public event Action<int, SpeakerEmbedding, double>? Embedded;

    /// <summary>Remembers the last <see cref="RingSeconds"/> of audio (decode thread).</summary>
    public void OnAudio(ReadOnlySpan<float> batch)
    {
        lock (_gate)
        {
            foreach (var v in batch)
                _ring[(int)(_written++ % _ring.Length)] = v;
        }
    }

    /// <summary>The frontier moved (stage thread): starts an embedding round when a second has passed and none is running.</summary>
    public void OnFrontier(SpeakerActivityTimeline timeline)
    {
        var frontier = timeline.FrontierSeconds;
        if (_disposed || frontier - _lastTick < IntervalSeconds)
            return;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            lock (_gate)
                _skipped++; // the next frontier move tries again
            return;
        }
        _lastTick = frontier;

        // Snapshot what the round needs now; the embedding itself runs off the stage thread.
        var jobs = CollectJobs(timeline);
        _ = Task.Run(() =>
        {
            try
            {
                foreach (var (channel, audio, fresh) in jobs)
                {
                    var sw = Stopwatch.StartNew();
                    var e = _embedder.Embed(audio);
                    Interlocked.Add(ref _busyTicks, sw.Elapsed.Ticks);
                    if (e is null)
                        continue;
                    lock (_gate)
                    {
                        _embeddings++;
                        _lastSeconds[channel] = e.Seconds;
                    }
                    Embedded?.Invoke(channel, e, fresh);
                }
            }
            catch (Exception)
            {
                // a probe failure never matters
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        });
    }

    private List<(int Channel, float[] Audio, double Fresh)> CollectJobs(SpeakerActivityTimeline timeline)
    {
        const double lookbackSeconds = RingSeconds - 1;
        long frames = timeline.FrameCount;
        long from = Math.Max(timeline.FirstFrame, frames - (long)(lookbackSeconds / SpeakerActivityTimeline.FrameSeconds));
        var rows = timeline.CopyRange(from, frames);
        var jobs = new List<(int, float[], double)>();
        int frameSamples = (int)(_rate * SpeakerActivityTimeline.FrameSeconds);
        for (int k = 0; k < N; k++)
        {
            // Latest-first walk over the exclusive frames of channel k until the window is full.
            int need = (int)(WindowSeconds / SpeakerActivityTimeline.FrameSeconds);
            var picked = new List<long>();
            for (long f = frames - 1; f >= from && picked.Count < need; f--)
            {
                int o = (int)((f - from) * N);
                if (rows[o + k] < Active)
                    continue;
                bool alone = true;
                for (int j = 0; j < N; j++)
                    if (j != k && rows[o + j] >= Active) { alone = false; break; }
                if (alone)
                    picked.Add(f);
            }
            // New exclusive speech of this channel since the last round (the probe length of the voice namer counts distinct speech).
            var fresh = 0.0;
            for (long f = Math.Max(from, _collectedUpTo[k]); f < frames; f++)
            {
                int o = (int)((f - from) * N);
                if (rows[o + k] < Active)
                    continue;
                var aloneNow = true;
                for (int j = 0; j < N; j++)
                    if (j != k && rows[o + j] >= Active) { aloneNow = false; break; }
                if (aloneNow)
                    fresh += SpeakerActivityTimeline.FrameSeconds;
            }
            if (picked.Count * SpeakerActivityTimeline.FrameSeconds < MinSpeechSeconds || fresh < Math.Max(MinFreshSeconds, FreshSecondsNeeded?.Invoke(k) ?? 0))
                continue; // too little speech, or nothing new since the last round (the fresh seconds keep adding up meanwhile)

            picked.Reverse();
            var audio = new float[picked.Count * frameSamples];
            lock (_gate)
            {
                for (int i = 0; i < picked.Count; i++)
                {
                    long start = picked[i] * frameSamples;
                    for (int s = 0; s < frameSamples; s++)
                    {
                        long absolute = start + s;
                        audio[i * frameSamples + s] = absolute >= _written - _ring.Length && absolute < _written
                            ? _ring[(int)(absolute % _ring.Length)]
                            : 0f;
                    }
                }
            }
            _collectedUpTo[k] = frames;
            jobs.Add((k, audio, fresh));
        }
        return jobs;
    }

    public void Dispose()
    {
        _disposed = true;
        _embedder.Dispose(); // a round still running fails inside its own try/catch
    }
}
