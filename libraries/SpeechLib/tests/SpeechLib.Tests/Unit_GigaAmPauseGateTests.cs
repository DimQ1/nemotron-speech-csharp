using SpeechLib.GigaAm;
using SpeechLib.ModelFormats;
using Xunit;

namespace SpeechLib.Tests;

public sealed class Unit_GigaAmPauseGateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "voicetype-gigaam-gate-" + Guid.NewGuid().ToString("N"));

    public Unit_GigaAmPauseGateTests() => Directory.CreateDirectory(Path.Combine(_root, "model"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string Model => Path.Combine(_root, "model");

    [Fact]
    public void FindSilero_PrefersTheModelFolderThenItsParent()
    {
        Assert.Null(GigaAmPauseGate.FindSilero(Model));

        var inParent = Path.Combine(_root, "silero_vad.onnx");
        File.WriteAllText(inParent, "x");
        Assert.Equal(inParent, GigaAmPauseGate.FindSilero(Model));

        var inFolder = Path.Combine(Model, "silero_vad.onnx");
        File.WriteAllText(inFolder, "x");
        Assert.Equal(inFolder, GigaAmPauseGate.FindSilero(Model + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void FindSilero_AnExistingExplicitPathWins()
    {
        var explicitPath = Path.Combine(_root, "mine.onnx");
        File.WriteAllText(explicitPath, "x");
        File.WriteAllText(Path.Combine(Model, "silero_vad.onnx"), "x");

        Assert.Equal(explicitPath, GigaAmPauseGate.FindSilero(Model, explicitPath));
        Assert.Equal(Path.Combine(Model, "silero_vad.onnx"), GigaAmPauseGate.FindSilero(Model, Path.Combine(_root, "missing.onnx")));
    }

    [Fact]
    public void IsCompleteGigaAmModel_NeedsEveryFileOfTheManifest()
    {
        File.WriteAllText(Path.Combine(Model, "config.json"), """
            {"model_type":"gigaam-multilingual-streaming",
             "encoder":{"file":"encoder_step.onnx","data":"encoder_step.onnx.data"},
             "heads":{"e2e":{"decoder":"decoder_e2e.onnx","joint":"joint_e2e.onnx","vocab":"vocab_e2e.txt"}}}
            """);
        Assert.True(GigaAmModelDetector.IsGigaAmModel(Model));
        Assert.False(GigaAmModelDetector.IsCompleteGigaAmModel(Model));

        foreach (var name in new[] { "encoder_step.onnx", "decoder_e2e.onnx", "joint_e2e.onnx", "vocab_e2e.txt" })
            File.WriteAllText(Path.Combine(Model, name), "x");
        Assert.False(GigaAmModelDetector.IsCompleteGigaAmModel(Model));   // the weights file the manifest names is missing

        // an empty weights file is a broken download
        File.WriteAllText(Path.Combine(Model, "encoder_step.onnx.data"), "");
        Assert.False(GigaAmModelDetector.IsCompleteGigaAmModel(Model));
        File.WriteAllText(Path.Combine(Model, "encoder_step.onnx.data"), "x");
        Assert.True(GigaAmModelDetector.IsCompleteGigaAmModel(Model));

        File.Delete(Path.Combine(Model, "joint_e2e.onnx"));
        Assert.False(GigaAmModelDetector.IsCompleteGigaAmModel(Model));
    }
}
