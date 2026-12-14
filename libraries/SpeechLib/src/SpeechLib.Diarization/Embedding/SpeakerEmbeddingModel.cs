using System.Text.Json;

namespace SpeechLib.Diarization;

/// <summary>Front end of a speaker-embedding graph.</summary>
public enum SpeakerFeatureKind
{
    /// <summary>3D-Speaker: Povey window, samples in [-1, 1] (CAM++ zh-en, en-voxceleb).</summary>
    ThreeDSpeaker,
    /// <summary>WeSpeaker: Hamming window, int16-range samples.</summary>
    WeSpeaker,
}

/// <summary>A validated speaker-embedding model folder.</summary>
/// <param name="Folder">Full folder path.</param>
/// <param name="ModelPath">The ONNX file.</param>
/// <param name="ModelId">Identity written into every embedding: vectors of different ids are never compared.</param>
/// <param name="Dimension">Length of the embedding.</param>
/// <param name="Features">Which fbank variant the graph expects.</param>
/// <param name="Bytes">Size of the ONNX file.</param>
public sealed record SpeakerEmbeddingModelDescriptor(
    string Folder, string ModelPath, string ModelId, int Dimension, SpeakerFeatureKind Features, long Bytes);

/// <summary>
/// Finds and validates a speaker-embedding model folder: <c>model.onnx</c> plus an optional <c>speaker_model.json</c>
/// (<c>{ "id": "...", "dim": 192, "features": "3dspeaker" | "wespeaker" }</c>). Without the JSON the folder is taken as the
/// 3D-Speaker CAM++ zh-en advanced export (the model chosen for the voice library): id = folder name, 192 dimensions.
/// </summary>
public static class SpeakerEmbeddingModelLocator
{
    /// <summary>Folder name of the 3D-Speaker CAM++ zh-en advanced export under <c>&lt;models root&gt;/diarization</c>.</summary>
    public const string CamPlusFolderName = "campplus-zh-en-advanced-onnx";

    /// <summary>The ONNX file of a folder.</summary>
    public const string ModelFile = "model.onnx";

    /// <summary>Optional metadata file.</summary>
    public const string MetadataFile = "speaker_model.json";

    /// <summary>Default embedding length of CAM++.</summary>
    public const int CamPlusDimension = 192;

    /// <summary>The folder of the first of <paramref name="modelRoots"/> that holds a valid CAM++ folder, or null.</summary>
    public static SpeakerEmbeddingModelDescriptor? Find(IEnumerable<string> modelRoots)
    {
        ArgumentNullException.ThrowIfNull(modelRoots);
        foreach (var root in modelRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
                continue;
            var dir = Path.Combine(root, CamPlusFolderName);
            if (Directory.Exists(dir) && TryValidate(dir, out var descriptor, out _))
                return descriptor;
        }
        return null;
    }

    /// <summary>Validates <paramref name="folder"/>; <paramref name="error"/> says why not.</summary>
    public static bool TryValidate(string folder, out SpeakerEmbeddingModelDescriptor descriptor, out string error)
    {
        descriptor = null!;
        var model = Path.Combine(folder, ModelFile);
        if (!File.Exists(model))
        {
            error = $"'{ModelFile}' is missing in '{folder}'.";
            return false;
        }

        var id = Path.GetFileName(folder.TrimEnd('/', '\\'));
        var dim = CamPlusDimension;
        var kind = SpeakerFeatureKind.ThreeDSpeaker;
        var meta = Path.Combine(folder, MetadataFile);
        if (File.Exists(meta))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(meta));
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idEl) && idEl.GetString() is { Length: > 0 } declared)
                    id = declared;
                if (root.TryGetProperty("dim", out var dimEl) && dimEl.TryGetInt32(out var d) && d > 0)
                    dim = d;
                if (root.TryGetProperty("features", out var fEl))
                {
                    kind = fEl.GetString()?.ToLowerInvariant() switch
                    {
                        "wespeaker" => SpeakerFeatureKind.WeSpeaker,
                        "3dspeaker" or null => SpeakerFeatureKind.ThreeDSpeaker,
                        var other => throw new JsonException($"unknown features '{other}'"),
                    };
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
            {
                error = $"'{MetadataFile}' in '{folder}' is not valid: {ex.Message}";
                return false;
            }
        }

        descriptor = new SpeakerEmbeddingModelDescriptor(folder, model, id, dim, kind, new FileInfo(model).Length);
        error = "";
        return true;
    }
}
