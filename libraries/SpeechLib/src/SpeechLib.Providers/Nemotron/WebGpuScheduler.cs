namespace SpeechLib.Nemotron;

/// <summary>How the WebGPU sessions of one process share the plugin's device.</summary>
internal enum WebGpuSharing
{
    /// <summary>One WebGPU user at a time (the first design): every other session runs on the CPU.</summary>
    Exclusive,

    /// <summary>Any number of WebGPU sessions, but every run and every session creation goes through <see cref="WebGpuScheduler"/>, one at a time.</summary>
    Serialized,

    /// <summary>EXPERIMENT ONLY (control group of the crash measurements): any number of sessions, runs not synchronised. Known to crash.</summary>
    Unsynchronized,
}

/// <summary>Who is asking for the GPU: the speech recognizer's encoder is on the real-time path and goes first.</summary>
internal enum WebGpuPriority
{
    /// <summary>The ASR encoder.</summary>
    Primary,

    /// <summary>Diarizer steps, speaker embeddings: they wait for a primary run that is waiting.</summary>
    Secondary,
}

/// <summary>
/// Serialises the work of all WebGPU sessions of the process (creation, warm-up, every <c>Run</c>): at most one call is inside the plugin at any
/// time, and a waiting <see cref="WebGpuPriority.Primary"/> call goes before every waiting secondary one.
/// </summary>
/// <remarks>
/// Hypothesis of this design: the crashes of two concurrent WebGPU recognizers came from concurrent calls into the plugin's one Dawn device,
/// not from the existence of two sessions. Measured in <c>docs/research/asr/voice-library-phase2-embedder.md</c> (section 10).
/// A call that is not on WebGPU never takes the lock.
/// </remarks>
internal sealed class WebGpuScheduler
{
    /// <summary>Environment variable that chooses the sharing mode: <c>serial</c> (default), <c>exclusive</c> or <c>free</c> (experiments only).</summary>
    internal const string SharingVariable = "SPEECHLIB_WEBGPU_SHARING";

    /// <summary>The scheduler of this process.</summary>
    public static WebGpuScheduler Shared { get; } = new(ParseSharing(Environment.GetEnvironmentVariable(SharingVariable)));

    private readonly object _sync = new();
    private bool _busy;
    private int _primaryWaiting;
    private long _waits;
    private long _waitTicks;
    private long _calls;

    /// <summary>A scheduler with an explicit mode (tests, experiments).</summary>
    public WebGpuScheduler(WebGpuSharing sharing) => Sharing = sharing;

    /// <summary>The mode.</summary>
    public WebGpuSharing Sharing { get; }

    /// <summary>
    /// Parses the value of <see cref="SharingVariable"/>. Unset or unknown is <see cref="WebGpuSharing.Serialized"/> (the design chosen by the
    /// measurements: 0 crashes in 15 runs, against 5 of 5 without synchronisation); <c>exclusive</c> brings back the one-user-at-a-time gate.
    /// </summary>
    internal static WebGpuSharing ParseSharing(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "exclusive" => WebGpuSharing.Exclusive,
        "free" or "unsynchronized" => WebGpuSharing.Unsynchronized,
        _ => WebGpuSharing.Serialized,
    };

    /// <summary>Calls that went through the lock and how long they waited in total (diagnostics of the measurements).</summary>
    public (long Calls, long Waits, TimeSpan Waited) Stats
    {
        get
        {
            lock (_sync)
                return (_calls, _waits, TimeSpan.FromTicks(_waitTicks));
        }
    }

    /// <summary>Runs <paramref name="work"/>; when <paramref name="onWebGpu"/> and the mode is <see cref="WebGpuSharing.Serialized"/> only while no other WebGPU call is inside the plugin.</summary>
    public T Run<T>(WebGpuPriority priority, bool onWebGpu, Func<T> work)
    {
        if (!onWebGpu || Sharing != WebGpuSharing.Serialized)
            return work();

        Enter(priority);
        try
        {
            return work();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Same for work without a result.</summary>
    public void Run(WebGpuPriority priority, bool onWebGpu, Action work) =>
        Run<object?>(priority, onWebGpu, () =>
        {
            work();
            return null;
        });

    private void Enter(WebGpuPriority priority)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        bool waited = false;
        lock (_sync)
        {
            if (priority == WebGpuPriority.Primary)
                _primaryWaiting++;
            while (_busy || (priority == WebGpuPriority.Secondary && _primaryWaiting > 0))
            {
                waited = true;
                Monitor.Wait(_sync);
            }
            if (priority == WebGpuPriority.Primary)
                _primaryWaiting--;
            _busy = true;
            _calls++;
            if (waited)
            {
                _waits++;
                _waitTicks += (long)((System.Diagnostics.Stopwatch.GetTimestamp() - start) * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
            }
        }
    }

    private void Exit()
    {
        lock (_sync)
        {
            _busy = false;
            Monitor.PulseAll(_sync);
        }
    }
}
