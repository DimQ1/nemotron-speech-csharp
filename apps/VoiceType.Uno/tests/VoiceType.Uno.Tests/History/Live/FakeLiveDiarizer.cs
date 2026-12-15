using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Tests.History.Live;

internal static class LiveTestModel
{
    public static DiarizerModelRef Ref { get; } = new(
        Path.Combine(Path.GetTempPath(), "nemotron-3-diarization-onnx-int8"), "Nemotron 3 Diarization INT8", "Int8", 106_000_000);

    // Every caller waits for something that must happen, so a long limit costs nothing when the test passes; 5 s was too short on a
    // loaded CI runner (LagFallback_... missed its first label on windows-latest while the other test classes ran in parallel).
    public static bool WaitUntil(Func<bool> condition, int timeoutMs = 30000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            if (condition())
                return true;
            Thread.Sleep(5);
        }
        return condition();
    }
}

/// <summary>
/// A diarizer without a model: speakers follow a script of (start, end, channel) in seconds; the frontier trails the fed audio by
/// <see cref="LatencySeconds"/> (the preset's buffer); <see cref="FeedGate"/> makes it slow on demand.
/// </summary>
internal sealed class FakeLiveDiarizer((double Start, double End, int Channel)[] script, double latencySeconds = 1.0) : ILiveDiarizerSession
{
    private const int N = SpeakerActivityTimeline.Speakers;
    private long _samples;
    private long _frames;

    public double LatencySeconds { get; } = latencySeconds;
    public ManualResetEventSlim? FeedGate { get; set; }
    public bool ThrowOnFeed { get; set; }
    public int FlushCalls { get; private set; }
    public bool Disposed { get; private set; }

    public DiarizationModeInfo Mode { get; } = new() { Preset = "ncpp_v3_streaming", LatencySec = 1.12, SpkcacheLen = 264, FifoLen = 80, ChunkLen = 13, RightContext = 1, UpdatePeriod = 40 };
    public string ExecutionProvider => "Cpu";
    public DiarizationPreset Preset => DiarizationPreset.NcppV3Streaming;
    public StreamingGeometry Geometry => new(13, 1, 80, 40);
    public double BufferLatencySeconds => LatencySeconds;
    public double FrontierSeconds => Timeline.FrontierSeconds;
    public SpeakerActivityTimeline Timeline { get; } = new();

    public DiarizationUpdate Feed(ReadOnlySpan<float> samples16k, CancellationToken ct = default)
    {
        FeedGate?.Wait(ct);
        ct.ThrowIfCancellationRequested();
        if (ThrowOnFeed)
            throw new InvalidOperationException("feed failed");
        _samples += samples16k.Length;
        return Advance(Math.Max(0, _samples / 16000.0 - LatencySeconds));
    }

    public DiarizationUpdate Flush(CancellationToken ct = default)
    {
        FlushCalls++;
        return Advance(_samples / 16000.0);
    }

    private DiarizationUpdate Advance(double toSeconds)
    {
        var target = (long)(toSeconds * 100);
        var rows = new List<float>();
        var first = _frames;
        for (; _frames < target; _frames++)
        {
            var t = _frames / 100.0;
            var row = new float[N];
            foreach (var (s, e, c) in script)
                if (t >= s && t < e)
                    row[c] = 0.9f;
            rows.AddRange(row);
        }
        Timeline.Append(rows.ToArray());
        return new DiarizationUpdate(first, rows.ToArray(), [], Timeline.FrontierSeconds);
    }

    public IReadOnlyList<SpeakerTurn> GetTurns() =>
        script.Where(s => s.Start < Timeline.FrontierSeconds).Select(s => new SpeakerTurn(s.Start, Math.Min(s.End, Timeline.FrontierSeconds), s.Channel)).ToList();

    public IReadOnlyList<SpeakerTurn> GetOpenTurns() => [];

    public void Dispose() => Disposed = true;
}

internal sealed class FakeLiveFactory(Func<FakeLiveDiarizer> make) : ILiveDiarizerFactory
{
    public List<FakeLiveDiarizer> Created { get; } = [];
    public ManualResetEventSlim? LoadGate { get; set; }
    public Exception? Throw { get; set; }
    public LiveDiarizerOptions? LastOptions { get; private set; }

    public ILiveDiarizerSession CreateLive(DiarizerModelRef model, LiveDiarizerOptions options)
    {
        LastOptions = options;
        LoadGate?.Wait();
        if (Throw is not null)
            throw Throw;
        var d = make();
        lock (Created)
            Created.Add(d);
        return d;
    }

    public FakeLiveDiarizer Only
    {
        get
        {
            lock (Created)
                return Created.Single();
        }
    }
}
