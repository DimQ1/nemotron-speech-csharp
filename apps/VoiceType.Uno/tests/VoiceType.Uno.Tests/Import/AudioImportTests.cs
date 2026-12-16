using System.Text.Json;
using SpeechLib.AudioStorage;
using VoiceType.Uno.History;
using VoiceType.Uno.Services;
using VoiceType.Uno.Tests.Fakes;
using VoiceType.Uno.Tests.History;
using Xunit;

namespace VoiceType.Uno.Tests.Import;

public class ImportNamingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("Weekly sync.mp3", "Weekly sync")]
    [InlineData("a.b.c.m4a", "a.b.c")]
    [InlineData("  spaced  .wav", "spaced")]
    [InlineData("noextension", "noextension")]
    public void TitleOf_ShouldBeTheFileNameWithoutExtension(string name, string expected) =>
        Assert.Equal(expected, ImportNaming.TitleOf(name));

    [Theory]
    [InlineData("")]
    [InlineData(".mp3")]
    [InlineData("   ")]
    public void TitleOf_ShouldBeNullWhenNothingIsLeft(string name) => Assert.Null(ImportNaming.TitleOf(name));

    [Theory]
    [InlineData("a.MP3", "mp3")]
    [InlineData("a.tar.Flac", "flac")]
    public void FormatOf_ShouldBeTheLowerCaseExtension(string name, string expected) => Assert.Equal(expected, ImportNaming.FormatOf(name));

    [Fact]
    public void FormatOf_ShouldBeNullWithoutExtension() => Assert.Null(ImportNaming.FormatOf("recording"));

    [Fact]
    public void RecordingTimes_ShouldEndAtTheModifiedTimeAndStartOneDurationEarlier()
    {
        var modified = new DateTimeOffset(2026, 11, 3, 9, 30, 0, TimeSpan.Zero);

        var (started, ended) = ImportNaming.RecordingTimes(modified, 90, Now);

        Assert.Equal(modified, ended);
        Assert.Equal(modified.AddSeconds(-90), started);
    }

    [Fact]
    public void RecordingTimes_ShouldFallBackToNowForMissingAncientAndFutureTimes()
    {
        foreach (DateTimeOffset? bad in new DateTimeOffset?[] { null, new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero), Now.AddDays(30) })
        {
            var (started, ended) = ImportNaming.RecordingTimes(bad, 60, Now);
            Assert.Equal(Now, ended);
            Assert.Equal(Now.AddSeconds(-60), started);
        }
    }
}

public class ImportFollowUpsTests
{
    private static ImportContext Context(Action<HistorySettings>? change = null, bool speakerModel = false, bool gemma = false, bool phone = false)
    {
        var history = new HistorySettings();
        change?.Invoke(history);
        return new ImportContext(history, "parakeet", null, "auto", speakerModel, gemma, phone);
    }

    [Fact]
    public void Decide_ShouldDetectSpeakersOnADesktopWithTheModelForALongEnoughFile()
    {
        var follow = ImportFollowUps.Decide(Context(speakerModel: true), 120);

        Assert.True(follow.Diarize);
        Assert.False(follow.Analyze);
        Assert.False(follow.Summarize);
    }

    [Fact]
    public void Decide_ShouldSkipSpeakersForShortFilesWithoutTheModelAndOnPhones()
    {
        Assert.False(ImportFollowUps.Decide(Context(speakerModel: true), 5).Diarize);
        Assert.False(ImportFollowUps.Decide(Context(speakerModel: false), 120).Diarize);
        Assert.False(ImportFollowUps.Decide(Context(speakerModel: true, phone: true), 120).Diarize);
    }

    [Fact]
    public void Decide_ShouldHonourSpeakersOff()
    {
        var follow = ImportFollowUps.Decide(Context(h => h.Speakers.AutoAfterStop = SpeakerAutoMode.Off, speakerModel: true), 120);

        Assert.False(follow.Diarize);
    }

