namespace SpeechLib.Nemotron;

/// <summary>
/// Lets at most one recognizer at a time use the WebGPU execution provider in this process; every other one runs on the CPU.
/// </summary>
/// <remarks>
/// <para>Measured: two recognizers with a WebGPU session each, running on two threads of one process, crashed or hung in three
/// of three runs (fail-fast 0xC0000409, heap corruption 0xC0000374, a hang); two processes sharing the GPU were fine, and so is
/// one recognizer used from different threads one after another. The plugin is not safe for concurrent use of its shared
/// device, and the apps do create a second recognizer next to a live one (the History offline job, the second engine of
/// <c>TranscribeWords</c>, benchmarks).</para>
/// <para>A holder that never disposes its recognizer does not block the process for good: the <see cref="Lease"/> has a
/// finalizer that gives the gate back.</para>
/// <para><see cref="ReportFailure"/> closes the gate for the rest of the process: a WebGPU session that failed to be created or
/// to run will not work better for the next recognizer, which would only pay the same seconds and warnings again.</para>
/// </remarks>
internal sealed class WebGpuProcessGate
{
    /// <summary>The gate of this process, shared by every recognizer.</summary>
    public static WebGpuProcessGate Shared { get; } = new(WebGpuScheduler.Shared.Sharing);

    private readonly object _sync = new();
    private readonly WebGpuSharing _sharing;
    private int _holders;
    private bool _primaryHeld;
    private string? _failure;
    private bool _primaryInterest;

    /// <summary>A gate with an explicit sharing mode (tests); <see cref="Shared"/> follows <c>SPEECHLIB_WEBGPU_SHARING</c>.</summary>
    public WebGpuProcessGate(WebGpuSharing sharing = WebGpuSharing.Exclusive) => _sharing = sharing;

    private bool Exclusive => _sharing == WebGpuSharing.Exclusive;

    /// <summary>True while a <see cref="Lease"/> is out.</summary>
    public bool IsHeld
    {
        get { lock (_sync) return _holders > 0; }
    }

    /// <summary>True once the ASR encoder asked for WebGPU in this process (<see cref="DeclarePrimaryInterest"/>).</summary>
    public bool HasPrimaryInterest
    {
        get { lock (_sync) return _primaryInterest; }
    }

    /// <summary>
    /// The ASR encoder (the primary user) asked for WebGPU: from now on a <b>secondary</b> user (the speaker-embedding model) is
    /// refused, whether or not the encoder got the gate, so that the ASR can never lose its GPU to a helper that started first.
    /// </summary>
    public void DeclarePrimaryInterest()
    {
        lock (_sync)
            _primaryInterest = true;
    }

    /// <summary>
    /// Takes the gate for a secondary user (speaker embeddings): refused while the gate is held or closed, and for the rest of the
    /// process once the ASR asked for WebGPU. A secondary lease is held only as long as its owner uses the GPU.
    /// </summary>
    public Lease? TryAcquireSecondary(out string? refusal)
    {
        lock (_sync)
        {
            if (_failure is not null)
            {
                refusal = $"WebGPU failed earlier in this process ({_failure})";
                return null;
            }
            if (Exclusive && _primaryInterest)
            {
                refusal = "the speech recognizer asked for WebGPU in this process and keeps priority";
                return null;
            }
            if (Exclusive && _holders > 0)
            {
                refusal = _primaryHeld
                    ? "the speech recognizer in this process uses WebGPU and keeps priority"
                    : "another speaker model in this process already uses WebGPU (one at a time)";
                return null;
            }
            _holders++;
            refusal = null;
            return new Lease(this, primary: false);
        }
    }

    /// <summary>Takes the gate, or says why it is closed.</summary>
    /// <param name="refusal">The reason when no lease was given.</param>
    /// <returns>The lease to dispose with the recognizer; null when the gate is held or closed.</returns>
    public Lease? TryAcquire(out string? refusal)
    {
        lock (_sync)
        {
            if (_failure is not null)
            {
                refusal = $"WebGPU failed earlier in this process ({_failure})";
                return null;
            }
            if (Exclusive && _holders > 0)
            {
                refusal = _primaryHeld
                    ? "another recognizer in this process already uses WebGPU (concurrent WebGPU recognizers crash)"
                    : "a speaker model in this process currently uses WebGPU (concurrent WebGPU sessions crash)";
                return null;
            }
            if (!Exclusive && _primaryHeld)
            {
                refusal = "another recognizer in this process already uses WebGPU";
                return null;
            }

            _holders++;
            _primaryHeld = true;
            refusal = null;
            return new Lease(this, primary: true);
        }
    }

    /// <summary>Closes the gate: later <see cref="TryAcquire"/> calls are refused with <paramref name="reason"/> (the first reason is kept).</summary>
    public void ReportFailure(string reason)
    {
        lock (_sync)
            _failure ??= reason;
    }

    private void Release(bool primary)
    {
        lock (_sync)
        {
            if (_holders > 0)
                _holders--;
            if (primary)
                _primaryHeld = false;
        }
    }

    /// <summary>Proof that the holder is a WebGPU user of the process; disposing it (or collecting it) hands its place back.</summary>
    public sealed class Lease : IDisposable
    {
        private WebGpuProcessGate? _gate;
        private readonly bool _primary;

        internal Lease(WebGpuProcessGate gate, bool primary)
        {
            _gate = gate;
            _primary = primary;
        }

        /// <summary>Gives the place back; repeated calls do nothing.</summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref _gate, null)?.Release(_primary);
            GC.SuppressFinalize(this);
        }

        ~Lease() => Interlocked.Exchange(ref _gate, null)?.Release(_primary);
    }
}
