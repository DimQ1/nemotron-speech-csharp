namespace SpeechLib.Diarization;

/// <summary>The accept-threshold line <c>T(L) = Intercept + Slope * log10(max(L, MinLibrary))</c> of one speech language (a data row, see <see cref="SpeakerThresholdRule.Languages"/>).</summary>
public sealed record LanguageThreshold(double Intercept, double Slope);

/// <summary>
/// How a speaker-embedding model turns a cosine score into a decision: the accept threshold grows with the library size
/// (<c>T(L) = Intercept + Slope * log10(max(L, MinLibrary))</c>), the suggestion tier sits <see cref="SuggestOffset"/> below it,
/// and two thresholds per case drive the duplicate questions between centroids. One rule per model: scores of different models
/// are not comparable.
/// </summary>
/// <remarks>
/// Every value is a measurement of <c>docs/research/asr/speaker-identification-spike.md</c> (CAM++ sections 11.5 and 12.8; TitaNet and the hybrid
/// sections 12.8 and 13.6): 3 s probes, Common Voice 17, thresholds picked on DEV people and checked on TEST people. **Common Voice has one
/// session per speaker**, so every rate is an upper bound: same-person scores across rooms and microphones will be lower. A rule with
/// <see cref="IsMeasured"/> false is a placeholder for a model nobody measured: the UI says the thresholds are unverified.
/// </remarks>
public sealed record SpeakerThresholdRule
{
    /// <summary>Speech a centroid needs to count as a "long enrolment" for the duplicate thresholds (the enrolment length of section 11.5).</summary>
    public const double LongEnrolmentSeconds = 10;

    /// <summary>Intercept of the accept threshold (cosine) for a probe of 3 s.</summary>
    public double Intercept { get; init; } = 0.48;

    /// <summary>Growth of the accept threshold per decade of library size.</summary>
    public double Slope { get; init; } = 0.06;

    /// <summary>The library size below which <c>T</c> does not fall: the measured range starts at 20 people (section 11).</summary>
    public int MinLibrary { get; init; } = 20;

    /// <summary>Suggestion threshold = accept threshold minus this (measured on DEV: the offset at which 5 % of strangers reach the threshold).</summary>
    public double SuggestOffset { get; init; } = 0.055;

    /// <summary>Added to the accept (and suggest) threshold for a probe of <see cref="LongProbeSeconds"/> or more (not evaluated, section 11.5 item 1).</summary>
    public double LongProbeBonus { get; init; } = 0.015;

    /// <summary>Probe length from which <see cref="LongProbeBonus"/> applies in full; between <see cref="MinAcceptSeconds"/> and this it ramps linearly.</summary>
    public double LongProbeSeconds { get; init; } = 5;

    /// <summary>
    /// Speech seconds from which <see cref="LongerProbeBonus"/> applies in full (0 = no second step: the bonus stays flat from <see cref="LongProbeSeconds"/>). Between
    /// <see cref="LongProbeSeconds"/> and this the bonus ramps linearly from <see cref="LongProbeBonus"/> to <see cref="LongerProbeBonus"/> (spike section 14: the DEV
    /// threshold keeps rising up to about 8 s of speech, the 5 s flat bonus let 8 s probes name about 2 % of strangers).
    /// </summary>
    public double LongerProbeSeconds { get; init; }

    /// <summary>Bonus from <see cref="LongerProbeSeconds"/> on.</summary>
    public double LongerProbeBonus { get; init; }

    /// <summary>
    /// Accept lines per speech language (two-letter code, lower case) that replace <see cref="Intercept"/> / <see cref="Slope"/> when the language of the speech is known;
    /// every other language, "auto" and an unknown one use <see cref="Intercept"/> / <see cref="Slope"/> (so those must be the strict ones). Data, not branches:
    /// the scores of Russian speech sit higher than those of English (spike sections 12.5 and 14).
    /// </summary>
    public IReadOnlyDictionary<string, LanguageThreshold> Languages { get; init; } = new Dictionary<string, LanguageThreshold>();

    /// <summary>
    /// Added to the accept (and suggest) threshold for a person enrolled with <see cref="EnrolmentBonusFullSeconds"/> of speech or more (ramping up from
    /// <see cref="EnrolmentBonusFromSeconds"/>). A centroid of more speech is a better model of the person AND of look-alikes: the DEV threshold for 1 % unknown-named
    /// is 0.03 higher for a 3-clip (about 13 s) enrolment than for a one-clip (about 4 s) one in every condition and library size (ru; spike section 14), so the rule
    /// measured on one-clip enrolments let about 3 % of strangers get a name against the people enrolled the way the app does it (at least 10 s). 0 = not measured for the model.
    /// </summary>
    public double EnrolmentBonus { get; init; }

