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

    /// <summary>The 25 European languages of Parakeet TDT v3 and everything built on it. Declared before <see cref="Models"/>, which uses it.</summary>
    private static readonly string[] ParakeetLanguages =
    [
        "bg", "cs", "da", "de", "el", "en", "es", "et", "fi", "fr", "hr", "hu", "it", "lt", "lv", "mt", "nl", "pl", "pt", "ro", "ru", "sk", "sl", "sv", "uk",
    ];

    /// <summary>
    /// Alloy knows the same languages but is not proposed for two of them, because it makes more errors there than Parakeet Ultra: Ukrainian, which sometimes
    /// goes to its Russian branch, and Slovenian, which comes out in English more often (docs/research/asr/hybrid-early-fork.md, "Другие языки").
    /// </summary>
    private static readonly string[] AlloyLanguages = [.. ParakeetLanguages.Except(["uk", "sl"])];

    /// <summary>The 21 languages of GigaAM-Multilingual v2 (<c>config.json</c> of the model).</summary>
    private static readonly string[] GigaAmLanguages =
    [
        "az", "ba", "be", "de", "en", "es", "fr", "hy", "it", "ka", "kk", "ky", "nl", "pl", "pt", "ro", "ru", "tg", "tk", "tt", "uz",
    ];

    /// <summary>
    /// The languages Nemotron 3.5 ASR transcribes as it is (model card: "transcription-ready" and "broad-coverage"). Its other eight locales need
    /// fine-tuning first; Thai gave no text at all in our test.
    /// </summary>
    private static readonly string[] NemotronLanguages =
    [
        "ar", "bg", "cs", "da", "de", "en", "es", "et", "fi", "fr", "hi", "hr", "hu", "it", "ja", "ko", "nb", "nl", "pl", "pt", "ro", "ru", "sk",
        "sv", "tr", "uk", "vi", "zh",
    ];

    /// <summary>
    /// WER per language on the nine sets that all models of build/wer-reports/gigaam-matrix-20261214.md were run on (Common Voice 17 TEST,
    /// 250 clips each, "ё" = "е").
    /// </summary>
    private static Dictionary<string, double> NineLanguages(double en, double ru, double de, double es, double fr, double it, double nl, double pt, double pl) => new()
    {
        ["en"] = en, ["ru"] = ru, ["de"] = de, ["es"] = es, ["fr"] = fr, ["it"] = it, ["nl"] = nl, ["pt"] = pt, ["pl"] = pl,
    };

    public static IReadOnlyList<ModelDescriptor> Models { get; } = new List<ModelDescriptor>
    {
        // ── Parakeet TDT 0.6B v3 (multilingual, 25 European languages, streaming) ─
        new(
            CommercialName: "Parakeet TDT 0.6B v3",
            RepoId: "DimQ1/parakeet-tdt-0.6b-v3-onnx",
            Languages: ParakeetLanguages,
            Tagline: "Original Parakeet v3, live text",
            Description: "NVIDIA's original Parakeet v3 with live streaming: words show within a fraction of a second and settle about a second later. 25 European languages, compact 4-bit download.",
            SizeBytes: 730_850_263,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(9.05, 6.67, 11.23), new SpeedMetrics(0.498), Cv17, "build/wer-reports/parakeet-tdt-int4-20261026.md", LongSpeechPercent: 10.14),
            QuantizationFolder: "int4"),
        new(
            CommercialName: "Parakeet TDT 0.6B v3 Compact",
            RepoId: "DimQ1/parakeet-tdt-0.6b-v3-onnx",
            Languages: ParakeetLanguages,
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
            Languages: ParakeetLanguages,
            Tagline: "Best accuracy, full precision",
            Description: "Full-precision Parakeet with live streaming. Slightly more accurate than INT4, at the cost of a much larger download and more memory.",
            SizeBytes: 2_549_945_719,
            Precision: ModelPrecision.Fp32,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.72, 6.14, 11.10), new SpeedMetrics(0.508), Cv17, "build/wer-reports/parakeet-tdt-fp32-20261026.md", LongSpeechPercent: 11.61),
            QuantizationFolder: "fp32"),
        new(
            CommercialName: "Parakeet TDT 0.6B v3",
            RepoId: "DimQ1/parakeet-tdt-0.6b-v3-onnx",
            Languages: ParakeetLanguages,
            Tagline: "Fastest Parakeet",
            Description: "Lightest CPU load of the Parakeet variants, with lower accuracy on our test set.",
            SizeBytes: 670_619_803,
            Precision: ModelPrecision.Int8,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(12.84, 9.86, 15.58), new SpeedMetrics(0.296), Cv17, "build/wer-reports/parakeet-tdt-int8-20261026.md"),
            QuantizationFolder: "int8"),

        // ── Parakeet Ultra (moondream/parakeet-ultra: parakeet-tdt-0.6b-v3 post-trained) ─
        // int4-v2 (2026-12-24): the encoder keeps the last 20 s in a cache instead of computing a 5 s window again, INT4 calibrated in closed form
        // (docs/research/asr/parakeet-hybrid-quality-speed.md). WER on the short clips of Common Voice is that of the build before, long recordings are the gain.
        // WER: tools/WerEval --streaming with a fixed step of 0.32 s, which is what an idle CPU gives the other entries too; RTF on an idle CPU.
        // The build before (int4: 0.433 in Retired) needs 0.28 with the recognizer of today, its catalog value is from the recognizer of its time.
        new(
            CommercialName: "Parakeet Ultra 0.6B",
            RepoId: "DimQ1/parakeet-ultra-onnx",
            Languages: ParakeetLanguages,
            Tagline: "Live text, easy on processor and memory",
            Description: "Parakeet v3 post-trained by Moondream. Words show within a fraction of a second and settle about a second later. Keeps the last 20 seconds in mind: in long recordings it misses and invents far fewer words than the previous version (tested in English). 25 European languages, compact 4-bit download.",
            SizeBytes: 474_343_319,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.72, 6.43, 10.83), new SpeedMetrics(0.21), Cv17, "docs/research/asr/parakeet-hybrid-quality-speed.md",
                NineLanguages(10.83, 6.24, 5.35, 4.52, 7.29, 4.43, 8.87, 8.75, 5.12), LongSpeechPercent: 2.30, BackgroundVoicesPercent: 13.97),
            QuantizationFolder: "int4-v2",
            IsRecommended: true,
            Replaces:
            [
                "parakeet-tdt-0.6b-v3-onnx-int4", "parakeet-tdt-0.6b-v3-onnx-int4-compact", "parakeet-tdt-0.6b-v3-onnx-int8", "parakeet-tdt-0.6b-v3-onnx-fp32",
                "parakeet-ultra-onnx-int4", "parakeet-ultra-onnx-int4-compact",
            ]),

        // ── Alloy (training-free hybrid, tools/converters/Alloy): layers 0..11 of Fluid Speech Pro (a Parakeet) as the shared trunk, then per language ──
        // either the GigaAM-v4 stack with its e2e head (punctuation, capitals; Russian) or layers 12..23 of Fluid Speech Pro (English and every other
        // language), chosen by a language identifier inside the encoder graph. Weights: Fluid Speech Pro, which goes back to Parakeet Ultra and Parakeet v3
        // (CC-BY-4.0), + GigaAM-v4 (MIT, Apache-2.0 parts); see the repo's NOTICE.md. int4-int8-v4 (2026-12-31, docs/research/asr/hybrid-early-fork.md):
        // the fork after 12 layers instead of 20, newer Parakeet weights, a language memory between steps, Russian feed-forward layers in INT4.
        // Russian: the e2e head writes yo, most references write e, so the strict WER of the card is higher than the one with yo = e in ErrorsByLanguage.
        // Speed: 0.71 (Russian) and 0.91 (English) of the time of int4-int8-v3 in runs side by side, applied to the 0.35 and 0.24 measured for that build.
        new(
            CommercialName: "Alloy Multilingual",
            RepoId: "DimQ1/alloy-asr-multilingual-onnx",
            Languages: AlloyLanguages,
            Tagline: "Russian, English and the other Parakeet languages",
            Description: "Alloy joins two models in one download, Fluid Speech Pro (a newer Parakeet) and a GigaAM stack for Russian, and picks the right one for the language you speak. Punctuation and capital letters in every language. After pauses and in noise it loses far fewer Russian words than the previous version, it makes fewer mistakes in English, and it is faster and needs less memory. Live text, compact 4-bit and 8-bit weights.",
            SizeBytes: 609_149_724,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.22, 5.71, 10.52), new SpeedMetrics(0.23), Cv17, "docs/research/asr/hybrid-early-fork.md",
                NineLanguages(10.52, 3.43, 5.90, 4.56, 7.41, 4.27, 8.92, 8.18, 5.12), LongSpeechPercent: 2.29, BackgroundVoicesPercent: 13.11),
            QuantizationFolder: "int4-int8-v4",
            Replaces:
            [
                "alloy-asr-multilingual-onnx-int4-int8", "alloy-asr-multilingual-onnx-int4-int8-v2", "alloy-asr-multilingual-onnx-int4-int8-v3",
            ]),

        // ── GigaAM-Multilingual v2 (ai-sage, MIT; 21 languages, plain ONNX Runtime) ─
        // Full context over a window with a cached left context, run by the Parakeet recognizer (2026-12-24, docs/research/asr/gigaam-window.md); the builds in
        // Retired are the model's own streaming mode, which hears at most 0.64 s ahead. CV17 TEST, 250 clips x 9 languages, the language told: 8.71 -> 6.85 %
        // strict, 8.47 -> 6.62 % with yo = e; all nine languages gained. The total of the entry is Russian and English only, like that of every other model.
        // Background voices: 36.64 % with the recognizer before 2026-12-31, which forgot its context in the pause itself (docs/research/asr/hybrid-early-fork.md).
        new(
            CommercialName: "GigaAM Multilingual v2",
            RepoId: "DimQ1/gigaam-multilingual-v2-onnx",
            Languages: GigaAmLanguages,
            Tagline: "21 languages, few errors, light on memory",
            Description: "GigaAM-Multilingual v2 by SberDevices: 21 languages with punctuation and capital letters. Text appears after about a second and is final about two seconds after you speak, with about a fifth fewer errors than the previous version. It is most accurate when you choose the language you speak. Compact 4-bit download.",
            SizeBytes: 503_433_497,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.63, 5.51, 11.50), new SpeedMetrics(0.164), Cv17, "docs/research/asr/gigaam-window.md",
                NineLanguages(11.50, 3.34, 5.39, 5.02, 9.20, 5.29, 8.31, 4.44, 6.05), LongSpeechPercent: 2.67, BackgroundVoicesPercent: 11.40),
            QuantizationFolder: "int4-v2",
            Replaces: ["gigaam-multilingual-v2-onnx-int4", "gigaam-multilingual-v2-onnx-int8"]),

        // ── Nemotron 3.5 ASR (RNN-T, ONNX Runtime, streaming) ──
        new(
            CommercialName: "Nemotron 3.5 ASR",
            RepoId: "DimQ1/nemotron-3.5-asr-streaming-0.6b-onnx-int4-c112-cpu",
            Languages: NemotronLanguages,
            Tagline: "Higher quality, low CPU load",
            Description: "More audio context for better accuracy and the lowest CPU load. Text appears with a slight lag.",
            SizeBytes: 793_577_927,
            Precision: ModelPrecision.Int4,
            ContextWindow: "1.12s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.HighQuality,
            Research: new ModelResearch(new WerMetrics(17.98, 14.75, 20.95), new SpeedMetrics(0.125), Cv17, "build/wer-reports/nemotron-cpu-int4-c112-20261026.md",
                NineLanguages(20.95, 14.56, 11.54, 9.03, 12.75, 9.76, 66.95, 11.03, 30.41))),
        new(
            CommercialName: "Nemotron 3.5 ASR Compact",
            RepoId: "DimQ1/nemotron-3.5-asr-streaming-0.6b-onnx-int4-c112-compact-cpu",
            Languages: NemotronLanguages,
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
            Languages: NemotronLanguages,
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
            Languages: NemotronLanguages,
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
            Languages: NemotronLanguages,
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
            Languages: NemotronLanguages,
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

    /// <summary>
    /// Former entries: builds that a newer one has replaced. They are not offered any more, but many users have them: the app needs their names, and their
    /// measured numbers to compare an offer with. Their folders stay on Hugging Face for the app versions that know nothing newer. The date tells them
    /// from their successor of the same name.
    /// </summary>
    public static IReadOnlyList<ModelDescriptor> Retired { get; } = new List<ModelDescriptor>
    {
        // Measured 2026-12-04, tools/WerEval --streaming on an idle CPU.
        new(
            CommercialName: "Parakeet Ultra 0.6B (2026-12-04)",
            RepoId: "DimQ1/parakeet-ultra-onnx",
            Languages: ParakeetLanguages,
            Tagline: "Previous version",
            Description: "The first build of Parakeet Ultra, replaced by a faster one that makes fewer errors in long recordings.",
            SizeBytes: 730_850_263,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.31, 5.51, 10.87), new SpeedMetrics(0.433), Cv17, "build/wer-reports/parakeet-ultra-int4-20261204.md",
                NineLanguages(10.87, 5.32, 5.64, 4.85, 7.56, 4.39, 9.01, 8.81, 4.90), LongSpeechPercent: 8.30),
            QuantizationFolder: "int4"),
        new(
            CommercialName: "Parakeet Ultra 0.6B Compact (2026-12-04)",
            RepoId: "DimQ1/parakeet-ultra-onnx",
            Languages: ParakeetLanguages,
            Tagline: "Previous version",
            Description: "The first compact build of Parakeet Ultra, replaced by a faster one that makes fewer errors in long recordings.",
            SizeBytes: 477_239_719,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.56, 5.71, 11.19), new SpeedMetrics(0.428), Cv17, "build/wer-reports/parakeet-ultra-int4-compact-20261204.md"),
            QuantizationFolder: "int4-compact"),
        // Revision 3, measured 2026-12-24 on an idle CPU.
        new(
            CommercialName: "Alloy Multilingual (2026-12-24)",
            RepoId: "DimQ1/alloy-asr-multilingual-onnx",
            Languages: [.. ParakeetLanguages.Except(["uk"])],
            Tagline: "Previous version",
            Description: "The third build of Alloy, replaced by a smaller and faster one that makes fewer errors in English and loses fewer Russian words after pauses.",
            SizeBytes: 724_154_245,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.31, 5.56, 10.83), new SpeedMetrics(0.30), Cv17, "docs/research/asr/parakeet-hybrid-quality-speed.md",
                NineLanguages(10.83, 3.24, 5.30, 4.43, 7.22, 4.15, 8.22, 8.56, 4.85), LongSpeechPercent: 2.62, BackgroundVoicesPercent: 13.24),
            QuantizationFolder: "int4-int8-v3"),
        // Revision 2, measured 2026-12-14 on an idle CPU; RTF of the Russian run (English 0.37, the other languages about 0.45).
        new(
            CommercialName: "Alloy Multilingual (2026-12-14)",
            RepoId: "DimQ1/alloy-asr-multilingual-onnx",
            Languages: [.. ParakeetLanguages.Except(["uk", "bg"])], // it takes both for Russian: three words in four wrong
            Tagline: "Previous version",
            Description: "The second build of Alloy, replaced by a faster one that makes fewer errors in long recordings and no longer takes Bulgarian for Russian.",
            SizeBytes: 727_001_625,
            Precision: ModelPrecision.Int4,
            ContextWindow: null,
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(8.40, 5.51, 11.05), new SpeedMetrics(0.53), Cv17, "build/wer-reports/alloy-asr-multilingual-int4-int8-e2e-20261214.md",
                NineLanguages(11.05, 3.19, 5.60, 4.89, 7.29, 4.19, 8.68, 8.94, 5.01), LongSpeechPercent: 10.09),
            QuantizationFolder: "int4-int8-v2"),
        // The streaming mode of the model itself, measured 2026-12-14 on an idle CPU, tools/WerEval gigaam --streaming --vad --future 640, the same nine sets
        // (strict normaliser; Russian with yo folded into e: 3.77 % INT4, 3.58 % INT8).
        new(
            CommercialName: "GigaAM Multilingual v2 (2026-12-14)",
            RepoId: "DimQ1/gigaam-multilingual-v2-onnx",
            Languages: GigaAmLanguages,
            Tagline: "Previous version",
            Description: "The first build of GigaAM-Multilingual v2, replaced by one that makes fewer errors.",
            SizeBytes: 521_330_629,
            Precision: ModelPrecision.Int4,
            ContextWindow: "0.64s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(9.81, 6.09, 13.23), new SpeedMetrics(0.127), Cv17, "build/wer-reports/gigaam-int4-20261214.md",
                NineLanguages(13.23, 3.77, 6.45, 5.40, 9.77, 6.91, 15.97, 5.52, 8.56), LongSpeechPercent: 3.10),
            QuantizationFolder: "int4"),
        new(
            CommercialName: "GigaAM Multilingual v2 (2026-12-14)",
            RepoId: "DimQ1/gigaam-multilingual-v2-onnx",
            Languages: GigaAmLanguages,
            Tagline: "Previous version",
            Description: "The first 8-bit build of GigaAM-Multilingual v2, replaced by a smaller one that makes fewer errors.",
            SizeBytes: 906_425_690,
            Precision: ModelPrecision.Int8,
            ContextWindow: "0.64s",
            Latency: ModelLatencyProfile.Streaming,
            UseCase: ModelUseCase.Multilingual,
            Research: new ModelResearch(new WerMetrics(9.37, 5.90, 12.56), new SpeedMetrics(0.154), Cv17, "build/wer-reports/gigaam-int8-20261214.md",
                NineLanguages(12.56, 3.58, 6.58, 5.44, 9.32, 5.89, 14.94, 5.26, 8.07)),
            QuantizationFolder: "int8"),
    };

    /// <summary>Every language that a model of the catalog states.</summary>
    public static IReadOnlyList<string> Languages { get; } =
        Models.SelectMany(m => m.Languages ?? []).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>The recommended everyday model (Parakeet Ultra: few errors, the lightest load of the accurate models, live streaming).</summary>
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
    /// Finds a catalog entry, also a former one (<see cref="Retired"/>), by its downloaded folder name (<see cref="ModelDescriptor.SubfolderName"/>),
    /// or null when the folder is not part of the catalog (custom/local model).
    /// </summary>
    public static ModelDescriptor? FindBySubfolder(string folderName)
        => Models.Concat(Retired).FirstOrDefault(m =>
            string.Equals(m.SubfolderName, folderName, StringComparison.OrdinalIgnoreCase));
}
