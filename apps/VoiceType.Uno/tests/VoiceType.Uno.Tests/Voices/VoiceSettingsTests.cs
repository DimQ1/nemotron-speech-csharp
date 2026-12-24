using VoiceType.Uno.History;
using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

public sealed class VoiceSettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Defaults_ShouldBeOffWithNumbersForUnfamiliarPeopleOnceItIsOn()
    {
        var voices = new AppSettings().History.Speakers.Voices;
        Assert.False(voices.Enabled);      // opt-in, off by default (maintainer decision)
        Assert.True(voices.LiveNames);
        Assert.True(voices.RememberUnknown);   // counts only while Enabled
        Assert.Null(voices.ModelId);
    }

    [Fact]
    public void RoundTrip_ShouldKeepTheVoiceSettings()
    {
        var path = Path.Combine(_dir.Path, "settings.json");
        var service = new SettingsService(path);
        var settings = new AppSettings();
        settings.History.Speakers.Voices.Enabled = true;
        settings.History.Speakers.Voices.LiveNames = false;
        settings.History.Speakers.Voices.RememberUnknown = false;
        settings.History.Speakers.Voices.ModelId = "titanet-large";
        service.Save(settings);

        var loaded = new SettingsService(path).Load().History.Speakers.Voices;
        Assert.True(loaded.Enabled);
        Assert.False(loaded.LiveNames);
        Assert.False(loaded.RememberUnknown);
        Assert.Equal("titanet-large", loaded.ModelId);
    }

    [Fact]
    public void Load_ShouldAcceptOldFilesAndNullVoices()
    {
        _dir.Write("a.json", """{ "History": { "Speakers": { "LiveLabels": true } } }""");
        _dir.Write("b.json", """{ "History": { "Speakers": { "Voices": null } } }""");
        var a = new SettingsService(Path.Combine(_dir.Path, "a.json")).Load().History.Speakers;
        var b = new SettingsService(Path.Combine(_dir.Path, "b.json")).Load().History.Speakers;
        Assert.True(a.LiveLabels);
        Assert.False(a.Voices.Enabled);
        Assert.False(b.Voices.Enabled);
    }

    [Fact]
    public void Clone_ShouldNotShareTheVoiceSettings()
    {
        var a = new AppSettings();
        var b = a.Clone();
        b.History.Speakers.Voices.Enabled = true;
        Assert.False(a.History.Speakers.Voices.Enabled);
    }

    [Fact]
    public void VoiceFile_ShouldLiveOutsideTheHistoryFolders()
    {
        var file = VoiceLibrary.FileIn(_dir.Path);
        Assert.Equal(Path.Combine(_dir.Path, "voices", "library.json"), file);
        Assert.DoesNotContain("sessions", file);
        Assert.DoesNotContain("chats", file);
    }

    [Fact]
    public void ManifestExport_ShouldNeverCarryVoiceVectors()
    {
        // The recording manifest holds only a back-reference (library id), the library name and a score, never a vector.
        var info = new VoiceSuggestionInfo { Person = "p1", Voice = "v1", Name = "Anna", Score = 0.6 };
        var json = System.Text.Json.JsonSerializer.Serialize(info);
        Assert.DoesNotContain("Data", json);
        Assert.DoesNotContain("Vector", json);
    }
}
