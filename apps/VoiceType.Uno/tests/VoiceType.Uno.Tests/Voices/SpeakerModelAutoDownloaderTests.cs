using System.Security.Cryptography;
using System.Text;
using SpeechLib.Diarization;
using SpeechLib.ModelDownload;
using VoiceType.Uno.History;
using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

public class SpeakerModelAutoDownloaderTests
{
    private sealed class Probe(string id, bool available = false, bool downloading = false)
    {
        public bool Available = available;
        public bool Downloading = downloading;
        public int Started;
        public bool Throw;

        public AutoModelItem Item => new(id, () => Available, () => Downloading, () =>
        {
            if (Throw)
                throw new InvalidOperationException("no disk");
            Started++;
            Downloading = true;
        });
    }

    private static SpeakerModelAutoDownloader Make(ISpeakerModelChoices choices, params Probe[] probes) =>
        new(probes.Select(p => p.Item).ToList(), choices, TimeSpan.FromMilliseconds(5), [TimeSpan.FromMilliseconds(10)]);

    [Fact]
    public void RunOnce_ShouldStartOnlyWhatIsMissing_NotDownloading_AndNotDeclined()
    {
        var missing = new Probe("a");
        var present = new Probe("b", available: true);
        var running = new Probe("c", downloading: true);
        var declined = new Probe("d");
        var choices = new VoiceModelServiceTests.RecordingChoices();
        choices.SetDeclined("d", true);
        using var auto = Make(choices, missing, present, running, declined);

        Assert.Equal(["a"], auto.Missing());
        var started = auto.RunOnce();

        Assert.Equal(["a"], started);
        Assert.Equal(new[] { 1, 0, 0, 0 }, new[] { missing.Started, present.Started, running.Started, declined.Started });
        Assert.Empty(auto.RunOnce()); // a is downloading now
    }

    [Fact]
    public void RunOnce_ShouldSurviveAnItemThatCannotStart_AndStillStartTheOthers()
    {
        var broken = new Probe("a") { Throw = true };
        var fine = new Probe("b");
        using var auto = Make(NoSpeakerModelChoices.Instance, broken, fine);

        var started = auto.RunOnce();

        Assert.Equal(["b"], started);
    }

    [Fact]
    public async Task Start_ShouldRunAfterTheDelay_AndAgainUntilTheModelIsThere()
    {
        var probe = new Probe("a");
        using var auto = Make(NoSpeakerModelChoices.Instance, probe);

        auto.Start();
        await WaitUntil(() => probe.Started >= 1);
        probe.Downloading = false; // the download failed: the model is still missing
        await WaitUntil(() => probe.Started >= 2);
        probe.Available = true;
        var after = probe.Started;
        await Task.Delay(80);

        Assert.Equal(after, probe.Started); // nothing more once it is installed
    }

    [Fact]
    public async Task Start_ShouldNotDownloadWhileTheUserDeclinedTheModel()
    {
        var probe = new Probe("a");
        var choices = new VoiceModelServiceTests.RecordingChoices();
        choices.SetDeclined("a", true);
        using var auto = Make(choices, probe);

        auto.Start();
        await Task.Delay(120);

        Assert.Equal(0, probe.Started);
    }

    [Fact]
    public void SettingsChoices_ShouldKeepTheDeletedModelsInTheSettings_AndSurviveAClone()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(new SettingsService(Path.Combine(temp.Path, "settings.json")));
        var choices = new SettingsSpeakerModelChoices(store);

        choices.SetDeclined("campp-titanet-s-hybrid", true);
        choices.SetDeclined("diarization", true);
        choices.SetDeclined("diarization", true); // twice: one entry

        Assert.True(choices.IsDeclined("CAMPP-TITANET-S-HYBRID"));
        Assert.Equal(["campp-titanet-s-hybrid", "diarization"], store.Current.History.Speakers.DeclinedModels.Order());
        Assert.Equal(2, store.Snapshot().History.Speakers.DeclinedModels.Count);

