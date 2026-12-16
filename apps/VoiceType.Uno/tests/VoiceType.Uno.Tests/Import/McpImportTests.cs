using System.Text.Json;
using VoiceType.Uno.History;
using VoiceType.Uno.Mcp;
using VoiceType.Uno.Tests.Fakes;
using VoiceType.Uno.Tests.History;
using Xunit;

namespace VoiceType.Uno.Tests.Import;

public class McpImportToolsTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingStore _store;
    private readonly JobQueue _queue;
    private readonly HashSet<string> _broken = [];
    private ImportContext _context = new(new HistorySettings(), "parakeet-int4", null, "auto", false, false, false);
    private readonly McpImportTools _tools;

    public McpImportToolsTests()
    {
        _store = new RecordingStore(Path.Combine(_directory.Path, "sessions"), _clock);
        _queue = new JobQueue(Path.Combine(_directory.Path, "jobs", "queue.json"), _clock);
        var service = new AudioImportService(_store, _queue, new ReprocessChain(_queue, _store), new Reader(_broken), () => _context, null, _clock);
        _tools = new McpImportTools(new AudioImportCoordinator(service), _queue, _store, _clock);
    }

    public void Dispose() => _directory.Dispose();

    private sealed class Reader(HashSet<string> broken) : IAudioFileReader
    {
        public float[] ReadMono(string path, int sampleRate) =>
            broken.Contains(Path.GetFileName(path)) ? throw new InvalidDataException("cannot decode") : new float[sampleRate * 4];
    }

    private string File(string name)
    {
        var path = Path.Combine(_directory.Path, "in", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllBytes(path, new byte[32]);
        return path;
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("default", null)]
    [InlineData("Sequential", AudioImportMode.Sequential)]
    [InlineData("one_by_one", AudioImportMode.Sequential)]
    [InlineData("BATCH", AudioImportMode.Batch)]
    public void ParseMode_ShouldAcceptTheDocumentedNames(string? text, AudioImportMode? expected) =>
        Assert.Equal(expected, McpImportTools.ParseMode(text));

    [Fact]
    public void ParseMode_ShouldRejectAnythingElseNamingTheChoices()
    {
        var ex = Assert.Throws<McpToolException>(() => McpImportTools.ParseMode("parallel"));

        Assert.Contains("sequential", ex.Message);
        Assert.Contains("batch", ex.Message);
    }

    [Fact]
    public async Task Import_ShouldReturnRecordingIdsAndJobIdsAndQueueTheRecognition()
    {
        var a = File("a.wav");
        var b = File("b.mp3");

        var json = Parse(await _tools.ImportAsync([a, b], "sequential", "ru"));

        Assert.Equal("sequential", json.GetProperty("mode").GetString());
        var imported = json.GetProperty("imported");
        Assert.Equal(2, imported.GetArrayLength());
        var first = imported[0];
        Assert.Equal(a, first.GetProperty("path").GetString());
        Assert.Equal("a", first.GetProperty("title").GetString());
        var recordingId = first.GetProperty("recordingId").GetString()!;
        Assert.NotNull(_store.Get(recordingId));
        Assert.Equal(_queue.Jobs[0].Id, first.GetProperty("jobIds")[0].GetString());
        Assert.Equal("ru", _queue.Jobs[0].Parameters.Language);
        Assert.Contains("import_status", json.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Import_ShouldUseBatchWhenAskedAndReturnTheBatchId()
    {
        var json = Parse(await _tools.ImportAsync([File("a.wav"), File("b.wav")], "batch", null));

        Assert.Equal("batch", json.GetProperty("mode").GetString());
        var batch = json.GetProperty("batchId").GetString();
        Assert.NotNull(batch);
        Assert.All(_queue.Jobs, j => Assert.Equal(batch, j.BatchId));
    }

    [Fact]
    public async Task Import_ShouldRefuseNetworkAndDevicePathsButImportTheRest()
    {
        var good = File("a.wav");

        var json = Parse(await _tools.ImportAsync([@"\\evil\share\x.wav", @"\\.\pipe\x", good, Path.Combine(_directory.Path, "missing.wav"), "relative.wav"], null, null));

        Assert.Equal(1, json.GetProperty("imported").GetArrayLength());
        var failed = json.GetProperty("failed");
        Assert.Equal(4, failed.GetArrayLength());
        Assert.Contains("Network and device paths", failed[0].GetProperty("error").GetString());
        Assert.Contains("File not found", failed[2].GetProperty("error").GetString());
        Assert.Contains("absolute", failed[3].GetProperty("error").GetString());
    }

    [Fact]
    public async Task Import_ShouldFailTheCallWhenNoPathIsAcceptable()
    {
        var ex = await Assert.ThrowsAsync<McpToolException>(() => _tools.ImportAsync([@"\\evil\share\x.wav"], null, null));

        Assert.Contains("Nothing to import", ex.Message);
        Assert.Empty(_queue.Jobs);
    }

    [Fact]
    public async Task Import_ShouldReportAFileThatCannotBeDecodedAsFailedNotAsACrash()
    {
        _broken.Add("bad.mp3");

        var json = Parse(await _tools.ImportAsync([File("bad.mp3"), File("good.wav")], null, null));

        Assert.Equal(1, json.GetProperty("imported").GetArrayLength());
        Assert.Contains("cannot decode", json.GetProperty("failed")[0].GetProperty("error").GetString());
    }

    [Fact]
    public async Task Import_ShouldValidateTheArguments()
    {
        await Assert.ThrowsAsync<McpToolException>(() => _tools.ImportAsync(null, null, null));
        await Assert.ThrowsAsync<McpToolException>(() => _tools.ImportAsync([], null, null));
        await Assert.ThrowsAsync<McpToolException>(
            () => _tools.ImportAsync(Enumerable.Repeat("x", McpImportTools.MaxFilesPerCall + 1).ToList(), null, null));
        await Assert.ThrowsAsync<McpToolException>(() => _tools.ImportAsync([File("a.wav")], "parallel", null));
    }

    [Fact]
    public async Task Import_ShouldExplainAMissingSpeechModel()
    {
        _context = _context with { ModelFolder = null };

        var ex = await Assert.ThrowsAsync<McpToolException>(() => _tools.ImportAsync([File("a.wav")], null, null));

        Assert.Contains("No speech model", ex.Message);
    }

    [Fact]
    public async Task Import_ShouldIgnoreTheSamePathGivenTwice()
    {
        var a = File("a.wav");

        var json = Parse(await _tools.ImportAsync([a, a], null, null));

        Assert.Equal(1, json.GetProperty("imported").GetArrayLength());
    }

    [Fact]
    public async Task Status_ShouldFollowAJobFromWaitingToRunningToDone()
    {
        var json = Parse(await _tools.ImportAsync([File("a.wav")], null, null));
        var id = json.GetProperty("imported")[0].GetProperty("recordingId").GetString()!;

        var waiting = Parse(_tools.Status(null)).GetProperty("recordings")[0];
        Assert.Equal(id, waiting.GetProperty("recordingId").GetString());
        Assert.Equal("waiting", waiting.GetProperty("state").GetString());
        Assert.Equal("a.wav", waiting.GetProperty("fileName").GetString());

        var job = _queue.TakeNext(new SchedulerContext(_clock.GetLocalNow()))!;
        _queue.ReportProgress(job.Id, 0.42);
        var running = Parse(_tools.Status([id])).GetProperty("recordings")[0];
        Assert.Equal("recognizing", running.GetProperty("state").GetString());
        Assert.Equal(42, running.GetProperty("percent").GetDouble());

        _store.AddVersion(id, HistoryFixtures.LiveSpec(), new TranscriptDocument
        {
            Segments = [new TranscriptSegment { Index = 0, Start = 0, End = 1, Text = "hello world" }],
        });
        _queue.Complete(job.Id, "v1");
        var done = Parse(_tools.Status([id])).GetProperty("recordings")[0];
        Assert.Equal("done", done.GetProperty("state").GetString());
        Assert.Equal(100, done.GetProperty("percent").GetDouble());
        Assert.Equal(2, done.GetProperty("words").GetInt32());
    }

    [Fact]
    public async Task Status_ShouldShowAFailureWithItsReasonAndACancelledJob()
    {
        var json = Parse(await _tools.ImportAsync([File("a.wav"), File("b.wav")], "sequential", null));
        var ids = json.GetProperty("imported").EnumerateArray().Select(i => i.GetProperty("recordingId").GetString()!).ToList();
        var first = _queue.TakeNext(new SchedulerContext(_clock.GetLocalNow()))!;
        _queue.Fail(first.Id, "The speech model could not be loaded");
        _queue.Cancel(_queue.Jobs.First(j => j.RecordingId == ids[1]).Id);

        var entries = Parse(_tools.Status(ids)).GetProperty("recordings");

        var byId = entries.EnumerateArray().ToDictionary(e => e.GetProperty("recordingId").GetString()!);
        Assert.Equal("failed", byId[ids[0]].GetProperty("state").GetString());
        Assert.Equal("The speech model could not be loaded", byId[ids[0]].GetProperty("error").GetString());
        Assert.Equal("cancelled", byId[ids[1]].GetProperty("state").GetString());
    }

    [Fact]
    public async Task Status_ShouldHideOldFinishedImportsButKeepRecentAndUnfinishedOnes()
    {
        var json = Parse(await _tools.ImportAsync([File("a.wav")], null, null));
        var id = json.GetProperty("imported")[0].GetProperty("recordingId").GetString()!;
        var job = _queue.TakeNext(new SchedulerContext(_clock.GetLocalNow()))!;
        _store.AddVersion(id, HistoryFixtures.LiveSpec(), new TranscriptDocument { Segments = [new TranscriptSegment { Text = "x" }] });
        _queue.Complete(job.Id, "v1");

        Assert.Equal(1, Parse(_tools.Status(null)).GetProperty("recordings").GetArrayLength());

        _clock.Advance(McpImportTools.RecentWindow + TimeSpan.FromMinutes(1));
        Assert.Equal(0, Parse(_tools.Status(null)).GetProperty("recordings").GetArrayLength());
        Assert.Equal(1, Parse(_tools.Status([id])).GetProperty("recordings").GetArrayLength());
    }

    [Fact]
    public void Status_ShouldRefuseALiveRecordingAndAnUnknownId()
    {
        var live = _store.CreateRecording(_clock.GetLocalNow());
        _store.FinishRecording(live.Id, _clock.GetLocalNow());

        Assert.Contains("live recording", Assert.Throws<McpToolException>(() => _tools.Status([live.Id])).Message);
        Assert.Contains("was not found", Assert.Throws<McpToolException>(() => _tools.Status(["nope00"])).Message);
    }

    [Fact]
    public async Task ListRecordings_ShouldNameTheFileAnImportCameFrom()
    {
        await _tools.ImportAsync([File("memo.m4a")], null, null);
        var history = new McpHistoryTools(_store, null, new NoRemover());

        var list = Parse(history.ListRecordings());

        var recording = list.GetProperty("recordings")[0];
        Assert.Equal("memo.m4a", recording.GetProperty("importedFrom").GetString());
        Assert.Equal(0, recording.GetProperty("versions").GetArrayLength());
        var id = recording.GetProperty("id").GetString()!;
        Assert.Contains("waiting for recognition", Assert.Throws<McpToolException>(() => history.GetTranscript(id)).Message);
    }

    private sealed class NoRemover : IMcpRecordingRemover
    {
        public Task<McpRemoval> RemoveAsync(string recordingId, CancellationToken cancellationToken) => Task.FromResult(new McpRemoval(0));
    }
}
