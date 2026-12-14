namespace SpeechLib.Diarization;

/// <summary>Where a speaker-embedding model runs and why.</summary>
/// <param name="Requested">What the caller asked for (<c>cpu</c> when nothing).</param>
/// <param name="Effective"><c>cpu</c> or <c>webgpu</c>.</param>
/// <param name="Adapter">The graphics card when <paramref name="Effective"/> is <c>webgpu</c>.</param>
/// <param name="Reason">Why a WebGPU request fell back to the CPU: one line for the user.</param>
public sealed record SpeakerEmbedderProvider(string Requested, string Effective, string? Adapter, string? Reason)
{
    /// <summary>The CPU, as asked.</summary>
    public static SpeakerEmbedderProvider Cpu { get; } = new("cpu", "cpu", null, null);
}
