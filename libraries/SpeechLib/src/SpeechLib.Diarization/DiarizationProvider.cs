namespace SpeechLib.Diarization;

/// <summary>Where the diarizer's step graph runs, which graph it is, and why a WebGPU request ended on the CPU.</summary>
/// <param name="Requested">What the caller asked for (<c>cpu</c> when nothing, <c>auto</c> as given).</param>
/// <param name="Effective"><c>cpu</c> or <c>webgpu</c>.</param>
/// <param name="Adapter">The graphics card when <paramref name="Effective"/> is <c>webgpu</c>.</param>
/// <param name="Reason">One line for the user: why a WebGPU request is on the CPU (also names the graph the CPU uses); null when nothing was refused.</param>
/// <param name="Precision"><c>Int8</c> or <c>Fp32</c>: the step graph in use now (WebGPU needs fp32).</param>
public sealed record DiarizationProvider(string Requested, string Effective, string? Adapter, string? Reason, string Precision)
{
    /// <summary>True when the step graph runs on WebGPU.</summary>
    public bool IsWebGpu => string.Equals(Effective, "webgpu", StringComparison.Ordinal);
}

/// <summary>
/// The folders a diarizer would use: the graph for the CPU (INT8 when installed) and, separately, the fp32 graph that WebGPU needs
/// (<see cref="DiarizationModelLocator.Choose"/>).
/// </summary>
/// <param name="Cpu">The default graph for the CPU (<see cref="DiarizationPrecision.Auto"/>: INT8 before fp32), or null when no model is installed.</param>
/// <param name="WebGpu">The fp32 graph for WebGPU, or null when it is not installed.</param>
/// <param name="WebGpuReason">Why <paramref name="WebGpu"/> is null: one line for the user (names the folder and the download size).</param>
public sealed record DiarizationModelChoice(DiarizationModelDescriptor? Cpu, DiarizationModelDescriptor? WebGpu, string? WebGpuReason)
{
    /// <summary>True when a WebGPU run is possible as far as the files go.</summary>
    public bool WebGpuInstalled => WebGpu is not null;

    /// <summary>
    /// Fills <see cref="DiarizationModelOptions.ModelFolder"/>, <see cref="DiarizationModelOptions.Precision"/> and
    /// <see cref="DiarizationModelOptions.WebGpuModelFolder"/> from this choice (the caller sets the provider and the threads).
    /// </summary>
    /// <exception cref="InvalidOperationException">No model is installed.</exception>
    public void Configure(DiarizationModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var cpu = Cpu ?? WebGpu ?? throw new InvalidOperationException("No diarization model is installed.");
        options.ModelFolder = cpu.Folder;
        options.Precision = cpu.Precision;
        options.WebGpuModelFolder = WebGpu?.Folder;
    }
}
