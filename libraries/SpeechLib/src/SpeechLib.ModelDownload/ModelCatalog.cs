namespace SpeechLib.ModelDownload;

/// <summary>
/// The single source of truth for the downloadable ASR model catalog, used
/// by the Uno app. Each entry carries a commercial name, a
/// plain-language description, and structured measured metrics (WER, speed).
/// Metrics come from build/wer-reports/*-20261026.md (Common Voice 17, 250 ru + 250 en
/// files, tools/WerEval --streaming on one machine and day: CPU, 4 threads for Nemotron,
/// library defaults; Parakeet's RTF includes its live preview passes).
/// </summary>
public static class ModelCatalog
{
    private const string Cv17 = "Common Voice 17 (250 ru + 250 en)";

    public static IReadOnlyList<ModelDescriptor> Models { get; } = new List<ModelDescriptor>
    {
        // ── Parakeet TDT 0.6B v3 (multilingual, 25 European languages, streaming) ─
        new(
            CommercialName: "Parakeet TDT 0.6B v3",
            RepoId: "DimQ1/parakeet-tdt-0.6b-v3-onnx",
            Tagline: "Original Parakeet v3, live text",
            Description: "NVIDIA's original Parakeet v3 with live streaming: words show within a fraction of a second and settle about a second later. 25 European languages, compact 4-bit download.",
            SizeBytes: 730_850_263,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(9.05, 6.67, 11.23), new SpeedMetrics(0.498), Cv17, "build/wer-reports/parakeet-tdt-int4-20261026.md"),
            QuantizationFolder: "int4"),
        new(
            CommercialName: "Parakeet TDT 0.6B v3 Compact",
            RepoId: "DimQ1/parakeet-tdt-0.6b-v3-onnx",
            Tagline: "Same accuracy, smaller download",
            Description: "The 4-bit Parakeet v3 with a repacked encoder: a third smaller download and about 190 MB less memory, with the same accuracy on our test set. Good for phones and machines with little RAM.",
            SizeBytes: 477_239_719,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.98, 6.58, 11.19), new SpeedMetrics(0.519), Cv17, "build/wer-reports/parakeet-tdt-int4-compact-20261026.md"),
            QuantizationFolder: "int4-compact"),
        new(
            CommercialName: "Parakeet TDT 0.6B v3",
            RepoId: "DimQ1/parakeet-tdt-0.6b-v3-onnx",
            Tagline: "Best accuracy, full precision",
            Description: "Full-precision Parakeet with live streaming. Slightly more accurate than INT4, at the cost of a much larger download and more memory.",
            SizeBytes: 2_549_945_719,
            Precision: ModelPrecision.Fp32,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.72, 6.14, 11.10), new SpeedMetrics(0.508), Cv17, "build/wer-reports/parakeet-tdt-fp32-20261026.md"),
            QuantizationFolder: "fp32"),
        new(
            CommercialName: "Parakeet TDT 0.6B v3",
            RepoId: "DimQ1/parakeet-tdt-0.6b-v3-onnx",
            Tagline: "Fastest Parakeet",
            Description: "Lightest CPU load of the Parakeet variants, with lower accuracy on our test set.",
            SizeBytes: 670_619_803,
            Precision: ModelPrecision.Int8,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(12.84, 9.86, 15.58), new SpeedMetrics(0.296), Cv17, "build/wer-reports/parakeet-tdt-int8-20261026.md"),
            QuantizationFolder: "int8"),

        // ── Parakeet Ultra (moondream/parakeet-ultra: parakeet-tdt-0.6b-v3 post-trained, same graphs and runtime) ─
        // Measured 2026-12-04 with the same WerEval --streaming setup; v3 rerun that day: INT4 9.12 %, compact 8.96 %.
        new(
            CommercialName: "Parakeet Ultra 0.6B",
            RepoId: "DimQ1/parakeet-ultra-onnx",
            Tagline: "Recommended — fewest errors, live text",
            Description: "Parakeet v3 post-trained by Moondream: the fewest errors on our test set, most of all in Russian. Words show within a fraction of a second and settle about a second later. 25 European languages, compact 4-bit download.",
            SizeBytes: 730_850_263,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.31, 5.51, 10.87), new SpeedMetrics(0.433), Cv17, "build/wer-reports/parakeet-ultra-int4-20261204.md"),
            QuantizationFolder: "int4",
            IsRecommended: true),
        new(
            CommercialName: "Parakeet Ultra 0.6B Compact",
            RepoId: "DimQ1/parakeet-ultra-onnx",
            Tagline: "Post-trained Parakeet, smaller download",
            Description: "Parakeet Ultra with a repacked encoder: a third smaller download and less memory, still fewer errors than the original Parakeet on our test set. Good for phones and machines with little RAM.",
            SizeBytes: 477_239_719,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.56, 5.71, 11.19), new SpeedMetrics(0.428), Cv17, "build/wer-reports/parakeet-ultra-int4-compact-20261204.md"),
            QuantizationFolder: "int4-compact"),

        // ── Alloy (training-free hybrid, tools/converters/Alloy): Parakeet Ultra layers 0..19 as the shared trunk, then per language ──
        // either the GigaAM-v4 stack with its e2e head (punctuation, capitals; Russian) or Parakeet Ultra layers 20..23 (English and every other
        // language), chosen by a language identifier inside the encoder graph. The first build sent English through the raw GigaAM head too,
        // which writes neither punctuation nor capitals: English now runs the Parakeet branch. Weights: Parakeet (CC-BY-4.0) + GigaAM-v4
        // (MIT, Apache-2.0 parts); see the repo's NOTICE.md. Measured 2026-12-14 on an idle CPU, tools/WerEval --streaming (default right context of
        // the folder: 0.96 s), CV17 TEST, 10 languages (en + ru re-run with this build, the other eight unchanged: same branch); RTF of the Russian
        // run (English 0.37, the other languages about 0.45). Russian: the e2e head writes e for yo, which the strict WER counts (5.51 %; 3.19 % with
        // yo folded into e; the raw head, which wrote no punctuation, had 2.66 %). A run under CPU load is NOT comparable: the streaming step rate adapts to the step time.
        new(
            CommercialName: "Alloy Multilingual",
            RepoId: "DimQ1/alloy-asr-multilingual-onnx",
            Tagline: "Best Russian, plus all Parakeet languages",
            Description: "Alloy joins Parakeet Ultra with a GigaAM Russian stack in one download and picks the right one for the language you speak. Punctuation and capital letters in every language, Russian errors well below Parakeet's when e and yo are treated alike, English and the other European languages as in Parakeet Ultra. Live text, compact 4-bit and 8-bit weights.",
            SizeBytes: 727_001_625,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(7.89, 5.51, 11.05), new SpeedMetrics(0.53), Cv17, "build/wer-reports/alloy-asr-multilingual-int4-int8-e2e-20261214.md"),
            QuantizationFolder: "int4-int8-v2"), // revision 2 (punctuation); int4-int8 on HF is revision 1, kept for old downloads
        // ── GigaAM-Multilingual v2 (ai-sage, MIT; 21 languages, cache-aware streaming, plain ONNX Runtime) ─
        // Measured 2026-12-14 on an idle CPU, tools/WerEval gigaam --streaming --vad --future 640, CV17 TEST, 250 clips x 9 languages (en ru de es fr it nl pt pl):
        // WER = total over the nine languages (strict normaliser; Russian with yo folded into e: 3.77 % INT4, 3.58 % INT8), RTF = whole run. The raw head would be
        // 7.72 % (INT4) but writes no punctuation; the app uses the e2e head.
        new(
            CommercialName: "GigaAM Multilingual v2",
            RepoId: "DimQ1/gigaam-multilingual-v2-onnx",
            Tagline: "21 languages, light on memory",
            Description: "GigaAM-Multilingual v2 by SberDevices: 21 languages with punctuation and capital letters. Live text in short steps, compact 4-bit download.",
            SizeBytes: 521_330_629,
            Precision: ModelPrecision.Int4,
            ContextWindow: "0.64s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.71, 6.09, 13.23), new SpeedMetrics(0.127), Cv17, "build/wer-reports/gigaam-int4-20261214.md"),
            QuantizationFolder: "int4"),
        new(
            CommercialName: "GigaAM Multilingual v2",
            RepoId: "DimQ1/gigaam-multilingual-v2-onnx",
            Tagline: "21 languages, 8-bit precision",
            Description: "The 8-bit build of GigaAM-Multilingual v2: a larger download and about twice the memory of the 4-bit one.",
            SizeBytes: 906_425_690,
            Precision: ModelPrecision.Int8,
            ContextWindow: "0.64s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.26, 5.90, 12.56), new SpeedMetrics(0.154), Cv17, "build/wer-reports/gigaam-int8-20261214.md"),
            QuantizationFolder: "int8"),

        // ── Nemotron 3.5 ASR (RNN-T, ONNX Runtime, streaming) ──
        new(
            CommercialName: "Nemotron 3.5 ASR",
            RepoId: "DimQ1/nemotron-3.5-asr-streaming-0.6b-onnx-int4-c112-cpu",
            Tagline: "Higher quality, low CPU load",
            Description: "More audio context for better accuracy and the lowest CPU load. Text appears with a slight lag.",
            SizeBytes: 793_577_927,
            Precision: ModelPrecision.Int4,
            ContextWindow: "1.12s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.HighQuality,
            Research: new ModelResearch(new WerMetrics(17.98, 14.75, 20.95), new SpeedMetrics(0.125), Cv17, "build/wer-reports/nemotron-cpu-int4-c112-20261026.md")),
        new(
            CommercialName: "Nemotron 3.5 ASR Compact",
            RepoId: "DimQ1/nemotron-3.5-asr-streaming-0.6b-onnx-int4-c112-compact-cpu",
            Tagline: "Higher quality, smaller and faster",
            Description: "The 1.12s Nemotron with a repacked encoder: a 37% smaller download, about a quarter faster and 250 MB less memory, with the same accuracy on our test set.",
            SizeBytes: 496_195_057,
            Precision: ModelPrecision.Int4,
            ContextWindow: "1.12s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.HighQuality,
            Research: new ModelResearch(new WerMetrics(17.94, 14.75, 20.86), new SpeedMetrics(0.095), Cv17, "build/wer-reports/nemotron-cpu-int4-c112-compact-20261026.md")),
        new(
            CommercialName: "Nemotron 3.5 ASR",
            RepoId: "DimQ1/nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c112-cpu",
            Tagline: "Best accuracy",
            Description: "Full precision and maximum accuracy, at the cost of a larger download and more memory.",
            SizeBytes: 2_599_226_295,
            Precision: ModelPrecision.Fp32,
            ContextWindow: "1.12s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.HighQuality,
            Research: new ModelResearch(new WerMetrics(16.22, 12.86, 19.31), new SpeedMetrics(0.127), Cv17, "build/wer-reports/nemotron-cpu-fp32-c112-20261026.md")),
        new(
            CommercialName: "Nemotron 3.5 ASR",
            RepoId: "DimQ1/nemotron-3.5-asr-streaming-0.6b-onnx-int4-c056-cpu",
            Tagline: "Fast response, low CPU load",
            Description: "Most responsive — words appear almost instantly as you speak. Compact 4-bit size.",
            SizeBytes: 793_577_927,
            Precision: ModelPrecision.Int4,
            ContextWindow: "0.56s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.FastDictation,
            Research: new ModelResearch(new WerMetrics(18.98, 15.18, 22.46), new SpeedMetrics(0.187), Cv17, "build/wer-reports/nemotron-cpu-int4-c056-20261026.md")),
        new(
            CommercialName: "Nemotron 3.5 ASR Compact",
            RepoId: "DimQ1/nemotron-3.5-asr-streaming-0.6b-onnx-int4-c056-compact-cpu",
            Tagline: "Fast response, smaller and faster",
            Description: "The 0.56s Nemotron with a repacked encoder: a third smaller download, about 30% faster and 200 MB less memory, with the same accuracy on our test set.",
            SizeBytes: 533_745_075,
            Precision: ModelPrecision.Int4,
            ContextWindow: "0.56s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.FastDictation,
            Research: new ModelResearch(new WerMetrics(18.98, 15.28, 22.37), new SpeedMetrics(0.133), Cv17, "build/wer-reports/nemotron-cpu-int4-c056-compact-20261026.md")),
        new(
            CommercialName: "Nemotron 3.5 ASR",
            RepoId: "DimQ1/nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c056-cpu",
            Tagline: "Fast response, full precision",
            Description: "Full precision with the shortest delay. Good when you want responsiveness without giving up accuracy.",
            SizeBytes: 2_599_226_295,
            Precision: ModelPrecision.Fp32,
            ContextWindow: "0.56s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.FastDictation,
            Research: new ModelResearch(new WerMetrics(16.57, 13.97, 18.95), new SpeedMetrics(0.211), Cv17, "build/wer-reports/nemotron-cpu-fp32-c056-20261026.md")),

        // ── Qwen3-ASR 1.7B (hybrid INT4 decoder, block streaming) ──
        new(
            CommercialName: "Qwen3-ASR 1.7B",
            RepoId: "andrewleech/qwen3-asr-1.7b-onnx",
            Tagline: "Qwen3 quality · block streaming",
            Description: "High-quality multilingual recognition using Qwen3's decoder with 2-second encoder blocks and a fixed 16-second feature context. Text appears sooner, with a higher CPU load than Nemotron.",
            SizeBytes: 4_133_826_683,
            Precision: ModelPrecision.Int4,
            ContextWindow: "16s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.HighQuality,
            Research: new ModelResearch(Dataset: Cv17)),

    };

    /// <summary>The recommended everyday model (Parakeet Ultra INT4: fewest errors, live streaming).</summary>
    public static ModelDescriptor Recommended => Models.First(m => m.IsRecommended);

    /// <summary>
    /// Catalog entries in display order: the recommended model first, then the
    /// remaining variants with their family kept together (stable sort).
    /// </summary>
    public static IReadOnlyList<ModelDescriptor> OrderedModels { get; } =
        Models.OrderBy(m => m.IsRecommended ? 0 : 1).ToList();

    /// <summary>Star ratings and category winners, computed once for the whole catalog.</summary>
    public static ModelRankingTable Ranking { get; } = ModelRankingTable.For(Models);

    /// <summary>
    /// Human-readable name of a downloaded model folder: the catalog title when the
    /// folder belongs to a known variant, otherwise the folder name itself.
    /// </summary>
    public static string DescribeFolder(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            return "no model selected";

        return FindBySubfolder(folderName)?.Title ?? folderName;
    }

    /// <summary>
    /// Finds a catalog entry by its downloaded folder name (<see cref="ModelDescriptor.SubfolderName"/>),
    /// or null when the folder is not part of the catalog (custom/local model).
    /// </summary>
    public static ModelDescriptor? FindBySubfolder(string folderName)
        => Models.FirstOrDefault(m =>
            string.Equals(m.SubfolderName, folderName, StringComparison.OrdinalIgnoreCase));
}