    /// <summary>Enrolment speech below which <see cref="EnrolmentBonus"/> is 0 (the one-clip enrolment of the measurements, about 4 s).</summary>
    public double EnrolmentBonusFromSeconds { get; init; } = 5;

    /// <summary>Enrolment speech from which <see cref="EnrolmentBonus"/> applies in full (the 3-clip enrolment, about 13 s; more is not measured).</summary>
    public double EnrolmentBonusFullSeconds { get; init; } = 12;

    /// <summary>Speech needed before a name is shown without a question (section 7).</summary>
    public double MinAcceptSeconds { get; init; } = 3;

    /// <summary>Speech needed before a "maybe Anna?" suggestion (section 7).</summary>
    public double MinSuggestSeconds { get; init; } = 2;

    /// <summary>
    /// Centroid against centroid at or above this, both made from at least <see cref="LongEnrolmentSeconds"/> of speech: "this voice is already in the library
    /// under another name". The smallest 0.01 step that flags at most 0.1 % of different-person pairs on DEV (section 12.8).
    /// </summary>
    public double DuplicateThreshold { get; init; } = 0.59;

    /// <summary>The same for a vector made from one clip of 3 to 5 s (a weaker duplicate test, so a lower threshold).</summary>
    public double DuplicateThresholdOneClip { get; init; } = 0.54;

    /// <summary>
    /// Added to <see cref="DuplicateThreshold"/> when two remembered voices are put together WITHOUT asking the user (numbers of unknown people that turn out to be one
    /// person): at the duplicate threshold itself 0 to 15 % of such merges joined two different people among 300 strangers, with this margin at most 1.3 %.
    /// </summary>
    public const double MergeMargin = 0.05;

    /// <summary>Two voices made from at least <see cref="LongEnrolmentSeconds"/> each are one person without a question from this cosine on.</summary>
    public double MergeThreshold => DuplicateThreshold + MergeMargin;

    /// <summary>
    /// The first percentile of same-person scores for an enrolment of at least <see cref="LongEnrolmentSeconds"/>: a correct assignment falls below it in
    /// about 1 to 2 % of the cases (section 12.8). Measured on same-session data; <see cref="SameNameMargin"/> is taken off for real use.
    /// </summary>
    public double SameNameThreshold { get; init; } = 0.582;

    /// <summary>The same for an enrolment made from one clip.</summary>
    public double SameNameThresholdOneClip { get; init; } = 0.335;

    /// <summary>
    /// Taken off <see cref="SameNameThreshold"/> for the "same name, different voice" question in the app (section 12.8: "suggested for real use: minus 0.10"):
    /// with it a wrong person still raises the question in 95 to 99 % of the cases while a correct assignment raises it about 1 %; the real cross-session rate is unmeasured.
    /// </summary>
    public double SameNameMargin { get; init; } = 0.10;

    /// <summary><see cref="SameNameMargin"/> for a vector made from one clip or one window; null = the same.</summary>
    public double? SameNameMarginOneClip { get; init; }

    /// <summary>
    /// Groups of replies of ONE recording are one person from this cosine on (<c>ReplyLinker</c>). Nobody has to be found among many people here, so it lies below
    /// <see cref="Accept"/> and does not grow with the library.
    /// </summary>
    public double SamePerson { get; init; } = ReplyLinker.SamePerson;

    /// <summary>
    /// A window further than this from the mean of a speaker's windows is somebody else's words or noise the detection gave them: it is left out of the voice, so a
    /// remembered voice is made of one person's speech.
    /// </summary>
    public double MinWindowCosine { get; init; } = 0.4;

    /// <summary>False for a placeholder that no measurement backs.</summary>
    public bool IsMeasured { get; init; } = true;