    [Fact]
    public void Decide_ShouldFollowTheAutoReprocessProfileWhenItIsOn()
    {
        var follow = ImportFollowUps.Decide(Context(h =>
        {
            h.Reprocess.AutoNew = true;
            h.Reprocess.Profile.Diarize = true;
            h.Reprocess.Profile.Analyze = true;
        }), 120);

        Assert.True(follow.Diarize);
        Assert.True(follow.Analyze);
    }

    [Fact]
    public void Decide_ShouldPrepareLongFilesForChatOnlyWithGemmaAndTheSwitch()
    {
        Assert.True(ImportFollowUps.Decide(Context(gemma: true), HistoryLlmJobs.PrepareChatMinSeconds + 1).Summarize);
        Assert.False(ImportFollowUps.Decide(Context(gemma: true), 60).Summarize);
        Assert.False(ImportFollowUps.Decide(Context(gemma: false), 3600).Summarize);
        Assert.False(ImportFollowUps.Decide(Context(h => h.AutoTitles = false, gemma: true), 3600).Summarize);
    }
}

public class AudioImportServiceTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingStore _store;
    private readonly JobQueue _queue;
    private readonly FakeReader _reader = new();
    private ImportContext _context;

    public AudioImportServiceTests()
    {
        _store = new RecordingStore(Path.Combine(_directory.Path, "sessions"), _clock);
        _queue = new JobQueue(Path.Combine(_directory.Path, "jobs", "queue.json"), _clock);
        _context = new ImportContext(new HistorySettings(), "parakeet-tdt-0.6b-v3-onnx-int4", "DimQ1/parakeet", "auto", false, false, false);
    }

    public void Dispose() => _directory.Dispose();

    private sealed class FakeReader : IAudioFileReader
    {
        public Dictionary<string, double> Seconds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Broken { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> NativeFailure { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Read { get; } = [];

        public float[] ReadMono(string path, int sampleRate)
        {
            Read.Add(Path.GetFileName(path));
            if (NativeFailure.Contains(Path.GetFileName(path)))
                throw new System.Runtime.InteropServices.COMException("The byte stream type is not supported.", unchecked((int)0xC00D36C4));
            if (Broken.Contains(Path.GetFileName(path)))
                throw new InvalidDataException("Unsupported audio file (expected Ogg Opus or WAV).");
            var seconds = Seconds.GetValueOrDefault(Path.GetFileName(path), 3);
            var samples = new float[(int)(seconds * sampleRate)];
            for (var i = 0; i < samples.Length; i++)
                samples[i] = 0.2f * MathF.Sin(i * 0.05f);
            return samples;
        }
    }

    private string File(string name, int bytes = 64, DateTime? modified = null)
    {
        var path = Path.Combine(_directory.Path, "in", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllBytes(path, new byte[bytes]);
        if (modified is { } m)
            System.IO.File.SetLastWriteTimeUtc(path, m);
        return path;
    }

    private AudioImportService Service(Func<Task>? ready = null) =>
        new(_store, _queue, new ReprocessChain(_queue, _store), _reader, () => _context, ready, _clock);

    private static IReadOnlyList<ImportCandidate> Candidates(params string[] paths) => paths.Select(p => new ImportCandidate(p)).ToList();

    [Fact]
    public async Task Import_ShouldSaveAStandardHistoryRecordingWithTheFilesAudioTitleAndTimes()
    {
        var modified = new DateTime(2026, 11, 3, 9, 30, 0, DateTimeKind.Utc);
        var path = File("Weekly sync.mp3", 2048, modified);
        _reader.Seconds["Weekly sync.mp3"] = 5;

        var result = await Service().ImportAsync(Candidates(path));

        var file = Assert.Single(result.Imported);
        Assert.Empty(result.Failed);
        var entry = _store.Get(file.RecordingId)!;
        var m = entry.Manifest;
        Assert.Equal(RecordingStates.Complete, m.State);
        Assert.False(System.IO.File.Exists(Path.Combine(entry.FolderPath, RecordingStore.LockFileName)));
        Assert.Equal("Weekly sync", m.Title);
        Assert.Equal("Weekly sync", m.EffectiveTitle);
        Assert.Equal(new DateTimeOffset(modified), m.EndedAt);
        Assert.Equal(new DateTimeOffset(modified).AddSeconds(-5), m.StartedAt);
        Assert.Empty(m.Versions);
        Assert.Null(m.CurrentVersion);
        Assert.Equal("audio.ogg", m.Audio!.File);
        Assert.Equal("opus", m.Audio.Codec);
        Assert.Equal(16000, m.Audio.SampleRate);
        Assert.Equal(AudioImportService.ImportAudioSource, m.Audio.Source);
        Assert.InRange(m.Audio.DurationSec, 4.9, 5.1);
        Assert.True(m.Audio.Bytes > 0);
        Assert.True(m.HasAudio);
        Assert.True(System.IO.File.Exists(Path.Combine(entry.FolderPath, "audio.ogg")));
        Assert.Equal("Weekly sync.mp3", m.Import!.FileName);
        Assert.Equal("mp3", m.Import.Format);
        Assert.Equal(2048, m.Import.SourceBytes);
        Assert.Equal(_clock.GetLocalNow(), m.Import.ImportedAt);
        // the stored audio is the app's own format and reads back
        Assert.InRange(RecordingAudioReader.ReadMono(Path.Combine(entry.FolderPath, "audio.ogg")).Length, 79_000, 81_000);
        // the original is neither kept nor referenced
        Assert.DoesNotContain(path, System.IO.File.ReadAllText(Path.Combine(entry.FolderPath, "manifest.json")));
    }

    [Fact]
    public async Task Import_ShouldWriteWavWhenTheAudioQualityIsHigh()
    {
        _context = _context with { History = new HistorySettings { AudioQuality = AudioQuality.High } };

        var result = await Service().ImportAsync(Candidates(File("a.wav")));

        var m = _store.Get(result.Imported[0].RecordingId)!.Manifest;
        Assert.Equal("audio.wav", m.Audio!.File);
        Assert.Equal("pcm16", m.Audio.Codec);
    }

    [Fact]
    public async Task Import_ShouldQueueARecognitionChainWithTheSelectedModelOriginImportAndMakeItCurrent()
    {
        var result = await Service().ImportAsync(Candidates(File("a.wav")), language: "ru");

        var jobs = _queue.Jobs;
        var job = Assert.Single(jobs);
        Assert.Equal(HistoryJobKind.Rerecognize, job.Kind);
        Assert.Equal(result.Imported[0].RecordingId, job.RecordingId);
        Assert.Equal([job.Id], result.Imported[0].JobIds);
        Assert.Equal("parakeet-tdt-0.6b-v3-onnx-int4", job.Parameters.ModelFolder);
        Assert.Equal("DimQ1/parakeet", job.Parameters.CatalogRepoId);
        Assert.Equal("ru", job.Parameters.Language);
        Assert.Equal(ReprocessOrigins.Import, job.Parameters.Origin);
        Assert.True(job.Parameters.MakeCurrent);
        Assert.Equal(JobConditionKind.Now, job.Condition.Kind);
        Assert.Equal(JobState.Queued, job.State);
        Assert.Equal("Import", JobDisplay.KindTitle(job));
    }

    [Fact]
    public async Task Import_ShouldUseTheAppLanguageWhenNoneIsGiven()
    {
        _context = _context with { Language = "de" };

        await Service().ImportAsync(Candidates(File("a.wav")));

        Assert.Equal("de", _queue.Jobs[0].Parameters.Language);
    }

    [Fact]
    public async Task Sequential_ShouldQueueEachFileAsItsOwnJobAsSoonAsItIsSaved()
    {
        var a = File("a.wav");
        var b = File("b.wav");
        var c = File("c.wav");
        var queuedWhenReading = new List<int>();
        var progress = new SyncProgress(p =>
        {
            if (p.Stage == ImportStage.Reading)
                queuedWhenReading.Add(_queue.Jobs.Count);
        });

        var result = await Service().ImportAsync(Candidates(a, b, c), AudioImportMode.Sequential, progress: progress);

        Assert.Equal(AudioImportMode.Sequential, result.Mode);
        Assert.Null(result.BatchId);
        Assert.Equal([0, 1, 2], queuedWhenReading);
        var jobs = _queue.Jobs;
        Assert.Equal(3, jobs.Count);
        Assert.All(jobs, j => Assert.Null(j.BatchId));
        Assert.Equal(result.Imported.Select(i => i.RecordingId), jobs.Select(j => j.RecordingId));
    }

    [Fact]
    public async Task Batch_ShouldQueueAllFilesTogetherAfterTheyAreSavedAsOneBatch()
    {
        var queuedWhenReading = new List<int>();
        var progress = new SyncProgress(p =>
        {
            if (p.Stage == ImportStage.Reading)
                queuedWhenReading.Add(_queue.Jobs.Count);
        });

        var result = await Service().ImportAsync(
            Candidates(File("a.wav"), File("b.wav"), File("c.wav")), AudioImportMode.Batch, progress: progress);

        Assert.Equal(AudioImportMode.Batch, result.Mode);
        Assert.Equal([0, 0, 0], queuedWhenReading);
        Assert.NotNull(result.BatchId);
        var jobs = _queue.Jobs;
        Assert.Equal(3, jobs.Count);
        Assert.All(jobs, j => Assert.Equal(result.BatchId, j.BatchId));
        Assert.Equal(3, jobs.Select(j => j.RecordingId).Distinct().Count());
        Assert.All(result.Imported, i => Assert.Single(i.JobIds));
    }

    [Fact]
    public async Task Import_ShouldTakeTheModeFromTheHistorySettingWhenNoneIsGiven()
    {
        _context = _context with { History = new HistorySettings { ImportMode = AudioImportMode.Batch } };

        var result = await Service().ImportAsync(Candidates(File("a.wav"), File("b.wav")));

        Assert.Equal(AudioImportMode.Batch, result.Mode);
        Assert.All(_queue.Jobs, j => Assert.Equal(result.BatchId, j.BatchId));
    }

    [Fact]
    public async Task Batch_OfOneFileShouldBeAPlainJob()
    {
        var result = await Service().ImportAsync(Candidates(File("a.wav")), AudioImportMode.Batch);

        Assert.Null(result.BatchId);
        Assert.Null(_queue.Jobs[0].BatchId);
    }

    [Fact]
    public async Task Import_ShouldChainSpeakersAndSummaryAfterRecognitionAsTheSettingsSay()
    {
        _reader.Seconds["long.wav"] = HistoryLlmJobs.PrepareChatMinSeconds + 10;
        _context = _context with { SpeakerModelAvailable = true, GemmaInstalled = true };

        var result = await Service().ImportAsync(Candidates(File("long.wav")));

        var jobs = _queue.Jobs;
        Assert.Equal([HistoryJobKind.Rerecognize, HistoryJobKind.Diarize, HistoryJobKind.Summarize], jobs.Select(j => j.Kind));
        Assert.Equal(jobs[0].Id, jobs[1].DependsOn);
        Assert.Equal(jobs[1].Id, jobs[2].DependsOn);
        Assert.Single(jobs.Select(j => j.ChainId).Distinct());
        Assert.Equal(jobs.Select(j => j.Id), result.Imported[0].JobIds);
        Assert.Equal(["rerecognize", "diarize", "summarize"], jobs[0].Parameters.ChainSteps);
    }

    [Fact]
    public async Task Import_ShouldReportAnUnreadableFileAndKeepTheOthers()
    {
        _reader.Broken.Add("bad.mp3");
        var good1 = File("one.wav");
        var bad = File("bad.mp3");
        var good2 = File("two.wav");

        var result = await Service().ImportAsync(Candidates(good1, bad, good2), AudioImportMode.Sequential);

        Assert.Equal(2, result.Imported.Count);
        var failure = Assert.Single(result.Failed);
        Assert.Equal("bad.mp3", failure.FileName);
        Assert.Contains("could not be read", failure.Reason);
        Assert.Contains("Unsupported audio file", failure.Reason);
        Assert.Equal(2, _queue.Jobs.Count);
        Assert.Equal(2, _store.LoadAll().Recordings.Count);
        Assert.Equal(2, Directory.GetDirectories(_store.SessionsDir).Length); // no folder is left for the broken one
    }

    [Fact]
    public async Task Import_ShouldTurnAnyExceptionOfADecoderIntoAFailureOfThatFile()
    {
        // Media Foundation reports "not audio" with its own COM based exception type, not an IOException or InvalidDataException.
        _reader.NativeFailure.Add("garbage.mp3");

        var result = await Service().ImportAsync(Candidates(File("garbage.mp3"), File("ok.wav")), AudioImportMode.Sequential);

        Assert.Equal("ok.wav", Assert.Single(result.Imported).FileName);
        var failure = Assert.Single(result.Failed);
        Assert.Equal("garbage.mp3", failure.FileName);
        Assert.Contains("byte stream type is not supported", failure.Reason);
        Assert.Single(_queue.Jobs);
    }

    [Fact]
    public async Task Import_ShouldRefuseMissingEmptyAndSilentFilesWithAClearReason()
    {
        var missing = Path.Combine(_directory.Path, "nope.wav");
        var empty = File("empty.wav", 0);
        var silent = File("silent.wav");
        _reader.Seconds["silent.wav"] = 0;

        var result = await Service().ImportAsync(Candidates(missing, empty, silent));

        Assert.Empty(result.Imported);
        Assert.Equal(3, result.Failed.Count);
        Assert.Contains("was not found", result.Failed[0].Reason);
        Assert.Contains("empty", result.Failed[1].Reason);
        Assert.Contains("no audio", result.Failed[2].Reason);
        Assert.Empty(_queue.Jobs);
        Assert.Empty(_store.LoadAll().Recordings);
    }

    [Fact]
    public async Task Import_ShouldRefuseWithoutASpeechModelBeforeWritingAnything()
    {
        _context = _context with { ModelFolder = null };

        var ex = await Assert.ThrowsAsync<AudioImportException>(() => Service().ImportAsync(Candidates(File("a.wav"))));

        Assert.Contains("No speech model", ex.Message);
        Assert.Empty(_store.LoadAll().Recordings);
        Assert.Empty(_queue.Jobs);
    }

    [Fact]
    public async Task Import_ShouldRefuseAReadOnlyQueue()
    {
        var queueFile = Path.Combine(_directory.Path, "newer", "queue.json");
        Directory.CreateDirectory(Path.GetDirectoryName(queueFile)!);
        System.IO.File.WriteAllText(queueFile, """{ "schema": 99, "jobs": [] }""");
        var queue = new JobQueue(queueFile, _clock);
        var service = new AudioImportService(_store, queue, new ReprocessChain(queue, _store), _reader, () => _context, null, _clock);

        var ex = await Assert.ThrowsAsync<AudioImportException>(() => service.ImportAsync(Candidates(File("a.wav"))));

        Assert.Contains("read-only", ex.Message);
        Assert.Empty(_store.LoadAll().Recordings);
    }

    [Fact]
    public async Task Import_ShouldWaitForStartupRecoveryBeforeWritingAFolder()
    {
        var gate = new TaskCompletionSource();
        var task = Service(() => gate.Task).ImportAsync(Candidates(File("a.wav")));

        await Task.Delay(100);
        Assert.False(task.IsCompleted);
        Assert.Empty(_store.LoadAll().Recordings);
        gate.SetResult();

        Assert.Single((await task).Imported);
    }

    [Fact]
    public async Task Import_ShouldStopWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p =>
        {
            if (p.Stage == ImportStage.Done)
                cts.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Service().ImportAsync(Candidates(File("a.wav"), File("b.wav")), AudioImportMode.Sequential, progress: progress, cancellationToken: cts.Token));

        Assert.Single(_queue.Jobs); // the first file is imported and queued, the second never started
    }

    [Fact]
    public async Task Imports_ShouldRunOneAtATime()
    {
        var gate = new TaskCompletionSource();
        var service = Service(() => gate.Task);
        var first = service.ImportAsync(Candidates(File("a.wav")));
        var second = service.ImportAsync(Candidates(File("b.wav")));

        await Task.Delay(100);
        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(2, _store.LoadAll().Recordings.Count);
    }

    [Fact]
    public async Task ImportedRecording_ShouldKeepItsAudioEvenWhenTheFileIsOlderThanTheRetention()
    {
        // a file recorded a year ago: sorted by its own time, but its audio ages from the import
        var path = File("old.wav", 64, DateTime.UtcNow.AddDays(-400));
        var result = await Service().ImportAsync(Candidates(path));
        var settings = new HistorySettings { AudioRetentionDays = 30 };

        var candidates = RetentionPolicy.CollectCandidates(_store.LoadAll().Recordings);
        var plan = RetentionPolicy.Plan(candidates, _clock.GetLocalNow(), settings);

        Assert.Equal(_clock.GetLocalNow().AddDays(-400).Year, _store.Get(result.Imported[0].RecordingId)!.Manifest.StartedAt.Year);
        Assert.Empty(plan);
        // 31 days after the import it is old like any other recording
        Assert.Single(RetentionPolicy.Plan(candidates, _clock.GetLocalNow().AddDays(31), settings));
    }

    [Fact]
    public async Task ImportedRecording_ShouldSurviveARoundTripThroughTheManifestFile()
    {
        var result = await Service().ImportAsync(Candidates(File("a.wav")));

        var loaded = _store.LoadAll().Recordings.Single().Manifest;

        Assert.Equal(result.Imported[0].RecordingId, loaded.Id);
        Assert.Equal("a.wav", loaded.Import!.FileName);
        Assert.Equal("File", loaded.Audio!.Source);
    }

    private sealed class SyncProgress(Action<AudioImportProgress> report) : IProgress<AudioImportProgress>
    {
        public void Report(AudioImportProgress value) => report(value);
    }
}

public class ImportedRecordingJobsTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly JobQueue _queue;

    public ImportedRecordingJobsTests() =>
        _queue = new JobQueue(Path.Combine(_directory.Path, "jobs", "queue.json"), new ManualTimeProvider(HistoryFixtures.T0));

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void CancelForRecording_ShouldCancelEveryUnfinishedJobOfThatRecordingOnly()
    {
        var a = _queue.Enqueue(HistoryJobKind.Rerecognize, "rec-a");
        var b = _queue.Enqueue(HistoryJobKind.Rerecognize, "rec-b");
        var done = _queue.Enqueue(HistoryJobKind.AutoTitle, "rec-a");
        _queue.TakeNext(new SchedulerContext(HistoryFixtures.T0));
        _queue.Complete(a.Id);

        var cancelled = _queue.CancelForRecording("rec-a");

        Assert.Equal(1, cancelled); // a is completed already
        Assert.Equal(JobState.Cancelled, _queue.Get(done.Id)!.State);
        Assert.Equal(JobState.Queued, _queue.Get(b.Id)!.State);
    }

    [Fact]
    public void CancelForRecording_ShouldCancelAWholeChainWithoutLeavingItRetryable()
    {
        var chain = new JobQueue.ChainStep[]
        {
            new(HistoryJobKind.Rerecognize, new JobParameters { Origin = ReprocessOrigins.Import }),
            new(HistoryJobKind.Diarize, new JobParameters()),
        };
        var jobs = _queue.EnqueueChain("rec", chain);

        Assert.Equal(2, _queue.CancelForRecording("rec"));

        Assert.All(jobs, j =>
        {
            var current = _queue.Get(j.Id)!;
            Assert.Equal(JobState.Cancelled, current.State);
            Assert.NotEqual(JobQueue.PreviousStepFailed, current.Error);
        });
    }

    [Fact]
    public void CancelForRecording_ShouldStopARunningJobForTheRunner()
    {
        var job = _queue.Enqueue(HistoryJobKind.Rerecognize, "rec");
        _queue.TakeNext(new SchedulerContext(HistoryFixtures.T0));

        _queue.CancelForRecording("rec");

        Assert.NotEqual(JobState.Running, _queue.Get(job.Id)!.State); // the runner stops a job that is no longer Running
    }

    [Fact]
    public void KindTitle_ShouldNameOnlyTheImportedRecognitionImport()
    {
        var imported = new HistoryJob { Kind = HistoryJobKind.Rerecognize, Parameters = new JobParameters { Origin = ReprocessOrigins.Import } };
        var plain = new HistoryJob { Kind = HistoryJobKind.Rerecognize, Parameters = new JobParameters { Origin = ReprocessOrigins.User } };
        var diarize = new HistoryJob { Kind = HistoryJobKind.Diarize, Parameters = new JobParameters { Origin = ReprocessOrigins.Import } };

        Assert.Equal("Import", JobDisplay.KindTitle(imported));
        Assert.Equal(JobDisplay.KindTitle(HistoryJobKind.Rerecognize), JobDisplay.KindTitle(plain));
        Assert.Equal(JobDisplay.KindTitle(HistoryJobKind.Diarize), JobDisplay.KindTitle(diarize));
    }

    [Fact]
    public void ImportMode_ShouldRoundTripThroughTheSettingsFile()
    {
        var path = Path.Combine(_directory.Path, "settings.json");
        var settings = new AppSettings();
        settings.History.ImportMode = AudioImportMode.Batch;
        new SettingsService(path).Save(settings);

        Assert.Equal(AudioImportMode.Batch, new SettingsService(path).Load().History.ImportMode);
        Assert.Equal(AudioImportMode.Sequential, new AppSettings().History.ImportMode);
        _directory.Write("old.json", """{ "History": { "ImportMode": "someday" } }""");
        Assert.Equal(AudioImportMode.Sequential, new SettingsService(Path.Combine(_directory.Path, "old.json")).Load().History.ImportMode);
    }
}

