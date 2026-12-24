using SpeechLib.Models;
using Xunit;
using SpeechLib;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Tests.Fakes;

namespace VoiceType.Uno.Tests.Meetings;

public class MeetingControllerTests
{
    private sealed class Source : IAudioActivitySource
    {
        public event Action<IReadOnlyList<AudioClient>>? Changed;
        public bool Disposed;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Emit(params AudioClient[] clients) => Changed?.Invoke(clients);
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Prompter : IMeetingPrompter
    {
        public readonly List<string> Log = [];
        public event Action<MeetingAnswer>? Answered;
        public void Offer(MeetingProgram program) => Log.Add($"offer {program.Key}");
        public void Withdraw() => Log.Add("withdraw");
        public void AskStillThere(MeetingProgram program) => Log.Add("still there?");
        public void Answer(MeetingAnswer answer) => Answered?.Invoke(answer);
    }

    private sealed class Recorder : IMeetingRecorder
    {
        public bool IsRecording { get; private set; }
        public CaptureHandover? Handover;
        public int Stops;
        public event Action? RecordingChanged;
        public event Action? UserTookOver;
        public event Action? SoundHeard;

        public void Hear() => SoundHeard?.Invoke();

        public Task<bool> StartAsync(MeetingProgram program, EarlyCapture capture)
        {
            Handover = capture.HandOver();
            Set(true);
            return Task.FromResult(true);
        }

        public void Stop()
        {
            Stops++;
            Set(false);
        }

        public void Set(bool recording)
        {
            IsRecording = recording;
            if (!recording)
            {
                Handover?.Dispose();
            }
            RecordingChanged?.Invoke();
        }

        public void TakeOver() => UserTookOver?.Invoke();
    }

    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero));
    private readonly MeetingSettings _settings = new() { Enabled = true };
    private readonly Source _source = new();
    private readonly Prompter _prompter = new();
    private readonly Recorder _recorder = new();
    private readonly FakeAudioSourceFactory _capture = new();
    private readonly FakeUiScheduler _scheduler = new();
    private readonly List<(string, MeetingMode)> _saved = [];

    private async Task<MeetingController> StartAsync()
    {
        var controller = new MeetingController(() => _source, _capture, _recorder, _prompter, _scheduler, () => _settings,
            (key, mode) => _saved.Add((key, mode)), _ => null, _time);
        await controller.ApplyAsync();
        return controller;
    }

    private void Hold(int seconds, params AudioClient[] clients)
    {
        _source.Emit(clients);
        for (var i = 0; i < seconds; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            _scheduler.Timer.Tick();
        }
    }

    private static readonly AudioClient ZoomMic = new(1, "Zoom", true, true);

    [Fact]
    public async Task CandidatePassedToAnotherProgram_KeepsTheSameCaptureAndItsSound()
    {
        var controller = await StartAsync();
        var browser = new AudioClient(2, "chrome", true, true);
        _source.Emit(browser);
        Thread.Sleep(100); // the fake delivers a batch every few milliseconds
        Hold(10, browser);

        Hold(6, browser, ZoomMic);

        Assert.Equal(["offer zoom"], _prompter.Log);
        Assert.Single(_capture.Sources); // never stopped or reopened
        controller.Answer(MeetingAnswer.Record);
        Assert.True(_recorder.Handover!.KeptSamples > 0);
        _recorder.Set(false);
        await controller.DisposeAsync();
    }

    [Fact]
    public async Task Record_HandsOverTheCaptureThatRanSinceTheMicrophoneWasOn()
    {
        var controller = await StartAsync();
        _source.Emit(ZoomMic);
        var source = Assert.Single(_capture.Sources);
        Assert.Equal(CaptureMode.Mix, source.Mode);
        Thread.Sleep(50); // the fake delivers a batch every few milliseconds
        Hold(6, ZoomMic);
        Assert.Equal(["offer zoom"], _prompter.Log);

        _prompter.Answer(MeetingAnswer.Record);

        Assert.True(_recorder.IsRecording);
        Assert.NotNull(_recorder.Handover);
        Assert.NotEmpty(_recorder.Handover.Kept);
        Assert.Single(_capture.Sources); // never stopped and opened again
        Assert.False(source.Finished);

        Hold(62);
        Assert.Equal(1, _recorder.Stops);
        Assert.Null(controller.OpenOffer);
    }

    [Theory]
    [InlineData(MeetingAnswer.NotNow)]
    [InlineData(MeetingAnswer.Never)]
    public async Task Refusal_ClosesTheCapture_AndNeverIsSaved(MeetingAnswer answer)
    {
        await StartAsync();
        Hold(6, ZoomMic);
        _prompter.Answer(answer);

        var source = Assert.Single(_capture.Sources);
        Assert.True(SpinWait.SpinUntil(() => source.Finished && source.Disposed, 5000));
        Assert.False(_recorder.IsRecording);
        Assert.Equal(answer == MeetingAnswer.Never ? [("zoom", MeetingMode.Off)] : [], _saved);
    }

    [Fact]
    public async Task ManualRecording_IsNotDisturbed_AndKeepBeginningOffOpensNothingBeforeTheAnswer()
    {
        await StartAsync();
        _recorder.Set(true); // the user's own recording
        Hold(30, ZoomMic);
        Assert.Empty(_capture.Sources);
        Assert.Empty(_prompter.Log);
        _recorder.Set(false);
        Assert.Equal(0, _recorder.Stops);

        _settings.KeepBeginning = false;
        Hold(70);
        Hold(6, ZoomMic);
        Assert.Empty(_capture.Sources);
        _prompter.Answer(MeetingAnswer.Record);
        Assert.Single(_capture.Sources);
        Assert.True(_recorder.IsRecording);
        _recorder.Stop();
    }

    [Fact]
    public async Task SwitchingTheFeatureOff_ErasesAndStopsWatching()
    {
        var controller = await StartAsync();
        Hold(2, ZoomMic);
        _settings.Enabled = false;
        await controller.ApplyAsync();

        Assert.True(_source.Disposed);
        Assert.False(controller.IsWatching);
        Assert.True(SpinWait.SpinUntil(() => _capture.Sources[0].Disposed, 5000));
    }
}
