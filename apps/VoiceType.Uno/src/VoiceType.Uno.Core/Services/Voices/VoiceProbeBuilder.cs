using SpeechLib.Diarization;

namespace VoiceType.Uno.Voices;

/// <summary>Embeds 16 kHz audio into voice vectors (the speaker-embedding model); one instance per job, disposed by the caller.</summary>
public interface IVoiceEmbedder : IDisposable
{
    /// <summary>The model: its vector space and thresholds.</summary>
    SpeakerModelProfile Profile { get; }

    /// <summary>Unit vectors of equal-length windows (null for a window the model cannot use: too short).</summary>
    IReadOnlyList<float[]?> EmbedBatch(IReadOnlyList<float[]> windows);

    /// <summary>
    /// Unit vector of one reply, however short: good enough to tell the people of ONE recording apart, not to recognise somebody
    /// from the library (that takes <see cref="VoiceSpeech.MinWindowSeconds"/>).
    /// </summary>
    float[]? EmbedReply(float[] speech) => EmbedBatch([speech])[0];
}

/// <summary>Reads stretches of a recording as 16 kHz mono floats. Audio is only ever held in memory for the length of one job.</summary>
public interface IVoiceAudioReader : IDisposable
{
    /// <summary>The samples of <paramref name="pieces"/> one after the other (pieces outside the recording give nothing).</summary>
    float[] Read(IReadOnlyList<SpeechRange> pieces);
}

/// <summary><see cref="IVoiceEmbedder"/> over <see cref="SpeakerEmbedder"/>.</summary>
public sealed class SpeakerVoiceEmbedder(SpeakerEmbedder embedder) : IVoiceEmbedder
{
    public SpeakerModelProfile Profile => embedder.Profile;

    public IReadOnlyList<float[]?> EmbedBatch(IReadOnlyList<float[]> windows) =>
        embedder.EmbedBatch(windows).Select(e => e?.Vector).ToList();

    public float[]? EmbedReply(float[] speech) => embedder.Embed(speech, minSamples: 1)?.Vector;

    public void Dispose() => embedder.Dispose();
}

/// <summary>Turns the speech ranges of one speaker into a <see cref="VoiceProbe"/>: windows of 3 s, embedded, averaged.</summary>
public static class VoiceProbeBuilder
{
    /// <summary>Windows per model run.</summary>
    public const int BatchSize = 8;

    /// <summary>Speech the enrolment of one recording uses at most (20 windows of 3 s: about 0.7 s of work for CAM++).</summary>
    public const double EnrolBudgetSeconds = 60;

    /// <summary>Speech a recognition probe uses at most.</summary>
    public const double IdentifyBudgetSeconds = 30;

    /// <summary>
    /// A window further than this (cosine) from the mean of the speaker's windows is somebody else's words or noise the detection gave them: it is left out, so a
    /// remembered voice is made of one person's speech.
    /// </summary>
    public const double MinWindowCosine = 0.4;

    /// <summary>
    /// The probe of <paramref name="ranges"/>, or null when no window could be embedded. <see cref="VoiceProbe.Seconds"/> is the
    /// speech that was embedded.
    /// </summary>
    public static VoiceProbe? Build(
        string key, IReadOnlyList<SpeechRange> ranges, double budgetSeconds, IVoiceAudioReader audio, IVoiceEmbedder embedder,
        CancellationToken cancellationToken = default)
    {
        var windows = VoiceSpeech.Windows(ranges, budgetSeconds);
        if (windows.Count == 0)
            return null;

        var vectors = new List<(float[] Vector, double Seconds)>();
        // Windows of equal length go through the model together; the odd short one alone.
        var samples = windows.Select(w => (Window: w, Audio: audio.Read(w.Pieces))).Where(x => x.Audio.Length > 0).ToList();
        foreach (var group in samples.GroupBy(x => x.Audio.Length))
        {
            foreach (var chunk in group.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var embedded = embedder.EmbedBatch(chunk.Select(x => x.Audio).ToList());
                for (var i = 0; i < chunk.Length; i++)
                {
                    if (embedded[i] is { } v)
                        vectors.Add((v, chunk[i].Window.Seconds));
                }
            }
        }
        var centroid = VoiceMath.Centroid(vectors.Select(x => (x.Vector, 1.0)));
        for (var round = 0; round < 2 && centroid is not null && vectors.Count > 2; round++)
        {
            var kept = vectors.Where(x => VoiceMath.Cosine(x.Vector, centroid) >= MinWindowCosine).ToList();
            if (kept.Count == 0 || kept.Count == vectors.Count)
                break;
            vectors = kept;
            centroid = VoiceMath.Centroid(vectors.Select(x => (x.Vector, 1.0)));
        }
        return centroid is null ? null : new VoiceProbe(key, centroid, vectors.Sum(x => x.Seconds), vectors.Count);
    }
}
