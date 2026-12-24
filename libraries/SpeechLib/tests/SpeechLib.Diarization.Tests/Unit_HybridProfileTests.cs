using Microsoft.ML.OnnxRuntime;

namespace SpeechLib.Diarization.Tests;

/// <summary>
/// The measured threshold rules of spike sections 11.5, 12.8 and 13.6, the CAM++ + TitaNet-small hybrid profile, its discovery under
/// <c>&lt;models&gt;/diarization</c>, and the raw-waveform engine (output by name, batch 1) on a tiny hand-made graph. No model files.
/// </summary>
public sealed class Unit_HybridProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "spk-hybrid-" + Guid.NewGuid().ToString("N"));

    public Unit_HybridProfileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // ---- thresholds: every value of the study ------------------------------------------------------------------------------------

    public static IEnumerable<object[]> Rules() =>
    [
        // model, intercept, slope, suggest offset, dup long, dup one clip, same-name long, same-name one clip
        [nameof(SpeakerThresholdRule.CamPlus), 0.48, 0.06, 0.055, 0.59, 0.54, 0.582, 0.335],
        [nameof(SpeakerThresholdRule.TitaNetSmall), 0.47, 0.066, 0.055, 0.58, 0.51, 0.521, 0.388],
        [nameof(SpeakerThresholdRule.TitaNetLarge), 0.45, 0.065, 0.055, 0.56, 0.48, 0.498, 0.293],
        [nameof(SpeakerThresholdRule.Hybrid), 0.455, 0.062, 0.05, 0.57, 0.50, 0.575, 0.379],
        [nameof(SpeakerThresholdRule.ReDimNet2B3), 0.482, 0.080, 0.052, 0.61, 0.53, 0.640, 0.446],
        [nameof(SpeakerThresholdRule.ReDimNet2Plus), 0.311, 0.104, 0.060, 0.46, 0.38, 0.556, 0.356],
    ];

    private static SpeakerThresholdRule RuleOf(string name) => name switch
    {
        nameof(SpeakerThresholdRule.CamPlus) => SpeakerThresholdRule.CamPlus,
        nameof(SpeakerThresholdRule.TitaNetSmall) => SpeakerThresholdRule.TitaNetSmall,
        nameof(SpeakerThresholdRule.TitaNetLarge) => SpeakerThresholdRule.TitaNetLarge,
        nameof(SpeakerThresholdRule.ReDimNet2B3) => SpeakerThresholdRule.ReDimNet2B3,
        nameof(SpeakerThresholdRule.ReDimNet2Plus) => SpeakerThresholdRule.ReDimNet2Plus,
        _ => SpeakerThresholdRule.Hybrid,
    };

    [Theory]
    [MemberData(nameof(Rules))]
    public void Rule_ShouldCarryTheMeasuredValues(string name, double a, double b, double suggest, double dup, double dup1, double same, double same1)
    {
        var r = RuleOf(name);
        Assert.Equal(a, r.Intercept);
        Assert.Equal(b, r.Slope);
        Assert.Equal(suggest, r.SuggestOffset);
        Assert.Equal(dup, r.DuplicateThreshold);
        Assert.Equal(dup1, r.DuplicateThresholdOneClip);
        Assert.Equal(same, r.SameNameThreshold);
        Assert.Equal(same1, r.SameNameThresholdOneClip);
        Assert.True(r.IsMeasured);
    }

    [Theory]
    [InlineData(nameof(SpeakerThresholdRule.CamPlus), 20, 0.558)]
    [InlineData(nameof(SpeakerThresholdRule.CamPlus), 300, 0.629)]
    [InlineData(nameof(SpeakerThresholdRule.TitaNetSmall), 20, 0.556)]
    [InlineData(nameof(SpeakerThresholdRule.TitaNetSmall), 50, 0.582)]
    [InlineData(nameof(SpeakerThresholdRule.TitaNetSmall), 100, 0.602)]
    [InlineData(nameof(SpeakerThresholdRule.TitaNetSmall), 300, 0.633)]
    [InlineData(nameof(SpeakerThresholdRule.TitaNetLarge), 20, 0.535)]
    [InlineData(nameof(SpeakerThresholdRule.TitaNetLarge), 50, 0.560)]
    [InlineData(nameof(SpeakerThresholdRule.TitaNetLarge), 100, 0.580)]
    [InlineData(nameof(SpeakerThresholdRule.TitaNetLarge), 300, 0.611)]
    [InlineData(nameof(SpeakerThresholdRule.Hybrid), 20, 0.536)]
    [InlineData(nameof(SpeakerThresholdRule.Hybrid), 50, 0.560)]
    [InlineData(nameof(SpeakerThresholdRule.Hybrid), 100, 0.579)]
    [InlineData(nameof(SpeakerThresholdRule.Hybrid), 300, 0.609)]
    public void Accept_ShouldReproduceTheTableOfSection12_8(string name, int people, double expected) =>
        Assert.Equal(expected, RuleOf(name).Accept(people, 3), 3);

    [Fact]
    public void ReDimNet2_ShouldCarryItsLinesAndBonuses()
    {
        var r = SpeakerThresholdRule.ReDimNet2B3;
        Assert.Equal(0.482 + 0.080 * 2, r.Accept(100, 3, "ru"), 6);
        Assert.Equal(0.482 + 0.080 * 2, r.Accept(100, 3, "auto"), 6);
        Assert.Equal(0.447 + 0.066 * 2, r.Accept(100, 3, "en-US"), 6);
        Assert.Equal(r.Accept(100, 3) + 0.015, r.Accept(100, 5), 6);
        Assert.Equal(r.Accept(100, 3) + 0.028, r.Accept(100, 60), 6);
        Assert.Equal(r.Accept(100, 3) + 0.03, r.Accept(100, 3, null, 60), 6);
        Assert.Equal(0.66, r.MergeThreshold, 6);   // two numbers become one without a question
        Assert.Equal((0.60, 0.40), (r.SamePerson, r.MinWindowCosine));
    }

    [Fact]
    public void ReDimNet2Plus_ShouldCarryItsLinesAndBonuses()
    {
        var r = SpeakerThresholdRule.ReDimNet2Plus;
        Assert.Equal(0.311 + 0.104 * 2, r.Accept(100, 3, "ru"), 6);
        Assert.Equal(0.311 + 0.104 * 2, r.Accept(100, 3, "de"), 6);
        Assert.Equal(0.300 + 0.076 * 2, r.Accept(100, 3, "en-US"), 6);
        Assert.Equal(r.Accept(100, 3) + 0.010, r.Accept(100, 5), 6);
        Assert.Equal(r.Accept(100, 3) + 0.022, r.Accept(100, 60), 6);
        Assert.Equal(r.Accept(100, 3) + 0.037, r.Accept(100, 3, null, 60), 6);
        Assert.Equal(0.51, r.MergeThreshold, 6);
        Assert.Equal((0.55, 0.30), (r.SamePerson, r.MinWindowCosine));
    }

    /// <summary>A name that was just given must not be taken away by the check of held names, with any model, language and size of the library.</summary>
    [Fact]
    public void SameName_ShouldLieBelowEveryAcceptLine()
    {
        foreach (var r in new[] { SpeakerThresholdRule.CamPlus, SpeakerThresholdRule.Hybrid, SpeakerThresholdRule.ReDimNet2B3, SpeakerThresholdRule.ReDimNet2Plus })
            foreach (var language in new[] { "ru", "en", null })
                Assert.True(r.SameName(60) < r.Accept(1, 3, language), $"{r.SameName(60)} {language} {r.Accept(1, 3, language)}");
    }

    [Fact]
    public void SameName_ShouldTakeItsOwnMarginForOneClip()
    {
        Assert.Equal(0.356, SpeakerThresholdRule.ReDimNet2Plus.SameName(12), 6);
        Assert.Equal(0.256, SpeakerThresholdRule.ReDimNet2Plus.SameName(3), 6);
    }

    // ---- accuracy study ru / en (spike section 14): one accept line per language, a two-step probe-length bonus ---------------------------

    [Theory]
    [InlineData("ru", 20, 0.462 + 0.059 * 1.30103)]
    [InlineData("RU", 100, 0.462 + 0.059 * 2)]
    [InlineData("ru-RU", 300, 0.462 + 0.059 * 2.4771213)]
    [InlineData("en", 20, 0.419 + 0.060 * 1.30103)]
    [InlineData("en-US", 100, 0.419 + 0.060 * 2)]
    [InlineData("en_GB", 300, 0.419 + 0.060 * 2.4771213)]
    [InlineData("auto", 100, 0.455 + 0.062 * 2)]
    [InlineData(null, 100, 0.455 + 0.062 * 2)]
    [InlineData("", 100, 0.455 + 0.062 * 2)]
    [InlineData("de", 100, 0.455 + 0.062 * 2)]
    public void Accept_ShouldUseTheLineOfTheSpeechLanguage(string? language, int people, double expected) =>
        Assert.Equal(expected, SpeakerThresholdRule.Hybrid.Accept(people, 3, language), 6);

    [Fact]
    public void Accept_ShouldBeLowerForEnglishThanForRussianAndNeverBelowEnglishForAuto()
    {
        var rule = SpeakerThresholdRule.Hybrid;
        foreach (var people in new[] { 20, 100, 300 })
        {
            Assert.True(rule.Accept(people, 3, "en") < rule.Accept(people, 3, "ru"));
            Assert.True(rule.Accept(people, 3, "en") < rule.Accept(people, 3));   // auto / unknown stay on the strict default line
        }
    }

    [Theory]
    [InlineData(2.0, 0.0)]
    [InlineData(3.0, 0.0)]
    [InlineData(4.0, 0.0085)]
    [InlineData(5.0, 0.017)]
    [InlineData(6.5, 0.022)]
    [InlineData(8.0, 0.027)]
    [InlineData(30.0, 0.027)]
    public void Accept_ShouldGrowWithTheProbeLengthUpToEightSeconds(double seconds, double bonus) =>
        Assert.Equal(SpeakerThresholdRule.Hybrid.Accept(100, 3, "en") + bonus, SpeakerThresholdRule.Hybrid.Accept(100, seconds, "en"), 9);

    [Theory]
    [InlineData(0, 0.0)]       // unknown enrolment length: no bonus
    [InlineData(4, 0.0)]
    [InlineData(5, 0.0)]
    [InlineData(8.5, 0.015)]
    [InlineData(12, 0.03)]
    [InlineData(60, 0.03)]
    public void Accept_ShouldAskMoreAgainstAPersonEnrolledWithMoreSpeech(double enrolmentSeconds, double bonus) =>
        Assert.Equal(SpeakerThresholdRule.Hybrid.Accept(100, 3, "en") + bonus, SpeakerThresholdRule.Hybrid.Accept(100, 3, "en", enrolmentSeconds), 9);

    [Fact]
    public void Suggest_ShouldFollowTheEnrolmentBonus() =>
        Assert.Equal(SpeakerThresholdRule.Hybrid.Accept(100, 3, "ru", 15) - 0.05, SpeakerThresholdRule.Hybrid.Suggest(100, 3, "ru", 15), 9);

    [Fact]
    public void OtherModels_ShouldKeepOneLineAndTheFlatBonus()
    {
        var rule = SpeakerThresholdRule.CamPlus;
        Assert.Equal(rule.Accept(100, 3), rule.Accept(100, 3, "en"), 9);
        Assert.Equal(rule.Accept(100, 3) + 0.015, rule.Accept(100, 30), 9);
        Assert.Empty(rule.Languages);
        Assert.Equal(rule.Accept(100, 3), rule.Accept(100, 3, null, 60), 9);   // the enrolment bonus is measured for the hybrid only
    }

    [Theory]
    [InlineData("ru-RU", "ru")]
    [InlineData(" EN ", "en")]
    [InlineData("auto", null)]
    [InlineData("AUTO", null)]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void NormalizeLanguage_ShouldGiveTheTwoLetterCode(string? tag, string? expected) =>
        Assert.Equal(expected, SpeakerThresholdRule.NormalizeLanguage(tag));

    [Fact]
    public void Suggest_ShouldUseTheModelsOwnOffset()
    {
        Assert.Equal(SpeakerThresholdRule.Hybrid.Accept(100, 3) - 0.05, SpeakerThresholdRule.Hybrid.Suggest(100, 3), 9);
        Assert.Equal(SpeakerThresholdRule.TitaNetSmall.Accept(100, 3) - 0.055, SpeakerThresholdRule.TitaNetSmall.Suggest(100, 3), 9);
    }

    [Fact]
    public void Duplicate_ShouldPickTheLongOrTheOneClipThresholdBySpeech()
    {
        var r = SpeakerThresholdRule.Hybrid;
        Assert.Equal(0.57, r.Duplicate(10));
        Assert.Equal(0.57, r.Duplicate(60));
        Assert.Equal(0.50, r.Duplicate(9.9));
        Assert.Equal(0.50, r.Duplicate(4));
    }

    [Fact]
    public void SameName_ShouldTakeTheMarginOffTheMeasuredThreshold()
    {
        var r = SpeakerThresholdRule.CamPlus;
        Assert.Equal(0.10, r.SameNameMargin);
        Assert.Equal(0.582 - 0.10, r.SameName(15), 9);
        Assert.Equal(0.335 - 0.10, r.SameName(4), 9);
        Assert.Equal(0.575 - 0.10, SpeakerThresholdRule.Hybrid.SameName(10), 9);
    }

    [Fact]
    public void Unmeasured_ShouldBeOnlyForUnknownModels()
    {
        Assert.False(SpeakerThresholdRule.Unmeasured.IsMeasured);
        Assert.All(SpeakerModelProfiles.All, p => Assert.True(p.Thresholds.IsMeasured, p.Id));
        Assert.False(SpeakerModelProfiles.Resolve("my-model", SpeakerFeatureKind.WeSpeaker, 256).Thresholds.IsMeasured);
    }

    // ---- profile ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Hybrid_ShouldHaveItsOwnSpaceAndStayOffTheGpu()
    {
        var h = SpeakerModelProfiles.Hybrid;
        Assert.Equal("campp-titanet-s-hybrid@1", h.Space);
        Assert.Equal(384, h.Dimension);
        Assert.Equal(SpeakerFeatureKind.Waveform, h.FrontEnd);
        Assert.Equal("cpu", h.RecommendedProvider);          // 700 ms on WebGPU against 65 to 76 ms on the CPU
        Assert.Equal("campp-titanet-s-hybrid-onnx", h.FolderName);
        Assert.False(h.IsDefault);
        Assert.True(SpeakerModelProfiles.ReDimNet2Plus.IsDefault);
        Assert.False(SpeakerModelProfiles.ReDimNet2B3.IsDefault);
        Assert.Equal(SpeakerModelProfiles.All.Count, SpeakerModelProfiles.All.Select(p => p.Space).Distinct().Count());
        Assert.NotEqual(SpeakerModelProfiles.CamPlus.Space, h.Space);
    }

    [Fact]
    public void ById_ShouldFindTheHybridByIdSpaceAndTheIdTheFolderDeclares()
    {
        Assert.Same(SpeakerModelProfiles.Hybrid, SpeakerModelProfiles.ById("campp-titanet-s-hybrid"));
        Assert.Same(SpeakerModelProfiles.Hybrid, SpeakerModelProfiles.ById("campp-titanet-s-hybrid@1"));
        Assert.Same(SpeakerModelProfiles.Hybrid, SpeakerModelProfiles.ById("campplus-zh-en-adv+titanet-small-hybrid-v1"));
        Assert.Same(SpeakerModelProfiles.Hybrid, SpeakerModelProfiles.ByFolder("campp-titanet-s-hybrid-onnx"));
    }

    // ---- discovery ---------------------------------------------------------------------------------------------------------------------

    private void Install(string folder, string? json = null)
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.onnx"), [1, 2, 3]);
        if (json is not null)
            File.WriteAllText(Path.Combine(dir, "speaker_model.json"), json);
    }

    private const string HybridJson = """
        { "id": "campplus-zh-en-adv+titanet-small-hybrid-v1", "dim": 384, "features": "waveform", "note": "raw waveform in" }
        """;

    [Fact]
    public void Locator_ShouldFindTheHybridFolderLikeCamPlus()
    {
        Install(SpeakerEmbeddingModelLocator.HybridFolderName, HybridJson);
        var d = SpeakerEmbeddingModelLocator.Find([_root], SpeakerModelProfiles.Hybrid);
        Assert.NotNull(d);
        Assert.Equal(SpeakerFeatureKind.Waveform, d!.Features);
        Assert.Equal(384, d.Dimension);
        Assert.Same(SpeakerModelProfiles.Hybrid, d.Profile);
        Assert.Equal("campp-titanet-s-hybrid@1", d.Space);
        Assert.Null(SpeakerEmbeddingModelLocator.Find([_root]));   // CAM++ is not installed: the default finder says so
    }

    [Fact]
    public void Locator_ShouldFindTheHybridWithoutTheMetadataFile()
    {
        Install(SpeakerEmbeddingModelLocator.HybridFolderName);
        var d = SpeakerEmbeddingModelLocator.Find([_root], SpeakerModelProfiles.Hybrid)!;
        Assert.Equal(SpeakerFeatureKind.Waveform, d.Features);   // the known folder implies its front end and size
        Assert.Equal(384, d.Dimension);
    }

    [Fact]
    public void FindAll_ShouldListCamPlusThenTheHybridThenTitaNet()
    {
        Install(SpeakerEmbeddingModelLocator.TitaNetSmallFolderName);
        Install(SpeakerEmbeddingModelLocator.HybridFolderName, HybridJson);
        Install(SpeakerEmbeddingModelLocator.CamPlusFolderName);
        var spaces = SpeakerEmbeddingModelLocator.FindAll([_root]).Select(d => d.Space).ToArray();
        Assert.Equal(new[] { "campplus-zh-en-advanced@1", "campp-titanet-s-hybrid@1", "titanet-small@1" }, spaces);
    }

    [Fact]
    public void Metadata_ShouldAcceptWaveformAndRaw()
    {
        Install("custom-a", """{ "id": "a", "dim": 5, "features": "waveform" }""");
        Install("custom-b", """{ "id": "b", "dim": 5, "features": "raw" }""");
        Assert.True(SpeakerEmbeddingModelLocator.TryValidate(Path.Combine(_root, "custom-a"), out var a, out _));
        Assert.True(SpeakerEmbeddingModelLocator.TryValidate(Path.Combine(_root, "custom-b"), out var b, out _));
        Assert.Equal(SpeakerFeatureKind.Waveform, a.Features);
        Assert.Equal(SpeakerFeatureKind.Waveform, b.Features);
    }

    // ---- the waveform engine on a tiny graph -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(new[] { "embedding" }, "embedding")]
    [InlineData(new[] { "logits", "embedding" }, "embedding")]
    [InlineData(new[] { "logits", "embs" }, "embs")]
    [InlineData(new[] { "output" }, "output")]
    public void OutputName_ShouldPreferTheNamedEmbeddingOverTheFirstOutput(string[] outputs, string expected) =>
        Assert.Equal(expected, OnnxSpeakerEmbeddingEngine.OutputName(outputs));

    [Fact]
    public void OutputName_ShouldRefuseSeveralOutputsWithoutAKnownName() =>
        Assert.Throws<DiarizationModelException>(() => OnnxSpeakerEmbeddingEngine.OutputName(["logits", "other"]));

    private SpeakerEmbedder WaveformEmbedder(out string model)
    {
        model = Path.Combine(_root, "wave.onnx");
        File.WriteAllBytes(model, TinyOnnx.WaveformTwoOutputs());
        var d = new SpeakerEmbeddingModelDescriptor(_root, model, "wave", 1, SpeakerFeatureKind.Waveform, 1);
        return new SpeakerEmbedder(d, new OnnxSpeakerEmbeddingEngine(model, 1, SpeakerFeatureKind.Waveform));
    }

    private static float[] Wave(int samples, float low, float high)
    {
        var a = new float[samples];
        for (int i = 0; i < a.Length; i++) a[i] = i % 2 == 0 ? low : high;
        return a;
    }

    [Fact]
    public void Waveform_ShouldReadTheEmbeddingByNameNotTheFirstOutput()
    {
        using var e = WaveformEmbedder(out _);
        // max = 0.2 (the "logits" output, positive), min = -0.5 (the "embedding" output, negative): the unit vector of the embedding is [-1].
        var v = e.Embed(Wave(16000, -0.5f, 0.2f))!;
        Assert.Single(v.Vector);
        Assert.Equal(-1f, v.Vector[0]);
        Assert.Equal(1.0, v.Seconds, 6);
    }

    [Fact]
    public void Waveform_ShouldFeedTheRawSamplesAsOneBatchOfOne()
    {
        using var e = WaveformEmbedder(out _);
        Assert.Equal(16000, e.Features(Wave(16000, -0.5f, 0.2f)).Length);   // the "features" are the waveform itself
        // windows of equal length: the graph is run one by one, every result equals the single run
        var windows = new List<float[]> { Wave(16000, -0.5f, 0.2f), Wave(16000, 0.1f, 0.9f), Wave(16000, -0.3f, -0.1f) };
        var batch = e.EmbedBatch(windows);
        for (int i = 0; i < windows.Count; i++)
            Assert.Equal(e.Embed(windows[i])!.Vector[0], batch[i]!.Vector[0]);
        Assert.Equal(1f, batch[1]!.Vector[0]);     // all samples positive: the minimum is positive
        Assert.Equal(-1f, batch[2]!.Vector[0]);
    }

    [Fact]
    public void Waveform_ShouldReturnNullBelowTheMinimumLikeTheOtherModels()
    {
        using var e = WaveformEmbedder(out _);
        Assert.Null(e.Embed(new float[SpeakerEmbedder.MinSamples - 1]));
    }

    [Fact]
    public void Waveform_ShouldRefuseAMultiBatchGraphCallOnlyThroughTheEngineSoWindowsNeverBatch()
    {
        // The engine API takes a list, but a waveform graph is run once per window: 3 windows = 3 results, no exception, no shape [3, N] fed to a batch-1 graph.
        using var e = WaveformEmbedder(out var model);
        using var engine = new OnnxSpeakerEmbeddingEngine(model, 1, SpeakerFeatureKind.Waveform);
        var raw = engine.RunBatch([Wave(8000, -0.2f, 0.4f), Wave(8000, -0.6f, 0.4f), Wave(8000, 0.3f, 0.4f)], 8000);
        Assert.Equal(3, raw.Length);
        Assert.Equal(new[] { -0.2f, -0.6f, 0.3f }, raw.Select(r => r[0]).ToArray());
    }
}
