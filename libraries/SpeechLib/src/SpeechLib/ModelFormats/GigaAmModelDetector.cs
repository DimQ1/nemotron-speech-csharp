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

    /// <summary>
    /// True when every file the manifest names is present and not empty: the encoder graph (and its weights file when the manifest names one in <c>encoder.data</c>), and the decoder, joint and vocabulary of each head. A folder that is a GigaAM export
    /// but fails this is a partial download.
    /// </summary>
    public static bool IsCompleteGigaAmModel(string? modelDir)
    {
        if (!IsGigaAmModel(modelDir)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(modelDir!, "config.json")));
            var root = doc.RootElement;
            var files = new List<string>();
            if (root.TryGetProperty("encoder", out var encoder) && encoder.TryGetProperty("file", out var file) && file.GetString() is { } name)
            {
                files.Add(name);
                if (encoder.TryGetProperty("data", out var data) && data.GetString() is { Length: > 0 } dataName)
                    files.Add(dataName);
            }
            else
                return false;
            if (!root.TryGetProperty("heads", out var heads))
                return false;
            foreach (var head in heads.EnumerateObject())
                foreach (var key in new[] { "decoder", "joint", "vocab" })
                    if (head.Value.TryGetProperty(key, out var v) && v.GetString() is { } n)
                        files.Add(n);
                    else
                        return false;
            return files.Count > 0 && files.All(n =>
            {
                var path = Path.Combine(modelDir!, n);
                return File.Exists(path) && new FileInfo(path).Length > 0;
            });
        }
        catch (JsonException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
