using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Services;

/// <summary>
/// Display names of the speech models, including the model that every first start installed before the choice by language and device
/// (<see cref="ModelAdvisor"/>): it is on many machines and not part of the model catalog.
/// </summary>
public static class KnownModels
{
    /// <summary>Folder of the former first-run model (its Hugging Face repo name).</summary>
    public const string DefaultFolder = "nemotron-3.5-asr-streaming-0.6b-onnx-int4-opset24-c056-cpu";

    /// <summary>
    /// Catalog folder whose measured numbers hold for <see cref="DefaultFolder"/>: the same weights and operators, only the opset stamp differs
    /// (docs/research/onnx/opset24-conversion.md).
    /// </summary>
    public const string DefaultMeasuredAs = "nemotron-3.5-asr-streaming-0.6b-onnx-int4-c056-cpu";

    /// <summary>Catalog-style title of the former first-run model.</summary>
    public const string DefaultTitle = "Nemotron 3.5 ASR · INT4 · 1.12s window";

    /// <summary>
    /// Human title of an installed model folder: the title of the former first-run model, a catalog title, or the
    /// folder name for a custom model. "no model selected" for an empty folder.
    /// </summary>
    public static string Describe(string? folderName) =>
        string.IsNullOrWhiteSpace(folderName) ? Loc.T("Models.Known.NoModelSelected")
        : string.Equals(folderName, DefaultFolder, StringComparison.OrdinalIgnoreCase)
            ? DefaultTitle
            : ModelCatalog.DescribeFolder(folderName);
}
