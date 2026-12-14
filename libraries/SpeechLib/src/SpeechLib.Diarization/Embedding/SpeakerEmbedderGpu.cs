using Microsoft.ML.OnnxRuntime;
using SpeechLib.Nemotron;

namespace SpeechLib.Diarization;

/// <summary>
/// What a speaker-embedding session needs from the machine to run on WebGPU: the adapters, the process gate, the crash marker and
/// the session factory. A seam so the policy and the guarded creation run in tests with a fake and never touch the real plugin.
/// </summary>
internal interface ISpeakerGpu
{
    /// <summary>Why WebGPU cannot be used at all, or null when an adapter is usable.</summary>
    string? UnavailableReason { get; }

    /// <summary>The adapters in discovery order.</summary>
    IReadOnlyList<WebGpuDeviceInfo> Devices { get; }

    /// <summary>The reason a start of an earlier process died on WebGPU (stale marker), or null.</summary>
    string? StaleMarker { get; }

    /// <summary>Takes the process gate as a secondary user (the ASR encoder keeps priority); null with the reason when refused.</summary>
    IDisposable? TryAcquire(out string? refusal);

    /// <summary>Appends the provider (high-performance power preference) for <paramref name="device"/>.</summary>
    bool TryApply(SessionOptions options, WebGpuDeviceInfo device, out string? error);

    /// <summary>Records that this process is about to create and use a WebGPU session.</summary>
    void Arm();

    /// <summary>WebGPU proved itself or was closed cleanly: removes the record.</summary>
    void Disarm();

    /// <summary>A WebGPU session failed: closes the gate for the rest of the process.</summary>
    void ReportFailure(string reason);

    /// <summary>Creates a session; <paramref name="webGpu"/> says whether the options carry the WebGPU provider.</summary>
    InferenceSession CreateSession(string path, SessionOptions options, bool webGpu);

    /// <summary>One-line warnings and notices.</summary>
    void Log(string message);

    /// <summary>Reads an environment variable.</summary>
    string? GetEnvironmentVariable(string name);
}

/// <summary><see cref="ISpeakerGpu"/> over the plugin, the process gate and the crash marker of <c>SpeechLib.Providers</c>.</summary>
internal sealed class PluginSpeakerGpu : ISpeakerGpu
{
    public static PluginSpeakerGpu Instance { get; } = new();

    private PluginSpeakerGpu()
    {
    }

    public string? UnavailableReason => PluginWebGpuAdapters.Instance.UnavailableReason;

    public IReadOnlyList<WebGpuDeviceInfo> Devices => PluginWebGpuAdapters.Instance.Devices;

    public string? StaleMarker => WebGpuCrashMarker.Default.FindStale();

    public IDisposable? TryAcquire(out string? refusal) => WebGpuProcessGate.Shared.TryAcquireSecondary(out refusal);

    public bool TryApply(SessionOptions options, WebGpuDeviceInfo device, out string? error) =>
        PluginWebGpuAdapters.Instance.TryApplyHighPerformance(options, device, out error);

    public void Arm() => WebGpuCrashMarker.Default.Arm();

    public void Disarm() => WebGpuCrashMarker.Default.Disarm();

    public void ReportFailure(string reason) => WebGpuProcessGate.Shared.ReportFailure(reason);

    public InferenceSession CreateSession(string path, SessionOptions options, bool webGpu) => new(path, options);

    public void Log(string message) => Console.WriteLine(message);

    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);
}

/// <summary>Where a speaker-embedding model runs and why.</summary>
/// <param name="Requested">What the caller asked for (<c>cpu</c> when nothing).</param>
/// <param name="Effective"><c>cpu</c> or <c>webgpu</c>.</param>
/// <param name="Adapter">The graphics card when <paramref name="Effective"/> is <c>webgpu</c>.</param>
/// <param name="Reason">Why a WebGPU request fell back to the CPU.</param>
public sealed record SpeakerEmbedderProvider(string Requested, string Effective, string? Adapter, string? Reason)
{
    /// <summary>The CPU, as asked.</summary>
    public static SpeakerEmbedderProvider Cpu { get; } = new("cpu", "cpu", null, null);
}

/// <summary>
/// Whether a speaker-embedding session may use WebGPU. Same rules as the Nemotron encoder (a discrete card only, no stale crash marker,
/// one WebGPU user per process) with one more: the embedder is a <b>secondary</b> user, so it never takes the gate when the ASR
/// encoder asked for WebGPU in this process (<see cref="WebGpuProcessGate.DeclarePrimaryInterest"/>).
/// </summary>
internal static class SpeakerEmbedderGpuPolicy
{
    /// <summary>The decision; a returned lease belongs to the caller.</summary>
    public static (SpeakerEmbedderProvider Info, WebGpuDeviceInfo? Device, IDisposable? Lease) Decide(string? requested, ISpeakerGpu gpu, bool quiet = false)
    {
        var request = WebGpuRequest.TryParse(requested);
        var name = string.IsNullOrWhiteSpace(requested) ? "cpu" : requested.Trim();
        if (request is null)
            return (SpeakerEmbedderProvider.Cpu with { Requested = name }, null, null);

        (SpeakerEmbedderProvider, WebGpuDeviceInfo?, IDisposable?) Refuse(string reason)
        {
            if (!quiet)
                gpu.Log($"  Warning: WebGPU not used for the speaker-embedding model ({reason}); using CPU.");
            return (new SpeakerEmbedderProvider(name, "cpu", null, reason), null, null);
        }

        if (request.PowerPreference == "low-power")
            return Refuse("integrated graphics are not used");
        if (gpu.UnavailableReason is { } unavailable)
            return Refuse(unavailable);
        var discrete = gpu.Devices.FirstOrDefault(d => d.IsDiscrete == true);
        if (discrete is null)
            return Refuse("no discrete graphics card found");
        if (gpu.GetEnvironmentVariable("SPEECHLIB_WEBGPU_RETRY") != "1" && gpu.StaleMarker is { } stale)
            return Refuse($"{stale}, so WebGPU stays off until it is re-enabled");
        var lease = gpu.TryAcquire(out var refusal);
        if (lease is null)
            return Refuse(refusal!);
        return (new SpeakerEmbedderProvider(name, "webgpu", discrete.Description ?? discrete.Vendor, null), discrete, lease);
    }
}
