using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;
using Xunit;

namespace VoiceType.Uno.Tests;

public sealed class ModelAdvisorTests
{
    private const string Alloy = "alloy-asr-multilingual-onnx-int4-int8-v4";
    private const string Ultra = "parakeet-ultra-onnx-int4-v2";
    private const string GigaAm = "gigaam-multilingual-v2-onnx-int4-v2";
    private const string Nemotron = "nemotron-3.5-asr-streaming-0.6b-onnx-int4-c112-compact-cpu";

    private static readonly DeviceProfile Strong = new(false, 16, 32L << 30);
    private static readonly DeviceProfile Phone = new(true, 8, 12L << 30);

    [Theory]
    [InlineData("ru", GigaAm, GigaAm)] // as good as Alloy, fewer words of people in the background, faster
    [InlineData("en", Ultra, GigaAm)]
    [InlineData("de", Ultra, GigaAm)]
    [InlineData("es", Ultra, GigaAm)]
    [InlineData("fr", Ultra, GigaAm)]
    [InlineData("it", Ultra, GigaAm)]
    [InlineData("nl", Ultra, GigaAm)]
    [InlineData("pl", Ultra, GigaAm)]
    [InlineData("pt", GigaAm, GigaAm)]
    // Not measured: the languages a model states decide, then its errors in the other languages.
    [InlineData("uk", Ultra, Nemotron)]
    [InlineData("cs", Ultra, Nemotron)]
    [InlineData("vi", Nemotron, Nemotron)]
    [InlineData("el", Ultra, GigaAm)] // nothing light knows Greek: the best of the light ones
    [InlineData("ro", Ultra, GigaAm)]
    [InlineData("kk", GigaAm, GigaAm)]
    [InlineData("be", GigaAm, GigaAm)]
    [InlineData("ja", Nemotron, Nemotron)]
    [InlineData("zh", Nemotron, Nemotron)]
    [InlineData("ko", Nemotron, Nemotron)]
    [InlineData("ar", Nemotron, Nemotron)]
    [InlineData("hi", Nemotron, Nemotron)]
    [InlineData("tr", Nemotron, Nemotron)]
    public void Best_ShouldChooseByLanguageAndDevice(string language, string onStrong, string onPhone)
    {
        Assert.Equal(onStrong, ModelAdvisor.Best([language], Strong).SubfolderName);
        Assert.Equal(onPhone, ModelAdvisor.Best([language], Phone).SubfolderName);
    }

    [Theory]
    [InlineData("ru en", GigaAm, GigaAm)]
    [InlineData("en de fr", Ultra, GigaAm)]
    [InlineData("ru sl", Ultra, GigaAm)] // nor for Slovenian
    [InlineData("ru uk", Ultra, Nemotron)] // Alloy is not proposed for Ukrainian, GigaAM does not know it
    [InlineData("ru bg", Alloy, Nemotron)]
    [InlineData("ru kk", GigaAm, GigaAm)]
    [InlineData("en ja", Nemotron, Nemotron)]
    [InlineData("uk kk", Ultra, GigaAm)] // no model knows both: of those that know one, the one with fewer errors
    public void Best_ShouldServeEveryLanguageOfTheUser(string languages, string onStrong, string onPhone)
    {
        Assert.Equal(onStrong, ModelAdvisor.Best(languages.Split(' '), Strong).SubfolderName);
        Assert.Equal(onPhone, ModelAdvisor.Best(languages.Split(' '), Phone).SubfolderName);
    }

    [Theory]
    [InlineData(20.0, 30.0, "a")]
    [InlineData(30.0, 20.0, "b")]
    [InlineData(null, 30.0, "b")] // not measured: never preferred on a guess
    [InlineData(null, null, "b")] // then the faster one
    public void Best_ShouldAskForBackgroundVoices_WhenTheErrorsAreEqual(double? a, double? b, string best)
    {
        static ModelDescriptor Model(string folder, double wer, double rtf, double? background) =>
            new(folder, "r/" + folder, "", "", 1, ModelPrecision.Int4, null, ModelLatencyProfile.Streaming, ModelUseCase.Multilingual,
                new ModelResearch(new WerMetrics(wer, wer, wer), new SpeedMetrics(rtf), BackgroundVoicesPercent: background));

        Assert.Equal("r/" + best, ModelAdvisor.Best(["ru"], Strong, [Model("a", 3.3, 0.3, a), Model("b", 3.2, 0.2, b)]).RepoId);
        Assert.Equal("r/b", ModelAdvisor.Best(["ru"], Strong, [Model("a", 5, 0.3, 10), Model("b", 3.2, 0.2, b)]).RepoId);
    }

