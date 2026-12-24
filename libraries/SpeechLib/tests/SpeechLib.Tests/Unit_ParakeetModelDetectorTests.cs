using SpeechLib.ModelFormats;
using Xunit;

namespace SpeechLib.Tests;

/// <summary>What the apps read from a folder in the Parakeet format before anything is loaded: which model it holds and whether it is complete.</summary>
public sealed class Unit_ParakeetModelDetectorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("parakeet-detector-").FullName;

    private void Config(string more = "") =>
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{ \"model_type\": \"nemo-conformer-tdt\"" + more + " }");

    private void Write(string name, long bytes)
    {
        using var file = File.Create(Path.Combine(_dir, name));
        file.SetLength(bytes);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(", \"language\": { \"slots\": 32, \"languages\": [ \"ru\" ] }", true)]
    [InlineData(", \"language\": \"ru\"", false)]
    public void IsGigaAmModel_ShouldAskForTheLanguageInput(string more, bool expected)
    {
        Config(more);
        Assert.True(ParakeetModelDetector.IsParakeetTdtModel(_dir));
        Assert.Equal(expected, ParakeetModelDetector.IsGigaAmModel(_dir));
        Assert.False(GigaAmModelDetector.IsGigaAmModel(_dir));   // that one is the chunked export, which needs another recognizer
    }

    [Fact]
    public void IsComplete_ShouldAskForTheWeightsOfAGraphWithoutThem()
    {
        Config();
        foreach (var name in new[] { "decoder_joint-model.onnx", "nemo128.onnx" })
            Write(name, 1000);
        Write("encoder-model.onnx", 3_000_000);
        Assert.False(ParakeetModelDetector.IsCompleteParakeetTdtModel(_dir));   // no vocabulary
        Write("vocab.txt", 100);
        Assert.False(ParakeetModelDetector.IsCompleteParakeetTdtModel(_dir));   // a graph of 3 MB has its weights elsewhere
        Write("encoder-model.onnx.data", 0);
        Assert.False(ParakeetModelDetector.IsCompleteParakeetTdtModel(_dir));
        Write("encoder-model.onnx.data", 1000);
        Assert.True(ParakeetModelDetector.IsCompleteParakeetTdtModel(_dir));
    }

    [Fact]
    public void IsComplete_ShouldAcceptAnEncoderWithTheWeightsInside()
    {
        Config();
        foreach (var name in new[] { "decoder_joint-model.onnx", "nemo128.onnx", "vocab.txt" })
            Write(name, 1000);
        Write("encoder-model.onnx", 101L << 20);
        Assert.True(ParakeetModelDetector.IsCompleteParakeetTdtModel(_dir));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
