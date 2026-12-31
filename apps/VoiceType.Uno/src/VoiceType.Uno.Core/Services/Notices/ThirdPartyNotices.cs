using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Notices;

/// <summary>What a notice is about.</summary>
public enum NoticeKind
{
    /// <summary>A voice (speaker-embedding) model of the voice library; the downloadable ones carry <see cref="ThirdPartyNotice.VoiceModelId"/>.</summary>
    VoiceModel,

    /// <summary>The ONNX exports the voice models are made from.</summary>
    Export,

    /// <summary>Speech recognition, speaker detection and voice activity models.</summary>
    OtherModel,
}

/// <summary>
/// One third-party notice: who made the work, under which licence, where it comes from, what was changed. All texts are English (licence texts are not
/// translated).
/// </summary>
/// <param name="Id">Stable id; for a voice model the <c>SpeakerModelProfile.Id</c>.</param>
/// <param name="Name">The work.</param>
/// <param name="Author">Who made it.</param>
/// <param name="Licence">The licence, short name.</param>
/// <param name="LicenceUrl">Where the licence text is (null: the licence file comes with the model).</param>
/// <param name="Source">Where the work (or the ONNX export the app downloads) comes from.</param>
/// <param name="Attribution">The credit line to show, as the licence asks.</param>
/// <param name="Changes">What was changed to make the file the app runs (null: unchanged).</param>
/// <param name="VoiceModelId">Set for a voice model the app downloads: the notice screen then shows the notice that came with the download.</param>
public sealed record ThirdPartyNotice(
    string Id, NoticeKind Kind, string Name, string Author, string Licence, string? LicenceUrl, string Source, string Attribution,
    string? Changes = null, string? VoiceModelId = null);

/// <summary>
/// The third-party notices of the models the app can download and run (Settings > General > About > Licences). ONE place for the texts, so a change
/// of wording is a change of this file and nothing else. The voice-model entries follow the <c>NOTICE.md</c> that comes with each model.
/// </summary>
public static class ThirdPartyNotices
{
    private const string Apache = "Apache License 2.0";
    private const string ApacheUrl = "https://www.apache.org/licenses/LICENSE-2.0";
    private const string CcBy4Url = "https://creativecommons.org/licenses/by/4.0/";
    private const string OptimizedForCpu = "MODIFIED. Converted to ONNX with the audio front end inside the graph; rewritten into an equal network with less work; hidden units that never "
        + "answer left out; the image convolutions quantised to 8 bits, the other weights stored in half precision. The weights were not retrained.";

