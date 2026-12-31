using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;
using Xunit;

namespace VoiceType.Uno.Tests;

public sealed class ModelUpgradesTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] European = ["en", "ru", "de"];

    private static ModelDescriptor Model(string repo, string? folder, double? wer = null, double? rtf = null, string[]? replaces = null, string[]? languages = null) =>
        new("Model " + repo, "DimQ1/" + repo, "tag", "text", 500_000_000, ModelPrecision.Int4, null, ModelLatencyProfile.Streaming, ModelUseCase.Multilingual,
            new ModelResearch(wer is { } w ? new WerMetrics(w, w, w) : null, rtf is { } r ? new SpeedMetrics(r) : null, "set", "report"),
            folder, Replaces: replaces, Languages: languages);

    private static readonly DeviceProfile Strong = new(false, 16, 32L << 30);
    private static readonly DeviceProfile Weak = new(false, 4, 32L << 30);

    private static ModelUpgradeContext Context(string? language = "en", bool strong = true, params string[] installed) =>
        new(language is null ? [] : language.Split(' '), strong ? Strong : Weak, f => installed.Contains(f));

    private static string? Offered(string? active, IReadOnlyList<ModelDescriptor> catalog, ModelUpgradeContext? context = null, AppSettings? settings = null) =>
        ModelUpgrades.Find(active, settings ?? new AppSettings(), context ?? Context(), Now, catalog)?.To.SubfolderName;

    [Fact]
    public void Find_ShouldOfferTheReplacementOfTheModelInUse()
    {
        ModelDescriptor[] catalog = [Model("old", "int4"), Model("new", "int4", replaces: ["old-int4"])];

        Assert.Equal("new-int4", Offered("OLD-int4", catalog));
        Assert.Null(Offered("new-int4", catalog));
        Assert.Null(Offered("my-own-model", catalog));
        Assert.Null(Offered("", catalog));
        Assert.Null(Offered(null, catalog));
    }

    [Fact]
    public void Find_ShouldFollowTheChainToTheNewestModel()
    {
        ModelDescriptor[] catalog =
        [
            Model("c", "x", replaces: ["b-x"]), Model("b", "x", replaces: ["a-x"]), Model("a", "x"),
        ];

        Assert.Equal("c-x", Offered("a-x", catalog));
        Assert.Equal("c-x", Offered("b-x", catalog));
    }

    [Fact]
    public void Find_ShouldStopAtTheLastModelThatSuits_AndSurviveACycle()
    {
        ModelDescriptor[] catalog =
        [
            Model("a", "x", rtf: 0.2, replaces: ["c-x"]), Model("b", "x", rtf: 0.2, replaces: ["a-x"]), Model("c", "x", rtf: 0.9, replaces: ["b-x"]),
        ];

        Assert.Equal("b-x", Offered("a-x", catalog, Context(strong: false)));
        Assert.Equal("c-x", Offered("a-x", catalog));
    }

    [Theory]
    [InlineData("auto", "ru", true)]
    [InlineData("auto", "ja", false)]
    [InlineData("", "de", true)]
    [InlineData(null, "zh-CN", false)]
    [InlineData("ja", "en", false)] // the chosen recognition language counts, not the interface
    [InlineData("ru", "ja", true)]
    [InlineData("en-US", "ja", true)]
    [InlineData("auto", null, true)] // the language of the system: English here
    public void Find_ShouldOfferAnotherModelOnlyWhenItKnowsTheLanguage(string? language, string? ui, bool offered)
    {
        ModelDescriptor[] catalog = [Model("wide", null), Model("european", null, replaces: ["wide"], languages: European)];

        Assert.Equal(offered ? "european" : null, Offered("wide", catalog, Context(ModelAdvisor.SpokenLanguage(language, ui, "en-US", Loc.HasInterface))));
    }

    [Fact]
    public void Find_ShouldNotAskForTheLanguage_WhenTheNewModelKnowsEveryLanguageOfTheOldOne()
    {
        ModelDescriptor[] catalog = [Model("v1", null, languages: ["en", "ru"]), Model("v2", null, replaces: ["v1"], languages: European)];

        Assert.Equal("v2", Offered("v1", catalog, Context("ja")));
    }

    [Theory]
    [InlineData(0.50, 0.40, true)]
    [InlineData(0.50, 0.54, true)] // within the measuring error
    [InlineData(0.20, 0.40, false)]
    [InlineData(null, 0.40, false)]
    [InlineData(0.50, null, false)]
    public void Find_ShouldNotOfferASlowerModelOnAWeakDevice(double? oldRtf, double? newRtf, bool offered)
    {
        ModelDescriptor[] catalog = [Model("old", null, rtf: oldRtf), Model("new", null, rtf: newRtf, replaces: ["old"])];

        Assert.Equal(offered ? "new" : null, Offered("old", catalog, Context(strong: false)));
        Assert.Equal("new", Offered("old", catalog));
    }

    [Fact]
    public void Find_ShouldAlwaysOfferANewerBuildOfTheSameRepository()
    {
        // The old folder left the catalog, so nothing is measured for it.
        ModelDescriptor[] catalog = [Model("alloy", "int4-v2", rtf: 0.5, replaces: ["alloy-int4"], languages: European)];

        Assert.Equal("alloy-int4-v2", Offered("alloy-int4", catalog, Context("ja", strong: false)));
    }

    [Fact]
    public void Find_ShouldRespectLaterAndDontOfferAgain()
    {
        ModelDescriptor[] catalog = [Model("b", "x", replaces: ["a-x"]), Model("a", "x")];
        var settings = new AppSettings { ModelUpgradeSnoozedUntil = Now.AddHours(1) };
        Assert.Null(Offered("a-x", catalog, settings: settings));
        settings.ModelUpgradeSnoozedUntil = Now.AddHours(-1);
        var offer = ModelUpgrades.Find("a-x", settings, Context(), Now, catalog);
        Assert.NotNull(offer);

        ModelUpgrades.Decline(settings, offer);
        ModelUpgrades.Decline(settings, offer);

        Assert.Equal(["b-x"], settings.DeclinedModelUpgrades);
        Assert.Null(Offered("a-x", catalog, settings: settings));
        // A later model is a new question.
        Assert.Equal("c-x", Offered("a-x", [.. catalog, Model("c", "x", replaces: ["b-x"])], settings: settings));
    }

    [Fact]
    public void Clone_ShouldNotShareTheDeclinedList()
    {
        var settings = new AppSettings { DeclinedModelUpgrades = ["a"] };
        var clone = settings.Clone();
        clone.DeclinedModelUpgrades.Add("b");
        clone.SpokenLanguages.Add("ru");

        Assert.Equal(["a"], settings.DeclinedModelUpgrades);
        Assert.Empty(settings.SpokenLanguages);
    }

    [Fact]
    public void WhenReady_ShouldWaitForStop_AndLeaveAnotherChoiceAlone()
    {
        ModelDescriptor[] catalog = [Model("b", "x", replaces: ["a-x"])];
        var offer = ModelUpgrades.Find("a-x", new AppSettings(), Context(), Now, catalog)!;

        Assert.Equal(ModelUpgradeSwitch.Now, ModelUpgrades.WhenReady(offer, "A-x", isRecording: false));
        Assert.Equal(ModelUpgradeSwitch.AfterRecording, ModelUpgrades.WhenReady(offer, "a-x", isRecording: true));
        Assert.Equal(ModelUpgradeSwitch.No, ModelUpgrades.WhenReady(offer, "other", isRecording: false));
        Assert.Equal(ModelUpgradeSwitch.No, ModelUpgrades.WhenReady(offer, null, isRecording: true));
    }

    private const string Alloy = "alloy-asr-multilingual-onnx-int4-int8-v4";
    private const string AlloyBefore = "alloy-asr-multilingual-onnx-int4-int8-v3";
    private const string Ultra = "parakeet-ultra-onnx-int4-v2";
    private const string OldAlloy = "alloy-asr-multilingual-onnx-int4-int8-v2";
    private const string OldUltra = "parakeet-ultra-onnx-int4";
    private const string GigaAm = "gigaam-multilingual-v2-onnx-int4-v2";
    private const string OldGigaAm = "gigaam-multilingual-v2-onnx-int4";

    [Theory]
    // The former first-run model: the model that a first start installs today.
    [InlineData(KnownModels.DefaultFolder, "en", true, Ultra)]
    [InlineData(KnownModels.DefaultFolder, "uk", true, Ultra)]
    [InlineData(KnownModels.DefaultFolder, "ru", true, GigaAm)]
    [InlineData(KnownModels.DefaultFolder, "ru", false, GigaAm)]
    [InlineData(KnownModels.DefaultFolder, "kk", true, GigaAm)]
    [InlineData(KnownModels.DefaultFolder, "ja", true, null)] // only Nemotron knows it, and the other builds are not much better
    [InlineData(KnownModels.DefaultFolder, "cs", false, null)] // nothing light knows Czech better
    // The next version of the same model, and a much better one where there is one.
    [InlineData("parakeet-tdt-0.6b-v3-onnx-int4", "en", true, Ultra)]
    [InlineData("parakeet-tdt-0.6b-v3-onnx-int4", "ja", true, Ultra)]
    [InlineData("parakeet-tdt-0.6b-v3-onnx-int4", "ru", true, GigaAm)]
    [InlineData("parakeet-tdt-0.6b-v3-onnx-int4-compact", "de", true, Ultra)]
    [InlineData("alloy-asr-multilingual-onnx-int4-int8", "en", false, Alloy)]
    // The builds that left the catalog: their successor, also on a weak device; for Russian the model that is much better in it.
    [InlineData(OldUltra, "en", false, Ultra)]
    [InlineData(OldUltra, "de", true, Ultra)]
    [InlineData("parakeet-ultra-onnx-int4-compact", "fr", true, Ultra)]
    [InlineData(OldUltra, "ru", true, GigaAm)]
    [InlineData(OldUltra, "ru", false, GigaAm)]
    [InlineData(OldAlloy, "ru", true, Alloy)]
    [InlineData(OldAlloy, "en", false, Alloy)]
    [InlineData(AlloyBefore, "ru", true, Alloy)]
    [InlineData(AlloyBefore, "en", false, Alloy)]
    [InlineData(AlloyBefore, "sl", true, null)] // the new build is weaker in Slovenian: they keep the one they have
    [InlineData(Ultra, "ru", true, GigaAm)]
    [InlineData(Ultra, "ru", false, GigaAm)]
    [InlineData(Ultra, "pt", true, GigaAm)]
    [InlineData(OldGigaAm, "ru", true, GigaAm)]
    [InlineData(OldGigaAm, "kk", false, GigaAm)]
    [InlineData(OldGigaAm, "pl", false, GigaAm)]
    [InlineData(OldGigaAm, "pl", true, Ultra)]
    // Good enough: no offer for a small difference.
    [InlineData(Ultra, "en", true, null)]
    [InlineData(Alloy, "fr", true, null)]
    [InlineData(GigaAm, "ru", true, null)]
    [InlineData(GigaAm, "pl", true, null)]
    [InlineData("qwen3-asr-1.7b-onnx", "en", true, null)] // not measured: no claim
    [InlineData("my-own-model", "en", true, null)]
    public void Find_ShouldOfferWhatTheCatalogMeasured(string folder, string language, bool strong, string? offered)
    {
        Assert.Equal(offered, ModelUpgrades.Find(folder, new AppSettings(), Context(language, strong), Now)?.To.SubfolderName);
    }

    [Fact]
    public void Find_ShouldOfferTheNextVersion_WhenTheMuchBetterModelWasDeclined()
    {
        var settings = new AppSettings { DeclinedModelUpgrades = [GigaAm] };

        Assert.Equal(Ultra, ModelUpgrades.Find("parakeet-tdt-0.6b-v3-onnx-int4", settings, Context("ru"), Now)?.To.SubfolderName);
        Assert.Null(ModelUpgrades.Find(KnownModels.DefaultFolder, settings, Context("ru"), Now));
    }

    [Theory]
    [InlineData(Ultra, "ru en", true, null)] // 1.2 times the errors of GigaAM
    [InlineData(Ultra, "en kk", true, GigaAm)] // Ultra does not know Kazakh
    [InlineData(Ultra, "en ja", true, "nemotron-3.5-asr-streaming-0.6b-onnx-int4-c112-compact-cpu")]
    [InlineData(KnownModels.DefaultFolder, "en ja", true, null)] // nothing better knows both
    [InlineData(KnownModels.DefaultFolder, "ru uk", true, Ultra)] // Alloy is not proposed for Ukrainian
    [InlineData(OldAlloy, "ru uk", true, Ultra)]
    [InlineData(AlloyBefore, "ru sl", true, null)] // no upgrade that loses a language
    [InlineData(AlloyBefore, "ru en", true, Alloy)]
    [InlineData(OldAlloy, "ru bg", true, Alloy)] // the build before took Bulgarian for Russian
    [InlineData(KnownModels.DefaultFolder, "ru uk", false, null)]
    [InlineData("parakeet-tdt-0.6b-v3-onnx-int4", "ru en", true, GigaAm)] // the next version is Ultra, but a new installation gets GigaAM
    [InlineData("parakeet-tdt-0.6b-v3-onnx-int4-compact", "en de", true, Ultra)]
    public void Find_ShouldServeAllLanguagesTheUserChose(string folder, string languages, bool strong, string? offered)
    {
        var settings = new AppSettings { SpokenLanguages = [.. languages.Split(' ')] };

        var offer = ModelUpgrades.Find(folder, settings, Context(languages, strong), Now);

        Assert.Equal(offered, offer?.To.SubfolderName);
        // A guess is no reason to offer a model for a language the user may never speak.
        if (folder == Ultra)
            Assert.Null(ModelUpgrades.Find(folder, new AppSettings(), Context(languages, strong), Now));
    }

    [Fact]
    public void Find_ShouldNeverOfferTheModelInUse()
    {
        // The next version makes more errors than the best model, and that is the one in use.
        ModelDescriptor[] catalog = [Model("best", null, wer: 5, rtf: 0.3), Model("next", null, wer: 8, rtf: 0.3, replaces: ["best"])];

        Assert.Equal("next", Offered("best", catalog));
    }

    [Fact]
    public void Text_ShouldNameTheLanguagesTheNewModelAdds()
    {
        var settings = new AppSettings { SpokenLanguages = ["ru", "kk", "tt"] };

        var facts = ModelUpgradeText.Facts(ModelUpgrades.Find(Ultra, settings, Context("ru kk tt"), Now)!);

        Assert.Equal("Also recognizes: Қазақша, Татарча", facts[0]);
        Assert.Equal("Wrong words in our test: 3.3% (now 6.2%)", facts[1]);
    }

    [Fact]
    public void Find_ShouldEndAtOneModel()
    {
        // Whoever follows the offers must arrive, not go round.
        foreach (var language in new[] { "en", "ru", "de", "es", "fr", "it", "nl", "pt", "pl", "uk", "kk", "ja", "ru en", "ru kk", "sl", "ru sl", "ru bg", "en ja kk", "pt en", "uk kk" })
        foreach (var strong in new[] { true, false })
        foreach (var start in ModelCatalog.Models.Concat(ModelCatalog.Retired))
        {
            var folder = start.SubfolderName;
            var steps = 0;
            while (ModelUpgrades.Find(folder, new AppSettings { SpokenLanguages = [.. language.Split(' ')] }, Context(language, strong), Now) is { } offer)
            {
                folder = offer.To.SubfolderName;
                Assert.True(++steps <= 3, $"{language}, strong={strong}: {start.SubfolderName} -> ... -> {folder}");
            }
        }
    }

    [Fact]
    public void Text_ShouldCompareTheMeasuredNumbers()
    {
        ModelDescriptor[] catalog = [Model("old", null, wer: 19, rtf: 0.2), Model("new", null, wer: 8.31, rtf: 0.4, replaces: ["old"])];
        var offer = ModelUpgrades.Find("old", new AppSettings(), Context(), Now, catalog)!;

        Assert.Equal("A better speech model is available: Model new", ModelUpgradeText.Banner(offer));
        Assert.Equal(
            ["Wrong words in our test: 8.3% (now 19.0%)", "Speed: ≈2.5× real-time (now ≈5.0×)", $"Download: {offer.To.SizeText}"],
            ModelUpgradeText.Facts(offer));
        Assert.StartsWith("VoiceType switches", ModelUpgradeText.After(offer));
        Assert.Equal("Already on this device", ModelUpgradeText.Facts(offer with { IsInstalled = true })[^1]);
        Assert.StartsWith("The current model stays", ModelUpgradeText.After(offer with { IsInstalled = true }));
    }

    [Theory]
    [InlineData(Ultra, "ru", "Wrong words in our test: 3.3% (now 6.2%)")]
    [InlineData(KnownModels.DefaultFolder, "ru", "Wrong words in our test: 3.3% (now 15.2%)")]
    [InlineData(KnownModels.DefaultFolder, "cs", "Wrong words in our test: 8.5% (now 18.8%)")] // Czech was not measured: Russian and English
    [InlineData("alloy-asr-multilingual-onnx-int4-int8", "fr", "Wrong words in our test: 7.4%")]
    public void Text_ShouldShowTheErrorsInTheLanguageOfTheUser(string folder, string language, string line)
    {
        Assert.Equal(line, ModelUpgradeText.Facts(ModelUpgrades.Find(folder, new AppSettings(), Context(language), Now)!)[0]);
    }

    [Fact]
    public void Text_ShouldCompareLongRecordings_WhenBothModelsWereMeasuredOnThem()
    {
        var facts = ModelUpgradeText.Facts(ModelUpgrades.Find(OldUltra, new AppSettings(), Context("en"), Now)!);

        Assert.Equal("Wrong words in long recordings (English): 2.3% (now 8.3%)", facts[1]);
        Assert.DoesNotContain(ModelUpgradeText.Facts(ModelUpgrades.Find("parakeet-ultra-onnx-int4-compact", new AppSettings(), Context("en"), Now)!), f => f.Contains("long recordings"));
    }

    [Fact]
    public void Intro_ShouldTellTheOldBuildFromTheNewOne()
    {
        Assert.Equal("You now use Parakeet Ultra 0.6B (2026-12-04) — 4-bit (INT4). We recommend Parakeet Ultra 0.6B — 4-bit (INT4) instead.",
            ModelUpgradeText.Intro(ModelUpgrades.Find(OldUltra, new AppSettings(), Context("en"), Now)!));
    }

    [Fact]
    public void Text_ShouldLeaveOutNumbersThatAreNotKnown()
    {
        ModelDescriptor[] catalog = [Model("new", null, wer: 8, replaces: ["gone"])];
        var offer = ModelUpgrades.Find("gone", new AppSettings(), Context(), Now, catalog)!;

        Assert.Equal(["Wrong words in our test: 8.0%", $"Download: {offer.To.SizeText}"], ModelUpgradeText.Facts(offer));
        Assert.Contains("gone", ModelUpgradeText.Intro(offer));
    }
}
