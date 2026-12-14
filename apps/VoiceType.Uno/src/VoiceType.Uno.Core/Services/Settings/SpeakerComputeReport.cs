using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Services;

/// <summary>Why a speaker model runs on the processor although the graphics card was wanted (or not wanted at all).</summary>
public enum SpeakerComputeReason
{
    /// <summary>The graphics card is in use, or the processor was chosen.</summary>
    None,

    /// <summary>No discrete adapter (the Intel integrated GPU measured slower than the CPU), or WebGPU is not available on this machine.</summary>
    NoDiscreteAdapter,

    /// <summary>The graphics card is busy with something that has priority (speech recognition) and the design does not share it.</summary>
    GpuBusy,

    /// <summary>The graphics card was tried and failed; it stays off for this session.</summary>
    Failed,

    /// <summary>WebGPU stopped the process last time: the processor is used until the stale marker is cleared.</summary>
    CrashMarker,

    /// <summary>The model files the graphics card needs (the fp32 diarizer graph) are not installed.</summary>
    ModelMissing,

    /// <summary>A phone: the graphics card is never used for speaker detection.</summary>
    Unsupported,
}

/// <summary>What one component (the diarizer or the voice model) is running on.</summary>
/// <param name="Detail">The library's own one-line reason (English, for logs and a tooltip), null when nothing was refused.</param>
public sealed record SpeakerComputeOutcome(string Component, bool OnGpu, SpeakerComputeReason Reason, string? Adapter = null, string? Detail = null);

/// <summary>
/// The last compute each speaker component got, for the one-line status under the compute setting. Written by the factories that create the
/// diarizer and the voice model, read by Settings; process-wide, thread-safe.
/// </summary>
public static class SpeakerComputeReport
{
    public const string Diarizer = "diarizer";
    public const string VoiceModel = "voice";

    private static readonly Lock s_gate = new();
    private static readonly Dictionary<string, SpeakerComputeOutcome> s_latest = [];

    /// <summary>Raised after every report (any thread).</summary>
    public static event Action? Changed;

    /// <summary>
    /// The outcome of a library provider result (<c>DiarizationProvider</c> / <c>SpeakerEmbedderProvider</c>): the one-line reason the library gives
    /// is mapped to a reason code, so the Settings line can be shown in the interface language. Unknown text counts as a failure.
    /// </summary>
    public static SpeakerComputeOutcome FromProvider(string component, bool onGpu, string? reason, string? adapter)
    {
        if (onGpu)
            return new SpeakerComputeOutcome(component, true, SpeakerComputeReason.None, adapter, null);
        return new SpeakerComputeOutcome(component, false, ReasonOf(reason), null, reason);
    }

    /// <summary>Maps a library reason line to a code (keywords of the refusals in <c>WebGpuGuard</c>, the gate and the diarizer).</summary>
    public static SpeakerComputeReason ReasonOf(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return SpeakerComputeReason.None;
        var r = reason.ToLowerInvariant();
        if (r.Contains("not installed"))
            return SpeakerComputeReason.ModelMissing;
        if (r.Contains("stays off until") || r.Contains("marker") || r.Contains("stopped the process"))
            return SpeakerComputeReason.CrashMarker;
        if (r.Contains("failed"))
            return SpeakerComputeReason.Failed;
        if (r.Contains("discrete") || r.Contains("integrated") || r.Contains("not available") || r.Contains("no webgpu"))
            return SpeakerComputeReason.NoDiscreteAdapter;
        if (r.Contains("priority") || r.Contains("already uses") || r.Contains("currently uses") || r.Contains("another"))
            return SpeakerComputeReason.GpuBusy;
        return SpeakerComputeReason.Failed;
    }

    public static void Report(SpeakerComputeOutcome outcome)
    {
        lock (s_gate)
            s_latest[outcome.Component] = outcome;
        Changed?.Invoke();
    }

    public static IReadOnlyList<SpeakerComputeOutcome> Latest()
    {
        lock (s_gate)
            return s_latest.Values.OrderBy(o => o.Component, StringComparer.Ordinal).ToList();
    }

    public static void Clear()
    {
        lock (s_gate)
            s_latest.Clear();
        Changed?.Invoke();
    }

    /// <summary>One line: <c>Running on the graphics card: NVIDIA ...</c> or <c>Running on the processor: no discrete graphics card.</c>; empty before anything ran.</summary>
    public static string Line()
    {
        var all = Latest();
        if (all.Count == 0)
            return "";
        if (all.Any(o => o.OnGpu))
        {
            var adapter = all.First(o => o.OnGpu).Adapter;
            var names = string.Join(", ", all.Where(o => o.OnGpu).Select(o => ComponentName(o.Component)));
            return Loc.F("SpeakerCompute.Status.Gpu", names, adapter ?? "");
        }
        // Several reasons: the first one that is not "just the processor" tells the most.
        var reason = all.Select(o => o.Reason).FirstOrDefault(r => r != SpeakerComputeReason.None);
        return reason == SpeakerComputeReason.None ? Loc.T("SpeakerCompute.Status.Cpu") : Loc.F("SpeakerCompute.Status.CpuBecause", ReasonText(reason));
    }

    public static string ComponentName(string component) =>
        component == VoiceModel ? Loc.T("SpeakerCompute.Component.Voice") : Loc.T("SpeakerCompute.Component.Diarizer");

    public static string ReasonText(SpeakerComputeReason reason) => reason switch
    {
        SpeakerComputeReason.NoDiscreteAdapter => Loc.T("SpeakerCompute.Reason.NoDiscreteAdapter"),
        SpeakerComputeReason.GpuBusy => Loc.T("SpeakerCompute.Reason.GpuBusy"),
        SpeakerComputeReason.Failed => Loc.T("SpeakerCompute.Reason.Failed"),
        SpeakerComputeReason.CrashMarker => Loc.T("SpeakerCompute.Reason.CrashMarker"),
        SpeakerComputeReason.ModelMissing => Loc.T("SpeakerCompute.Reason.ModelMissing"),
        SpeakerComputeReason.Unsupported => Loc.T("SpeakerCompute.Reason.Unsupported"),
        _ => "",
    };
}
