using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

/// <summary>Which speaker-embedding model the app uses: discovery under the models root, the default, the choice in Settings, the notes. No model is loaded.</summary>
public sealed class VoiceEmbedderFactoryTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly VoiceLibrarySettings _settings = new();

    public void Dispose() => _dir.Dispose();

    private void Install(string folder, string? json = null)
    {
        _dir.Write(Path.Combine(folder, "model.onnx"), "x");
        if (json is not null)
            _dir.Write(Path.Combine(folder, "speaker_model.json"), json);
    }

    private VoiceEmbedderFactory Factory() => new(() => [_dir.Path], () => _settings);

    private const string HybridJson = """{ "id": "campplus-zh-en-adv+titanet-small-hybrid-v1", "dim": 384, "features": "waveform" }""";

    [Fact]
    public void NothingInstalled_ShouldGiveNoModel()
    {
        Assert.Null(Factory().ActiveProfile);
        Assert.Empty(Factory().Installed);
        Assert.Null(Factory().Create());
    }

    [Fact]
    public void ReDimNet2_ShouldBeUsedAsSoonAsItIsInstalled_UnlessTheUserChoseAnother()
    {
        Install(SpeakerEmbeddingModelLocator.CamPlusFolderName);
        Assert.Equal("campplus-zh-en-advanced", Factory().ActiveProfile!.Id);   // until the download is there
        Install(SpeakerEmbeddingModelLocator.ReDimNet2B3FolderName, "{ \"id\": \"redimnet2-b3\", \"dim\": 192, \"features\": \"waveform\" }");
        Assert.Equal("redimnet2-b3@1", Factory().ActiveProfile!.Space);
        Install(SpeakerEmbeddingModelLocator.ReDimNet2PlusFolderName, "{ \"id\": \"redimnet2-plus\", \"dim\": 192, \"features\": \"waveform\" }");
        Assert.Equal("redimnet2-plus@1", Factory().ActiveProfile!.Space);
        _settings.ModelId = "campplus-zh-en-advanced";
        Assert.Equal("campplus-zh-en-advanced", Factory().ActiveProfile!.Id);
        Assert.Null(Factory().Create("titanet-small@1"));                         // a space whose model is not installed
    }

    [Fact]
    public void CamPlus_ShouldGoBeforeTheHybridWithoutAChoice()
    {
        Install(SpeakerEmbeddingModelLocator.HybridFolderName, HybridJson);
        Install(SpeakerEmbeddingModelLocator.CamPlusFolderName);
        var factory = Factory();
        Assert.Equal(new[] { "campplus-zh-en-advanced", "campp-titanet-s-hybrid" }, factory.Installed.Select(p => p.Id).ToArray());
        Assert.Equal("campplus-zh-en-advanced", factory.ActiveProfile!.Id);
    }

    [Fact]
    public void TheChoiceInSettings_ShouldSelectTheHybridOnlyWhenItIsInstalled()
    {
        Install(SpeakerEmbeddingModelLocator.CamPlusFolderName);
        _settings.ModelId = "campp-titanet-s-hybrid";
        Assert.Equal("campplus-zh-en-advanced", Factory().ActiveProfile!.Id);    // chosen but missing: back to CAM++

        Install(SpeakerEmbeddingModelLocator.HybridFolderName, HybridJson);
        Assert.Equal("campp-titanet-s-hybrid", Factory().ActiveProfile!.Id);
        Assert.Equal("campp-titanet-s-hybrid@1", Factory().ActiveProfile!.Space);
    }

    [Fact]
    public void OnlyTheHybridInstalled_ShouldBeUsedEvenWithoutAChoice()
    {
        Install(SpeakerEmbeddingModelLocator.HybridFolderName, HybridJson);
        Assert.Equal("campp-titanet-s-hybrid", Factory().ActiveProfile!.Id);
    }

    [Fact]
    public void SwitchingTheModel_ShouldMakeTheOtherModelsVectorsUnusable_NotLost()
    {
        var library = new VoiceLibrary();
        var camp = SpeakerModelProfiles.CamPlus;
        library.AddPerson("Anna", [VoiceFakes.Stored(camp.Space, VoiceFakes.Vector(0))]);
        Assert.Equal(1, library.CountUsable(camp.Space));
        Assert.Equal(0, library.CountUsable(SpeakerModelProfiles.Hybrid.Space));
        Assert.Equal("Anna", Assert.Single(library.NeedingReenrol(SpeakerModelProfiles.Hybrid.Space)).Name);   // "not used with this model / Add again from History"
        Assert.Empty(library.NeedingReenrol(camp.Space));                                                     // switching back works: nothing was deleted
    }

    [Fact]
    public void Notes_ShouldDescribeEveryKnownModel_AndNothingElse()
    {
        foreach (var p in SpeakerModelProfiles.All)
        {
            var note = VoiceUi.ModelNote(p);
            Assert.False(string.IsNullOrWhiteSpace(note), p.Id);
            Assert.DoesNotContain("Voices.Model", note);
        }
        Assert.Contains("2x the CPU of CAM++", VoiceUi.ModelNote(SpeakerModelProfiles.Hybrid));
        Assert.Contains("More accurate", VoiceUi.ModelNote(SpeakerModelProfiles.Hybrid));
        Assert.Equal("", VoiceUi.ModelNote(null));
        Assert.Equal(VoiceUi.ModelNote(SpeakerModelProfiles.Hybrid), VoiceUi.ModelDetail(SpeakerModelProfiles.Hybrid));   // measured: no "unverified" sentence
        Assert.Contains("not measured", VoiceUi.ModelDetail(SpeakerModelProfiles.Resolve("mystery", SpeakerFeatureKind.WeSpeaker, 8)));
    }
}
