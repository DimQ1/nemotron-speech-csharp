using System.Text.Json;

namespace SpeechLib.Diarization.Tests;

/// <summary>
/// The CAM++ + TitaNet-small hybrid (one ONNX graph, raw waveform in, both front ends inside) through the C# embedder against the reference of the
/// model's own study (<c>hybrid_expected.json</c>: the fused vector of the SEPARATE Python pipelines, an independent reference). Skipped without the
/// model folder (<c>SPEECHLIB_HYBRID_MODEL</c>, or <c>campp-titanet-s-hybrid-onnx</c> under <c>&lt;models&gt;/diarization</c>).
/// </summary>
public sealed class E2E_HybridEmbedderTests(Xunit.Abstractions.ITestOutputHelper output)
{
    internal static string? Folder()
    {
        if (Environment.GetEnvironmentVariable("SPEECHLIB_HYBRID_MODEL") is { Length: > 0 } env && Directory.Exists(env))
            return env;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "models", "diarization", SpeakerEmbeddingModelLocator.HybridFolderName);
            if (Directory.Exists(path)) return path;
            if (dir.Name == ".claude" && dir.Parent is not null)
            {
                path = Path.Combine(dir.Parent.FullName, "models", "diarization", SpeakerEmbeddingModelLocator.HybridFolderName);
                if (Directory.Exists(path)) return path;
            }
        }
        return null;
    }

    private static string Data(string file) => Path.Combine(AppContext.BaseDirectory, "Data", "hybrid", file);

    private static float[] Reference(string clip)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Data("hybrid_expected.json")));
        return doc.RootElement.GetProperty(clip).EnumerateArray().Select(e => (float)e.GetDouble()).ToArray();
    }

    public static IEnumerable<object[]> Clips() =>
        new[] { "1s_ru_0", "3s_en_1", "3s_ru_0", "5s_en_1", "5s_ru_0", "quiet_3s" }.Select(c => new object[] { c });

    [HybridTheory]
    [MemberData(nameof(Clips))]
    public void Embed_ShouldMatchThePythonReference(string clip)
    {
        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = Folder()! });
        var e = embedder.Embed(SpeakerModel.ReadWav16(Data(clip + ".wav")));

        Assert.NotNull(e);
        Assert.Equal("campp-titanet-s-hybrid@1", embedder.Profile.Space);
        Assert.Equal(384, e!.Vector.Length);
        Assert.Equal(1.0, e.Vector.Sum(x => (double)x * x), 5);
        var reference = Reference(clip);
        Assert.Equal(reference.Length, e.Vector.Length);
        var cosine = SpeakerEmbedding.Cosine(e, new SpeakerEmbedding(e.ModelId, reference, 0));
        var maxAbs = e.Vector.Zip(reference).Max(p => Math.Abs(p.First - p.Second));
        output.WriteLine($"{clip}: cosine {cosine:F8}, max abs difference {maxAbs:E2}");
        Assert.True(cosine >= 0.99999f, $"{clip}: cosine {cosine}");
        Assert.True(maxAbs < 1e-4);
    }

    [HybridFact]
    public void Embed_ShouldKnowTheGraphAndItsOutput()
    {
        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = Folder()! });
        Assert.Equal(SpeakerFeatureKind.Waveform, embedder.Descriptor.Features);
        Assert.Equal("cpu", embedder.Provider.Effective);
        Assert.Same(SpeakerModelProfiles.Hybrid, embedder.Profile);
        Assert.Equal(384, embedder.Descriptor.Dimension);
    }

    [HybridFact]
    public void EmbedBatch_ShouldEqualSingleEmbeds_BecauseTheGraphIsBatch1()
    {
        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = Folder()! });
        var wav = SpeakerModel.ReadWav16(Data("5s_ru_0.wav"));
        var windows = Enumerable.Range(0, 3).Select(i => wav.AsSpan(i * 8000, 32000).ToArray()).ToList();
        var batch = embedder.EmbedBatch(windows);
        for (int i = 0; i < windows.Count; i++)
            Assert.True(SpeakerEmbedding.Cosine(embedder.Embed(windows[i])!, batch[i]!) >= 0.999999f);
    }

    [HybridFact]
    public void Score_ShouldBeTheMeanOfTheTwoModelsCosines_ForTwoClips()
    {
        // The study's claim (README): the dot product of two outputs = (cos_campplus + cos_titanet) / 2. Components of the references are in the model folder.
        var components = Path.Combine(Folder()!, "reference", "components_expected.json");
        if (!File.Exists(components))
            return;
        using var doc = JsonDocument.Parse(File.ReadAllText(components));
        var props = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        if (!props.TryGetValue("3s_en_1", out var a) || !props.TryGetValue("3s_ru_0", out var b))
            return;
        float[] Vec(JsonElement e, string part) => e.GetProperty(part).EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
        float Dot(float[] x, float[] y) => x.Zip(y, (p, q) => p * q).Sum();
        var expected = (Dot(Vec(a, "campplus"), Vec(b, "campplus")) + Dot(Vec(a, "titanet_small"), Vec(b, "titanet_small"))) / 2;

        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = Folder()! });
        var ea = embedder.Embed(SpeakerModel.ReadWav16(Data("3s_en_1.wav")))!;
        var eb = embedder.Embed(SpeakerModel.ReadWav16(Data("3s_ru_0.wav")))!;
        Assert.Equal(expected, SpeakerEmbedding.Cosine(ea, eb), 4);
    }
}

/// <summary>Skipped unless the hybrid model folder is found.</summary>
public sealed class HybridFactAttribute : FactAttribute
{
    public HybridFactAttribute()
    {
        if (E2E_HybridEmbedderTests.Folder() is null)
            Skip = "Hybrid model folder not found: set SPEECHLIB_HYBRID_MODEL or put campp-titanet-s-hybrid-onnx under <models>/diarization.";
    }
}

/// <summary><see cref="HybridFactAttribute"/> for a theory.</summary>
public sealed class HybridTheoryAttribute : TheoryAttribute
{
    public HybridTheoryAttribute()
    {
        if (E2E_HybridEmbedderTests.Folder() is null)
            Skip = "Hybrid model folder not found: set SPEECHLIB_HYBRID_MODEL or put campp-titanet-s-hybrid-onnx under <models>/diarization.";
    }
}