    /// <summary>
    /// Accept threshold for a library of <paramref name="people"/> and a probe of <paramref name="probeSeconds"/> of speech in <paramref name="language"/>
    /// (a code such as <c>ru</c>, <c>en-US</c>, <c>auto</c> or null: unknown languages use the default, strict line).
    /// </summary>
    /// <param name="enrolmentSeconds">Speech behind the library person's vectors (0 = unknown: no <see cref="EnrolmentBonus"/>).</param>
    public double Accept(int people, double probeSeconds, string? language = null, double enrolmentSeconds = 0)
    {
        var line = LineFor(language);
        return line.Intercept + line.Slope * Math.Log10(Math.Max(people, MinLibrary)) + Bonus(probeSeconds) + EnrolBonus(enrolmentSeconds);
    }

    /// <summary>Suggestion threshold: <see cref="Accept"/> minus <see cref="SuggestOffset"/>.</summary>
    public double Suggest(int people, double probeSeconds, string? language = null, double enrolmentSeconds = 0) =>
        Accept(people, probeSeconds, language, enrolmentSeconds) - SuggestOffset;

    private double EnrolBonus(double seconds)
    {
        if (EnrolmentBonus == 0 || seconds <= EnrolmentBonusFromSeconds)
            return 0;
        if (seconds >= EnrolmentBonusFullSeconds || EnrolmentBonusFullSeconds <= EnrolmentBonusFromSeconds)
            return EnrolmentBonus;
        return EnrolmentBonus * (seconds - EnrolmentBonusFromSeconds) / (EnrolmentBonusFullSeconds - EnrolmentBonusFromSeconds);
    }

    /// <summary>The accept line of a language code (<c>ru</c>, <c>RU</c>, <c>ru-RU</c>), else the default line.</summary>
    public LanguageThreshold LineFor(string? language)
    {
        if (Languages.Count > 0 && NormalizeLanguage(language) is { } code && Languages.TryGetValue(code, out var line))
            return line;
        return new LanguageThreshold(Intercept, Slope);
    }

