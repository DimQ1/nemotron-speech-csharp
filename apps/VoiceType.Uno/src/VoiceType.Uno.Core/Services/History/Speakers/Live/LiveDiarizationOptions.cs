using SpeechLib.Diarization;

namespace VoiceType.Uno.History;

/// <summary>How the live stage runs the diarizer (design §10.7).</summary>
public sealed record LiveDiarizerOptions
{
    /// <summary>Config key of the preset (<see cref="DiarizationConfig.ConfigKey"/>).</summary>
    public string Preset { get; init; } = LiveDiarizationDefaults.Preset;

    /// <summary>Intra-op threads of the step graph.</summary>
    public int Threads { get; init; } = LiveDiarizationDefaults.DesktopThreads;

    /// <summary>ONNX Runtime workers park between kernels instead of spin-waiting (less CPU time next to the ASR).</summary>
    public bool DisableThreadSpinning { get; init; } = true;

    /// <summary>
    /// The model does not run on chunks of long silence or room tone (the speaker timeline is the same: no speaker; the first chunk with
    /// anything over the noise floor runs the model again). Without it the diarizer cost 0.75 to 1 core in a recording nobody speaks in.
    /// </summary>
    public bool SkipQuietChunks { get; init; } = true;
}

/// <summary>Defaults of the live stage, chosen from the measurements in docs/research/asr/live-diarization-phase1.md.</summary>
public static class LiveDiarizationDefaults
{
    /// <summary>Preset of the live stage on a desktop: 1.12 s buffer, FIFO 80; about half the cost of <c>low_latency</c> at the same DER.</summary>
    public const string Preset = "ncpp_v3_streaming";

    /// <summary>Intra-op threads of the step graph on a desktop.</summary>
    public const int DesktopThreads = 4;

    /// <summary>
    /// Audio that may wait for the diarizer before the stage gives up (design §10.7: "queue longer than 3 s"): the labels
    /// pause and the offline run after Stop adds them.
    /// </summary>
    public const double MaxLagSeconds = 3.0;

    /// <summary>The model load takes a moment while audio keeps arriving; the queue may grow this far during it.</summary>
    public const double LoadGraceSeconds = 20.0;
}

/// <summary>Everything the stage and its session need that varies per recording.</summary>
public sealed record LiveDiarizationOptions
{
    public LiveDiarizerOptions Diarizer { get; init; } = new();

    /// <summary>Queue length (seconds of audio waiting for the diarizer) that stops the stage.</summary>
    public double MaxLagSeconds { get; init; } = LiveDiarizationDefaults.MaxLagSeconds;

    /// <summary>Queue length allowed while the model is still loading.</summary>
    public double LoadGraceSeconds { get; init; } = LiveDiarizationDefaults.LoadGraceSeconds;

    /// <summary>Sample rate of the audio the stage is fed; the diarizer needs 16 kHz.</summary>
    public int SampleRate { get; init; } = DiarizationConfig.SampleRate;

    /// <summary>
    /// INTERNAL, off for users: also embed the exclusive speech of every channel with the speaker-embedding model while the
    /// stage runs, to prove what phase 3 (live names) would cost. Set only by a debug environment variable.
    /// </summary>
    public IChannelEmbedder? ChannelEmbedder { get; init; }
}

/// <summary>A loaded diarizer in streaming mode, one per live recording. Disposing unloads the model.</summary>
public interface ILiveDiarizerSession : IDiarizer
{
    /// <summary>Geometry as the run file stores it.</summary>
    DiarizationModeInfo Mode { get; }

    /// <summary>The execution provider actually in use.</summary>
    string ExecutionProvider { get; }
}

/// <summary>Creates the streaming diarizer of the live stage; faked in tests.</summary>
public interface ILiveDiarizerFactory
{
    ILiveDiarizerSession CreateLive(DiarizerModelRef model, LiveDiarizerOptions options);
}

/// <summary>Embeds a stretch of 16 kHz audio into a voice vector (the speaker-embedding model); null when it is too short.</summary>
public interface IChannelEmbedder : IDisposable
{
    SpeakerEmbedding? Embed(ReadOnlySpan<float> samples16k);
}

/// <summary><see cref="IChannelEmbedder"/> over <see cref="SpeakerEmbedder"/>.</summary>
public sealed class SpeakerEmbedderAdapter(SpeakerEmbedder embedder) : IChannelEmbedder
{
    public SpeakerEmbedding? Embed(ReadOnlySpan<float> samples16k) => embedder.Embed(samples16k);

    public void Dispose() => embedder.Dispose();
}
