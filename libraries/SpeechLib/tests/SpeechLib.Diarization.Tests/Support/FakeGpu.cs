using Microsoft.ML.OnnxRuntime;

namespace SpeechLib.Diarization.Tests;

/// <summary>A fake machine for the guarded WebGPU users (embedder, diarizer): adapters, gate, marker and session creation, no plugin, no GPU.</summary>
internal sealed class FakeGpu : IGuardedWebGpu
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

    public int Scheduled;
    public T Schedule<T>(Func<T> work)
    {
        Scheduled++;
        return work();
    }

    void IGuardedWebGpu.Log(string message) => Log.Add(message);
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

