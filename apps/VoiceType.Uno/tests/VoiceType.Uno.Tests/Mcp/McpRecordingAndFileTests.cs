using System.Text.Json;
using SpeechLib;
using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Mcp;
using Xunit;

namespace VoiceType.Uno.Tests.Mcp;

public class McpRecordingToolsTests
{
    private sealed class FakeControl : IMcpRecordingControl
    {
        public McpRecordingSnapshot State { get; set; } = Idle();
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public bool StartFails { get; set; }

        public static McpRecordingSnapshot Idle() =>
            new(false, false, false, false, true, TimeSpan.Zero, "Mic", "Parakeet INT4", null, "", "Ready");

        public Task<McpRecordingSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) => Task.FromResult(State);

        public Task<McpRecordingSnapshot> StartAsync(CancellationToken cancellationToken)
        {
            Starts++;
            if (!StartFails)
                State = State with { IsRecording = true, RecordingId = "ab12cd", Elapsed = TimeSpan.FromSeconds(0.5) };
            else
                State = State with { StatusText = "Model load error: file missing" };
            return Task.FromResult(State);
        }

        public Task<McpRecordingSnapshot> StopAsync(CancellationToken cancellationToken)
        {
            Stops++;
            var before = State;
            State = State with { IsRecording = false, RecordingId = null, Elapsed = TimeSpan.Zero };
            return Task.FromResult(before);
        }
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    [Fact]
    public async Task Start_ShouldStartAndReportTheRecording()
    {
        var control = new FakeControl();

        var result = Json(await new McpRecordingTools(control).StartAsync());

        Assert.Equal(1, control.Starts);
        Assert.True(result.GetProperty("isRecording").GetBoolean());
        Assert.Equal("recording", result.GetProperty("state").GetString());
        Assert.Equal("ab12cd", result.GetProperty("recordingId").GetString());
        Assert.Equal("Recording started.", result.GetProperty("note").GetString());
        Assert.Equal("Mic", result.GetProperty("audioSource").GetString());
    }