        choices.SetDeclined("diarization", false);
        Assert.False(choices.IsDeclined("diarization"));
        Assert.Single(store.Current.History.Speakers.DeclinedModels);
    }

    [Fact]
    public void Settings_ShouldRoundTripTheDeclinedList_AndReadOldFilesWithoutIt()
    {
        using var temp = new TempDirectory();
        var file = Path.Combine(temp.Path, "settings.json");
        var store = new SettingsStore(new SettingsService(file));
        new SettingsSpeakerModelChoices(store).SetDeclined("diarization", true);
        store.SaveAsync().GetAwaiter().GetResult();

        var loaded = new SettingsService(file).Load();
        Assert.Equal(["diarization"], loaded.History.Speakers.DeclinedModels);

        File.WriteAllText(file, "{\"history\":{\"speakers\":{\"modelFolder\":\"x\"}}}");
        var old = new SettingsService(file).Load();
        Assert.NotNull(old.History.Speakers.DeclinedModels);
        Assert.Empty(old.History.Speakers.DeclinedModels);
    }

    // ── the real services behind the items ────────────────────────────────────

    [Theory]
    [InlineData(false, 4, "redimnet2-b3")]
    [InlineData(true, 2, "campplus-zh-en-advanced")]
    public void Items_ShouldCoverTheDiarizerAndTheVoiceModels_AndFetchOnlyTheVoiceModelInUse(bool phone, int count, string fetched)
    {
        using var temp = new TempDirectory();
        var layout = new ModelStorageLayout(Path.Combine(temp.Path, "models"));
        using var downloads = new ModelDownloadManager(new HuggingFaceClient(new VoiceModelServiceTests.FakeRepoTransport()));
        var factory = new VoiceEmbedderFactory(() => layout.DiarizationScanRoots, () => new VoiceLibrarySettings());
        using var voices = new VoiceModelService(downloads, factory, () => layout, isPhone: phone);
        using var diarizer = new DiarizationModelService(downloads, () => layout, isPhone: phone);

        var items = SpeakerModelAutoDownloader.Items(diarizer, voices, phone);

        Assert.Equal(count, items.Count);
        Assert.Equal(DiarizationModelService.DeclinedKey, items[0].Id);
        Assert.Contains(items, i => i.Id == VoiceModelCatalog.CamPlus.Id);
        Assert.Equal(!phone, items.Any(i => i.Id == VoiceModelCatalog.Hybrid.Id));
        Assert.All(items, i => Assert.False(i.IsAvailable()));
        Assert.Equal([DiarizationModelService.DeclinedKey, fetched], items.Where(i => i.IsMissing).Select(i => i.Id));
    }

    [Fact]
    public async Task EndToEnd_AFreshStartDownloadsTheModelInUse_AChoiceBringsTheOtherOne_AndADeletedOneStaysDeleted()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "models");
        var layout = new ModelStorageLayout(root);
        var transport = new VoiceModelServiceTests.FakeRepoTransport();
        var cam = Encoding.UTF8.GetBytes("cam");
        var hyb = Encoding.UTF8.GetBytes("hybrid!");
        transport.AddRepo(VoiceModelRepos.CamPlus, ("model.onnx", cam), ("NOTICE.md", "n"u8.ToArray()), ("LICENSE", "l"u8.ToArray()));
        transport.AddRepo(VoiceModelRepos.Hybrid, ("model.onnx", hyb), ("NOTICE.md", "n"u8.ToArray()), ("speaker_model.json", "{}"u8.ToArray()),
            ("licenses/LICENSE-3D-Speaker-Apache-2.0.txt", "a"u8.ToArray()), ("licenses/LICENSE-NeMo-Apache-2.0.txt", "b"u8.ToArray()));
        var diarizerFiles = new (string, byte[])[]
        {
            ("int8/diar_step.int8.onnx", new byte[10]), ("int8/diar_frontend.onnx", new byte[5]), ("int8/diar_config.json", "{}"u8.ToArray()),
        };
        transport.AddRepo(DiarizationModelCatalog.RepoId, diarizerFiles);
        using var downloads = new ModelDownloadManager(new HuggingFaceClient(transport), progressInterval: TimeSpan.FromMilliseconds(10));
        var choices = new VoiceModelServiceTests.RecordingChoices();
        string? chosen = null;
        var factory = new VoiceEmbedderFactory(() => layout.DiarizationScanRoots, () => new VoiceLibrarySettings { ModelId = chosen });
        var catalog = new[]
        {
            VoiceModelCatalog.CamPlus with { SizeBytes = cam.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(cam)), RequiredFiles = ["NOTICE.md", "LICENSE"] },
            VoiceModelCatalog.Hybrid with
            {
                SizeBytes = hyb.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(hyb)),
                RequiredFiles = ["NOTICE.md", "speaker_model.json", "licenses/LICENSE-3D-Speaker-Apache-2.0.txt", "licenses/LICENSE-NeMo-Apache-2.0.txt"],
            },
        };
        using var voices = new VoiceModelService(downloads, factory, () => layout, () => chosen, catalog: catalog, choices: choices);
        using var diarizer = new DiarizationModelService(downloads, () => layout, choices: choices);
        using var auto = SpeakerModelAutoDownloader.ForServices(diarizer, voices, choices, isPhone: false,
            startDelay: TimeSpan.FromMilliseconds(5), retryDelays: [TimeSpan.FromMilliseconds(20)]);
        Assert.False(Directory.Exists(root)); // nothing before the first round

        // The diarizer files here are stand-ins, so its validation fails; the voice models are what this checks.
        auto.Start();
        await WaitUntil(() => voices.StateOf(catalog[0]) == VoiceModelState.Active);
        await Task.Delay(100); // several rounds
        Assert.Equal(VoiceModelState.NotInstalled, voices.StateOf(catalog[1])); // nobody chose it

        chosen = catalog[1].Id;
        await WaitUntil(() => voices.StateOf(catalog[1]) == VoiceModelState.Active);

        Assert.True(File.Exists(Path.Combine(root, "diarization", "campplus-zh-en-advanced-onnx", "model.onnx")));
        Assert.True(File.Exists(Path.Combine(root, "diarization", "campp-titanet-s-hybrid-onnx", "licenses", "LICENSE-NeMo-Apache-2.0.txt")));
        Assert.Contains(downloads.Jobs, j => j.Key == "diarization-int8"); // the diarizer was asked for too
        Assert.Null(voices.LastError);

        voices.Delete(catalog[1]);
        await Task.Delay(150); // several rounds
        Assert.Equal(VoiceModelState.NotInstalled, voices.StateOf(catalog[1]));
        Assert.DoesNotContain(downloads.Jobs, j => j.Key == "voice-campp-titanet-s-hybrid" && j.IsActive);
    }

    private static async Task WaitUntil(Func<bool> condition, int milliseconds = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }
}
