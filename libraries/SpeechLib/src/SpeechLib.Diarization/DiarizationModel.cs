using Microsoft.ML.OnnxRuntime;
using SpeechLib.Nemotron;
using SpeechLib;

namespace SpeechLib.Diarization;

/// <summary>
/// The loaded model: the front-end and step sessions plus the parsed configuration. Thread-safe and shareable
/// by many diarizers; per-stream state (mel cache, AOSC, probabilities) lives in the diarizers.
/// <see cref="Dispose"/> waits for in-flight runs; afterwards every call throws <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class DiarizationModel : IDisposable
{
    internal const string Subject = "the diarizer";

    private readonly object _gate = new();
    private readonly object _swapLock = new();
    private readonly List<IDiarizationEngine> _retired = [];
    private readonly IGuardedWebGpu? _gpu;
    private readonly Func<(IDiarizationEngine Engine, DiarizationModelDescriptor Descriptor)>? _cpuFallback;
    private IDiarizationEngine _engine;
    private WebGpuUse? _use;
    private int _active;
    private bool _disposed;

    internal DiarizationModel(DiarizationModelDescriptor descriptor, DiarizationConfig config,
        IDiarizationEngine engine, string executionProvider)
    {
        Descriptor = descriptor;
        Config = config;
        _engine = engine;
        ExecutionProvider = executionProvider;
        Provider = new DiarizationProvider("cpu", "cpu", null, null, descriptor.Precision.ToString());
    }

    /// <summary>A model whose step graph may be on WebGPU: <paramref name="use"/> is the hold on it, <paramref name="cpuFallback"/> builds the CPU engine of a failed run.</summary>
    internal DiarizationModel(DiarizationModelDescriptor descriptor, DiarizationConfig config, IDiarizationEngine engine,
        DiarizationProvider provider, WebGpuUse? use, IGuardedWebGpu? gpu,
        Func<(IDiarizationEngine Engine, DiarizationModelDescriptor Descriptor)>? cpuFallback)
        : this(descriptor, config, engine, provider.IsWebGpu ? "WebGpu" : "Cpu")
    {
        Provider = provider;
        _use = use;
        _gpu = gpu;
        _cpuFallback = cpuFallback;
    }

    /// <summary>Folder, precision and files in use now (changes when a failed WebGPU run moves the model to the CPU graph).</summary>
    public DiarizationModelDescriptor Descriptor { get; private set; }

    /// <summary>Parsed <c>diar_config.json</c>.</summary>
    public DiarizationConfig Config { get; }

    /// <summary>Execution provider actually configured ("Cpu", "Cuda", "Dml", "WebGpu").</summary>
    public string ExecutionProvider { get; private set; }

    /// <summary>Where the step graph runs, which graph it is, and the reason of a refused WebGPU request (the app shows it in one line).</summary>
    public DiarizationProvider Provider { get; private set; }

    /// <summary>Loads and validates the model. Throws <see cref="DiarizationModelException"/> on bad files.</summary>
    public static DiarizationModel Load(DiarizationModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var descriptor = DiarizationModelLocator.Validate(options.ModelFolder, options.Precision);
        var config = DiarizationConfig.Load(descriptor.ConfigPath);

        string? requested = options.ExecutionProvider;
        bool auto = string.Equals(requested?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
        if (auto || WebGpuRequest.TryParse(requested) is not null)
        {
            // The fp32 graph WebGPU needs: the folder named for it, else the model folder itself when it has diar_step.onnx.
            var gpuFolder = string.IsNullOrWhiteSpace(options.WebGpuModelFolder) ? options.ModelFolder : options.WebGpuModelFolder;
            DiarizationModelDescriptor? gpuDescriptor = DiarizationModelLocator.TryValidate(gpuFolder, DiarizationPrecision.Fp32, out var fp32, out _) ? fp32 : null;
            return Create(descriptor, gpuDescriptor, config, options, auto ? "webgpu" : requested!, auto, requestedName: auto ? "auto" : requested!,
                PluginGuardedWebGpu.Instance, DefaultEngineFactory(options, PluginGuardedWebGpu.Instance));
        }

        using var stepOptions = OnnxEngine.CreateOptions(options.Threads, options.DisableThreadSpinning);
        var kind = ExecutionProviderSelector.Apply(stepOptions, options.ExecutionProvider);
        string ep = kind.ToString();
        options.ConfigureSessionOptions?.Invoke(stepOptions);
        // The 1.2 MB front-end is a strided Conv1d + matmul: CPU is always right for it.
        using var frontendOptions = OnnxEngine.CreateOptions(options.Threads, options.DisableThreadSpinning);
        var model = new DiarizationModel(descriptor, config, OnnxEngine.Create(descriptor, stepOptions, frontendOptions), ep);
        model.Provider = new DiarizationProvider(string.IsNullOrWhiteSpace(options.ExecutionProvider) ? "cpu" : options.ExecutionProvider!.Trim(),
            kind == ExecutionProviderSelector.ProviderKind.WebGpu ? "webgpu" : "cpu", null, null, descriptor.Precision.ToString());
        return model;
    }

    /// <summary>Builds an engine for a graph: <paramref name="configureStep"/> may add the WebGPU provider to the step options and returns an error or null.</summary>
    internal delegate IDiarizationEngine EngineFactory(DiarizationModelDescriptor descriptor, Func<SessionOptions, string?>? configureStep, bool webGpu);

    private static EngineFactory DefaultEngineFactory(DiarizationModelOptions options, IGuardedWebGpu gpu) => (descriptor, configureStep, webGpu) =>
    {
        using var stepOptions = OnnxEngine.CreateOptions(options.Threads, options.DisableThreadSpinning);
        if (configureStep?.Invoke(stepOptions) is { } error)
            throw new DiarizationModelException($"WebGPU could not be configured: {error}");
        options.ConfigureSessionOptions?.Invoke(stepOptions);
        using var frontendOptions = OnnxEngine.CreateOptions(options.Threads, options.DisableThreadSpinning);
        return OnnxEngine.Create(descriptor, stepOptions, frontendOptions, (path, o) => gpu.CreateSession(path, o, webGpu));
    };

    /// <summary>
    /// The guarded WebGPU load (public <see cref="Load"/> passes the real plugin and the real engine factory; tests pass fakes): decides with
    /// <see cref="GuardedWebGpuPolicy"/>, creates the fp32 step graph on WebGPU, and on any refusal or failure creates the CPU graph
    /// (<paramref name="cpu"/>) with the reason in <see cref="Provider"/>.
    /// </summary>
    internal static DiarizationModel Create(DiarizationModelDescriptor cpu, DiarizationModelDescriptor? gpuGraph, DiarizationConfig config,
        DiarizationModelOptions options, string request, bool quiet, string requestedName, IGuardedWebGpu gpu, EngineFactory createEngine)
    {
        string CpuNote(string reason) => $"{reason}; the {cpu.Precision.ToString().ToUpperInvariant()} graph runs on the CPU";

        var d = GuardedWebGpuPolicy.Decide(request, gpu, quiet, Subject,
            () => gpuGraph is null ? "the fp32 diarization graph (diar_step.onnx, 399 MB) is not installed" : null);

        DiarizationModel OnCpu(string? reason, string? effectiveReason = null) =>
            new(cpu, config, createEngine(cpu, null, false),
                new DiarizationProvider(requestedName, "cpu", null, reason is null ? null : CpuNote(reason), cpu.Precision.ToString()), null, null, null);

        if (d.Device is null)
            return OnCpu(d.Reason);

        var use = new WebGpuUse(gpu, d.Lease!, Subject, quiet);
        IDiarizationEngine? engine = null;
        string? error = null;
        use.Arm();
        try
        {
            engine = createEngine(gpuGraph!, step =>
            {
                if (gpu.TryApply(step, d.Device, out var applyError))
                    return null;
                return applyError ?? "the WebGPU provider could not be added";
            }, true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            error = $"the session could not be created: {e.Message}";
        }
        if (engine is null)
        {
            use.GiveUp(error!);
            return OnCpu(error);
        }

        gpu.Log($"  Diarizer: fp32 step graph on WebGPU ({d.Adapter}).");
        var provider = new DiarizationProvider(requestedName, "webgpu", d.Adapter, null, gpuGraph!.Precision.ToString());
        return new DiarizationModel(gpuGraph, config, engine, provider, use, gpu,
            () => (createEngine(cpu, null, false), cpu));
    }

    /// <summary>Runs the step graph. <paramref name="cached"/> holds <paramref name="cachedFrames"/> x 512 floats (may be empty).</summary>
    internal StepOutput RunStep(float[] features, int melFrames, float[] cached, int cachedFrames)
    {
        Enter();
        try
        {
            var engine = Volatile.Read(ref _engine);
            var use = Volatile.Read(ref _use);
            if (use is null || _gpu is null)
                return engine.RunStep(features, melFrames, cached, cachedFrames);
            try
            {
                var output = _gpu.Schedule(() => engine.RunStep(features, melFrames, cached, cachedFrames));
                use.RunSucceeded();
                return output;
            }
            catch (Exception e) when (e is not OperationCanceledException and not ObjectDisposedException)
            {
                // A step that fails on WebGPU moves the model to the CPU graph for good (the step is stateless: the diarizer keeps the caches).
                SwapToCpu(engine, $"a run failed: {e.Message}");
                return Volatile.Read(ref _engine).RunStep(features, melFrames, cached, cachedFrames);
            }
        }
        finally
        {
            Exit();
        }
    }

    private void SwapToCpu(IDiarizationEngine failed, string reason)
    {
        lock (_swapLock)
        {
            if (!ReferenceEquals(Volatile.Read(ref _engine), failed) || _cpuFallback is null)
                return;
            var (cpuEngine, cpuDescriptor) = _cpuFallback();
            _retired.Add(failed);               // disposed with the model: another thread may still be inside it
            Volatile.Write(ref _engine, cpuEngine);
            var old = Provider;
            Descriptor = cpuDescriptor;
            ExecutionProvider = "Cpu";
            Provider = new DiarizationProvider(old.Requested, "cpu", null,
                $"{reason}; the {cpuDescriptor.Precision.ToString().ToUpperInvariant()} graph runs on the CPU", cpuDescriptor.Precision.ToString());
            Interlocked.Exchange(ref _use, null)?.GiveUp(reason);
        }
    }

    /// <summary>Runs the mel front-end on <paramref name="samples"/> (pre-emphasized, centered signal); returns frames x 128 log-mel.</summary>
    internal float[] RunFrontend(float[] samples)
    {
        Enter();
        try { return Volatile.Read(ref _engine).RunFrontend(samples); }
        finally { Exit(); }
    }

    private void Enter()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _active++;
        }
    }

    private void Exit()
    {
        lock (_gate)
        {
            _active--;
            if (_active == 0) Monitor.PulseAll(_gate);
        }
    }

    /// <summary>True once <see cref="Dispose"/> was called.</summary>
    public bool IsDisposed
    {
        get { lock (_gate) return _disposed; }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            while (_active > 0) Monitor.Wait(_gate);
        }
        Volatile.Read(ref _engine).Dispose();
        foreach (var retired in _retired)
            retired.Dispose();
        Interlocked.Exchange(ref _use, null)?.Dispose();
    }
}
