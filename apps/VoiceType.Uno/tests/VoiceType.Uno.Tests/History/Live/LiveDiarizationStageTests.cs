using Xunit;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Tests.History.Live;

public class LiveDiarizationStageTests
{
    private static readonly (double, double, int)[] Script = [(0, 4, 0), (4, 8, 1)];

    private static (LiveDiarizationStage Stage, FakeLiveFactory Factory) Create(
        Func<FakeLiveDiarizer>? make = null, LiveDiarizationOptions? options = null)
    {
        var factory = new FakeLiveFactory(make ?? (() => new FakeLiveDiarizer(Script)));
        // A burst of unpaced test audio must not look like lag: only the lag tests set the real limit.
        return (new LiveDiarizationStage(LiveTestModel.Ref, factory, options ?? new LiveDiarizationOptions { MaxLagSeconds = 1000 }), factory);
    }

    private static void Feed(LiveDiarizationStage stage, double seconds, double batchSeconds = 0.1)
    {
        for (var fed = 0.0; fed < seconds - 1e-9; fed += batchSeconds)
            Assert.True(stage.TryEnqueue(new float[(int)(batchSeconds * 16000)]));
    }

    [Fact]
    public void Start_ShouldLoadTheModelBeforeRunning()
    {
        var (stage, factory) = Create();
        factory.LoadGate = new ManualResetEventSlim(false);
        using var _ = stage;
        var states = new List<LiveStageState>();
        stage.StateChanged += states.Add;

        Assert.Equal(LiveStageState.Idle, stage.State);
        stage.Start();
        Assert.Equal(LiveStageState.Loading, stage.State);
        Assert.Empty(factory.Created);

        factory.LoadGate.Set();
        Assert.True(LiveTestModel.WaitUntil(() => stage.State == LiveStageState.Running));
        Assert.Equal([LiveStageState.Loading, LiveStageState.Running], states);
    }

    [Fact]
    public void Start_ShouldPassThePresetThreadsAndNoSpinningToTheFactory()
    {
        var (stage, factory) = Create(options: new LiveDiarizationOptions { MaxLagSeconds = 1000, Diarizer = new LiveDiarizerOptions { Preset = "low_latency", Threads = 2, DisableThreadSpinning = true } });
        using var _ = stage;
        stage.Start();
        Assert.True(LiveTestModel.WaitUntil(() => stage.State == LiveStageState.Running));

        Assert.Equal("low_latency", factory.LastOptions!.Preset);
        Assert.Equal(2, factory.LastOptions.Threads);
        Assert.True(factory.LastOptions.DisableThreadSpinning);
    }

    [Fact]
    public void Defaults_ShouldDisableSpinningAndUseTheMeasuredPreset()
    {
        var o = new LiveDiarizerOptions();
        Assert.True(o.DisableThreadSpinning);
        Assert.Equal(LiveDiarizationDefaults.Preset, o.Preset);
        Assert.Equal(3.0, LiveDiarizationDefaults.MaxLagSeconds);
    }

    [Fact]
    public void TryEnqueue_ShouldCopyTheBatch()
    {
        var (stage, factory) = Create();
        using var _ = stage;
        stage.Start();
        var batch = new float[1600];
        Assert.True(stage.TryEnqueue(batch));
        Array.Fill(batch, 1f); // the caller reuses its array
        Feed(stage, 1.0);
        var result = stage.CompleteAsync().Result;

        Assert.Equal(1.1, result.DurationSeconds, 3);
        Assert.True(factory.Only.Disposed);
    }

    [Fact]
    public async Task CompleteAsync_ShouldDrainFlushAndUnloadTheModel()
    {
        var (stage, factory) = Create();
        using var _ = stage;
        stage.Start();
        Feed(stage, 9.0);

        var result = await stage.CompleteAsync();

        Assert.Equal(LiveStageState.Completed, result.State);
        Assert.True(result.IsComplete);
        Assert.Equal(9.0, result.DurationSeconds, 3);
        Assert.Equal(1, factory.Only.FlushCalls);
        Assert.True(factory.Only.Disposed);
        Assert.Equal(9.0, result.Timeline.FrontierSeconds, 2); // flushed: everything is final
        Assert.Contains(result.Turns, t => t.Speaker == 0);
        Assert.Contains(result.Turns, t => t.Speaker == 1);
        Assert.Equal("ncpp_v3_streaming", result.Mode!.Preset);
        Assert.Equal("Cpu", result.ExecutionProvider);
        Assert.Null(result.FellBehindAtSeconds);
        Assert.False(stage.TryEnqueue(new float[100])); // after Complete nothing is taken
        Assert.Equal(LiveStageState.Completed, stage.State);
    }

    [Fact]
    public async Task Frontier_ShouldTrailTheAudioByTheBufferLatency()
    {
        var (stage, _) = Create(() => new FakeLiveDiarizer(Script, latencySeconds: 1.5));
        using var _ = stage;
        stage.Start();
        Feed(stage, 5.0);

        Assert.True(LiveTestModel.WaitUntil(() => stage.FrontierSeconds >= 3.4));
        Assert.True(stage.FrontierSeconds <= 3.5 + 1e-6);
        await stage.CompleteAsync();
    }

