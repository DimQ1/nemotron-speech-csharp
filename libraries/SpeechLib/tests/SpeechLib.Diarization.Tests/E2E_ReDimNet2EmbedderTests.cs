using System.Text.Json;

namespace SpeechLib.Diarization.Tests;

/// <summary>
/// ReDimNet2+ and ReDimNet2 b3 (one ONNX graph each, raw waveform in, 8-bit convolutions) through the C# embedder against vectors PyTorch made with the authors'
/// code and weights (<c>tools/converters/ReDimNet2/export.py --reference</c>). Skipped without the model folders (<c>SPEECHLIB_REDIMNET2_MODELS</c> = the folder that
/// holds <c>redimnet2-plus-onnx</c> and <c>redimnet2-b3-onnx</c>, or <c>&lt;models&gt;/diarization</c>).
/// </summary>
public sealed class E2E_ReDimNet2EmbedderTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly SpeakerModelProfile[] Profiles = [SpeakerModelProfiles.ReDimNet2Plus, SpeakerModelProfiles.ReDimNet2B3];

    internal static string? Folder(SpeakerModelProfile profile)
    {
        if (Environment.GetEnvironmentVariable("SPEECHLIB_REDIMNET2_MODELS") is { Length: > 0 } env && Directory.Exists(Path.Combine(env, profile.FolderName)))
            return Path.Combine(env, profile.FolderName);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "models", "diarization", profile.FolderName);
            if (Directory.Exists(path))
                return path;
        }
        return null;
    }

    internal static string? Missing() => Profiles.FirstOrDefault(p => Folder(p) is null)?.FolderName;

    private static float[] Audio(string clip) => SpeakerModel.ReadWav16(Path.Combine(AppContext.BaseDirectory, "Data", "hybrid", clip + ".wav"));

    private static SpeakerEmbedder Load(string id) =>
        SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = Folder(SpeakerModelProfiles.ById(id)!)! });

    public static IEnumerable<object[]> Ids() => Profiles.Select(p => new object[] { p.Id });

    [ReDimNet2Theory]
    [MemberData(nameof(Ids))]
    public void Embed_ShouldMatchPyTorch(string id)
    {
        using var embedder = Load(id);
        Assert.Equal(id, embedder.Profile.Id);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "redimnet2", id + ".json")));
        foreach (var clip in new[] { "1s_ru_0", "3s_en_1", "3s_ru_0", "5s_en_1", "5s_ru_0", "quiet_3s" })
        {
            var e = embedder.Embed(Audio(clip));
            Assert.NotNull(e);
            var reference = doc.RootElement.GetProperty(clip).EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
            Assert.Equal(reference.Length, e.Vector.Length);
            var cosine = SpeakerEmbedding.Cosine(e, new SpeakerEmbedding(e.ModelId, reference, 0));
            output.WriteLine($"{id} {clip}: cosine {cosine:F5}");
            Assert.True(cosine >= 0.985f, $"{clip}: cosine {cosine}");          // 8 bits: 0.997 to 0.999 on average, 0.991 at the worst of 500 windows
        }
    }

    [ReDimNet2Theory]
    [MemberData(nameof(Ids))]
    public void EmbedBatch_ShouldEqualSingleEmbeds(string id)
    {
        using var embedder = Load(id);
        var wav = Audio("5s_ru_0");
        var windows = Enumerable.Range(0, 3).Select(i => wav.AsSpan(i * 8000, 48000).ToArray()).ToList();
        var batch = embedder.EmbedBatch(windows);
        for (var i = 0; i < windows.Count; i++)
            Assert.True(SpeakerEmbedding.Cosine(embedder.Embed(windows[i])!, batch[i]!) >= 0.99999f);
    }

    [ReDimNet2Theory]
    [MemberData(nameof(Ids))]
    public void Vectors_ShouldTellTwoPeopleApart(string id)
    {
        using var embedder = Load(id);
        SpeakerEmbedding Of(string clip) => embedder.Embed(Audio(clip))!;
        var (a3, a5, b3) = (Of("3s_ru_0"), Of("5s_ru_0"), Of("3s_en_1"));
        Assert.True(SpeakerEmbedding.Cosine(a3, a5) > SpeakerEmbedding.Cosine(a3, b3) + 0.3f);
    }
}

/// <summary>Skipped unless both model folders are found.</summary>
public sealed class ReDimNet2TheoryAttribute : TheoryAttribute
{
    public ReDimNet2TheoryAttribute()
    {
        if (E2E_ReDimNet2EmbedderTests.Missing() is { } folder)
            Skip = $"Model folder not found: set SPEECHLIB_REDIMNET2_MODELS or put {folder} under <models>/diarization.";
    }
}
