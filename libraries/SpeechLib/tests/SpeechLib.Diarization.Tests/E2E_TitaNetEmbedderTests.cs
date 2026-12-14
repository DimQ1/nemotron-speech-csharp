using System.Text.Json;

namespace SpeechLib.Diarization.Tests;

/// <summary>
/// The C# NeMo mel front end + the TitaNet ONNX graph against the Python reference of the TitaNet research (numpy port of NVIDIA's
/// <c>FilterbankFeatures</c> + onnxruntime, features within 3e-4 of NeMo itself). Skipped without the model folder
/// (<c>SPEECHLIB_TITANET_LARGE_MODEL</c> / <c>SPEECHLIB_TITANET_SMALL_MODEL</c>, or <c>titanet-*-onnx</c> under <c>&lt;models&gt;/diarization</c>).
/// </summary>
public sealed class E2E_TitaNetEmbedderTests
{
    internal static string? Folder(string size)
    {
        if (Environment.GetEnvironmentVariable($"SPEECHLIB_TITANET_{size.ToUpperInvariant()}_MODEL") is { Length: > 0 } env && Directory.Exists(env))
            return env;
        var name = size == "large" ? SpeakerEmbeddingModelLocator.TitaNetLargeFolderName : SpeakerEmbeddingModelLocator.TitaNetSmallFolderName;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "models", "diarization", name);
            if (Directory.Exists(path)) return path;
            if (dir.Name == ".claude" && dir.Parent is not null)
            {
                path = Path.Combine(dir.Parent.FullName, "models", "diarization", name);
                if (Directory.Exists(path)) return path;
            }
        }
        return null;
    }

    private static string Data(string file) => Path.Combine(AppContext.BaseDirectory, "Data", "titanet", file);

    private static float[] Reference(string size, string clip)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Data("titanet_ref.json")));
        return doc.RootElement.GetProperty("embeddings").GetProperty(size).GetProperty(clip)
            .EnumerateArray().Select(e => (float)e.GetDouble()).ToArray();
    }

    public static IEnumerable<object[]> Cases() =>
        from size in new[] { "large", "small" }
        from clip in new[] { "1s_ru_0", "3s_en_1", "5s_ru_0" }
        select new object[] { size, clip };

    [TitaNetTheory]
    [MemberData(nameof(Cases))]
    public void Embed_ShouldMatchThePythonReference(string size, string clip)
    {
        var folder = Folder(size);
        if (folder is null)
            return;   // only the one size missing: the other cases still run
        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = folder });
        var e = embedder.Embed(SpeakerModel.ReadWav16(Data(clip + ".wav")));

        Assert.NotNull(e);
        Assert.Equal(size == "large" ? "titanet-large@1" : "titanet-small@1", embedder.Profile.Space);
        var reference = Reference(size, clip);
        Assert.Equal(reference.Length, e!.Vector.Length);
        Assert.True(SpeakerEmbedding.Cosine(e, new SpeakerEmbedding(e.ModelId, reference, 0)) >= 0.999f);
        Assert.True(e.Vector.Zip(reference).Max(p => Math.Abs(p.First - p.Second)) < 1e-4);
    }

    [TitaNetFact]
    public void EmbedBatch_ShouldEqualSingleEmbedsForTitaNet()
    {
        var folder = Folder("small") ?? Folder("large");
        if (folder is null)
            return;
        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = folder });
        var wav = SpeakerModel.ReadWav16(Data("5s_ru_0.wav"));
        var windows = Enumerable.Range(0, 4).Select(i => wav.AsSpan(i * 8000, 32000).ToArray()).ToList();
        var batch = embedder.EmbedBatch(windows);
        for (int i = 0; i < windows.Count; i++)
        {
            var single = embedder.Embed(windows[i])!;
            Assert.True(SpeakerEmbedding.Cosine(single, batch[i]!) >= 0.9999f);
        }
    }
}

/// <summary>Skipped unless at least one TitaNet model folder is found.</summary>
public sealed class TitaNetFactAttribute : FactAttribute
{
    public TitaNetFactAttribute()
    {
        if (E2E_TitaNetEmbedderTests.Folder("large") is null && E2E_TitaNetEmbedderTests.Folder("small") is null)
            Skip = "TitaNet model folder not found: set SPEECHLIB_TITANET_LARGE_MODEL / SPEECHLIB_TITANET_SMALL_MODEL or put titanet-*-onnx under <models>/diarization.";
    }
}

/// <summary><see cref="TitaNetFactAttribute"/> for a theory.</summary>
public sealed class TitaNetTheoryAttribute : TheoryAttribute
{
    public TitaNetTheoryAttribute()
    {
        if (E2E_TitaNetEmbedderTests.Folder("large") is null && E2E_TitaNetEmbedderTests.Folder("small") is null)
            Skip = "TitaNet model folder not found: set SPEECHLIB_TITANET_LARGE_MODEL / SPEECHLIB_TITANET_SMALL_MODEL or put titanet-*-onnx under <models>/diarization.";
    }
}