    public static IReadOnlyList<ThirdPartyNotice> All { get; } =
    [
        // ── Voice models (the ones the app downloads, and what they are made of) ──
        new("redimnet2-plus", NoticeKind.VoiceModel,
            "ReDimNet2+",
            "LAB260; the network by Palabra.ai",
            "MIT (GitHub), Apache License 2.0 (Hugging Face)", "https://github.com/lab260ai/redimnet2-plus/blob/main/LICENSE",
            "https://github.com/lab260ai/redimnet2-plus ; downloaded from https://huggingface.co/" + VoiceModelRepos.ReDimNet2Plus,
            "ReDimNet2+ speaker model, Copyright (c) 2026 LAB260, MIT licence (on Hugging Face: Apache License 2.0). Borodin, Kudryavtsev and Mkrchian, \"ReDimNet2+ for Robust Speaker Verification under Channel "
            + "and Codec Shift\". Built on ReDimNet2, Copyright (c) 2026 Palabra.ai, MIT licence. The converted file is not published or endorsed by LAB260 or Palabra.ai.",
            Changes: OptimizedForCpu,
            VoiceModelId: "redimnet2-plus"),

        new("redimnet2-b3", NoticeKind.VoiceModel,
            "ReDimNet2 b3",
            "Palabra.ai",
            "MIT", "https://github.com/PalabraAI/redimnet2/blob/main/LICENSE",
            "https://github.com/PalabraAI/redimnet2 ; downloaded from https://huggingface.co/" + VoiceModelRepos.ReDimNet2B3,
            "ReDimNet2 b3 speaker model, Copyright (c) 2026 Palabra.ai, MIT licence. Yakovlev and Okhotnikov, \"ReDimNet2: Scaling Speaker Verification via "
            + "Time-Pooled Dimension Reshaping\" (Interspeech 2026). The converted file is not published or endorsed by Palabra.ai.",
            Changes: OptimizedForCpu,
            VoiceModelId: "redimnet2-b3"),

        new("campplus-zh-en-advanced", NoticeKind.VoiceModel,
            "3D-Speaker CAM++ (zh-en, \"common advanced\")",
            "The 3D-Speaker team (Alibaba)",
            Apache, ApacheUrl,
            "https://www.modelscope.cn/models/iic/speech_campplus_sv_zh_en_16k-common_advanced ; project https://github.com/modelscope/3D-Speaker ; "
            + "downloaded from https://huggingface.co/" + VoiceModelRepos.CamPlus,
            "CAM++ zh-en \"common advanced\" speaker model by the 3D-Speaker team (https://github.com/modelscope/3D-Speaker), Apache License 2.0. "
            + "Wang, Zheng, Chen, Cheng and Chen, \"CAM++: A Fast and Efficient Network for Speaker Verification Using Context-Aware Masking\" (arXiv:2303.00332). "
            + "Provided as an ONNX file exported by the k2-fsa / sherpa-onnx project (Apache-2.0).",
            Changes: null,
            VoiceModelId: "campplus-zh-en-advanced"),

        new("titanet-small", NoticeKind.VoiceModel,
            "NVIDIA TitaNet-small",
            "NVIDIA",
            "NeMo Toolkit license (Apache License 2.0)", ApacheUrl,
            "https://catalog.ngc.nvidia.com/orgs/nvidia/teams/nemo/models/titanet_small ; used inside https://huggingface.co/" + VoiceModelRepos.Hybrid,
            "NVIDIA TitaNet-small, NVIDIA NeMo, licensed under the NeMo Toolkit license (Apache-2.0). "
            + "Koluguri, Park and Ginsburg, \"TitaNet: Neural Model for speaker representation with 1D Depth-wise separable convolutions and global context\" (ICASSP 2022).",
            Changes: "Converted to ONNX; the classifier head (logits) removed; the NeMo log-mel front end folded into the graph. The weights were not retrained."),

        new("campp-titanet-s-hybrid", NoticeKind.VoiceModel,
            "CAM++ + TitaNet-small (combined speaker model)",
            "Combination by the VoiceType project of the two models above",
            "Apache License 2.0 (CAM++ and NeMo Toolkit)", ApacheUrl,
            "https://huggingface.co/" + VoiceModelRepos.Hybrid,
            "Combined speaker model (optional): a modified work that merges the CAM++ model above with NVIDIA TitaNet-small "
            + "(NVIDIA NeMo, licensed under the NeMo Toolkit license, Apache-2.0). Not published, endorsed or sponsored by NVIDIA or the 3D-Speaker authors.",
            Changes: "MODIFIED. The two networks were converted to ONNX (CAM++ from opset 13 to 17), merged into one graph, the classifier head of TitaNet was removed, "
            + "both audio front ends were folded into the graph and the two embeddings were concatenated into one 384-value vector. The weights were not retrained.",
            VoiceModelId: "campp-titanet-s-hybrid"),

        new("sherpa-onnx-speaker-exports", NoticeKind.Export,
            "sherpa-onnx speaker-recognition model exports",
            "The k2-fsa / sherpa-onnx project",
            Apache + " (sherpa-onnx)", ApacheUrl,
            "https://github.com/k2-fsa/sherpa-onnx/releases/tag/speaker-recongition-models",
            "The ONNX files of CAM++ and TitaNet-small come from the speaker-recognition model release of the k2-fsa / sherpa-onnx project (Apache-2.0).",
            Changes: null),

        // ── Other models the app can download ──
        new("nemotron-3-diarization", NoticeKind.OtherModel,
            "Nemotron 3 Diarization (speaker detection)",
            "NVIDIA",
            "OpenMDW-1.1", null,
            "https://huggingface.co/DimQ1/nemotron-3-diarization-onnx (ONNX export of NVIDIA Nemotron-3-Diarization)",
            "Speaker detection uses an ONNX export of NVIDIA Nemotron-3-Diarization, under the OpenMDW-1.1 licence. The licence text comes with the model.",
            Changes: "Converted to ONNX; the INT8 version is quantised."),

        new("parakeet-tdt-0.6b-v3", NoticeKind.OtherModel,
            "Parakeet TDT 0.6B v3 and Parakeet Ultra (speech recognition)",
            "NVIDIA",
            "CC BY 4.0", CcBy4Url,
            "https://huggingface.co/DimQ1/parakeet-tdt-0.6b-v3-onnx ; https://huggingface.co/DimQ1/parakeet-ultra-onnx",
            "Speech recognition uses NVIDIA Parakeet TDT 0.6B v3, licensed under CC BY 4.0.",
            Changes: "Converted to ONNX; the INT8 and INT4 versions are quantised."),

        new("gigaam-multilingual-v2", NoticeKind.OtherModel,
            "GigaAM Multilingual v2 (speech recognition)",
            "ai-sage / SberDevices",
            "MIT", null,
            "https://huggingface.co/DimQ1/gigaam-multilingual-v2-onnx (ONNX export of ai-sage/GigaAM-Multilingual-v2)",
            "Speech recognition uses GigaAM-Multilingual v2 by ai-sage / SberDevices, under the MIT licence.",
            Changes: "Converted to ONNX; the INT4 and INT8 versions are quantised."),

        new("alloy-asr-multilingual", NoticeKind.OtherModel,
            "Alloy Multilingual (speech recognition)",
            "Combination by the VoiceType project of Fluid Speech Pro (FluidVoice), built on Parakeet (NVIDIA) and Parakeet Ultra (Moondream), and GigaAM (ai-sage / SberDevices)",
            "CC BY 4.0 (Parakeet parts); MIT and Apache-2.0 (GigaAM parts)", CcBy4Url,
            "https://huggingface.co/DimQ1/alloy-asr-multilingual-onnx (see the NOTICE.md of the repo)",
            "Alloy joins Fluid Speech Pro by FluidVoice, built on NVIDIA Parakeet TDT 0.6B v3 and Moondream Parakeet Ultra (CC BY 4.0), with the GigaAM-v4 Russian stack (ai-sage / SberDevices, MIT and Apache-2.0 parts). Builds before int4-int8-v4 hold Parakeet Ultra itself.",
            Changes: "MODIFIED. Layers of the two models combined in one ONNX graph; quantised to INT4 and INT8."),

        new("silero-vad", NoticeKind.OtherModel,
            "Silero VAD (voice activity detection)",
            "Silero Team (snakers4)",
            "MIT", null,
            "https://github.com/snakers4/silero-vad",
            "Pauses in speech are found with the Silero VAD model, under the MIT licence.",
            Changes: null),
    ];

    public static ThirdPartyNotice? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : All.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The notice of a downloadable voice model.</summary>
    public static ThirdPartyNotice? For(VoiceCatalogModel model) =>
        All.FirstOrDefault(n => string.Equals(n.VoiceModelId, model.Id, StringComparison.Ordinal));

    public static IReadOnlyList<ThirdPartyNotice> OfKind(NoticeKind kind) => All.Where(n => n.Kind == kind).ToList();

    /// <summary>Largest notice file the screen reads (the file of a model repo is a few KB; anything bigger is not a notice).</summary>
    public const int MaxNoticeFileBytes = 64 * 1024;

    /// <summary>
    /// The <c>NOTICE.md</c> that came with an installed voice model (the model's own text), or null when the model is not installed in
    /// <paramref name="layout"/> or the file is missing (a folder copied by hand).
    /// </summary>
    public static string? InstalledNoticeText(VoiceCatalogModel model, ModelStorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(layout);
        var path = Path.Combine(layout.DiarizationModelPath(model.Folder), VoiceModelCatalog.NoticeFile);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > MaxNoticeFileBytes)
                return null;
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
