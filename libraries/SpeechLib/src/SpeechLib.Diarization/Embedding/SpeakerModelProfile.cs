namespace SpeechLib.Diarization;

/// <summary>
/// How a speaker-embedding model turns a cosine score into a decision: the accept threshold grows with the library size
/// (<c>T(L) = Intercept + Slope * log10(max(L, MinLibrary))</c>), the suggestion tier sits <see cref="SuggestOffset"/> below it,
/// and two fixed thresholds drive the duplicate questions between centroids. One rule per model: scores of different models
/// are not comparable.
/// </summary>
/// <remarks>
/// The CAM++ values are section 11.5 of <c>docs/research/asr/speaker-identification-spike.md</c> (accept) and section 7 (duplicate
/// 0.60, same name 0.45). A rule with <see cref="IsMeasured"/> false is a placeholder: the UI says the thresholds are unverified.
/// </remarks>
public sealed record SpeakerThresholdRule
{
    /// <summary>Intercept of the accept threshold (cosine) for a probe of 3 s.</summary>
    public double Intercept { get; init; } = 0.48;

    /// <summary>Growth of the accept threshold per decade of library size.</summary>
    public double Slope { get; init; } = 0.06;

    /// <summary>The library size below which <c>T</c> does not fall: the measured range starts at 20 people (section 11).</summary>
    public int MinLibrary { get; init; } = 20;

    /// <summary>Suggestion threshold = accept threshold minus this (section 11.5 item 2).</summary>
    public double SuggestOffset { get; init; } = 0.055;

    /// <summary>Added to the accept (and suggest) threshold for a probe of <see cref="LongProbeSeconds"/> or more (not evaluated, section 11.5 item 1).</summary>
    public double LongProbeBonus { get; init; } = 0.015;

    /// <summary>Probe length from which <see cref="LongProbeBonus"/> applies in full; between <see cref="MinAcceptSeconds"/> and this it ramps linearly.</summary>
    public double LongProbeSeconds { get; init; } = 5;

    /// <summary>Speech needed before a name is shown without a question (section 7).</summary>
    public double MinAcceptSeconds { get; init; } = 3;

    /// <summary>Speech needed before a "maybe Anna?" suggestion (section 7).</summary>
    public double MinSuggestSeconds { get; init; } = 2;

    /// <summary>Centroid against centroid at or above this: "this voice is already in the library under another name" (section 7).</summary>
    public double DuplicateThreshold { get; init; } = 0.60;

    /// <summary>The same name with a centroid score below this: "a different voice called the same" (section 7, derived, not measured).</summary>
    public double SameNameThreshold { get; init; } = 0.45;

    /// <summary>False for a placeholder that no measurement backs.</summary>
    public bool IsMeasured { get; init; } = true;

    /// <summary>Accept threshold for a library of <paramref name="people"/> and a probe of <paramref name="probeSeconds"/> of speech.</summary>
    public double Accept(int people, double probeSeconds) =>
        Intercept + Slope * Math.Log10(Math.Max(people, MinLibrary)) + Bonus(probeSeconds);

    /// <summary>Suggestion threshold: <see cref="Accept"/> minus <see cref="SuggestOffset"/>.</summary>
    public double Suggest(int people, double probeSeconds) => Accept(people, probeSeconds) - SuggestOffset;

    private double Bonus(double probeSeconds)
    {
        if (probeSeconds >= LongProbeSeconds)
            return LongProbeBonus;
        if (probeSeconds <= MinAcceptSeconds || LongProbeSeconds <= MinAcceptSeconds)
            return 0;
        return LongProbeBonus * (probeSeconds - MinAcceptSeconds) / (LongProbeSeconds - MinAcceptSeconds);
    }

    /// <summary>CAM++ zh-en advanced: the rule of section 11.5.</summary>
    public static SpeakerThresholdRule CamPlus { get; } = new();

    /// <summary>
    /// TitaNet placeholder: section 7 says TitaNet-small needs thresholds 0.02 to 0.04 higher than CAM++ for the same false-name
    /// rate at 3 s, so the intercept is raised by 0.03. NOT measured for large libraries; replaced when section 12 of the spike has numbers.
    /// </summary>
    public static SpeakerThresholdRule TitaNetPlaceholder { get; } = new() { Intercept = 0.51, IsMeasured = false };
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
        SpeakerFeatureKind.NemoMel, SpeakerThresholdRule.TitaNetPlaceholder) { RecommendedProvider = "webgpu" };

    /// <summary>NVIDIA TitaNet-small, 192 dimensions, NeMo mel front end.</summary>
    public static SpeakerModelProfile TitaNetSmall { get; } = new(
        "titanet-small", 1, SpeakerEmbeddingModelLocator.TitaNetSmallFolderName, "NVIDIA TitaNet small", 192,
        SpeakerFeatureKind.NemoMel, SpeakerThresholdRule.TitaNetPlaceholder);

    /// <summary>All known profiles; the first is the default.</summary>
    public static IReadOnlyList<SpeakerModelProfile> All { get; } = [CamPlus, TitaNetLarge, TitaNetSmall];

    /// <summary>The default model (CAM++).</summary>
    public static SpeakerModelProfile Default => CamPlus;

    /// <summary>The profile of an id (<see cref="SpeakerModelProfile.Id"/> or its <see cref="SpeakerModelProfile.Space"/>), or null.</summary>
    public static SpeakerModelProfile? ById(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : All.FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Space, id, StringComparison.OrdinalIgnoreCase));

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
            SpeakerThresholdRule.CamPlus with { IsMeasured = false });
}
