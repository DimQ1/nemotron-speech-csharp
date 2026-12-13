using SpeechLib.Providers;
using SpeechLib.ModelFormats;
using SpeechLib.ParakeetTdt;
using Xunit;

namespace SpeechLib.ParakeetTdt.Tests;

/// <summary>
/// The alloy models (tools/converters/Alloy) are ordinary Parakeet-style folders that carry their own streaming default in
/// config.json (<c>"streaming_defaults": {"right_context_seconds": 0.64}</c>): the folder as downloaded must be found by the model
/// scanner, built by <see cref="RecognizerFactory"/> and run with that right context without any setting. The graphs are the few-KB
/// toy model of <see cref="Unit_ParakeetGeometryTests"/>.
/// </summary>
public sealed class Unit_ParakeetStreamingDefaultsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "alloy-defaults-" + Guid.NewGuid().ToString("N"));

    private string MakeFolder(string name, string configJson)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var toy = Path.Combine(AppContext.BaseDirectory, "Fixtures", "toy-geometry");
        foreach (var f in new[] { "encoder-model.onnx", "decoder_joint-model.onnx", "nemo128.onnx", "vocab.txt" })
            File.Copy(Path.Combine(toy, f), Path.Combine(dir, f));
        File.WriteAllText(Path.Combine(dir, "config.json"), configJson);
        return dir;
    }

    private const string Geometry = "\"features_size\": 2, \"max_tokens_per_step\": 10, \"encoder_frame_samples\": 640, \"window_align_samples\": 1280";

    [Fact]
    public void RightContext_ShouldFollowTheFolderDefaultWhenNoneIsGiven()
    {
        var dir = MakeFolder("alloy", "{ \"model_type\": \"nemo-conformer-tdt\", " + Geometry + ", \"streaming_defaults\": { \"right_context_seconds\": 0.64 } }");
        using var recognizer = new ParakeetTdtRecognizer(dir);
        Assert.Equal(0.64, recognizer.RightContextSeconds, 6);
    }

    [Fact]
    public void RightContext_ShouldPreferAnExplicitValueOverTheFolderDefault()
    {
        var dir = MakeFolder("alloy-explicit", "{ \"model_type\": \"nemo-conformer-tdt\", " + Geometry + ", \"streaming_defaults\": { \"right_context_seconds\": 0.64 } }");
        using var recognizer = new ParakeetTdtRecognizer(dir, rightContextSeconds: 0.32);
        Assert.Equal(0.32, recognizer.RightContextSeconds, 6);
    }

    [Fact]
    public void RightContext_ShouldFallBackToTheLibraryDefaultForAnOrdinaryFolder()
    {
        var dir = MakeFolder("plain", "{ \"model_type\": \"nemo-conformer-tdt\", " + Geometry + " }");
        using var recognizer = new ParakeetTdtRecognizer(dir);
        // 1.0 s on an 80 ms grid is 12.5 frames: the grid snap gives 12 frames = 0.96 s (the "Quality" context of the catalog numbers).
        Assert.Equal(0.96, recognizer.RightContextSeconds, 6);
    }

    [Theory]
    [InlineData("{ \"model_type\": \"nemo-conformer-tdt\", \"streaming_defaults\": { \"right_context_seconds\": \"fast\" } }")]
    [InlineData("{ \"model_type\": \"nemo-conformer-tdt\", \"streaming_defaults\": { \"right_context_seconds\": -1 } }")]
    [InlineData("{ \"model_type\": \"nemo-conformer-tdt\", \"streaming_defaults\": 5 }")]
    public void LoadConfigDouble_ShouldIgnoreAMalformedSection(string json)
    {
        var path = Path.Combine(_root, "bad.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(path, json);
        Assert.Null(ParakeetTdtRecognizer.LoadConfigDouble(path, "streaming_defaults", "right_context_seconds"));
    }

    [Fact]
    public void Factory_ShouldBuildTheFolderAsDownloadedWithItsOwnDefault()
    {
        var dir = MakeFolder("alloy-factory", "{ \"model_type\": \"nemo-conformer-tdt\", " + Geometry + ", \"streaming_defaults\": { \"right_context_seconds\": 0.64 } }");

        Assert.True(ParakeetModelDetector.IsParakeetTdtModel(dir));
        Assert.True(ParakeetTdtRecognizer.IsParakeetTdtModel(dir));
        using var recognizer = RecognizerFactory.Create(new RecognizerFactoryOptions { ModelPath = dir });
        var parakeet = Assert.IsType<ParakeetTdtRecognizer>(recognizer);
        Assert.Equal(0.64, parakeet.RightContextSeconds, 6);

        using var overridden = RecognizerFactory.Create(new RecognizerFactoryOptions { ModelPath = dir, StreamingRightContextSeconds = 0.96 });
        Assert.Equal(0.96, Assert.IsType<ParakeetTdtRecognizer>(overridden).RightContextSeconds, 6);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
