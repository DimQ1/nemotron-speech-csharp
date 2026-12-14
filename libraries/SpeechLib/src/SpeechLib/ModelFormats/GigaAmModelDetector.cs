using System.Text.Json;

namespace SpeechLib.ModelFormats;

/// <summary>
/// Detects GigaAM-Multilingual ONNX exports without taking a dependency on the inference assembly. A GigaAM export is a folder
/// containing <c>config.json</c> with <c>model_type: "gigaam-multilingual-streaming"</c> (the manifest written by
/// <c>tools/converters/GigaAmMultilingual</c>; the upstream Hugging Face <c>config.json</c> says <c>"gigaam"</c> and belongs to a
/// PyTorch checkpoint, not to an ONNX export, so it is not matched).
/// </summary>
public static class GigaAmModelDetector
{
    public const string GigaAmModelType = "gigaam-multilingual-streaming";

    public static bool IsGigaAmModel(string? modelDir)
    {
        if (string.IsNullOrWhiteSpace(modelDir)) return false;
        var config = Path.Combine(modelDir, "config.json");
        if (!File.Exists(config)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(config));
            return doc.RootElement.TryGetProperty("model_type", out var t)
                && t.GetString() == GigaAmModelType;
        }
        catch (JsonException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