public class ImportRowBadgeTests
{
    private static RecordingManifest Manifest(bool imported, bool withVersion, bool audio = true)
    {
        var m = new RecordingManifest
        {
            Id = "abc123",
            StartedAt = HistoryFixtures.T0,
            State = RecordingStates.Complete,
            Audio = audio ? new AudioInfo { File = "audio.ogg", DurationSec = 10 } : null,
            Import = imported ? new ImportInfo { FileName = "x.mp3" } : null,
        };
        if (withVersion)
        {
            m.Versions.Add(new TranscriptVersion { Id = "v1", File = "transcripts/v1.json", Excerpt = "hello" });
            m.CurrentVersion = "v1";
        }
        return m;
    }

    [Fact]
    public void Badges_ShouldShowWaitingForRecognitionForAnImportedFileWithAJob()
    {
        var badges = HistoryUiRows.Badges(Manifest(imported: true, withVersion: false), 0, recognitionPending: true);

        Assert.Equal(["Waiting for recognition", "Imported"], badges.Select(b => b.Text));
    }

    [Fact]
    public void Badges_ShouldShowNotRecognizedWhenNoJobIsLeft()
    {
        var badges = HistoryUiRows.Badges(Manifest(imported: true, withVersion: false), 0, recognitionPending: false);

        Assert.Equal(["Not recognized", "Imported"], badges.Select(b => b.Text));
        Assert.Equal(HistoryBadgeKind.Warning, badges[0].Kind);
    }

