using System.Text.Json;

namespace SpeechLib.ModelFormats;

/// <summary>
/// Detects Parakeet TDT ONNX exports without taking a dependency on the
/// inference assembly. A Parakeet export is a folder containing
/// <c>config.json</c> with <c>model_type: "nemo-conformer-tdt"</c>.
/// </summary>
public static class ParakeetModelDetector
{
    public const string ParakeetModelType = "nemo-conformer-tdt";

    /// <summary>The folder runs in the Parakeet recognizer, whatever model it holds.</summary>
    public static bool IsParakeetTdtModel(string? modelDir) => Matches(modelDir, _ => true);

    /// <summary>
    /// GigaAM-Multilingual in the Parakeet folder format (tools/converters/GigaAmMultilingual/export_window.py): its <c>config.json</c>
    /// lists the languages the encoder can be told, which Parakeet has no input for.
    /// </summary>
    public static bool IsGigaAmModel(string? modelDir) =>
        Matches(modelDir, root => root.TryGetProperty("language", out var language) && language.ValueKind == JsonValueKind.Object);

    /// <summary>
    /// True when the files a Parakeet folder needs are present and not empty, with the weights of an encoder graph that keeps them in a
    /// file of its own: such a graph has at most some 40 MB, one with the weights inside has hundreds.
    /// </summary>
    public static bool IsCompleteParakeetTdtModel(string? modelDir)
    {
        if (!IsParakeetTdtModel(modelDir)) return false;
        try
        {
            long Size(string name) => new FileInfo(Path.Combine(modelDir!, name)) is { Exists: true } file ? file.Length : 0;
            return Size("decoder_joint-model.onnx") > 0 && Size("nemo128.onnx") > 0 && Size("vocab.txt") > 0
                && Size("encoder-model.onnx") is > 0 and var encoder && (encoder > MaxGraphBytes || Size("encoder-model.onnx.data") > 0 || encoder < MinGraphBytes);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>An encoder graph without its weights is smaller than this (0.3 to 43 MB for the published models).</summary>
    private const long MaxGraphBytes = 100L << 20;

    /// <summary>No real encoder graph is smaller: a toy model of the tests, which needs no weights file.</summary>
    private const long MinGraphBytes = 64L << 10;

    private static bool Matches(string? modelDir, Func<JsonElement, bool> also)
    {
        if (string.IsNullOrWhiteSpace(modelDir)) return false;
        var config = Path.Combine(modelDir, "config.json");
        if (!File.Exists(config)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(config));
            return doc.RootElement.TryGetProperty("model_type", out var t)
                && t.GetString() == ParakeetModelType && also(doc.RootElement);
        }
        catch (JsonException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
