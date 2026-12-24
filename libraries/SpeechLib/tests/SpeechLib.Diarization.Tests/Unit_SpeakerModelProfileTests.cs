namespace SpeechLib.Diarization.Tests;

/// <summary>Threshold rule of section 11.5 of the speaker-id spike, the model profiles and the folder discovery.</summary>
public sealed class Unit_SpeakerModelProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "spk-profile-" + Guid.NewGuid().ToString("N"));

    public Unit_SpeakerModelProfileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(20, 0.558)]
    [InlineData(50, 0.582)]
    [InlineData(100, 0.600)]
    [InlineData(300, 0.629)]
    [InlineData(1000, 0.660)]
    public void Accept_ShouldFollowTheSection11Rule(int people, double expected) =>
        Assert.Equal(expected, SpeakerThresholdRule.CamPlus.Accept(people, 3), 3);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(20)]
    public void Accept_ShouldNotFallBelowTheMeasuredLibrarySize(int people) =>
        Assert.Equal(SpeakerThresholdRule.CamPlus.Accept(20, 3), SpeakerThresholdRule.CamPlus.Accept(people, 3), 9);

    [Fact]
    public void Suggest_ShouldSitTheOffsetBelowAccept()
    {
        var rule = SpeakerThresholdRule.CamPlus;
        Assert.Equal(rule.Accept(100, 3) - 0.055, rule.Suggest(100, 3), 9);
    }

    [Theory]
    [InlineData(2, 0.0)]
    [InlineData(3, 0.0)]
    [InlineData(4, 0.0075)]
    [InlineData(5, 0.015)]
    [InlineData(30, 0.015)]
    public void Accept_ShouldAddTheLongProbeBonus(double seconds, double bonus) =>
        Assert.Equal(SpeakerThresholdRule.CamPlus.Accept(100, 3) + bonus, SpeakerThresholdRule.CamPlus.Accept(100, seconds), 9);

    [Fact]
    public void Profiles_ShouldHaveUniqueSpacesAndReDimNet2AsDefault()
    {
        Assert.Same(SpeakerModelProfiles.ReDimNet2Plus, SpeakerModelProfiles.Default);
        Assert.Equal("redimnet2-plus@1", SpeakerModelProfiles.Default.Space);
        Assert.Equal(192, SpeakerModelProfiles.Default.Dimension);
        Assert.Equal(SpeakerFeatureKind.Waveform, SpeakerModelProfiles.Default.FrontEnd);
        Assert.Equal(SpeakerModelProfiles.All.Count, SpeakerModelProfiles.All.Select(p => p.Space).Distinct().Count());
        Assert.True(SpeakerModelProfiles.CamPlus.Thresholds.IsMeasured);
        Assert.True(SpeakerModelProfiles.TitaNetLarge.Thresholds.IsMeasured);
    }

    [Fact]
    public void RecommendedProvider_ShouldBeTheCpuExceptForTitaNetLarge()
    {
        // Measured (docs/research/asr/voice-library-phase2-embedder.md): CAM++ and TitaNet-small gain little or nothing on WebGPU, TitaNet-large 16x.
        Assert.Equal("cpu", SpeakerModelProfiles.CamPlus.RecommendedProvider);
        Assert.Equal("cpu", SpeakerModelProfiles.TitaNetSmall.RecommendedProvider);
        Assert.Equal("webgpu", SpeakerModelProfiles.TitaNetLarge.RecommendedProvider);
        Assert.Equal("cpu", SpeakerModelProfiles.Resolve("my-model", SpeakerFeatureKind.WeSpeaker, 256).RecommendedProvider);
    }

    [Fact]
    public void Resolve_ShouldMatchTheFolderNameAndGiveUnknownModelsTheirOwnSpace()
    {
        Assert.Same(SpeakerModelProfiles.CamPlus, SpeakerModelProfiles.Resolve("campplus-zh-en-advanced-onnx", SpeakerFeatureKind.ThreeDSpeaker, 192));
        var other = SpeakerModelProfiles.Resolve("my-model", SpeakerFeatureKind.WeSpeaker, 256);
        Assert.Equal("my-model@1", other.Space);
        Assert.Equal(256, other.Dimension);
        Assert.False(other.Thresholds.IsMeasured);
    }

    private void Install(string folder, string? json = null)
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.onnx"), [1, 2, 3]);
        if (json is not null)
            File.WriteAllText(Path.Combine(dir, "speaker_model.json"), json);
    }

    [Fact]
    public void FindAll_ShouldListInstalledModelsInTheOrderOfPreference()
    {
        Install(SpeakerEmbeddingModelLocator.TitaNetSmallFolderName);
        Install(SpeakerEmbeddingModelLocator.CamPlusFolderName);
        Install(SpeakerEmbeddingModelLocator.ReDimNet2B3FolderName);
        Install(SpeakerEmbeddingModelLocator.ReDimNet2PlusFolderName);
        var found = SpeakerEmbeddingModelLocator.FindAll([_root]);
        Assert.Equal(["redimnet2-plus@1", "redimnet2-b3@1", "campplus-zh-en-advanced@1", "titanet-small@1"], found.Select(d => d.Space));
        Assert.Equal(SpeakerFeatureKind.Waveform, found[0].Features);
        Assert.Equal(SpeakerFeatureKind.NemoMel, found[3].Features);
        Assert.Equal(192, found[3].Dimension);
    }

    [Fact]
    public void Find_ShouldReturnNullForAModelThatIsNotInstalled()
    {
        Install(SpeakerEmbeddingModelLocator.CamPlusFolderName);
        Assert.Null(SpeakerEmbeddingModelLocator.Find([_root], SpeakerModelProfiles.TitaNetLarge));
        Assert.NotNull(SpeakerEmbeddingModelLocator.Find([_root]));
    }

    [Fact]
    public void TryValidate_ShouldReadTheNemoFeatureKindFromTheMetadata()
    {
        Install("custom", """{ "id": "custom-nemo", "dim": 256, "features": "nemo" }""");
        Assert.True(SpeakerEmbeddingModelLocator.TryValidate(Path.Combine(_root, "custom"), out var d, out _));
        Assert.Equal(SpeakerFeatureKind.NemoMel, d.Features);
        Assert.Equal("custom-nemo@1", d.Space);
    }
}
