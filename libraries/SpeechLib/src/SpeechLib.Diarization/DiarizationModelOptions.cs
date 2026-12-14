using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SpeechLib.Diarization;

/// <summary>How to load the diarization model.</summary>
public sealed class DiarizationModelOptions
{
    /// <summary>Folder holding <c>diar_step[.int8].onnx</c>, <c>diar_frontend.onnx</c> and <c>diar_config.json</c>.</summary>
    public string ModelFolder { get; set; } = "";

    /// <summary>
    /// <see cref="DiarizationPrecision.Auto"/> picks int8 when the folder has it. Int8 is the recommended
    /// default (4x smaller, 2-3x faster, same DER); fp32 is the reference.
    /// </summary>
    public DiarizationPrecision Precision { get; set; } = DiarizationPrecision.Auto;

    /// <summary>
    /// Intra-op threads of the step graph. 4 was the fastest on a 8P+12E laptop (more threads were slower:
    /// E-cores join in). 0 leaves ONNX Runtime's default (all cores). Use 2 on phones next to streaming ASR.
    /// </summary>
    public int Threads { get; set; } = 4;

    /// <summary>
    /// Requested execution provider. <c>null</c> or <c>cpu</c> = CPU (default). <c>webgpu</c> (also <c>webgpu:hp</c>) = the guarded WebGPU path:
    /// a discrete graphics card, no stale crash marker, the process gate (the ASR encoder keeps priority; see <c>WebGpuProcessGate</c>), the fp32
    /// step graph (<see cref="WebGpuModelFolder"/> or <see cref="ModelFolder"/> must have <c>diar_step.onnx</c>), a guarded session, and a
    /// run-time fallback; anything that is not met runs the graph of <see cref="ModelFolder"/> on the CPU and says why in
    /// <see cref="DiarizationModel.Provider"/>. <c>auto</c> = the same request, but a refusal is quiet (no console warning). Other values
    /// (a stale persisted "cuda") go through <c>ExecutionProviderSelector.Apply</c> and fall back to CPU.
    /// </summary>
    public string? ExecutionProvider { get; set; }

    /// <summary>
    /// Folder that holds the fp32 step graph for a WebGPU run (<c>nemotron-3-diarization-onnx-fp32</c> or the full folder); null = look for
    /// <c>diar_step.onnx</c> in <see cref="ModelFolder"/>. <see cref="DiarizationModelLocator.Choose"/> finds it.
    /// </summary>
    public string? WebGpuModelFolder { get; set; }

    /// <summary>
    /// Sets <c>session.intra_op.allow_spinning=0</c> (and inter-op) on both sessions: ONNX Runtime's workers park between
    /// kernels instead of busy-waiting, which lowers CPU time per audio second next to a streaming ASR (spike: spinning
    /// inflated the CPU time of the diarizer; <see cref="SpeechLib.OrtCpuTuning.DisableThreadSpinning"/>). Off by default
    /// = the behaviour of earlier versions; the live stage of the Uno app turns it on.
    /// </summary>
    public bool DisableThreadSpinning { get; set; }

    /// <summary>Optional last-minute tweak of the step graph's <see cref="SessionOptions"/> (profiling, arena settings).</summary>
    public Action<SessionOptions>? ConfigureSessionOptions { get; set; }
}