    [Fact]
    public void Best_ShouldAnswerForEveryInterfaceLanguage_WithADownloadOfReasonableSize()
    {
        foreach (var language in Loc.Languages.Select(l => ModelAdvisor.Primary(l.Code)!))
        foreach (var device in new[] { Strong, Phone, new DeviceProfile(false, 2, 4L << 30) })
        {
            var model = ModelAdvisor.Best([language], device);
            Assert.True(ModelAdvisor.Knows(model, language));
            Assert.True(model.SizeBytes < ModelAdvisor.MaxDownloadBytes);
            Assert.NotEqual(ModelPrecision.Fp32, model.Precision);
        }
        Assert.Same(ModelCatalog.Recommended, ModelAdvisor.Best([], Strong));
    }

    [Theory]
    [InlineData(false, 8, 7, true)]
    [InlineData(false, 8, 6, false)]
    [InlineData(false, 7, 32, false)]
    [InlineData(true, 8, 12, false)]
    public void IsStrong_ShouldNeedProcessorsAndMemory_AndNoPhone(bool phone, int processors, long gigabytes, bool strong)
    {
        Assert.Equal(strong, new DeviceProfile(phone, processors, gigabytes << 30).IsStrong);
    }

    [Fact]
    public void Current_ShouldReadThisMachine()
    {
        var device = DeviceProfile.Current(isPhone: false);

        Assert.Equal(Environment.ProcessorCount, device.LogicalProcessors);
        Assert.InRange(device.MemoryBytes, 1L << 28, 1L << 45);
    }

    [Theory]
    [InlineData("de", "ru", "ru-RU", "de")] // chosen for the recognition
    [InlineData("pt-BR", "en", "en-US", "pt")]
    [InlineData("auto", "ru", "en-US", "ru")] // the answer to the first-run question
    [InlineData("AUTO", "en", "ru-RU", "en")]
    [InlineData("", "en", "cs-CZ", "cs")] // no interface in Czech: English is a second choice
    [InlineData(null, "ru", "kk-KZ", "kk")]
    [InlineData("kz", "ru", "ru-RU", "kk")]
    [InlineData(null, "en", "no-NO", "nb")]
    [InlineData("auto", "", "pt-PT", "pt")]
    [InlineData("auto", "en", "", "en")] // invariant culture
    [InlineData(null, null, null, null)]
    public void SpokenLanguage_ShouldTakeTheBestHint(string? recognition, string? ui, string? system, string? spoken)
    {
        Assert.Equal(spoken, ModelAdvisor.SpokenLanguage(recognition, ui, system, Loc.HasInterface));
    }

    [Fact]
    public void CommonErrors_ShouldCompareOnlyWhatBothMeasured()
    {
        static ModelDescriptor Model(Dictionary<string, double>? errors, WerMetrics? wer) =>
            new("m", "r/m", "", "", 1, ModelPrecision.Int4, null, ModelLatencyProfile.Streaming, ModelUseCase.Multilingual,
                new ModelResearch(wer, ErrorsByLanguage: errors));
        var a = Model(new() { ["en"] = 20, ["ru"] = 10, ["nl"] = 90 }, null);
        var b = Model(null, new WerMetrics(7.5, RuPercent: 5, EnPercent: 10));

        Assert.Equal((20, 10), ModelAdvisor.CommonErrors(a, b, ["en"]));
        Assert.Equal((15, 7.5), ModelAdvisor.CommonErrors(a, b, ["nl"])); // b was not measured in Dutch: the average of en and ru
        Assert.Null(ModelAdvisor.CommonErrors(a, Model(null, new WerMetrics(5)), ["en"]));
    }
}