    [Fact]
    public async Task Start_WhileRecordingShouldChangeNothing()
    {
        var control = new FakeControl { State = FakeControl.Idle() with { IsRecording = true } };

        var result = Json(await new McpRecordingTools(control).StartAsync());

        Assert.Equal(0, control.Starts);
        Assert.Contains("Already recording", result.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Start_ShouldReportAFailureAsAToolErrorWithTheReason()
    {
        var control = new FakeControl { StartFails = true };

        var error = await Assert.ThrowsAsync<McpToolException>(() => new McpRecordingTools(control).StartAsync());

        Assert.Contains("Model load error: file missing", error.Message);
    }

    [Fact]
    public async Task Start_ShouldWaitOutADownloadWithAClearMessage()
    {
        var control = new FakeControl { State = FakeControl.Idle() with { IsModelDownloading = true } };

        var error = await Assert.ThrowsAsync<McpToolException>(() => new McpRecordingTools(control).StartAsync());

        Assert.Contains("downloading", error.Message);
        Assert.Equal(0, control.Starts);
    }

    [Fact]
    public async Task Stop_ShouldNameTheSavedRecording()
    {
        var control = new FakeControl { State = FakeControl.Idle() with { IsRecording = true, RecordingId = "ab12cd", Elapsed = TimeSpan.FromSeconds(42) } };

        var result = Json(await new McpRecordingTools(control).StopAsync());

        Assert.Equal(1, control.Stops);
        Assert.False(result.GetProperty("isRecording").GetBoolean());
        Assert.Equal("ab12cd", result.GetProperty("recordingId").GetString());
        Assert.Equal(42, result.GetProperty("elapsedSeconds").GetDouble());
        Assert.Contains("saved to History as recording ab12cd", result.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Stop_WhenIdleShouldChangeNothing()
    {
        var control = new FakeControl();

        var result = Json(await new McpRecordingTools(control).StopAsync());

        Assert.Equal(0, control.Stops);
        Assert.Contains("Not recording", result.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Stop_WithoutHistoryShouldSaySoInsteadOfNamingARecording()
    {
        var control = new FakeControl { State = FakeControl.Idle() with { IsRecording = true, RecordingId = null } };

        var result = Json(await new McpRecordingTools(control).StopAsync());

        Assert.Contains("nothing was saved", result.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Status_ShouldDescribeMutedLoadingAndIdle()
    {
        var control = new FakeControl { State = FakeControl.Idle() with { IsRecording = true, IsMuted = true } };
        var tools = new McpRecordingTools(control);
        Assert.Equal("recording (muted)", Json(await tools.StatusAsync()).GetProperty("state").GetString());

        control.State = FakeControl.Idle() with { IsModelLoading = true, IsModelReady = false };
        Assert.Equal("loading the speech model", Json(await tools.StatusAsync()).GetProperty("state").GetString());

        control.State = FakeControl.Idle();
        Assert.Equal("idle", Json(await tools.StatusAsync()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task LiveText_ShouldReturnTheEndOfTheTextWhenCapped()
    {
        var control = new FakeControl { State = FakeControl.Idle() with { IsRecording = true, LiveText = "hello brave new world" } };
        var tools = new McpRecordingTools(control);

        var all = Json(await tools.LiveTextAsync());
        var tail = Json(await tools.LiveTextAsync(lastCharacters: 5));

        Assert.Equal("hello brave new world", all.GetProperty("text").GetString());
        Assert.True(all.GetProperty("isRecording").GetBoolean());
        Assert.Equal("world", tail.GetProperty("text").GetString());
        Assert.Equal(5, tail.GetProperty("characters").GetInt32());
    }
}

public class McpFileTranscriberTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private string AudioFile(string name = "talk.wav", int bytes = 100)
    {
        var path = Path.Combine(_directory.Path, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private sealed class FakeReader(double seconds) : IAudioFileReader
    {
        public List<int> Rates { get; } = [];

        public float[] ReadMono(string path, int sampleRate)
        {
            Rates.Add(sampleRate);
            return new float[(int)(seconds * sampleRate)];
        }
    }

    /// <summary>Says "hello there" in the first second of speech and "second part" five seconds later; a pause closes each segment.</summary>
    private sealed class FakeRecognizer(Action? onChunk = null) : IStreamingSpeechRecognizer
    {
        private long _fed;
        public int SampleRate => 16000;
        public int ChunkSamples => 16000;
        public bool Disposed { get; private set; }

        public string? ProcessAudio(float[] chunk)
        {
            _fed += chunk.Length;
            onChunk?.Invoke();
            return _fed switch
            {
                16000 => " hello there",
                80000 => " second part",
                _ => "",
            };
        }

        public string? Flush() => "";
        public void ResetStreamingState() => _fed = 0;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeSource(FakeRecognizer? recognizer = null, string title = "Parakeet INT4") : IMcpRecognizerSource
    {
        public List<string> Languages { get; } = [];
        public FakeRecognizer Last { get; private set; } = recognizer ?? new FakeRecognizer();
        public string ModelTitle => title;

        public IStreamingSpeechRecognizer Create(string language)
        {
            Languages.Add(language);
            return Last;
        }
    }

    private sealed class FakeDiarizers(bool installed = true) : IDiarizerFactory
    {
        public int Created { get; private set; }

        public DiarizerModelRef? Find(string? preferredFolder = null) =>
            installed ? new DiarizerModelRef(Path.Combine(Path.GetTempPath(), "m", "nemotron-3-diarization-onnx-int8"), "Nemotron 3 Diarization INT8", "Int8", 1) : null;

        public IJobDiarizer Create(DiarizerModelRef model, DiarizerRunOptions options)
        {
            Created++;
            return new Job();
        }

        private sealed class Job : IJobDiarizer
        {
            public DiarizerRunResult Diarize(Func<IEnumerable<ReadOnlyMemory<float>>> audio, double totalSeconds, Func<float[], float[]?>? voice,
                IProgress<double>? progress, CancellationToken cancellationToken)
            {
                var samples = audio().Sum(b => (long)b.Length);
                var seconds = samples / 16000.0;
                // Speaker 0 talks to second 4, speaker 1 after it (the first segment is at 1 s, the second at 5 s).
                var turns = new List<SpeakerTurn> { new(0, 4, 0), new(4, seconds, 1) };
                var rows = turns.Select(t => new RunTurn { Start = t.Start, End = t.End, Speaker = t.Speaker }).ToList();
                return new DiarizerRunResult(turns, RunProbabilityCodec.FromTurns(rows, seconds), seconds, 0.1,
                    new DiarizationModeInfo { Preset = "offline" }, "Cpu");
            }

            public void Dispose() { }
        }
    }

    private McpFileTranscriber Transcriber(
        FakeSource? source = null, FakeDiarizers? diarizers = null, double seconds = 10, IAudioFileReader? reader = null) =>
        new(reader ?? new FakeReader(seconds), source ?? new FakeSource(), diarizers ?? new FakeDiarizers(), () => new HistorySettings());

    [Fact]
    public async Task Transcribe_ShouldGiveTimestampedTextWithModelAndDurationInTheHeader()
    {
        var path = AudioFile();

        var text = await Transcriber().TranscribeAsync(path, null, speakers: false, null, CancellationToken.None);

        Assert.StartsWith("# talk.wav", text);
        Assert.Contains("Audio 0:10", text);
        Assert.Contains("model Parakeet INT4", text);
        Assert.Contains("hello there", text);
        Assert.Contains("second part", text);
        Assert.Matches(@"\[00:00:0\d\] hello there", text);
        Assert.DoesNotContain("Speaker 1", text);
    }

    [Fact]
    public async Task Transcribe_ShouldDisposeItsOwnRecognizerAndPassTheLanguage()
    {
        var source = new FakeSource();

        await Transcriber(source).TranscribeAsync(AudioFile(), "ru", speakers: false, null, CancellationToken.None);
        await Transcriber(source).TranscribeAsync(AudioFile("b.wav"), "  ", speakers: false, null, CancellationToken.None);

        Assert.True(source.Last.Disposed);
        Assert.Equal(["ru", "auto"], source.Languages);
    }

    [Fact]
    public async Task Transcribe_ShouldLabelSpeakersWhenTheModelIsInstalled()
    {
        var diarizers = new FakeDiarizers();

        var text = await Transcriber(diarizers: diarizers).TranscribeAsync(AudioFile(), "en", speakers: true, null, CancellationToken.None);

        Assert.Equal(1, diarizers.Created);
        Assert.Contains("speakers: Speaker 1, Speaker 2", text);
        Assert.Matches(@"\[00:00:\d\d\] Speaker 1: hello there", text);
        Assert.Matches(@"\[00:00:\d\d\] Speaker 2: second part", text);
    }

    [Fact]
    public async Task Transcribe_ShouldSkipSpeakersWithANoteWhenTheModelIsMissing()
    {
        var text = await Transcriber(diarizers: new FakeDiarizers(installed: false))
            .TranscribeAsync(AudioFile(), null, speakers: true, null, CancellationToken.None);

        Assert.Contains("Speakers were not labelled", text);
        Assert.Contains("hello there", text);
        Assert.DoesNotContain("Speaker 1:", text);
    }

    [Fact]
    public async Task Transcribe_ShouldReportProgressUpToOne()
    {
        var progress = new List<double>();

        await Transcriber().TranscribeAsync(AudioFile(), null, speakers: true, new SyncProgress(progress.Add), CancellationToken.None);

        Assert.NotEmpty(progress);
        Assert.Equal(1.0, progress[^1]);
        Assert.Equal(progress.Order().ToList(), progress); // never goes back
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    [Fact]
    public async Task Transcribe_ShouldStopOnCancellation()
    {
        using var cts = new CancellationTokenSource();
        var source = new FakeSource(new FakeRecognizer(onChunk: cts.Cancel));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Transcriber(source).TranscribeAsync(AudioFile(), null, speakers: false, null, cts.Token));
    }

    [Fact]
    public async Task Transcribe_ShouldRunOneFileAtATime()
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var source = new FakeSource(new FakeRecognizer(onChunk: () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        }));
        var transcriber = Transcriber(source);
        var first = transcriber.TranscribeAsync(AudioFile(), null, speakers: false, null, CancellationToken.None);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var error = await Assert.ThrowsAsync<McpToolException>(
            () => transcriber.TranscribeAsync(AudioFile("b.wav"), null, speakers: false, null, CancellationToken.None));
        release.Set();
        await first;

        Assert.Contains("Another file", error.Message);
        // and the slot is free again
        await transcriber.TranscribeAsync(AudioFile("c.wav"), null, speakers: false, null, CancellationToken.None);
    }

    [Fact]
    public async Task Transcribe_ShouldTurnUnreadableAudioIntoAToolError()
    {
        var reader = new ThrowingReader();

        var error = await Assert.ThrowsAsync<McpToolException>(
            () => Transcriber(reader: reader).TranscribeAsync(AudioFile("song.mp3"), null, speakers: false, null, CancellationToken.None));

        Assert.Contains("could not be read", error.Message);
        Assert.Contains("convert to WAV", error.Message);
    }

    private sealed class ThrowingReader : IAudioFileReader
    {
        public float[] ReadMono(string path, int sampleRate) => throw new NotSupportedException("convert to WAV first");
    }

    [Fact]
    public async Task Transcribe_ShouldSayWhenThereIsNoSpeech()
    {
        var silent = new FakeSource(new FakeRecognizer());
        var text = await Transcriber(silent, seconds: 0.5).TranscribeAsync(AudioFile(), null, speakers: false, null, CancellationToken.None);

        Assert.Contains("[No speech recognized.]", text);
    }

    // ── path rules ──────────────────────────────────────────────────────

    [Fact]
    public void ValidatePath_ShouldAcceptAnExistingAbsoluteFileAndStripQuotes()
    {
        var path = AudioFile();

        Assert.Equal(path, McpFileTranscriber.ValidatePath(path));
        Assert.Equal(path, McpFileTranscriber.ValidatePath("\"" + path + "\""));
    }

    [Theory]
    [InlineData(null, "path is required")]
    [InlineData("", "path is required")]
    [InlineData("   ", "path is required")]
    [InlineData("talk.wav", "must be absolute")]
    [InlineData("..\\talk.wav", "must be absolute")]
    [InlineData("\\\\server\\share\\talk.wav", "Network and device paths")]
    [InlineData("//server/share/talk.wav", "Network and device paths")]
    [InlineData("\\\\.\\C:\\talk.wav", "Network and device paths")]
    public void ValidatePath_ShouldRefuseRelativeNetworkAndEmptyPaths(string? path, string expected)
    {
        var error = Assert.Throws<McpToolException>(() => McpFileTranscriber.ValidatePath(path));

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void ValidatePath_ShouldRefuseMissingFilesFoldersAndEmptyFiles()
    {
        Assert.Contains("File not found", Assert.Throws<McpToolException>(() => McpFileTranscriber.ValidatePath(Path.Combine(_directory.Path, "none.wav"))).Message);
        Assert.Contains("is a folder", Assert.Throws<McpToolException>(() => McpFileTranscriber.ValidatePath(_directory.Path)).Message);
        Assert.Contains("empty", Assert.Throws<McpToolException>(() => McpFileTranscriber.ValidatePath(AudioFile("empty.wav", bytes: 0))).Message);
    }

    [Fact]
    public async Task Transcribe_ShouldNotWriteAnythingNextToTheFile()
    {
        var path = AudioFile();
        var before = Directory.GetFileSystemEntries(_directory.Path).Order().ToArray();
        var length = new FileInfo(path).Length;

        await Transcriber().TranscribeAsync(path, null, speakers: true, null, CancellationToken.None);

        Assert.Equal(before, Directory.GetFileSystemEntries(_directory.Path).Order().ToArray());
        Assert.Equal(length, new FileInfo(path).Length);
    }
}