    /// <summary>Two-letter lower-case code of a language tag; null for empty and for <c>auto</c>.</summary>
    public static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            return null;
        var tag = language.Trim();
        var cut = tag.IndexOfAny(['-', '_']);
        return (cut > 0 ? tag[..cut] : tag).ToLowerInvariant();
    }

    /// <summary>
    /// The duplicate-voice threshold for two centroids made from <paramref name="seconds"/> of speech (the shorter of the two): the long-enrolment value from
    /// <see cref="LongEnrolmentSeconds"/> on, else the one-clip value.
    /// </summary>
    public double Duplicate(double seconds) => seconds >= LongEnrolmentSeconds ? DuplicateThreshold : DuplicateThresholdOneClip;

    /// <summary>The score below which "same name, different voice" is asked: the measured threshold minus <see cref="SameNameMargin"/>.</summary>
    public double SameName(double seconds) =>
        seconds >= LongEnrolmentSeconds ? SameNameThreshold - SameNameMargin : SameNameThresholdOneClip - (SameNameMarginOneClip ?? SameNameMargin);

    private double Bonus(double probeSeconds)
    {
        if (LongerProbeSeconds > LongProbeSeconds && probeSeconds > LongProbeSeconds)
        {
            var t = Math.Min(1.0, (probeSeconds - LongProbeSeconds) / (LongerProbeSeconds - LongProbeSeconds));
            return LongProbeBonus + (LongerProbeBonus - LongProbeBonus) * t;
        }
        if (probeSeconds >= LongProbeSeconds)
            return LongProbeBonus;
        if (probeSeconds <= MinAcceptSeconds || LongProbeSeconds <= MinAcceptSeconds)
            return 0;
        return LongProbeBonus * (probeSeconds - MinAcceptSeconds) / (LongProbeSeconds - MinAcceptSeconds);
    }

    /// <summary>CAM++ zh-en advanced: accept 0.48 + 0.06 log10 L (11.5), suggest T - 0.055, duplicate 0.59 / 0.54, same name 0.582 / 0.335 (12.8).</summary>
    public static SpeakerThresholdRule CamPlus { get; } = new();

    /// <summary>TitaNet-small: accept 0.47 + 0.066 log10 L, suggest T - 0.055, duplicate 0.58 / 0.51, same name 0.521 / 0.388 (12.8).</summary>
    public static SpeakerThresholdRule TitaNetSmall { get; } = new()
    {
        Intercept = 0.47, Slope = 0.066, SuggestOffset = 0.055,
        DuplicateThreshold = 0.58, DuplicateThresholdOneClip = 0.51, SameNameThreshold = 0.521, SameNameThresholdOneClip = 0.388,
    };

    /// <summary>TitaNet-large: accept 0.45 + 0.065 log10 L, suggest T - 0.055, duplicate 0.56 / 0.48, same name 0.498 / 0.293 (12.8).</summary>
    public static SpeakerThresholdRule TitaNetLarge { get; } = new()
    {
        Intercept = 0.45, Slope = 0.065, SuggestOffset = 0.055,
        DuplicateThreshold = 0.56, DuplicateThresholdOneClip = 0.48, SameNameThreshold = 0.498, SameNameThresholdOneClip = 0.293,
    };

    /// <summary>
    /// CAM++ + TitaNet-small in one model: accept 0.455 + 0.062 log10 L (the line for "auto" / other languages), suggest T - 0.05, duplicate 0.57 / 0.50,
    /// same name 0.575 / 0.379 (12.8, 13.6). Spike section 14 (accuracy ru / en): one line per language from the clean 3 s DEV fits, ru 0.462 + 0.059 log10 L
    /// and en 0.419 + 0.060 log10 L (English strangers score lower, so the shared line cost English 2.5 points clean and 13 points at 10 dB); the probe-length bonus
    /// is 0.017 at 5 s and 0.027 from 8 s (the DEV thresholds of ru probes of 5.5 s and 8 s, en 5 s), and the threshold is 0.03 higher against a person enrolled with 12 s of speech or more.
    /// </summary>
    public static SpeakerThresholdRule Hybrid { get; } = new()
    {
        Intercept = 0.455, Slope = 0.062, SuggestOffset = 0.05,
        DuplicateThreshold = 0.57, DuplicateThresholdOneClip = 0.50, SameNameThreshold = 0.575, SameNameThresholdOneClip = 0.379,
        LongProbeBonus = 0.017, LongerProbeSeconds = 8, LongerProbeBonus = 0.027, EnrolmentBonus = 0.03,
        Languages = new Dictionary<string, LanguageThreshold>
        {
            ["ru"] = new(0.462, 0.059),
            ["en"] = new(0.419, 0.060),
        },
    };

    /// <summary>
    /// ReDimNet2 b3: accept 0.482 + 0.080 log10 L (Russian, "auto" and every other language), English 0.447 + 0.066 log10 L; suggest T - 0.052, duplicate 0.61 / 0.53,
    /// same name 0.640 / 0.446 (held names are given up below 0.50, under the accept line of a small English library); +0.015 for 5 s of speech, +0.028 from 8 s, +0.03 against a person enrolled with 12 s or more. Fitted by <c>tools/SpeakerIdBench/accuracy/fit_profile.py</c>
    /// on the DEV people of Common Voice, checked on the TEST people: docs/research/asr/redimnet2-voices.md.
    /// </summary>
    public static SpeakerThresholdRule ReDimNet2B3 { get; } = new()
    {
        Intercept = 0.482, Slope = 0.080, SuggestOffset = 0.052,
        DuplicateThreshold = 0.61, DuplicateThresholdOneClip = 0.53,
        SameNameThreshold = 0.640, SameNameThresholdOneClip = 0.446, SameNameMargin = 0.14, SameNameMarginOneClip = 0.10,
        LongProbeBonus = 0.015, LongerProbeSeconds = 8, LongerProbeBonus = 0.028, EnrolmentBonus = 0.03,
        Languages = new Dictionary<string, LanguageThreshold>
        {
            ["ru"] = new(0.482, 0.080),
            ["en"] = new(0.447, 0.066),
        },
    };

    /// <summary>
    /// ReDimNet2+, fitted and checked like ReDimNet2 b3. Its cosines are lower: accept 0.311 + 0.104 log10 L (Russian, "auto" and every other language), English
    /// 0.300 + 0.076 log10 L; suggest T - 0.060, duplicate 0.46 / 0.38, same name 0.556 / 0.356; +0.010 for 5 s of speech, +0.022 from 8 s, +0.037 against a person enrolled
    /// with 12 s or more. A held name is given up below 0.356 (one window 0.256): 0.3 to 0.6 % of the right person's windows and 98 to 99 % of somebody else's lie below it,
    /// and it stays under the accept line of a small library.
    /// </summary>
    public static SpeakerThresholdRule ReDimNet2Plus { get; } = new()
    {
        Intercept = 0.311, Slope = 0.104, SuggestOffset = 0.060,
        DuplicateThreshold = 0.46, DuplicateThresholdOneClip = 0.38,
        SameNameThreshold = 0.556, SameNameThresholdOneClip = 0.356, SameNameMargin = 0.20, SameNameMarginOneClip = 0.10,
        LongProbeBonus = 0.010, LongerProbeSeconds = 8, LongerProbeBonus = 0.022, EnrolmentBonus = 0.037,
        SamePerson = 0.55, MinWindowCosine = 0.3,
        Languages = new Dictionary<string, LanguageThreshold>
        {
            ["ru"] = new(0.311, 0.104),
            ["en"] = new(0.300, 0.076),
        },
    };

    /// <summary>A model nobody measured (an unknown folder): the CAM++ values, marked unmeasured.</summary>
    public static SpeakerThresholdRule Unmeasured { get; } = CamPlus with { IsMeasured = false };
}

