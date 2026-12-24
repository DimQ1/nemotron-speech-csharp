using System.Text.Json;

namespace SpeechLib.Diarization;

/// <summary>Front end of a speaker-embedding graph.</summary>
public enum SpeakerFeatureKind
{
    /// <summary>3D-Speaker: Povey window, samples in [-1, 1] (CAM++ zh-en, en-voxceleb).</summary>
    ThreeDSpeaker,
    /// <summary>WeSpeaker: Hamming window, int16-range samples.</summary>
    WeSpeaker,
    /// <summary>NVIDIA NeMo log-mel (TitaNet): 80 slaney mel bins, centred STFT, per-feature normalisation; the graph takes <c>[1, 80, T]</c> and a length.</summary>
    NemoMel,
    /// <summary>
    /// No front end in C#: the graph takes the raw 16 kHz mono waveform <c>[1, N]</c> as float in [-1, 1] and computes its features inside (the CAM++ + TitaNet-small
    /// hybrid). Batch 1 only: windows are never batched. The embedding is read from the output named <c>embedding</c>.
    /// </summary>
    Waveform,
}

/// <summary>A validated speaker-embedding model folder.</summary>
/// <param name="Folder">Full folder path.</param>
/// <param name="ModelPath">The ONNX file.</param>
/// <param name="ModelId">Identity written into every embedding: vectors of different ids are never compared.</param>
/// <param name="Dimension">Length of the embedding.</param>
/// <param name="Features">Which fbank variant the graph expects.</param>
/// <param name="Bytes">Size of the ONNX file.</param>
public sealed record SpeakerEmbeddingModelDescriptor(
    string Folder, string ModelPath, string ModelId, int Dimension, SpeakerFeatureKind Features, long Bytes)
{
    /// <summary>The known model this folder is (id, front end and thresholds); an unknown folder gets a placeholder profile.</summary>
    public SpeakerModelProfile Profile =>
        SpeakerModelProfiles.ByFolder(Path.GetFileName(Folder.TrimEnd('/', '\\')))
        ?? SpeakerModelProfiles.Resolve(ModelId, Features, Dimension);

    /// <summary>The vector space of this model (<see cref="SpeakerModelProfile.Space"/>): vectors of different spaces are never compared.</summary>
    public string Space => Profile.Space;
}

/// <summary>
/// Finds and validates a speaker-embedding model folder: <c>model.onnx</c> plus an optional <c>speaker_model.json</c>
/// (<c>{ "id": "...", "dim": 192, "features": "3dspeaker" | "wespeaker" | "nemo" | "waveform" }</c>). Without the JSON the folder is taken as the
/// 3D-Speaker CAM++ zh-en advanced export (the model chosen for the voice library): id = folder name, 192 dimensions.
/// </summary>
public static class SpeakerEmbeddingModelLocator
{
    /// <summary>Folder name of the 3D-Speaker CAM++ zh-en advanced export under <c>&lt;models root&gt;/diarization</c>.</summary>
    public const string CamPlusFolderName = "campplus-zh-en-advanced-onnx";

    /// <summary>Folder name of the NVIDIA TitaNet-large export.</summary>
    public const string TitaNetLargeFolderName = "titanet-large-onnx";

    /// <summary>Folder name of the NVIDIA TitaNet-small export.</summary>
    public const string TitaNetSmallFolderName = "titanet-small-onnx";

    /// <summary>Folder name of the CAM++ + TitaNet-small hybrid (one ONNX file with both front ends inside).</summary>
    public const string HybridFolderName = "campp-titanet-s-hybrid-onnx";

    /// <summary>Folder name of the ReDimNet2+ export (one ONNX file, the front end inside).</summary>
    public const string ReDimNet2PlusFolderName = "redimnet2-plus-onnx";

    /// <summary>Folder name of the ReDimNet2 b3 export (one ONNX file, the front end inside).</summary>
    public const string ReDimNet2B3FolderName = "redimnet2-b3-onnx";

    /// <summary>The ONNX file of a folder.</summary>
    public const string ModelFile = "model.onnx";

    /// <summary>Optional metadata file.</summary>
    public const string MetadataFile = "speaker_model.json";

    /// <summary>Default embedding length of CAM++.</summary>
    public const int CamPlusDimension = 192;

    /// <summary>The folder of the first of <paramref name="modelRoots"/> that holds a valid CAM++ folder, or null.</summary>
    public static SpeakerEmbeddingModelDescriptor? Find(IEnumerable<string> modelRoots) =>
        Find(modelRoots, SpeakerModelProfiles.CamPlus);

    /// <summary>The valid folder of <paramref name="profile"/> in the first of <paramref name="modelRoots"/> that has one, or null.</summary>
    public static SpeakerEmbeddingModelDescriptor? Find(IEnumerable<string> modelRoots, SpeakerModelProfile profile)
    {
        ArgumentNullException.ThrowIfNull(modelRoots);
        ArgumentNullException.ThrowIfNull(profile);
        foreach (var root in modelRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
                continue;
            var dir = Path.Combine(root, profile.FolderName);
            if (Directory.Exists(dir) && TryValidate(dir, out var descriptor, out _))
                return descriptor;
        }
        return null;
    }

    /// <summary>Every known model that is installed under <paramref name="modelRoots"/>, in the order of <see cref="SpeakerModelProfiles.All"/> (the default first).</summary>
    public static IReadOnlyList<SpeakerEmbeddingModelDescriptor> FindAll(IEnumerable<string> modelRoots)
    {
        ArgumentNullException.ThrowIfNull(modelRoots);
        var roots = modelRoots.ToList();
        var result = new List<SpeakerEmbeddingModelDescriptor>();
        foreach (var profile in SpeakerModelProfiles.All)
        {
            if (Find(roots, profile) is { } found)
                result.Add(found);
        }
        return result;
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
        var known = SpeakerModelProfiles.ByFolder(id);
        var dim = known?.Dimension ?? CamPlusDimension;
        var kind = known?.FrontEnd ?? SpeakerFeatureKind.ThreeDSpeaker;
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
                        "nemo" or "nemomel" => SpeakerFeatureKind.NemoMel,
                        "waveform" or "raw" => SpeakerFeatureKind.Waveform,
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