    [Fact]
    public async Task LagFallback_ShouldPauseTheStageAndUnloadTheModel_WhenTheQueueGetsLongerThanThreeSeconds()
    {
        var gate = new ManualResetEventSlim(false);
        var (stage, factory) = Create(() => new FakeLiveDiarizer(Script) { FeedGate = gate }, new LiveDiarizationOptions());
        using var _ = stage;
        var states = new List<LiveStageState>();
        stage.StateChanged += states.Add;
        stage.Start();
        Assert.True(LiveTestModel.WaitUntil(() => stage.State == LiveStageState.Running));

        var refusedAt = -1;
        for (var i = 0; i < 60 && refusedAt < 0; i++)
            if (!stage.TryEnqueue(new float[1600]))
                refusedAt = i;

        Assert.True(refusedAt is >= 30 and <= 32, $"refused at batch {refusedAt}");
        Assert.Equal(LiveStageState.Paused, stage.State);
        Assert.False(stage.TryEnqueue(new float[1600]));

        gate.Set();
        var result = await stage.CompleteAsync();

        Assert.Equal(LiveStageState.Paused, result.State);
        Assert.False(result.IsComplete);
        Assert.InRange(result.FellBehindAtSeconds!.Value, 3.0, 3.3);
        Assert.InRange(result.MaxLagSeconds, 3.0, 3.3);
        Assert.True(factory.Only.Disposed);
        Assert.Equal(0, factory.Only.FlushCalls);
        Assert.Equal([LiveStageState.Loading, LiveStageState.Running, LiveStageState.Paused], states);
    }

    [Fact]
    public async Task LagFallback_ShouldNotTriggerAtRealTimePace()
    {
        var (stage, _) = Create(options: new LiveDiarizationOptions());
        using var _ = stage;
        stage.Start();
        for (var i = 0; i < 100; i++)
        {
            Assert.True(stage.TryEnqueue(new float[1600]));
            Thread.Sleep(1);
        }
        var result = await stage.CompleteAsync();
        Assert.Equal(LiveStageState.Completed, result.State);
        Assert.True(result.MaxLagSeconds < 3.0);
    }

    [Fact]
    public async Task Loading_ShouldTolerateALongerQueueThanRunning()
    {
        var (stage, factory) = Create(options: new LiveDiarizationOptions());
        factory.LoadGate = new ManualResetEventSlim(false);
        using var _ = stage;
        stage.Start();

        Feed(stage, 10.0); // 10 s waits during the load: above 3 s, below the 20 s grace
        Assert.Equal(LiveStageState.Loading, stage.State);

        factory.LoadGate.Set();
        var result = await stage.CompleteAsync();
        Assert.Equal(LiveStageState.Completed, result.State);
        Assert.Equal(10.0, result.DurationSeconds, 3);
    }

    [Fact]
    public async Task Loading_ShouldPauseWhenTheModelTakesLongerThanTheGrace()
    {
        var (stage, factory) = Create(options: new LiveDiarizationOptions { LoadGraceSeconds = 2.0 });
        factory.LoadGate = new ManualResetEventSlim(false);
        using var _ = stage;
        stage.Start();

        var accepted = true;
        for (var i = 0; i < 40 && accepted; i++)
            accepted = stage.TryEnqueue(new float[1600]);

        Assert.False(accepted);
        Assert.Equal(LiveStageState.Paused, stage.State);
        factory.LoadGate.Set();
        var result = await stage.CompleteAsync();
        Assert.Equal(LiveStageState.Paused, result.State);
        Assert.True(factory.Only.Disposed); // the model that finished loading late is unloaded again
    }

    [Fact]
    public async Task Failure_ShouldEndTheStageWithoutThrowingIntoTheCaller_WhenTheModelCannotBeLoaded()
    {
        var (stage, factory) = Create();
        factory.Throw = new InvalidOperationException("no memory");
        using var _ = stage;
        stage.Start();
        Assert.True(LiveTestModel.WaitUntil(() => stage.State == LiveStageState.Failed));

        Assert.False(stage.TryEnqueue(new float[1600]));
        var result = await stage.CompleteAsync();
        Assert.Equal(LiveStageState.Failed, result.State);
        Assert.Equal("no memory", result.Error);
        Assert.Equal("no memory", stage.Error);
    }

    [Fact]
    public async Task Failure_ShouldEndTheStage_WhenTheDiarizerThrows()
    {
        var (stage, factory) = Create(() => new FakeLiveDiarizer(Script) { ThrowOnFeed = true });
        using var _ = stage;
        stage.Start();
        stage.TryEnqueue(new float[1600]);
        Assert.True(LiveTestModel.WaitUntil(() => stage.State == LiveStageState.Failed));

        var result = await stage.CompleteAsync();
        Assert.Equal(LiveStageState.Failed, result.State);
        Assert.Equal("feed failed", result.Error);
        Assert.True(factory.Only.Disposed);
    }

    [Fact]
    public async Task CompleteAsync_ShouldReportAFailureForAStageThatNeverStarted()
    {
        var (stage, _) = Create();
        var result = await stage.CompleteAsync();
        Assert.Equal(LiveStageState.Failed, result.State);
    }

    [Fact]
    public void Start_ShouldRefuseASecondStart()
    {
        var (stage, _) = Create();
        using var _ = stage;
        stage.Start();
        Assert.Throws<InvalidOperationException>(stage.Start);
    }

    [Fact]
    public void Dispose_ShouldUnloadTheModelWithoutAResult()
    {
        var (stage, factory) = Create();
        stage.Start();
        Feed(stage, 1.0);
        Assert.True(LiveTestModel.WaitUntil(() => stage.State == LiveStageState.Running));

        stage.Dispose();

        Assert.True(factory.Only.Disposed);
        Assert.False(stage.TryEnqueue(new float[100]));
    }

    [Fact]
    public async Task Advanced_ShouldFireAsTheFrontierMoves()
    {
        var (stage, _) = Create();
        using var _ = stage;
        var count = 0;
        stage.Advanced += () => Interlocked.Increment(ref count);
        stage.Start();
        Feed(stage, 3.0);
        await stage.CompleteAsync();
        Assert.True(count >= 10);
    }
}