    [Fact]
    public void Badges_ShouldOnlyShowImportedOnceTheFileHasText()
    {
        var badges = HistoryUiRows.Badges(Manifest(imported: true, withVersion: true), 0);

        Assert.Equal(["Imported"], badges.Select(b => b.Text));
    }

    [Fact]
    public void Badges_ShouldStayQuietForALiveRecording()
    {
        Assert.Empty(HistoryUiRows.Badges(Manifest(imported: false, withVersion: true), 0));
    }

    [Fact]
    public void Build_ShouldCarryTheRecognizingFlagToTheBadge()
    {
        var row = HistoryUiRows.Build(Manifest(imported: true, withVersion: false), 0, HistoryFixtures.T0, recognitionPending: true);

        Assert.Contains(row.Badges, b => b.Text == "Waiting for recognition");
    }
}

public class AudioImportCoordinatorTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly RecordingStore _store;
    private readonly JobQueue _queue;
    private ImportContext _context = new(new HistorySettings(), "model", null, "auto", false, false, false);
    private readonly HashSet<string> _broken = [];

    public AudioImportCoordinatorTests()
    {
        _store = new RecordingStore(Path.Combine(_directory.Path, "sessions"));
        _queue = new JobQueue(Path.Combine(_directory.Path, "jobs", "queue.json"));
    }

    public void Dispose() => _directory.Dispose();

    private sealed class Reader(HashSet<string> broken) : IAudioFileReader
    {
        public float[] ReadMono(string path, int sampleRate) =>
            broken.Contains(Path.GetFileName(path)) ? throw new InvalidDataException("not audio") : new float[sampleRate * 2];
    }

    private AudioImportCoordinator Coordinator() => new(new AudioImportService(
        _store, _queue, new ReprocessChain(_queue, _store), new Reader(_broken), () => _context));

    private string File(string name)
    {
        var path = Path.Combine(_directory.Path, "in", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllBytes(path, new byte[16]);
        return path;
    }

    [Fact]
    public async Task Snapshot_ShouldCountImportedFilesAndKeepTheFailuresUntilDismissed()
    {
        _broken.Add("bad.mp3");
        var coordinator = Coordinator();
        var changes = 0;
        coordinator.Changed += () => Interlocked.Increment(ref changes);
        Assert.False(coordinator.Snapshot.HasContent);

        await coordinator.ImportAsync([new ImportCandidate(File("a.wav")), new ImportCandidate(File("bad.mp3"))]);

        var snapshot = coordinator.Snapshot;
        Assert.False(snapshot.IsRunning);
        Assert.Null(snapshot.Progress);
        Assert.Equal(1, snapshot.Imported);
        Assert.Equal("bad.mp3", Assert.Single(snapshot.Failures).FileName);
        Assert.True(snapshot.HasContent);
        Assert.True(changes >= 4);

        coordinator.Dismiss();

        Assert.False(coordinator.Snapshot.HasContent);
    }

    [Fact]
    public async Task Snapshot_ShouldTellWhySomethingWasRefusedAsAWhole()
    {
        _context = _context with { ModelFolder = null };
        var coordinator = Coordinator();

        await Assert.ThrowsAsync<AudioImportException>(() => coordinator.ImportAsync([new ImportCandidate(File("a.wav"))]));

        Assert.Contains("No speech model", coordinator.Snapshot.Notice);
        Assert.False(coordinator.Snapshot.IsRunning);
    }

    [Fact]
    public async Task Snapshot_ShouldShowTheFileBeingReadWhileTheImportRuns()
    {
        var coordinator = Coordinator();
        var seen = new List<AudioImportProgress>();
        coordinator.Changed += () =>
        {
            if (coordinator.Snapshot.Progress is { } p)
                seen.Add(p);
        };

        await coordinator.ImportAsync([new ImportCandidate(File("a.wav")), new ImportCandidate(File("b.wav"))]);

        Assert.Contains(seen, p => p is { Index: 1, Total: 2, FileName: "a.wav", Stage: ImportStage.Reading });
        Assert.Contains(seen, p => p is { Index: 2, Total: 2, FileName: "b.wav", Stage: ImportStage.Saving });
    }
}
