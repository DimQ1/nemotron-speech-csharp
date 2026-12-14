using Microsoft.ML.OnnxRuntime;

namespace SpeechLib.Diarization.Tests;

/// <summary>The real ONNX engine on a tiny hand-made graph (no model files), batching, and the guarded WebGPU path with a fake GPU.</summary>
public sealed class Unit_SpeakerEmbedderEngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "spk-engine-" + Guid.NewGuid().ToString("N"));
    private readonly string _model;

    public Unit_SpeakerEmbedderEngineTests()
    {
        Directory.CreateDirectory(_dir);
        _model = Path.Combine(_dir, "model.onnx");
        File.WriteAllBytes(_model, TinyOnnx.MaxOverTime());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private SpeakerEmbedder Embedder(string? provider = null, ISpeakerGpu? gpu = null, bool quiet = false)
    {
        var d = new SpeakerEmbeddingModelDescriptor(_dir, _model, "tiny", 80, SpeakerFeatureKind.ThreeDSpeaker, 1);
        return new SpeakerEmbedder(d, new OnnxSpeakerEmbeddingEngine(_model, 1, SpeakerFeatureKind.ThreeDSpeaker, provider, gpu, quiet));
    }

    private static float[] Noise(int samples, int seed)
    {
        var r = new Random(seed);
        var a = new float[samples];
        for (int i = 0; i < a.Length; i++) a[i] = (float)(r.NextDouble() - 0.5) * 0.4f + 0.2f * MathF.Sin(i * 0.05f * (1 + seed));
        return a;
    }

    [Fact]
    public void Embed_ShouldReturnAUnitVectorFromARealSession()
    {
        using var e = Embedder();
        var v = e.Embed(Noise(16000, 1))!;
        Assert.Equal(80, v.Vector.Length);
        Assert.Equal(1.0, v.Vector.Sum(x => (double)x * x), 4);
        Assert.Equal("cpu", e.Provider.Effective);
    }

    [Fact]
    public void Embed_ShouldReturnNullBelowTheMinimumWithoutRunningTheGraph()
    {
        using var e = Embedder();
        Assert.Null(e.Embed(Noise(SpeakerEmbedder.MinSamples - 1, 1)));
    }

    [Fact]
    public void EmbedBatch_ShouldEqualSingleEmbeds_SkipShortWindowsAndGroupByLength()
    {
        using var e = Embedder();
        var windows = new List<float[]> { Noise(16000, 1), Noise(4000, 2), Noise(16000, 3), Noise(24000, 4), Noise(16000, 5) };
        var batch = e.EmbedBatch(windows);

        Assert.Equal(5, batch.Count);
        Assert.Null(batch[1]);
        foreach (var i in new[] { 0, 2, 3, 4 })
        {
            var single = e.Embed(windows[i])!;
            Assert.Equal(single.Seconds, batch[i]!.Seconds);
            Assert.True(single.Vector.Zip(batch[i]!.Vector).Max(p => Math.Abs(p.First - p.Second)) < 1e-5);
        }
    }

    [Fact]
    public void EmbedBatch_ShouldAcceptAnEmptyList()
    {
        using var e = Embedder();
        Assert.Empty(e.EmbedBatch([]));
    }

    // ---- guarded WebGPU ----------------------------------------------------------------------------------------------

    private sealed class FakeGpu : ISpeakerGpu
    {
        public string? UnavailableReason { get; init; }
        public IReadOnlyList<WebGpuDeviceInfo> Devices { get; init; } = [new(0, "WebGpuExecutionProvider", "NVIDIA", 0x10DE, 1, true, "RTX test")];
        public string? StaleMarker { get; init; }
        public string? Refusal { get; init; }
        public bool ApplyFails { get; init; }
        public bool SessionFails { get; init; }
        public Dictionary<string, string?> Env { get; } = [];
        public List<string> Log { get; } = [];
        public int Armed, Disarmed, LeaseTaken, LeaseReleased, Failures;
        public bool WebGpuSessionRequested;

        public IDisposable? TryAcquire(out string? refusal)
        {
            refusal = Refusal;
            if (Refusal is not null) return null;
            LeaseTaken++;
            return new Lease(this);
        }

        public bool TryApply(SessionOptions options, WebGpuDeviceInfo device, out string? error)
        {
            error = ApplyFails ? "cannot append" : null;
            return !ApplyFails;
        }

        public void Arm() => Armed++;
        public void Disarm() => Disarmed++;
        public void ReportFailure(string reason) => Failures++;

        public InferenceSession CreateSession(string path, SessionOptions options, bool webGpu)
        {
            WebGpuSessionRequested |= webGpu;
            if (webGpu && SessionFails) { using var bad = new InferenceSession([1, 2, 3]); }   // a real OnnxRuntimeException, like EP_FAIL
            return new InferenceSession(path, options);   // the real session is on the CPU either way
        }

        void ISpeakerGpu.Log(string message) => Log.Add(message);
        public string? GetEnvironmentVariable(string name) => Env.GetValueOrDefault(name);

        private sealed class Lease(FakeGpu gpu) : IDisposable
        {
            private bool _done;
            public void Dispose()
            {
                if (_done) return;
                _done = true;
                gpu.LeaseReleased++;
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cpu")]
    [InlineData("cuda")]
    [InlineData("follow_config")]
    public void Provider_ShouldBeCpuForEverythingThatIsNotWebGpu(string? requested)
    {
        var gpu = new FakeGpu();
        using var e = Embedder(requested, gpu);
        Assert.Equal("cpu", e.Provider.Effective);
        Assert.Equal(0, gpu.LeaseTaken);
        Assert.False(gpu.WebGpuSessionRequested);
    }

    [Fact]
    public void Provider_ShouldUseWebGpuOnADiscreteAdapter_ArmTheMarker_AndReleaseEverythingOnDispose()
    {
        var gpu = new FakeGpu();
        var e = Embedder("webgpu", gpu);
        Assert.Equal("webgpu", e.Provider.Effective);
        Assert.Equal("RTX test", e.Provider.Adapter);
        Assert.True(gpu.WebGpuSessionRequested);
        Assert.Equal(1, gpu.Armed);
        Assert.Equal(0, gpu.Disarmed);

        for (int i = 0; i < OnnxSpeakerEmbeddingEngine.RunsUntilProven; i++)
            Assert.NotNull(e.Embed(Noise(16000, i)));
        Assert.Equal(1, gpu.Disarmed);          // proven: the crash marker is gone

        e.Dispose();
        Assert.Equal(1, gpu.LeaseReleased);
    }

    [Theory]
    [InlineData("webgpu:lp", "integrated")]
    public void Provider_ShouldRefuseTheLowPowerAdapter(string requested, string reason)
    {
        var gpu = new FakeGpu();
        using var e = Embedder(requested, gpu);
        Assert.Equal("cpu", e.Provider.Effective);
        Assert.Contains(reason, e.Provider.Reason);
        Assert.Equal(0, gpu.LeaseTaken);
    }

    [Fact]
    public void Provider_ShouldRefuseWhenThereIsNoDiscreteAdapter()
    {
        var gpu = new FakeGpu { Devices = [new(0, "WebGpuExecutionProvider", "Intel", 0x8086, 1, false, "iGPU")] };
        using var e = Embedder("webgpu", gpu);
        Assert.Equal("cpu", e.Provider.Effective);
        Assert.Contains("no discrete", e.Provider.Reason);
    }

    [Fact]
    public void Provider_ShouldRefuseQuietlyForAnAutoRequestAndWithAWarningForAnExplicitOne()
    {
        var quiet = new FakeGpu { UnavailableReason = "plugin not found" };
        using (var e = Embedder("webgpu", quiet, quiet: true))
            Assert.Equal("cpu", e.Provider.Effective);
        Assert.Empty(quiet.Log);

        var loud = new FakeGpu { UnavailableReason = "plugin not found" };
        using (var e = Embedder("webgpu", loud))
            Assert.Equal("cpu", e.Provider.Effective);
        Assert.Contains(loud.Log, l => l.Contains("plugin not found"));
    }

    [Fact]
    public void Provider_ShouldRefuseWhenThePluginIsMissing()
    {
        using var e = Embedder("webgpu", new FakeGpu { UnavailableReason = "plugin not found" });
        Assert.Equal("cpu", e.Provider.Effective);
        Assert.Equal("plugin not found", e.Provider.Reason);
    }

    [Fact]
    public void Provider_ShouldStayOnTheCpuAfterACrashUntilRetried()
    {
        var gpu = new FakeGpu { StaleMarker = "a process died on WebGPU" };
        using (var e = Embedder("webgpu", gpu))
            Assert.Equal("cpu", e.Provider.Effective);

        gpu.Env["SPEECHLIB_WEBGPU_RETRY"] = "1";
        using var retried = Embedder("webgpu", gpu);
        Assert.Equal("webgpu", retried.Provider.Effective);
    }

    [Fact]
    public void Provider_ShouldYieldToTheAsrThatHoldsTheGate()
    {
        var gpu = new FakeGpu { Refusal = "the speech recognizer asked for WebGPU in this process and keeps priority" };
        using var e = Embedder("webgpu", gpu);
        Assert.Equal("cpu", e.Provider.Effective);
        Assert.Contains("keeps priority", e.Provider.Reason);
        Assert.NotNull(e.Embed(Noise(16000, 1)));
        Assert.Equal(0, gpu.Armed);
    }

    [Fact]
    public void Provider_ShouldFallBackToTheCpuWhenTheSessionCannotBeCreated()
    {
        var gpu = new FakeGpu { SessionFails = true };
        using var e = Embedder("webgpu", gpu);
        Assert.Equal("cpu", e.Provider.Effective);
        Assert.Contains("could not be created", e.Provider.Reason);
        Assert.Equal(1, gpu.Failures);          // the gate is closed for the rest of the process
        Assert.Equal(1, gpu.Disarmed);          // the marker is not left behind
        Assert.Equal(1, gpu.LeaseReleased);
        Assert.NotNull(e.Embed(Noise(16000, 1)));
    }

    [Fact]
    public void Provider_ShouldFallBackToTheCpuWhenTheProviderCannotBeAppended()
    {
        var gpu = new FakeGpu { ApplyFails = true };
        using var e = Embedder("webgpu", gpu);
        Assert.Equal("cpu", e.Provider.Effective);
        Assert.Contains("cannot append", e.Provider.Reason);
        Assert.Equal(1, gpu.Failures);
        Assert.Equal(0, gpu.Armed);
    }
}
