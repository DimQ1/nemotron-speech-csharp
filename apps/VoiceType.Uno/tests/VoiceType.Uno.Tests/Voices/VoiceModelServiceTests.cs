using System.Security.Cryptography;
using System.Text;
using SpeechLib.Diarization;
using SpeechLib.ModelDownload;
using VoiceType.Uno.History;
using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

public class VoiceModelCatalogTests
{
    [Fact]
    public void Catalog_ShouldOfferReDimNet2AsTheDefault()
    {
        Assert.Equal(["redimnet2-plus", "redimnet2-b3", "campplus-zh-en-advanced", "campp-titanet-s-hybrid"], VoiceModelCatalog.All.Select(m => m.Id));
        Assert.Same(VoiceModelCatalog.ReDimNet2Plus, VoiceModelCatalog.Default);
        Assert.Equal(["redimnet2-plus"], VoiceModelCatalog.All.Where(m => m.IsRecommended).Select(m => m.Id));
        Assert.Equal(SpeakerModelProfiles.Default.Id, VoiceModelCatalog.Default.Id);
    }

    [Fact]
    public void Catalog_ShouldNameTheRepos_AndKeepTheThirdPartyProductNameOutOfTheHybridRepo()
    {
        Assert.Equal("DimQ1/redimnet2-plus-onnx", VoiceModelCatalog.ReDimNet2Plus.RepoId);
        Assert.Equal("DimQ1/redimnet2-b3-onnx", VoiceModelCatalog.ReDimNet2B3.RepoId);
        Assert.Equal("DimQ1/campplus-zh-en-advanced-onnx", VoiceModelCatalog.CamPlus.RepoId);
        Assert.Equal("DimQ1/speaker-embedding-hybrid-onnx", VoiceModelCatalog.Hybrid.RepoId);
        Assert.DoesNotContain("titanet", VoiceModelRepos.Hybrid, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Catalog_ShouldUseTheFolderNamesTheLocatorFinds()
    {
        Assert.Equal("redimnet2-plus-onnx", VoiceModelCatalog.ReDimNet2Plus.Folder);
        Assert.Equal("redimnet2-b3-onnx", VoiceModelCatalog.ReDimNet2B3.Folder);
        Assert.Equal(SpeakerEmbeddingModelLocator.CamPlusFolderName, VoiceModelCatalog.CamPlus.Folder);
        Assert.Equal(SpeakerEmbeddingModelLocator.HybridFolderName, VoiceModelCatalog.Hybrid.Folder);
        Assert.Equal("campp-titanet-s-hybrid-onnx", VoiceModelCatalog.Hybrid.Folder);
    }

    [Fact]
    public void Catalog_ShouldCarryTheCheckedSizesAndHashes()
    {
        Assert.Equal(23_863_814, VoiceModelCatalog.ReDimNet2Plus.SizeBytes);
        Assert.Equal("5ec3ec809720e6203654f54aaf853078a4f01089031d2e03496812de00458092", VoiceModelCatalog.ReDimNet2Plus.Sha256);
        Assert.Equal(10_454_812, VoiceModelCatalog.ReDimNet2B3.SizeBytes);
        Assert.Equal("1b07e27163b29d35ac5b50e99d9b79d2b2700933cdbd0182b3dd1c22e6e13a07", VoiceModelCatalog.ReDimNet2B3.Sha256);
        Assert.Equal(28_281_165, VoiceModelCatalog.CamPlus.SizeBytes);
        Assert.Equal("53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b", VoiceModelCatalog.CamPlus.Sha256);
        Assert.Equal(57_585_403, VoiceModelCatalog.Hybrid.SizeBytes);
        Assert.Equal("00918e3505c3e2c5b08db55d516aaf2ac296caf5f51ad5466e1a42a281228146", VoiceModelCatalog.Hybrid.Sha256);
        Assert.All(VoiceModelCatalog.All, m => Assert.Matches("^[0-9a-f]{64}$", m.Sha256));
    }

    [Fact]
    public void Catalog_ShouldRequireTheLicenceFilesNextToTheModel()
    {
        Assert.Equal(["NOTICE.md", "LICENSE", "speaker_model.json", "licenses/LICENSE-LAB260-Apache-2.0.txt", "licenses/LICENSE-Palabra.ai-MIT.txt"],
            VoiceModelCatalog.ReDimNet2Plus.RequiredFiles);
        Assert.Equal(["NOTICE.md", "LICENSE", "speaker_model.json"], VoiceModelCatalog.ReDimNet2B3.RequiredFiles);
        Assert.Contains("NOTICE.md", VoiceModelCatalog.CamPlus.RequiredFiles);
        Assert.Contains("LICENSE", VoiceModelCatalog.CamPlus.RequiredFiles);
        Assert.Contains("NOTICE.md", VoiceModelCatalog.Hybrid.RequiredFiles);
        Assert.Contains("speaker_model.json", VoiceModelCatalog.Hybrid.RequiredFiles);
        Assert.Contains("licenses/LICENSE-3D-Speaker-Apache-2.0.txt", VoiceModelCatalog.Hybrid.RequiredFiles);
        Assert.Contains("licenses/LICENSE-NeMo-Apache-2.0.txt", VoiceModelCatalog.Hybrid.RequiredFiles);
        Assert.DoesNotContain(VoiceModelCatalog.Hybrid.RequiredFiles, f => f.Contains("CC-BY", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("model.onnx", true)]
    [InlineData("NOTICE.md", true)]
    [InlineData("LICENSE", true)]
    [InlineData("README.md", true)]
    [InlineData("speaker_model.json", true)]
    [InlineData("licenses/LICENSE-NeMo-Apache-2.0.txt", true)]
    [InlineData("reference/3s_en_1.wav", false)]
    [InlineData("reference/hybrid_expected.json", false)]
    [InlineData("other/model.onnx", false)]
    public void IncludesFile_ShouldTakeTheRootAndLicences_NeverTheReferenceData(string path, bool expected) =>
        Assert.Equal(expected, VoiceCatalogModel.IncludesFile(new RemoteFile(path, path, 1)));

    [Fact]
    public void Catalog_ShouldFindByIdSpaceAndDeclaredId_AndKnowNoCatalogEntryForTitaNet()
    {
        Assert.Same(VoiceModelCatalog.Hybrid, VoiceModelCatalog.Find("campp-titanet-s-hybrid"));
        Assert.Same(VoiceModelCatalog.Hybrid, VoiceModelCatalog.Find("campp-titanet-s-hybrid@1"));
        Assert.Same(VoiceModelCatalog.Hybrid, VoiceModelCatalog.Find("campplus-zh-en-adv+titanet-small-hybrid-v1"));
        Assert.Same(VoiceModelCatalog.CamPlus, VoiceModelCatalog.Find("CAMPPLUS-ZH-EN-ADVANCED"));
        Assert.Null(VoiceModelCatalog.Find("titanet-large"));
        Assert.Null(VoiceModelCatalog.Find(null));
    }

    [Fact]
    public void DownloadKeys_ShouldBeUnique() =>
        Assert.Equal(["voice-redimnet2-plus", "voice-redimnet2-b3", "voice-campplus-zh-en-advanced", "voice-campp-titanet-s-hybrid"], VoiceModelCatalog.All.Select(VoiceModelCatalog.DownloadKey));

    [Fact]
    public void Offer_APhoneGetsTheLightModels_AndB3IsTheRecommendedOneThere()
    {
        Assert.Equal(["redimnet2-b3", "campplus-zh-en-advanced"], VoiceModelCatalog.ForDevice(isPhone: true).Select(m => m.Id));
        Assert.Equal([true, false], VoiceModelCatalog.ForDevice(isPhone: true).Select(m => m.IsRecommended));
        Assert.Equal(VoiceModelCatalog.All, VoiceModelCatalog.ForDevice(isPhone: false));
    }
}

public sealed class VoiceModelServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeRepoTransport _transport = new();
    private readonly ModelDownloadManager _downloads;
    private readonly ModelStorageLayout _layout;
    private readonly VoiceEmbedderFactory _factory;
    private readonly RecordingChoices _choices = new();
    private string? _selected;

    // Small stand-ins for the two catalog models: real folder names and profiles, tiny files with their real SHA-256.
    private static readonly byte[] CamBytes = Encoding.UTF8.GetBytes("cam++ weights stand-in");
    private static readonly byte[] HybridBytes = Encoding.UTF8.GetBytes("hybrid weights stand-in, a bit longer");

    private static VoiceCatalogModel TestCam => VoiceModelCatalog.CamPlus with
    {
        SizeBytes = CamBytes.Length, Sha256 = Sha(CamBytes), RequiredFiles = ["NOTICE.md", "LICENSE"],
    };

    private static VoiceCatalogModel TestHybrid => VoiceModelCatalog.Hybrid with
    {
        SizeBytes = HybridBytes.Length, Sha256 = Sha(HybridBytes),
        RequiredFiles = ["NOTICE.md", "speaker_model.json", "licenses/LICENSE-3D-Speaker-Apache-2.0.txt", "licenses/LICENSE-NeMo-Apache-2.0.txt"],
    };

    public VoiceModelServiceTests()
    {
        _layout = new ModelStorageLayout(Path.Combine(_temp.Path, "models"));
        _downloads = new ModelDownloadManager(new HuggingFaceClient(_transport), progressInterval: TimeSpan.FromMilliseconds(10));
        _factory = new VoiceEmbedderFactory(() => _layout.DiarizationScanRoots, () => new VoiceLibrarySettings { ModelId = _selected });
        _transport.AddRepo(VoiceModelRepos.CamPlus,
            ("model.onnx", CamBytes), ("NOTICE.md", "notice"u8.ToArray()), ("LICENSE", "apache"u8.ToArray()), ("README.md", "card"u8.ToArray()),
            ("reference/clip.wav", new byte[100]));
        _transport.AddRepo(VoiceModelRepos.Hybrid,
            ("model.onnx", HybridBytes), ("NOTICE.md", "notice"u8.ToArray()), ("speaker_model.json", "{\"id\":\"x\",\"dim\":384,\"features\":\"waveform\"}"u8.ToArray()),
            ("licenses/LICENSE-3D-Speaker-Apache-2.0.txt", "a"u8.ToArray()), ("licenses/LICENSE-NeMo-Apache-2.0.txt", "b"u8.ToArray()),
            ("reference/hybrid_expected.json", new byte[100]));
    }

    public void Dispose()
    {
        _downloads.Dispose();
        _temp.Dispose();
    }

    private VoiceModelService NewService(bool isPhone = false, VoiceCatalogModel[]? catalog = null) =>
        new(_downloads, _factory, () => _layout, () => _selected, id => { _selected = id; return Task.CompletedTask; },
            catalog ?? [TestCam, TestHybrid], _choices, isPhone);

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public void State_ShouldStartAsNotInstalled()
    {
        using var service = NewService();

        Assert.Equal(VoiceModelState.NotInstalled, service.StateOf(TestCam));
        Assert.Null(service.Active);
        Assert.False(service.IsAnyModelInstalled);
        Assert.False(service.IsDownloading);
        Assert.Null(service.LastError);
        Assert.Equal(VoiceModelCatalog.CamPlus.Id, service.Selected.Id);
    }

    [Fact]
    public async Task Download_ShouldInstallTheCheckedFolderAtomically_WithTheLicenceFiles_AndWithoutTheReferenceData()
    {
        using var service = NewService();
        _transport.Hold = new TaskCompletionSource();

        service.StartDownload(TestHybrid);
        await WaitUntil(() => service.DownloadPercent(TestHybrid) is > 0);
        Assert.Equal(VoiceModelState.Downloading, service.StateOf(TestHybrid));
        Assert.True(service.IsDownloading);
        Assert.Contains("%", service.DownloadProgressText(TestHybrid));
        var staging = _layout.DiarizationModelPath(TestHybrid.Folder + VoiceModelService.PartialSuffix);
        Assert.True(Directory.Exists(staging)); // downloaded next to the final folder
        Assert.False(Directory.Exists(_layout.DiarizationModelPath(TestHybrid.Folder))); // the locator sees nothing yet

        _transport.Hold.SetResult();
        await WaitUntil(() => service.StateOf(TestHybrid) is VoiceModelState.Active);

        var folder = _layout.DiarizationModelPath(TestHybrid.Folder);
        Assert.False(Directory.Exists(staging));
        Assert.Equal(HybridBytes, File.ReadAllBytes(Path.Combine(folder, "model.onnx")));
        Assert.True(File.Exists(Path.Combine(folder, "NOTICE.md")));
        Assert.True(File.Exists(Path.Combine(folder, "speaker_model.json")));
        Assert.True(File.Exists(Path.Combine(folder, "licenses", "LICENSE-NeMo-Apache-2.0.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "licenses", "LICENSE-3D-Speaker-Apache-2.0.txt")));
        Assert.False(Directory.Exists(Path.Combine(folder, "reference")));
        Assert.True(service.IsAnyModelInstalled);
        Assert.Equal(TestHybrid.Id, service.Active!.Id);
        Assert.False(service.IsDownloading);
        Assert.True(SpeakerEmbeddingModelLocator.TryValidate(folder, out var descriptor, out _));
        Assert.Equal(SpeakerModelProfiles.Hybrid.Id, descriptor.Profile.Id);
    }

    [Fact]
    public async Task Download_ShouldInstallCamPlusWithItsLicenceFile()
    {
        using var service = NewService();

        service.StartDownload(TestCam);
        await WaitUntil(() => service.StateOf(TestCam) == VoiceModelState.Active);

        var folder = _layout.DiarizationModelPath(TestCam.Folder);
        Assert.True(File.Exists(Path.Combine(folder, "LICENSE")));
        Assert.True(File.Exists(Path.Combine(folder, "NOTICE.md")));
        Assert.False(Directory.Exists(Path.Combine(folder, "reference")));
        Assert.NotNull(VoiceType.Uno.Notices.ThirdPartyNotices.InstalledNoticeText(TestCam, _layout));
    }

    [Fact]
    public async Task Download_ShouldFail_WhenTheChecksumIsWrong_AndLeaveNoInstalledFolder()
    {
        using var service = NewService();
        var wrong = TestCam with { Sha256 = new string('0', 64) };

        service.StartDownload(wrong);
        await WaitUntil(() => service.LastError is not null);

        Assert.Contains("damaged", service.LastError);
        Assert.Equal(VoiceModelState.NotInstalled, service.StateOf(wrong));
        Assert.False(Directory.Exists(_layout.DiarizationModelPath(wrong.Folder)));
        // The bad file is gone from the staging folder, so the next attempt fetches it again.
        Assert.False(File.Exists(Path.Combine(_layout.DiarizationModelPath(wrong.Folder + VoiceModelService.PartialSuffix), "model.onnx")));
    }

    [Fact]
    public async Task Download_ShouldFail_WhenTheSizeIsWrong()
    {
        using var service = NewService();
        var wrong = TestCam with { SizeBytes = CamBytes.Length + 1 };

        service.StartDownload(wrong);
        await WaitUntil(() => service.LastError is not null);

        Assert.Equal(VoiceModelState.NotInstalled, service.StateOf(wrong));
    }

    [Fact]
    public async Task Download_ShouldFail_WhenALicenceFileIsMissingInTheRepo()
    {
        using var service = NewService();
        _transport.AddRepo(VoiceModelRepos.CamPlus, ("model.onnx", CamBytes), ("NOTICE.md", "n"u8.ToArray())); // no LICENSE

        service.StartDownload(TestCam);
        await WaitUntil(() => service.LastError is not null);

        Assert.Contains("LICENSE", service.LastError);
        Assert.Equal(VoiceModelState.NotInstalled, service.StateOf(TestCam));
        Assert.False(Directory.Exists(_layout.DiarizationModelPath(TestCam.Folder)));
    }

    [Fact]
    public async Task Download_ShouldReplaceABrokenFolderAtTheFinalPath()
    {
        using var service = NewService();
        var folder = _layout.DiarizationModelPath(TestCam.Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "junk.txt"), "x"); // not a model: no model.onnx

        service.StartDownload(TestCam);
        await WaitUntil(() => service.StateOf(TestCam) == VoiceModelState.Active);

        Assert.False(File.Exists(Path.Combine(folder, "junk.txt")));
    }

    [Fact]
    public async Task Download_ShouldNotStartTwice_OrWhenInstalled()
    {
        using var service = NewService();
        _transport.Hold = new TaskCompletionSource();

        service.StartDownload(TestCam);
        service.StartDownload(TestCam);
        await WaitUntil(() => service.DownloadPercent(TestCam) is > 0);
        Assert.Single(_downloads.Jobs);

        _transport.Hold.SetResult();
        await WaitUntil(() => service.StateOf(TestCam) == VoiceModelState.Active);
        service.StartDownload(TestCam);
        Assert.Single(_downloads.Jobs);
    }

    [Fact]
    public async Task Cancel_ShouldReturnToNotInstalled_AndKeepTheModelFolderUntouched()
    {
        using var service = NewService();
        _transport.Hold = new TaskCompletionSource();

        service.StartDownload(TestCam);
        await WaitUntil(() => service.DownloadPercent(TestCam) is > 0);
        service.CancelDownload(TestCam);

        await WaitUntil(() => service.StateOf(TestCam) == VoiceModelState.NotInstalled);
        Assert.False(Directory.Exists(_layout.DiarizationModelPath(TestCam.Folder)));
    }

    [Fact]
    public async Task ForeignFolder_ShouldCountAsInstalled_WithoutADownload()
    {
        using var service = NewService();
        var folder = _layout.DiarizationModelPath(TestCam.Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "model.onnx"), [1, 2, 3]); // copied by hand, as before the catalog existed

        Assert.Equal(VoiceModelState.Active, service.StateOf(TestCam));
        service.StartDownload(TestCam);
        await Task.Delay(50);
        Assert.Empty(_downloads.Jobs);
    }

    [Fact]
    public async Task Select_ShouldSaveTheChoice_AndRefuseAModelThatIsNotInstalled()
    {
        using var service = NewService();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectAsync(TestHybrid));

        service.StartDownload(TestHybrid);
        await WaitUntil(() => service.StateOf(TestHybrid) != VoiceModelState.NotInstalled && !service.IsDownloading);
        await service.SelectAsync(TestHybrid);

        Assert.Equal(TestHybrid.Id, _selected);
        Assert.Equal(TestHybrid.Id, service.Selected.Id);
    }

    [Fact]
    public async Task Delete_ShouldRemoveTheFolders_AndRememberTheUserDoesNotWantTheModel()
    {
        using var service = NewService();
        service.StartDownload(TestCam);
        await WaitUntil(() => service.StateOf(TestCam) == VoiceModelState.Active);
        Directory.CreateDirectory(_layout.DiarizationModelPath(TestCam.Folder + VoiceModelService.PartialSuffix));

        service.Delete(TestCam);

        Assert.False(Directory.Exists(_layout.DiarizationModelPath(TestCam.Folder)));
        Assert.False(Directory.Exists(_layout.DiarizationModelPath(TestCam.Folder + VoiceModelService.PartialSuffix)));
        Assert.Equal(VoiceModelState.NotInstalled, service.StateOf(TestCam));
        Assert.True(_choices.IsDeclined(TestCam.Id));
        Assert.False(_choices.IsDeclined(TestHybrid.Id));
    }

    [Fact]
    public async Task StartDownloadByHand_ShouldLiftTheDeclinedChoice_ButAnAutomaticOneNeverTouchesIt()
    {
        using var service = NewService();
        _choices.SetDeclined(TestCam.Id, true);

        service.StartAutomaticDownload(TestCam);
        Assert.True(_choices.IsDeclined(TestCam.Id));
        await WaitUntil(() => service.StateOf(TestCam) == VoiceModelState.Active);
        service.Delete(TestCam);

        service.StartDownload(TestCam);

        Assert.False(_choices.IsDeclined(TestCam.Id));
        await WaitUntil(() => service.StateOf(TestCam) == VoiceModelState.Active);
    }

    [Fact]
    public async Task AutomaticDownload_ShouldFailQuietly_ButADownloadByHandReportsTheError()
    {
        using var service = NewService();
        var broken = TestCam with { Sha256 = new string('0', 64) };

        service.StartAutomaticDownload(broken);
        await WaitUntil(() => !service.IsDownloading && _downloads.Jobs.Any(j => j.State == DownloadJobState.Failed));
        Assert.Null(service.LastError);

        service.StartDownload(broken);
        await WaitUntil(() => service.LastError is not null);
    }

    [Fact]
    public void Phone_ShouldNotOfferTheHybrid()
    {
        using var service = NewService(isPhone: true);

        Assert.Equal([TestCam.Id], service.Models.Select(m => m.Id));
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

    internal sealed class RecordingChoices : ISpeakerModelChoices
    {
        private readonly HashSet<string> _declined = new(StringComparer.OrdinalIgnoreCase);

        public bool IsDeclined(string id)
        {
            lock (_declined)
                return _declined.Contains(id);
        }

        public void SetDeclined(string id, bool declined)
        {
            lock (_declined)
            {
                if (declined)
                    _declined.Add(id);
                else
                    _declined.Remove(id);
            }
        }
    }

    /// <summary>A hub with fixed repos of real bytes; the listing and the files come from memory.</summary>
    internal sealed class FakeRepoTransport : IHubTransport
    {
        private readonly Dictionary<string, List<(string Path, byte[] Bytes)>> _repos = new();
        private int _failures;

        public TaskCompletionSource? Hold { get; set; }

        public void AddRepo(string repo, params (string Path, byte[] Bytes)[] files) => _repos[repo] = [.. files];

        /// <summary>The next <paramref name="count"/> file requests fail (a network error).</summary>
        public void FailNext(int count) => Interlocked.Exchange(ref _failures, count);

        public Task<string> GetStringAsync(string url, CancellationToken cancellationToken)
        {
            if (Interlocked.Decrement(ref _failures) >= 0)
                throw new HttpRequestException("offline");
            Interlocked.Increment(ref _failures);
            var repo = url[(url.IndexOf("/api/models/", StringComparison.Ordinal) + "/api/models/".Length)..];
            repo = repo[..repo.IndexOf('?')];
            var siblings = string.Join(",", _repos[repo].Select(f => $"{{\"rfilename\":\"{f.Path}\",\"size\":{f.Bytes.Length}}}"));
            return Task.FromResult($"{{\"siblings\":[{siblings}]}}");
        }

        public async Task DownloadToFileAsync(string url, string tempPath, long expectedSize, Action<long> onBytes, CancellationToken cancellationToken)
        {
            const string marker = "/resolve/main/";
            var at = url.IndexOf(marker, StringComparison.Ordinal);
            var repo = url[(url.IndexOf("//", StringComparison.Ordinal) + 2)..at];
            repo = repo[(repo.IndexOf('/') + 1)..];
            var path = Uri.UnescapeDataString(url[(at + marker.Length)..]);
            var bytes = _repos[repo].First(f => f.Path == path).Bytes;
            await using var stream = File.Create(tempPath);
            var half = bytes.Length / 2;
            await stream.WriteAsync(bytes.AsMemory(0, half), cancellationToken);
            onBytes(half);
            if (Hold is { } hold)
                await hold.Task.WaitAsync(cancellationToken);
            await stream.WriteAsync(bytes.AsMemory(half), cancellationToken);
            onBytes(bytes.Length - half);
        }
    }
}