/// <summary>
/// One speaker-embedding model the voice library can use: identity (id + version = the vector space), size of the vector, the
/// front end its graph expects, where its folder is looked for, and its <see cref="SpeakerThresholdRule"/>.
/// </summary>
/// <param name="Id">Stable id written into every stored vector, e.g. <c>campplus-zh-en-advanced</c>.</param>
/// <param name="Version">Bumped when the front end or the graph changes so old vectors become unusable (they are never compared).</param>
/// <param name="FolderName">Folder under <c>&lt;models root&gt;/diarization</c> that holds <c>model.onnx</c>.</param>
/// <param name="Title">Name for the UI.</param>
/// <param name="Dimension">Length of the embedding.</param>
/// <param name="FrontEnd">Feature extraction the graph expects.</param>
/// <param name="Thresholds">Decision thresholds on the cosine of this model.</param>
public sealed record SpeakerModelProfile(
    string Id, int Version, string FolderName, string Title, int Dimension, SpeakerFeatureKind FrontEnd, SpeakerThresholdRule Thresholds)
{
    /// <summary>The vector space: vectors are comparable only when this is equal, e.g. <c>campplus-zh-en-advanced@1</c>.</summary>
    public string Space => Id + "@" + Version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// What <c>SpeakerEmbedderOptions.ExecutionProvider = "auto"</c> asks for: <c>cpu</c> or <c>webgpu</c> (the guarded request: a discrete
    /// card, no crash marker, the ASR encoder not on WebGPU; otherwise the CPU, quietly). From the measurements of
    /// <c>docs/research/asr/voice-library-phase2-embedder.md</c>: CAM++ gains nothing on the GPU, TitaNet-large is 16x faster and uses 25x less CPU time.
    /// </summary>
    public string RecommendedProvider { get; init; } = "cpu";

    /// <summary>Other ids a model folder declares in <c>speaker_model.json</c> (the hybrid's <c>campplus-zh-en-adv+titanet-small-hybrid-v1</c>).</summary>
    public IReadOnlyList<string> DeclaredIds { get; init; } = [];

    /// <summary>The model is the default of the app (<see cref="SpeakerModelProfiles.Default"/>).</summary>
    public bool IsDefault => string.Equals(Id, SpeakerModelProfiles.Default.Id, StringComparison.Ordinal);
}

/// <summary>
/// The models the app knows, the preferred one first: ReDimNet2+ is the default, ReDimNet2 b3 the one of a phone; an installed one further down takes the place until
/// the download is there. TitaNet is an alternative found only when its folder exists.
/// </summary>
public static class SpeakerModelProfiles
{
    /// <summary>
    /// ReDimNet2+ (LAB260, MIT): ReDimNet2 b6 trained further for telephone, codecs, noise and echo. 192 dimensions, raw waveform in, batch 1, INT8 by
    /// <c>tools/converters/ReDimNet2/optimize.py</c>: about 230 ms of CPU per 3 s window (480 as published).
    /// </summary>
    public static SpeakerModelProfile ReDimNet2Plus { get; } = new(
        "redimnet2-plus", 1, SpeakerEmbeddingModelLocator.ReDimNet2PlusFolderName, "ReDimNet2+", 192,
        SpeakerFeatureKind.Waveform, SpeakerThresholdRule.ReDimNet2Plus);

