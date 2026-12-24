using SpeechLib.ModelDownload;

namespace VoiceType.Uno.Services;

/// <summary>
/// The model that every first start installed before the choice by language and device (<see cref="ModelAdvisor"/>). Many machines still have
/// it; it is published at the root of its own repo and is not part of the model catalog.
/// </summary>
internal static class DefaultAsrModel
{
    /// <summary>Its Hugging Face repo.</summary>
    public const string RepoId = "DimQ1/" + KnownModels.DefaultFolder;

    /// <summary>Catalog-style title.</summary>
    public const string Title = KnownModels.DefaultTitle;

    /// <summary>Folder the model is installed in (the repo name).</summary>
    public const string FolderName = KnownModels.DefaultFolder;

    /// <summary>
    /// Display name of an installed model folder: this model is not part of the catalog, so <see cref="ModelCatalog.DescribeFolder"/> alone would
    /// show its raw folder name.
    /// </summary>
    public static string Describe(string? folderName) => KnownModels.Describe(folderName);

    /// <summary>Full path of the installed model folder: <c>&lt;models root&gt;/asr/&lt;folder&gt;</c>.</summary>
    public static string FolderPath(ModelStorageLayout layout) => layout.AsrModelPath(FolderName);
}
