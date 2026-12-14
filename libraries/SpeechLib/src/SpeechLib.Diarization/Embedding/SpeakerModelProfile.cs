namespace SpeechLib.Diarization;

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

    /// <summary>False for a placeholder that no measurement backs.</summary>
    public bool IsMeasured { get; init; } = true;

    /// <summary>Accept threshold for a library of <paramref name="people"/> and a probe of <paramref name="probeSeconds"/> of speech.</summary>
    public double Accept(int people, double probeSeconds) =>
        Intercept + Slope * Math.Log10(Math.Max(people, MinLibrary)) + Bonus(probeSeconds);

    /// <summary>Suggestion threshold: <see cref="Accept"/> minus <see cref="SuggestOffset"/>.</summary>
    public double Suggest(int people, double probeSeconds) => Accept(people, probeSeconds) - SuggestOffset;

    /// <summary>
    /// The duplicate-voice threshold for two centroids made from <paramref name="seconds"/> of speech (the shorter of the two): the long-enrolment value from
    /// <see cref="LongEnrolmentSeconds"/> on, else the one-clip value.
    /// </summary>
    public double Duplicate(double seconds) => seconds >= LongEnrolmentSeconds ? DuplicateThreshold : DuplicateThresholdOneClip;

    /// <summary>The score below which "same name, different voice" is asked: the measured threshold minus <see cref="SameNameMargin"/>.</summary>
    public double SameName(double seconds) =>
        (seconds >= LongEnrolmentSeconds ? SameNameThreshold : SameNameThresholdOneClip) - SameNameMargin;

    private double Bonus(double probeSeconds)
    {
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

    /// <summary>CAM++ + TitaNet-small in one model: accept 0.455 + 0.062 log10 L, suggest T - 0.05, duplicate 0.57 / 0.50, same name 0.575 / 0.379 (12.8, 13.6).</summary>
    public static SpeakerThresholdRule Hybrid { get; } = new()
    {
        Intercept = 0.455, Slope = 0.062, SuggestOffset = 0.05,
        DuplicateThreshold = 0.57, DuplicateThresholdOneClip = 0.50, SameNameThreshold = 0.575, SameNameThresholdOneClip = 0.379,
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

    /// <summary>The model is the default of the app; CAM++ only (the maintainer decides when another model becomes the default).</summary>
    public bool IsDefault => string.Equals(Id, SpeakerModelProfiles.Default.Id, StringComparison.Ordinal);
}

/// <summary>The models the app knows. CAM++ is the default; TitaNet is an alternative found only when its folder exists.</summary>
public static class SpeakerModelProfiles
{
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

    /// <summary>All known profiles; the first is the default.</summary>
    public static IReadOnlyList<SpeakerModelProfile> All { get; } = [CamPlus, Hybrid, TitaNetLarge, TitaNetSmall];

    /// <summary>The default model (CAM++).</summary>
    public static SpeakerModelProfile Default => CamPlus;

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