    /// <summary>
    /// ReDimNet2 b3 (Palabra.ai, MIT), 192 dimensions, raw waveform in, batch 1. Names 82 to 91 % of the people from another recording that the hybrid names
    /// 57 to 75 % of; INT8 as above, about 70 ms of CPU per 3 s window (CAM++ 30, the hybrid 56).
    /// </summary>
    public static SpeakerModelProfile ReDimNet2B3 { get; } = new(
        "redimnet2-b3", 1, SpeakerEmbeddingModelLocator.ReDimNet2B3FolderName, "ReDimNet2 b3", 192,
        SpeakerFeatureKind.Waveform, SpeakerThresholdRule.ReDimNet2B3);

    /// <summary>3D-Speaker CAM++ zh-en advanced, 28 MB, 192 dimensions, Kaldi fbank.</summary>
    public static SpeakerModelProfile CamPlus { get; } = new(
        "campplus-zh-en-advanced", 1, SpeakerEmbeddingModelLocator.CamPlusFolderName, "3D-Speaker CAM++ (zh-en)", 192,
        SpeakerFeatureKind.ThreeDSpeaker, SpeakerThresholdRule.CamPlus);

    /// <summary>NVIDIA TitaNet-large, 192 dimensions, NeMo mel front end.</summary>
    public static SpeakerModelProfile TitaNetLarge { get; } = new(
        "titanet-large", 1, SpeakerEmbeddingModelLocator.TitaNetLargeFolderName, "NVIDIA TitaNet large", 192,
        SpeakerFeatureKind.NemoMel, SpeakerThresholdRule.TitaNetLarge) { RecommendedProvider = "webgpu" };

    /// <summary>NVIDIA TitaNet-small, 192 dimensions, NeMo mel front end.</summary>
    public static SpeakerModelProfile TitaNetSmall { get; } = new(
        "titanet-small", 1, SpeakerEmbeddingModelLocator.TitaNetSmallFolderName, "NVIDIA TitaNet small", 192,
        SpeakerFeatureKind.NemoMel, SpeakerThresholdRule.TitaNetSmall);

    /// <summary>
    /// CAM++ zh-en advanced + TitaNet-small fused in ONE ONNX graph (57.6 MB, raw waveform in, both front ends inside, batch 1): 384 dimensions, the cosine of two
    /// vectors is the mean of the two models' cosines. More accurate than CAM++ (spike section 12: more right names in all 48 cells), about twice the CPU.
    /// On WebGPU it is about 10 times slower than on the CPU, so it stays on the CPU even under <c>auto</c>.
    /// </summary>
    public static SpeakerModelProfile Hybrid { get; } = new(
        "campp-titanet-s-hybrid", 1, SpeakerEmbeddingModelLocator.HybridFolderName, "CAM++ + TitaNet-small", 384,
        SpeakerFeatureKind.Waveform, SpeakerThresholdRule.Hybrid) { DeclaredIds = ["campplus-zh-en-adv+titanet-small-hybrid-v1"] };

    /// <summary>
    /// All known profiles in the order of preference: the first installed one is used when the user chose none. The hybrid stands after CAM++ although it is more
    /// accurate: it was never the default, and every change of the model means computing the remembered voices again.
    /// </summary>
    public static IReadOnlyList<SpeakerModelProfile> All { get; } = [ReDimNet2Plus, ReDimNet2B3, CamPlus, Hybrid, TitaNetLarge, TitaNetSmall];

    /// <summary>The default model (ReDimNet2+).</summary>
    public static SpeakerModelProfile Default => ReDimNet2Plus;

    /// <summary>The profile of an id (<see cref="SpeakerModelProfile.Id"/> or its <see cref="SpeakerModelProfile.Space"/>), or null.</summary>
    public static SpeakerModelProfile? ById(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : All.FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Space, id, StringComparison.OrdinalIgnoreCase)
            || p.DeclaredIds.Any(d => string.Equals(d, id, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The profile of a folder name, or null for a folder this app does not know.</summary>
    public static SpeakerModelProfile? ByFolder(string? folderName) =>
        string.IsNullOrWhiteSpace(folderName) ? null : All.FirstOrDefault(p =>
            string.Equals(p.FolderName, folderName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The profile that describes a validated folder: by the declared id, then the folder name; an unknown model becomes a
    /// placeholder profile with unmeasured thresholds (its own id, so its vectors never mix with another model's).
    /// </summary>
    public static SpeakerModelProfile Resolve(string modelId, SpeakerFeatureKind features, int dimension) =>
        ById(modelId) ?? ByFolder(modelId)
        ?? new SpeakerModelProfile(modelId, 1, modelId, modelId, dimension, features,
            SpeakerThresholdRule.Unmeasured);
}
