using Microsoft.ML.OnnxRuntime;
using SpeechLib.Nemotron;

namespace SpeechLib.Diarization;

/// <summary>
/// What a secondary WebGPU user (the diarizer, the speaker-embedding model) needs from the machine: the adapters, the process gate, the
/// scheduler, the crash marker and the session factory. A seam so the policy and the guarded creation run in tests with a fake and never
/// touch the real plugin.
/// </summary>
internal interface IGuardedWebGpu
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

    /// <summary>WebGPU proved itself or was closed cleanly: removes this user's share of the record.</summary>
    void Disarm();

    /// <summary>A WebGPU session failed: closes the gate for the rest of the process.</summary>
    void ReportFailure(string reason);

    /// <summary>Creates a session; <paramref name="webGpu"/> says whether the options carry the WebGPU provider.</summary>
    InferenceSession CreateSession(string path, SessionOptions options, bool webGpu);

    /// <summary>Runs one call into a WebGPU session through the process-wide scheduler (secondary priority).</summary>
    T Schedule<T>(Func<T> work);

    /// <summary>One-line warnings and notices.</summary>
    void Log(string message);

    /// <summary>Reads an environment variable.</summary>
    string? GetEnvironmentVariable(string name);
}

/// <summary><see cref="IGuardedWebGpu"/> over the plugin, the process gate, the scheduler and the crash marker of <c>SpeechLib.Providers</c>.</summary>
internal sealed class PluginGuardedWebGpu : IGuardedWebGpu
{
    public static PluginGuardedWebGpu Instance { get; } = new();

    private PluginGuardedWebGpu()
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

    public InferenceSession CreateSession(string path, SessionOptions options, bool webGpu) =>
        WebGpuScheduler.Shared.Run(WebGpuPriority.Secondary, webGpu, () => new InferenceSession(path, options));

    public T Schedule<T>(Func<T> work) => WebGpuScheduler.Shared.Run(WebGpuPriority.Secondary, true, work);

    public void Log(string message) => Console.WriteLine(message);

    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);
}

/// <summary>
/// Whether a secondary session (diarizer, speaker embeddings) may use WebGPU. Same rules as the Nemotron encoder (a discrete card only, no stale
/// crash marker, the process gate) with one more in <see cref="WebGpuSharing.Exclusive"/> mode: a secondary user never takes the gate when the
/// ASR encoder asked for WebGPU in this process (<see cref="WebGpuProcessGate.DeclarePrimaryInterest"/>).
/// </summary>
internal static class GuardedWebGpuPolicy
{
    /// <summary>The decision; a returned lease belongs to the caller.</summary>
    /// <param name="requested">The request (<c>webgpu</c>, <c>webgpu:hp</c>...); anything else is the CPU.</param>
    /// <param name="subject">Who asks, for the one-line reason ("the speaker-embedding model", "the diarizer").</param>
    /// <param name="precondition">Checked before the gate is taken: a reason that stops the request (a graph that is not installed), or null.</param>
    public static (string Requested, string Effective, string? Adapter, string? Reason, WebGpuDeviceInfo? Device, IDisposable? Lease) Decide(
        string? requested, IGuardedWebGpu gpu, bool quiet, string subject, Func<string?>? precondition = null)
    {
        var request = WebGpuRequest.TryParse(requested);
        var name = string.IsNullOrWhiteSpace(requested) ? "cpu" : requested.Trim();
        if (request is null)
            return (name, "cpu", null, null, null, null);

        (string, string, string?, string?, WebGpuDeviceInfo?, IDisposable?) Refuse(string reason)
        {
            if (!quiet)
                gpu.Log($"  Warning: WebGPU not used for {subject} ({reason}); using CPU.");
            return (name, "cpu", null, reason, null, null);
        }

        if (request.PowerPreference == "low-power")
            return Refuse("integrated graphics are not used");
        if (precondition?.Invoke() is { } blocked)
            return Refuse(blocked);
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
        return (name, "webgpu", discrete.Description ?? discrete.Vendor, null, discrete, lease);
    }
}

/// <summary>
/// One secondary user's hold on WebGPU: the gate lease, its share of the crash marker, the count of successful runs after which the marker goes
/// ("proven"), and the way out when the session fails.
/// </summary>
internal sealed class WebGpuUse : IDisposable
{
    /// <summary>Runs after which WebGPU counts as working for this user and its marker share is removed.</summary>
    internal const int RunsUntilProven = 4;

    private readonly IGuardedWebGpu _gpu;
    private readonly string _subject;
    private readonly bool _quiet;
    private IDisposable? _lease;
    private int _armed;
    private int _runs;

    public WebGpuUse(IGuardedWebGpu gpu, IDisposable lease, string subject, bool quiet)
    {
        _gpu = gpu;
        _lease = lease;
        _subject = subject;
        _quiet = quiet;
    }

    /// <summary>Records the start of a WebGPU session in the crash marker (before it exists).</summary>
    public void Arm()
    {
        if (Interlocked.Exchange(ref _armed, 1) == 0)
            _gpu.Arm();
    }

    /// <summary>A run succeeded; the marker share goes after <see cref="RunsUntilProven"/>.</summary>
    public void RunSucceeded()
    {
        if (Volatile.Read(ref _armed) == 1 && Interlocked.Increment(ref _runs) >= RunsUntilProven)
            Disarm();
    }

    /// <summary>The session failed: one warning, WebGPU closed for the process, marker share and lease given back.</summary>
    public void GiveUp(string reason)
    {
        if (!_quiet)
            _gpu.Log($"  Warning: WebGPU failed for {_subject} ({reason}); using CPU.");
        _gpu.ReportFailure(reason);
        Dispose();
    }

    private void Disarm()
    {
        if (Interlocked.Exchange(ref _armed, 0) == 1)
            _gpu.Disarm();
    }

    /// <summary>A clean close: marker share and lease are given back.</summary>
    public void Dispose()
    {
        Disarm();
        Interlocked.Exchange(ref _lease, null)?.Dispose();
    }
}
