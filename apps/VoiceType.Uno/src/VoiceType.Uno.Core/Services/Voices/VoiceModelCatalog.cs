using SpeechLib.Diarization;
using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Voices;

/// <summary>The Hugging Face repos of the downloadable voice (speaker-embedding) models: the one place that names them.</summary>
public static class VoiceModelRepos
{
    /// <summary>ReDimNet2 b3 by Palabra.ai, one ONNX file with the front end inside.</summary>
    public const string ReDimNet2B3 = "DimQ1/redimnet2-b3-onnx";

    /// <summary>3D-Speaker CAM++ zh-en advanced, the sherpa-onnx export unchanged.</summary>
    public const string CamPlus = "DimQ1/campplus-zh-en-advanced-onnx";

    /// <summary>The CAM++ + TitaNet-small hybrid (one ONNX file, both front ends folded in). The repo name has no product name of a third party.</summary>
    public const string Hybrid = "DimQ1/speaker-embedding-hybrid-onnx";
}

/// <summary>
/// One downloadable voice model: a <see cref="SpeakerModelProfile"/> (its folder name is the one <see cref="SpeakerEmbeddingModelLocator"/> finds), the
/// repo it comes from and what a good download looks like (size and SHA-256 of <c>model.onnx</c>, the files that must be there).
/// </summary>
/// <param name="Profile">The known model (id, vector space, folder, title).</param>
/// <param name="RepoId">Hugging Face repo; the files are at its root, the licences in <c>licenses/</c>.</param>
/// <param name="SizeBytes">Exact size of <c>model.onnx</c>.</param>
/// <param name="Sha256">SHA-256 of <c>model.onnx</c>, lower-case hex.</param>
/// <param name="RequiredFiles">Root files that must exist after the download besides <c>model.onnx</c> (the notice, and the metadata the folder needs).</param>
/// <param name="IsRecommended">The default model of the app.</param>
/// <param name="PhoneSupported">Offered (and downloaded automatically) on a phone: CAM++ yes; ReDimNet2 b3 needs about four times its processor time and the hybrid twice, both stay on the desktop.</param>
public sealed record VoiceCatalogModel(
    SpeakerModelProfile Profile, string RepoId, long SizeBytes, string Sha256, IReadOnlyList<string> RequiredFiles, bool IsRecommended, bool PhoneSupported)
{
    /// <summary>Stable id: the profile id (<c>campplus-zh-en-advanced</c>).</summary>
    public string Id => Profile.Id;

    public string Title => Profile.Title;

    /// <summary>Local folder name under <c>diarization/</c>.</summary>
    public string Folder => Profile.FolderName;

    /// <summary>Id of the licence entry of this model in <see cref="VoiceType.Uno.Notices.ThirdPartyNotices"/>.</summary>
    public string NoticeId => Profile.Id;

    /// <summary>Which repo files the app downloads: the root files and <c>licenses/</c>; never the <c>reference/</c> test data.</summary>
    public static bool IncludesFile(RemoteFile file)
    {
        var path = file.RepoPath;
        return path.IndexOf('/') < 0 || path.StartsWith("licenses/", StringComparison.Ordinal);
    }
}

/// <summary>The voice models offered for download (the voice library of Settings > History > Voices; ReDimNet2 b3 is the default, CAM++ on a phone).</summary>
public static class VoiceModelCatalog
{
    public const string NoticeFile = "NOTICE.md";

    /// <summary>The licence text of ReDimNet2 (MIT) and of CAM++ (the Apache-2.0 text the 3D-Speaker project ships); the hybrid carries its licences in <c>licenses/</c>.</summary>
    public const string LicenseFile = "LICENSE";

    /// <summary>ReDimNet2 b3: 19 MB, the most accurate model a laptop runs live (docs/research/asr/redimnet2-voices.md).</summary>
    public static VoiceCatalogModel ReDimNet2B3 { get; } = new(
        SpeakerModelProfiles.ReDimNet2B3, VoiceModelRepos.ReDimNet2B3, 19_365_668,
        "161f3f19eacc4f9b8c6b625fdedfdbe836b18949b734e4d4fb954980a816bedb",
        [NoticeFile, LicenseFile, SpeakerEmbeddingModelLocator.MetadataFile], IsRecommended: true, PhoneSupported: false);

    /// <summary>CAM++: the sherpa-onnx export, 28 MB, unchanged (its SHA-256 equals the release checksum).</summary>
    public static VoiceCatalogModel CamPlus { get; } = new(
        SpeakerModelProfiles.CamPlus, VoiceModelRepos.CamPlus, 28_281_165,
        "53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b",
        [NoticeFile, LicenseFile], IsRecommended: false, PhoneSupported: true);

    /// <summary>The hybrid: 57.6 MB, both front ends and both networks in one graph.</summary>
    public static VoiceCatalogModel Hybrid { get; } = new(
        SpeakerModelProfiles.Hybrid, VoiceModelRepos.Hybrid, 57_585_403,
        "00918e3505c3e2c5b08db55d516aaf2ac296caf5f51ad5466e1a42a281228146",
        [NoticeFile, SpeakerEmbeddingModelLocator.MetadataFile, "licenses/LICENSE-3D-Speaker-Apache-2.0.txt", "licenses/LICENSE-NeMo-Apache-2.0.txt"],
        IsRecommended: false, PhoneSupported: false);

    public static IReadOnlyList<VoiceCatalogModel> All { get; } = [ReDimNet2B3, CamPlus, Hybrid];

    public static VoiceCatalogModel Default => ReDimNet2B3;

    /// <summary>The models of a device: on a phone the ones it runs well, and the first of them is the recommended one there.</summary>
    public static IReadOnlyList<VoiceCatalogModel> ForDevice(bool isPhone, IReadOnlyList<VoiceCatalogModel>? catalog = null)
    {
        var models = (catalog ?? All).Where(m => !isPhone || m.PhoneSupported).ToList();
        if (models.Count > 0 && !models.Any(m => m.IsRecommended))
            models[0] = models[0] with { IsRecommended = true };
        return models;
    }

    /// <summary>The entry of a profile id (also a <c>Space</c> or a declared id), or null: TitaNet has no entry, it is found only when its folder is there.</summary>
    public static VoiceCatalogModel? Find(string? id)
    {
        if (SpeakerModelProfiles.ById(id) is not { } profile)
            return null;
        return All.FirstOrDefault(m => m.Profile.Id == profile.Id);
    }

    /// <summary>Download-queue key: one job per model.</summary>
    public static string DownloadKey(VoiceCatalogModel model) => "voice-" + model.Id;

    /// <summary>Name of the model in the interface (the profile title; the model names are not translated).</summary>
    public static string TitleOf(VoiceCatalogModel model) => model.Title;

    /// <summary>One sentence of what the model is good for (the same text as under the model choice in Settings).</summary>
    public static string NoteOf(VoiceCatalogModel model) => VoiceUi.ModelNote(model.Profile);

    /// <summary>"28.3 MB" style size for the interface (the shared formatter of the downloads).</summary>
    public static string SizeText(VoiceCatalogModel model) => Services.DownloadProgressFormatter.FormatBytes(model.SizeBytes);

    /// <summary>Settings text for the not-downloaded suffix of a combo entry: "Hybrid (not downloaded)".</summary>
    public static string NotDownloadedLabel(string title) => Loc.F("Voices.Model.NotDownloadedLabel", title);
}
