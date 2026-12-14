namespace SpeechLib.Diarization.Tests;

/// <summary>
/// The guarded WebGPU diarizer with a fake machine and fake engines (never the real plugin): provider choice, every fallback reason, the run-time
/// fallback, the folder/precision choice and the option names.
/// </summary>
public sealed class Unit_DiarizationWebGpuTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "diar-gpu-" + Guid.NewGuid().ToString("N"));

    public Unit_DiarizationWebGpuTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static DiarizationModelDescriptor Descriptor(string folder, DiarizationPrecision precision) =>
        new(folder, precision, precision == DiarizationPrecision.Int8 ? "diar_step.int8.onnx" : "diar_step.onnx", "f", "c", 0, [precision]);

    private sealed class Rig
    {
        public readonly FakeGpu Gpu;
        public readonly List<(DiarizationModelDescriptor Descriptor, bool WebGpu, FakeEngine Engine)> Created = [];
        public bool FailGpuCreation;
        public Action? GpuStepHook;

        public Rig(FakeGpu? gpu = null) => Gpu = gpu ?? new FakeGpu();

        public DiarizationModel.EngineFactory Factory => (descriptor, configureStep, webGpu) =>
        {
            if (configureStep is not null && configureStep(new Microsoft.ML.OnnxRuntime.SessionOptions()) is { } error)
                throw new DiarizationModelException(error);
            if (webGpu && FailGpuCreation)
                throw new DiarizationModelException("EP_FAIL: could not create the device");
            var engine = new FakeEngine { OnStep = webGpu ? GpuStepHook : null };
            Created.Add((descriptor, webGpu, engine));
            return engine;
        };

        public DiarizationModel Load(string request, bool quiet = false, bool fp32Installed = true, string requestedName = "webgpu") =>
            DiarizationModel.Create(Descriptor("int8-folder", DiarizationPrecision.Int8),
                fp32Installed ? Descriptor("fp32-folder", DiarizationPrecision.Fp32) : null,
                TestConfig.Default, new DiarizationModelOptions(), request, quiet, requestedName, Gpu, Factory);
    }

    // ---- provider choice ---------------------------------------------------------------------------------------------

    [Fact]
    public void Create_ShouldUseTheFp32GraphOnWebGpu_WhenEverythingIsAllowed()
    {
        var rig = new Rig();
        using var model = rig.Load("webgpu");

        Assert.True(model.Provider.IsWebGpu);
        Assert.Equal("Fp32", model.Provider.Precision);
        Assert.Equal("RTX test", model.Provider.Adapter);
        Assert.Null(model.Provider.Reason);
        Assert.Equal("WebGpu", model.ExecutionProvider);
        Assert.Equal("fp32-folder", model.Descriptor.Folder);
        Assert.Single(rig.Created);
        Assert.True(rig.Created[0].WebGpu);
        Assert.Equal(1, rig.Gpu.Armed);
        Assert.Equal(1, rig.Gpu.LeaseTaken);
    }

    [Fact]
    public void Dispose_ShouldGiveTheLeaseAndTheMarkerBack()
    {
        var rig = new Rig();
        var model = rig.Load("webgpu");
        model.Dispose();
        Assert.Equal(1, rig.Gpu.LeaseReleased);
        Assert.Equal(1, rig.Gpu.Disarmed);
        Assert.True(rig.Created[0].Engine.IsDisposed);
    }

    [Theory]
    [InlineData("webgpu")]
    [InlineData("webgpu:hp")]
    [InlineData("WebGPU")]
    public void Create_ShouldAcceptEveryWebGpuSpelling(string request)
    {
        using var model = new Rig().Load(request, requestedName: request);
        Assert.True(model.Provider.IsWebGpu);
        Assert.Equal(request, model.Provider.Requested);
    }

    [Fact]
    public void Create_ShouldRefuseTheLowPowerAdapter_WithTheInt8GraphOnTheCpu()
    {
        var rig = new Rig();
        using var model = rig.Load("webgpu:lp");
        Assert.False(model.Provider.IsWebGpu);
        Assert.Equal("Int8", model.Provider.Precision);
        Assert.Contains("integrated", model.Provider.Reason);
        Assert.Contains("INT8 graph runs on the CPU", model.Provider.Reason);
        Assert.False(rig.Created.Single().WebGpu);
        Assert.Equal("int8-folder", model.Descriptor.Folder);
    }

    [Fact]
    public void Create_ShouldFallBackWithoutTakingTheGate_WhenTheFp32GraphIsNotInstalled()
    {
        var rig = new Rig();
        using var model = rig.Load("webgpu", fp32Installed: false);
        Assert.False(model.Provider.IsWebGpu);
        Assert.Contains("fp32 diarization graph", model.Provider.Reason);
        Assert.Equal(0, rig.Gpu.LeaseTaken);
        Assert.Equal(0, rig.Gpu.Armed);
    }

    [Fact]
    public void Create_ShouldFallBackWhenThereIsNoDiscreteAdapter()
    {
        var rig = new Rig(new FakeGpu { Devices = [new(0, "WebGpuExecutionProvider", "Intel", 0x8086, 1, false, "iGPU")] });
        using var model = rig.Load("webgpu");
        Assert.False(model.Provider.IsWebGpu);
        Assert.Contains("no discrete", model.Provider.Reason);
    }

    [Fact]
    public void Create_ShouldFallBackWhenThePluginIsMissing()
    {
        using var model = new Rig(new FakeGpu { UnavailableReason = "plugin not found" }).Load("webgpu");
        Assert.Contains("plugin not found", model.Provider.Reason);
    }

    [Fact]
    public void Create_ShouldYieldToTheAsrThatHoldsTheGate()
    {
        var rig = new Rig(new FakeGpu { Refusal = "the speech recognizer in this process uses WebGPU and keeps priority" });
        using var model = rig.Load("webgpu");
        Assert.False(model.Provider.IsWebGpu);
        Assert.Contains("keeps priority", model.Provider.Reason);
        Assert.Equal(0, rig.Gpu.Armed);
    }

    [Fact]
    public void Create_ShouldRefuseAnotherSecondaryWhileOneIsAlive()
    {
        var rig = new Rig(new FakeGpu { Refusal = "another speaker model in this process already uses WebGPU (one at a time)" });
        using var model = rig.Load("webgpu");
        Assert.Contains("one at a time", model.Provider.Reason);
    }

    [Fact]
    public void Create_ShouldStayOnTheCpuAfterACrash_UntilRetried()
    {
        var rig = new Rig(new FakeGpu { StaleMarker = "a process died on WebGPU" });
        using (var model = rig.Load("webgpu"))
            Assert.Contains("a process died on WebGPU", model.Provider.Reason);
        rig.Gpu.Env["SPEECHLIB_WEBGPU_RETRY"] = "1";
        using var retried = rig.Load("webgpu");
        Assert.True(retried.Provider.IsWebGpu);
    }

    [Fact]
    public void Create_ShouldWarnForAnExplicitRequestAndStayQuietForAuto()
    {
        var loud = new Rig(new FakeGpu { UnavailableReason = "plugin not found" });
        loud.Load("webgpu").Dispose();
        Assert.Contains(loud.Gpu.Log, l => l.Contains("the diarizer") && l.Contains("plugin not found"));

        var quiet = new Rig(new FakeGpu { UnavailableReason = "plugin not found" });
        using var model = quiet.Load("webgpu", quiet: true, requestedName: "auto");
        Assert.Empty(quiet.Gpu.Log);
        Assert.Equal("auto", model.Provider.Requested);
        Assert.Contains("plugin not found", model.Provider.Reason);   // the reason is still there for the settings page
    }

    // ---- failures ----------------------------------------------------------------------------------------------------

    [Fact]
    public void Create_ShouldFallBackToTheCpuGraph_WhenTheSessionCannotBeCreated()
    {
        var rig = new Rig { FailGpuCreation = true };
        using var model = rig.Load("webgpu");
        Assert.False(model.Provider.IsWebGpu);
        Assert.Contains("EP_FAIL", model.Provider.Reason);
        Assert.Equal("Int8", model.Provider.Precision);
        Assert.Equal(1, rig.Gpu.Failures);        // WebGPU is closed for the rest of the process
        Assert.Equal(1, rig.Gpu.Disarmed);        // the marker is not left behind
        Assert.Equal(1, rig.Gpu.LeaseReleased);
        Assert.False(rig.Created.Single().WebGpu);
    }

    [Fact]
    public void Create_ShouldFallBackToTheCpuGraph_WhenTheProviderCannotBeAppended()
    {
        var rig = new Rig(new FakeGpu { ApplyFails = true });
        using var model = rig.Load("webgpu");
        Assert.False(model.Provider.IsWebGpu);
        Assert.Contains("cannot append", model.Provider.Reason);
        Assert.Equal(1, rig.Gpu.Failures);
    }

    [Fact]
    public void RunStep_ShouldMoveToTheCpuGraphForGood_WhenAStepFailsOnWebGpu_AndTheStreamGoesOn()
    {
        var rig = new Rig();
        rig.GpuStepHook = () => throw new InvalidOperationException("device lost (simulated)");
        using var model = rig.Load("webgpu");
        using var diar = new StreamingDiarizer(model, new StreamingDiarizerOptions { Preset = DiarizationPreset.NcppV3Streaming });

        var audio = FakeEngine.Audio(10, (1, 4, 0.5f), (5, 9, -0.5f));
        for (int i = 0; i < audio.Length; i += 1600)
            diar.Feed(audio.AsSpan(i, Math.Min(1600, audio.Length - i)));
        diar.Flush();

        Assert.False(model.Provider.IsWebGpu);
        Assert.Contains("a run failed", model.Provider.Reason);
        Assert.Contains("device lost", model.Provider.Reason);
        Assert.Equal("Int8", model.Provider.Precision);
        Assert.Equal("int8-folder", model.Descriptor.Folder);
        Assert.Equal("Cpu", model.ExecutionProvider);
        Assert.Equal(1, rig.Gpu.Failures);
        Assert.Equal(1, rig.Gpu.LeaseReleased);
        Assert.Equal(2, rig.Created.Count);
        Assert.True(rig.Created[1].Engine.StepCalls > 0, "the CPU engine took over");
        Assert.Contains(diar.GetTurns(), t => t.Speaker == 0);
        Assert.Contains(diar.GetTurns(), t => t.Speaker == 1);
    }

    [Fact]
    public void RunStep_ShouldGoThroughTheScheduler_AndGiveTheMarkerBackWhenProven()
    {
        var rig = new Rig();
        using var model = rig.Load("webgpu");
        using var diar = new StreamingDiarizer(model, new StreamingDiarizerOptions { Preset = DiarizationPreset.NcppV3Streaming });
        var audio = FakeEngine.Audio(10, (1, 9, 0.5f));
        for (int i = 0; i < audio.Length; i += 1600)
            diar.Feed(audio.AsSpan(i, Math.Min(1600, audio.Length - i)));

        Assert.True(rig.Gpu.Scheduled >= WebGpuUse.RunsUntilProven);
        Assert.Equal(1, rig.Gpu.Disarmed);
        Assert.True(model.Provider.IsWebGpu);
    }

    [Fact]
    public void Create_ForCpu_ShouldNotTouchTheGpuAtAll()
    {
        var rig = new Rig();
        using var model = rig.Load("cpu");
        Assert.Equal("cpu", model.Provider.Effective);
        Assert.Null(model.Provider.Reason);
        Assert.Equal(0, rig.Gpu.LeaseTaken);
        Assert.False(rig.Created.Single().WebGpu);
    }

    // ---- folder and precision choice -----------------------------------------------------------------------------------

    private string Install(string folder, bool int8, bool fp32)
    {
        var dir = Path.Combine(_root, "diarization", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, DiarizationModelLocator.FrontendFileName), new byte[1_100_000]);
        File.WriteAllText(Path.Combine(dir, DiarizationModelLocator.ConfigFileName), TestConfig.Json());
        // The sizes are checked loosely (a truncated download fails): sparse files of the right order.
        if (int8) Sparse(Path.Combine(dir, DiarizationModelLocator.Int8StepFileName), 95_000_000);
        if (fp32) Sparse(Path.Combine(dir, DiarizationModelLocator.Fp32StepFileName), 360_000_000);
        return dir;
    }

    private static void Sparse(string path, long length)
    {
        using var f = File.Create(path);
        f.SetLength(length);
    }

    private IEnumerable<string> Roots => [Path.Combine(_root, "diarization")];

    [Fact]
    public void Choose_ShouldPickInt8ForTheCpuAndTheFp32FolderForWebGpu()
    {
        Install(DiarizationModelLocator.Int8FolderName, int8: true, fp32: false);
        Install(DiarizationModelLocator.Fp32FolderName, int8: false, fp32: true);

        var choice = DiarizationModelLocator.Choose(Roots);

        Assert.Equal(DiarizationPrecision.Int8, choice.Cpu!.Precision);
        Assert.EndsWith(DiarizationModelLocator.Int8FolderName, choice.Cpu.Folder);
        Assert.Equal(DiarizationPrecision.Fp32, choice.WebGpu!.Precision);
        Assert.EndsWith(DiarizationModelLocator.Fp32FolderName, choice.WebGpu.Folder);
        Assert.True(choice.WebGpuInstalled);
        Assert.Null(choice.WebGpuReason);
    }

    [Fact]
    public void Choose_ShouldSayWhatIsMissing_WhenOnlyInt8IsInstalled()
    {
        Install(DiarizationModelLocator.Int8FolderName, int8: true, fp32: false);
        var choice = DiarizationModelLocator.Choose(Roots);
        Assert.NotNull(choice.Cpu);
        Assert.Null(choice.WebGpu);
        Assert.Contains(DiarizationModelLocator.Fp32FolderName, choice.WebGpuReason);
        Assert.Contains("399 MB", choice.WebGpuReason);
    }

    [Fact]
    public void Choose_ShouldUseTheFullFolderForBoth()
    {
        Install(DiarizationModelLocator.FolderName, int8: true, fp32: true);
        var choice = DiarizationModelLocator.Choose(Roots);
        Assert.Equal(choice.Cpu!.Folder, choice.WebGpu!.Folder);
        Assert.Equal(DiarizationPrecision.Int8, choice.Cpu.Precision);
        Assert.Equal(DiarizationPrecision.Fp32, choice.WebGpu.Precision);
    }

    [Fact]
    public void Choose_ShouldUseTheFp32FolderForTheCpuToo_WhenItIsTheOnlyOne()
    {
        Install(DiarizationModelLocator.Fp32FolderName, int8: false, fp32: true);
        var choice = DiarizationModelLocator.Choose(Roots);
        Assert.Equal(DiarizationPrecision.Fp32, choice.Cpu!.Precision);
        Assert.NotNull(choice.WebGpu);
    }

    [Fact]
    public void Choose_ShouldReturnNothing_WhenNothingIsInstalled()
    {
        var choice = DiarizationModelLocator.Choose(Roots);
        Assert.Null(choice.Cpu);
        Assert.Null(choice.WebGpu);
        Assert.False(choice.WebGpuInstalled);
        Assert.Throws<InvalidOperationException>(() => choice.Configure(new DiarizationModelOptions()));
    }

    [Fact]
    public void Choose_ShouldHonourThePreferredFolder()
    {
        Install(DiarizationModelLocator.Int8FolderName, int8: true, fp32: false);
        Install(DiarizationModelLocator.FolderName, int8: true, fp32: true);
        var choice = DiarizationModelLocator.Choose(Roots, DiarizationModelLocator.FolderName);
        Assert.EndsWith(DiarizationModelLocator.FolderName, choice.Cpu!.Folder);
        Assert.EndsWith(DiarizationModelLocator.FolderName, choice.WebGpu!.Folder);
    }

    [Fact]
    public void Configure_ShouldFillTheOptions()
    {
        Install(DiarizationModelLocator.Int8FolderName, int8: true, fp32: false);
        Install(DiarizationModelLocator.Fp32FolderName, int8: false, fp32: true);
        var options = new DiarizationModelOptions { ExecutionProvider = "auto" };

        DiarizationModelLocator.Choose(Roots).Configure(options);

        Assert.EndsWith(DiarizationModelLocator.Int8FolderName, options.ModelFolder);
        Assert.Equal(DiarizationPrecision.Int8, options.Precision);
        Assert.EndsWith(DiarizationModelLocator.Fp32FolderName, options.WebGpuModelFolder);
        Assert.Equal("auto", options.ExecutionProvider);
    }

    // ---- option names ------------------------------------------------------------------------------------------------

    [Fact]
    public void Options_ShouldDefaultToTheCpu()
    {
        var options = new DiarizationModelOptions();
        Assert.Null(options.ExecutionProvider);
        Assert.Null(options.WebGpuModelFolder);
    }
}
