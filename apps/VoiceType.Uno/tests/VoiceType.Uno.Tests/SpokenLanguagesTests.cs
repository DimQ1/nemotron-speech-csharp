using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;
using Xunit;

namespace VoiceType.Uno.Tests;

public sealed class SpokenLanguagesTests
{
    [Fact]
    public void Options_ShouldNameEveryLanguageOnce_WithTheLikelyOnesFirst()
    {
        var options = SpokenLanguages.Options(["uk"], "ru", "de-DE");

        Assert.Equal(["uk", "ru", "de", "en"], options.Take(4).Select(o => o.Code));
        Assert.Equal(ModelCatalog.Languages, options.Select(o => o.Code).Order(StringComparer.Ordinal));
        Assert.All(options, o => Assert.NotEqual(o.Code, o.Name)); // a new language in the catalog needs a name
        Assert.Equal(options.Count, options.Select(o => o.Name).Distinct().Count());
        Assert.Equal("en", SpokenLanguages.Options([], "xx", null)[0].Code);
    }

    [Fact]
    public void Of_ShouldUseTheAnswer_ElseTheGuess()
    {
        static string Of(AppSettings s) => string.Join(' ', SpokenLanguages.Of(s, "ru", "en-US", Loc.HasInterface));

        Assert.Equal("ru", Of(new AppSettings()));
        Assert.Equal("de", Of(new AppSettings { Language = "de" }));
        Assert.Equal("en uk", Of(new AppSettings { SpokenLanguages = ["en", "uk"] }));
        Assert.Equal("en uk", Of(new AppSettings { SpokenLanguages = ["en", "uk"], Language = "uk" }));
        Assert.Equal("en uk pl", Of(new AppSettings { SpokenLanguages = ["en", "uk"], Language = "pl" }));
        Assert.Empty(SpokenLanguages.Of(new AppSettings(), null, null, Loc.HasInterface));
    }

    [Fact]
    public void Choose_ShouldSetTheRecognitionLanguage_ForOneLanguageOnly()
    {
        var settings = new AppSettings();

        SpokenLanguages.Choose(settings, ["ru"]);
        Assert.Equal("ru", settings.Language);
        SpokenLanguages.Choose(settings, ["ru", "en", "ru"]);
        Assert.Equal(["ru", "en"], settings.SpokenLanguages);
        Assert.Equal("auto", settings.Language);
        SpokenLanguages.Choose(settings, ["kk"]); // not in the list of recognition languages
        Assert.Equal("auto", settings.Language);

        settings.Language = "de"; // set by hand
        SpokenLanguages.Choose(settings, ["ru"]);
        Assert.Equal("de", settings.Language);
    }

    [Fact]
    public void Settings_ShouldSurviveANullList()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{ "SpokenLanguages": null }""")!;

        Assert.Empty(settings.SpokenLanguages);
        Assert.Empty(settings.Clone().SpokenLanguages);
    }
}
