using System.Text.Json;

namespace SpeechLib.Diarization.Tests;

/// <summary>
/// ReDimNet2 (one ONNX graph, raw waveform in) through the C# embedder against vectors PyTorch made with the authors' code
/// (<c>tools/converters/ReDimNet2/export.py --reference</c>). Skipped without the model folder (<c>SPEECHLIB_B3_MODEL</c>, or the folder of the profile under
/// <c>&lt;models&gt;/diarization</c>).
/// </summary>
public sealed class E2E_ReDimNet2EmbedderTests(Xunit.Abstractions.ITestOutputHelper output)
{
    internal static string? Folder()
    {
        if (Environment.GetEnvironmentVariable("SPEECHLIB_B3_MODEL") is { Length: > 0 } env && Directory.Exists(env))
            return env;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "models", "diarization", SpeakerModelProfiles.ReDimNet2B3.FolderName);
            if (Directory.Exists(path))
                return path;
        }
        return null;
    }

    private static string Wav(string clip) => Path.Combine(AppContext.BaseDirectory, "Data", "hybrid", clip + ".wav");

    private static SpeakerEmbedder Load() => SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = Folder()! });

    public static IEnumerable<object[]> Clips() =>
        new[] { "1s_ru_0", "3s_en_1", "3s_ru_0", "5s_en_1", "5s_ru_0", "quiet_3s" }.Select(c => new object[] { c });

    [ReDimNet2Theory]
    [MemberData(nameof(Clips))]
    public void Embed_ShouldMatchPyTorch(string clip)
    {
        using var embedder = Load();
        var e = embedder.Embed(SpeakerModel.ReadWav16(Wav(clip)));

        Assert.NotNull(e);
        Assert.Same(SpeakerModelProfiles.ReDimNet2B3, embedder.Profile);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "redimnet2", "b3_expected.json")));
        var reference = doc.RootElement.GetProperty(clip).EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
        Assert.Equal(reference.Length, e!.Vector.Length);
        var cosine = SpeakerEmbedding.Cosine(e, new SpeakerEmbedding(e.ModelId, reference, 0));
        output.WriteLine($"{clip}: cosine {cosine:F7}");
        Assert.True(cosine >= 0.9999f, $"{clip}: cosine {cosine}");
    }

    [ReDimNet2Fact]
    public void EmbedBatch_ShouldEqualSingleEmbeds()
    {
        using var embedder = Load();
        var wav = SpeakerModel.ReadWav16(Wav("5s_ru_0"));
        var windows = Enumerable.Range(0, 3).Select(i => wav.AsSpan(i * 8000, 48000).ToArray()).ToList();
        var batch = embedder.EmbedBatch(windows);
        for (var i = 0; i < windows.Count; i++)
            Assert.True(SpeakerEmbedding.Cosine(embedder.Embed(windows[i])!, batch[i]!) >= 0.99999f);
    }

    [ReDimNet2Fact]
    public void Vectors_ShouldTellTwoPeopleApart()
    {
        using var embedder = Load();
        SpeakerEmbedding Of(string clip) => embedder.Embed(SpeakerModel.ReadWav16(Wav(clip)))!;
        var (a3, a5, b3) = (Of("3s_ru_0"), Of("5s_ru_0"), Of("3s_en_1"));
        Assert.True(SpeakerEmbedding.Cosine(a3, a5) > SpeakerEmbedding.Cosine(a3, b3) + 0.3f);
    }
}

/// <summary>Skipped unless the model folder is found.</summary>
public sealed class ReDimNet2FactAttribute : FactAttribute
{
    public ReDimNet2FactAttribute()
    {
        if (E2E_ReDimNet2EmbedderTests.Folder() is null)
            Skip = $"Model folder not found: set SPEECHLIB_B3_MODEL or put {SpeakerModelProfiles.ReDimNet2B3.FolderName} under <models>/diarization.";
    }
}

/// <summary><see cref="ReDimNet2FactAttribute"/> for a theory.</summary>
public sealed class ReDimNet2TheoryAttribute : TheoryAttribute
{
    public ReDimNet2TheoryAttribute()
    {
        if (E2E_ReDimNet2EmbedderTests.Folder() is null)
            Skip = $"Model folder not found: set SPEECHLIB_B3_MODEL or put {SpeakerModelProfiles.ReDimNet2B3.FolderName} under <models>/diarization.";
    }
}
