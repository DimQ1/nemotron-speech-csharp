using System.Text.Json;

namespace SpeechLib.Diarization.Tests;

/// <summary>Skipped unless the CAM++ zh-en advanced model folder and the Test-Audio clips are found.</summary>
public sealed class SpeakerModelFactAttribute : FactAttribute
{
    public SpeakerModelFactAttribute()
    {
        if (SpeakerModel.Folder is null)
            Skip = "CAM++ model folder not found: set SPEECHLIB_SPEAKER_MODEL (folder with model.onnx) or put campplus-zh-en-advanced-onnx under <models>/diarization.";
        else if (SpeakerModel.Clip("0001") is null)
            Skip = "Test-Audio/cv17/en/0001.wav not found (SPEECHLIB_TEST_AUDIO).";
    }
}

internal static class SpeakerModel
{
    public static string? Folder
    {
        get
        {
            if (Environment.GetEnvironmentVariable("SPEECHLIB_SPEAKER_MODEL") is { Length: > 0 } env && Directory.Exists(env))
                return env;
            return Walk(AppContext.BaseDirectory, d => Path.Combine(d, "models", "diarization", SpeakerEmbeddingModelLocator.CamPlusFolderName))
                ?? MainCheckout(d => Path.Combine(d, "models", "diarization", SpeakerEmbeddingModelLocator.CamPlusFolderName));
        }
    }

    public static string? Clip(string name)
    {
        var rel = Path.Combine("cv17", "en", name + ".wav");
        if (Environment.GetEnvironmentVariable("SPEECHLIB_TEST_AUDIO") is { Length: > 0 } env && File.Exists(Path.Combine(env, rel)))
            return Path.Combine(env, rel);
        return Walk(AppContext.BaseDirectory, d => Path.Combine(d, "Test-Audio", rel))
            ?? MainCheckout(d => Path.Combine(d, "Test-Audio", rel));
    }

    private static string? Walk(string start, Func<string, string> candidate)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var path = candidate(dir.FullName);
            if (File.Exists(path) || Directory.Exists(path))
                return path;
        }
        return null;
    }

    /// <summary>A worktree lives in <c>&lt;main checkout&gt;/.claude/worktrees/&lt;name&gt;</c>: look in the main checkout too.</summary>
    private static string? MainCheckout(Func<string, string> candidate)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (dir.Name == ".claude" && dir.Parent is not null)
            {
                var path = candidate(dir.Parent.FullName);
                return File.Exists(path) || Directory.Exists(path) ? path : null;
            }
        }
        return null;
    }

    public static float[] ReadWav16(string path)
    {
        var b = File.ReadAllBytes(path);
        int pos = 12;
        while (pos + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
            int len = BitConverter.ToInt32(b, pos + 4);
            if (id == "data")
            {
                var s = new float[len / 2];
                for (int i = 0; i < s.Length; i++) s[i] = BitConverter.ToInt16(b, pos + 8 + i * 2) / 32768f;
                return s;
            }
            pos += 8 + len;
        }
        throw new InvalidDataException("no data chunk");
    }

    public static float[] Reference(string name)
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", $"campplus_ref_cv17_en_{name}.json"));
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("embedding").EnumerateArray().Select(e => (float)e.GetDouble()).ToArray();
    }
}

/// <summary>
/// The C# fbank + ONNX CAM++ against the Python reference (kaldi-native-fbank + onnxruntime, tools/SpeakerIdBench/
/// make_reference_embedding.py): the vectors are in Data/. The spike measured cosine 1.0000000 and a maximum difference of 4e-6.
/// </summary>
public sealed class E2E_SpeakerEmbedderTests
{
    [SpeakerModelTheory("0001")]
    [InlineData("0001")]
    [InlineData("0002")]
    public void Embed_ShouldMatchThePythonReference(string clip)
    {
        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = SpeakerModel.Folder! });
        var e = embedder.Embed(SpeakerModel.ReadWav16(SpeakerModel.Clip(clip)!));

        Assert.NotNull(e);
        Assert.Equal(SpeakerEmbeddingModelLocator.CamPlusFolderName, e!.ModelId);
        var reference = SpeakerModel.Reference(clip);
        Assert.Equal(reference.Length, e.Vector.Length);
        Assert.Equal(1.0, SpeakerEmbedding.Cosine(e, new SpeakerEmbedding(e.ModelId, reference, 0)), 5);
        Assert.True(e.Vector.Zip(reference).Max(p => Math.Abs(p.First - p.Second)) < 1e-4);
    }

    [SpeakerModelFact]
    public void Embed_ShouldSeparateTwoDifferentClips()
    {
        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = SpeakerModel.Folder! });
        var a = embedder.Embed(SpeakerModel.ReadWav16(SpeakerModel.Clip("0001")!))!;
        var b = embedder.Embed(SpeakerModel.ReadWav16(SpeakerModel.Clip("0002")!))!;
        Assert.True(SpeakerEmbedding.Cosine(a, b) < 0.9f);
    }

    [SpeakerModelFact]
    public void Embed_ShouldSurviveManyRunsWithOneLongLivedRunOptions()
    {
        // The spike's crash (0xC0000005) came from a throwaway RunOptions finalized during a Run; hammer the path with GCs.
        using var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = SpeakerModel.Folder! });
        var audio = SpeakerModel.ReadWav16(SpeakerModel.Clip("0001")!).AsSpan(0, 24000).ToArray();
        for (int i = 0; i < 60; i++)
        {
            Assert.NotNull(embedder.Embed(audio));
            if (i % 10 == 0) GC.Collect();
        }
    }
}

/// <summary><see cref="SpeakerModelFactAttribute"/> for a theory.</summary>
public sealed class SpeakerModelTheoryAttribute : TheoryAttribute
{
    public SpeakerModelTheoryAttribute(string clip)
    {
        if (SpeakerModel.Folder is null)
            Skip = "CAM++ model folder not found: set SPEECHLIB_SPEAKER_MODEL or put campplus-zh-en-advanced-onnx under <models>/diarization.";
        else if (SpeakerModel.Clip(clip) is null)
            Skip = $"Test-Audio/cv17/en/{clip}.wav not found (SPEECHLIB_TEST_AUDIO).";
    }
}
