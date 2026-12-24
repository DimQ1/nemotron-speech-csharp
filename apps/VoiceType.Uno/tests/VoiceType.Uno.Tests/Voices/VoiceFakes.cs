using SpeechLib.Diarization;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Tests.Voices;

/// <summary>
/// Voices without a model: a "voice" is an integer; the audio fake writes it into every sample (0.01 * (id + 1)) and the embedder fake
/// turns the mean sample back into a vector that is close to the basis vector of that voice (tiny deterministic noise), so cosines
/// between the same voice are about 1 and between different voices about 0.
/// </summary>
internal static class VoiceFakes
{
    public const int Dim = 16;

    public static float[] Vector(int voice, double noise = 0.0, int seed = 0)
    {
        var v = new float[Dim];
        v[voice % Dim] = 1f;
        var rng = new Random(seed * 31 + voice);
        for (var i = 0; i < Dim; i++)
            v[i] += (float)((rng.NextDouble() - 0.5) * noise);
        return VoiceMath.Normalize(v);
    }

    /// <summary>A vector with the given cosine to <see cref="Vector"/> of <paramref name="voice"/> (the rest goes to another axis).</summary>
    public static float[] AtCosine(int voice, double cosine, int otherAxis = 15)
    {
        var v = new float[Dim];
        v[voice % Dim] = (float)cosine;
        v[otherAxis % Dim] += (float)Math.Sqrt(1 - cosine * cosine);
        return VoiceMath.Normalize(v);
    }

    public static VoiceVector Stored(string space, float[] vector, double seconds = 15, string? source = null) => new()
    {
        Space = space, Data = VoiceMath.Encode(vector), Seconds = seconds, AddedAt = DateTimeOffset.UnixEpoch, Source = source,
    };

    public static SpeakerModelProfile Profile(string id = "fake-model", int version = 1) =>
        new(id, version, id + "-onnx", id, Dim, SpeakerFeatureKind.ThreeDSpeaker, SpeakerThresholdRule.CamPlus);
}

internal sealed class FakeVoiceEmbedder(SpeakerModelProfile profile) : IVoiceEmbedder
{
    public int Batches;
    public int Windows;
    public bool Disposed;

    public SpeakerModelProfile Profile => profile;

    public IReadOnlyList<float[]?> EmbedBatch(IReadOnlyList<float[]> windows)
    {
        Batches++;
        Windows += windows.Count;
        return windows.Select(w =>
        {
            if (w.Length < 8000)
                return null;
            var voice = (int)Math.Round(w.Average() / 0.01) - 1;
            return (float[]?)VoiceFakes.Vector(voice);
        }).ToList();
    }

    public void Dispose() => Disposed = true;
}

internal sealed class FakeVoiceEmbedderFactory(SpeakerModelProfile? profile) : IVoiceEmbedderFactory
{
    public SpeakerModelProfile? Profile { get; set; } = profile;
    public int Created;

    /// <summary>Models that are on the disk but not selected (the one before a switch).</summary>
    public List<SpeakerModelProfile> Others { get; } = [];

    public SpeakerModelProfile? ActiveProfile => Profile;
    public IReadOnlyList<SpeakerModelProfile> Installed => Profile is null ? [] : [Profile, .. Others];

    public IVoiceEmbedder? Create()
    {
        if (Profile is null)
            return null;
        Created++;
        return new FakeVoiceEmbedder(Profile);
    }

    public IVoiceEmbedder? Create(string space) => Installed.FirstOrDefault(p => p.Space == space) is { } profile ? new FakeVoiceEmbedder(profile) : null;

    public VoiceType.Uno.History.IChannelEmbedder? CreateLive() => null;
}

/// <summary>The audio of a recording: at every second the voice of <c>speakerAt</c> (the sample value encodes it).</summary>
internal sealed class FakeVoiceAudio(Func<double, int> voiceAt) : IVoiceAudioReader
{
    public int Reads;

    public float[] Read(IReadOnlyList<SpeechRange> pieces)
    {
        Reads++;
        var samples = new List<float>();
        foreach (var p in pieces)
        {
            var n = (int)Math.Round(p.Length * 16000);
            var voice = voiceAt((p.Start + p.End) / 2);
            samples.AddRange(Enumerable.Repeat(0.01f * (voice + 1), n));
        }
        return [.. samples];
    }

    public void Dispose()
    {
    }
}
