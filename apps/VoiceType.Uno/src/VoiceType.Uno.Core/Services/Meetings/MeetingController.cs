using SpeechLib.Models;
using SpeechLib;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Meetings;

public enum MeetingAnswer
{
    Record,
    NotNow,
    Never,
}

/// <summary>Asks the user (notification, tray menu, a line in the window). Calls come on the owner thread.</summary>
public interface IMeetingPrompter
{
    void Offer(MeetingProgram program);

    void Withdraw();

    void AskStillThere(MeetingProgram program);

    /// <summary>The answer to the open offer; raised on any thread.</summary>
    event Action<MeetingAnswer>? Answered;
}

/// <summary>The app's recording, as the meeting feature drives it. Calls and events come on the owner thread.</summary>
public interface IMeetingRecorder
{
    /// <summary>Any recording is running or starting.</summary>
    bool IsRecording { get; }

    /// <summary>
    /// Starts a meeting recording on the capture that already runs. The recorder owns <paramref name="capture"/> from here on
    /// (also when it fails). False when no recording started.
    /// </summary>
    Task<bool> StartAsync(MeetingProgram program, EarlyCapture capture);

    void Stop();

    /// <summary>A recording began or ended, whoever asked for it.</summary>
    event Action? RecordingChanged;

    /// <summary>The user paused, typed into the field or changed the source.</summary>
    event Action? UserTookOver;

    /// <summary>The recording hears something (at most about once a second), so it is not left over after a call.</summary>
    event Action? SoundHeard;
}

/// <summary>
/// Wires the watcher to the detector, the early buffer, the prompt and the recording. All state is touched on the owner
/// thread only (<see cref="IUiScheduler"/>).
/// </summary>
public sealed class MeetingController : IAsyncDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly Func<IAudioActivitySource> _sourceFactory;
    private readonly IAudioSourceFactory _capture;
    private readonly IMeetingRecorder _recorder;
    private readonly IMeetingPrompter _prompter;
    private readonly IUiScheduler _scheduler;
    private readonly Func<MeetingSettings> _settings;
    private readonly Action<string, MeetingMode> _saveProgramMode;
    private readonly ProcessLookup _processes;
    private readonly TimeProvider _time;
    private readonly IUiTimer _tick;

    private IAudioActivitySource? _source;
    private EarlyCapture? _early;
    private IReadOnlyList<AudioClient> _clients = [];
    private readonly HashSet<string> _seen = [];
    private bool _starting, _ours;

    public MeetingController(
        Func<IAudioActivitySource> source, IAudioSourceFactory capture, IMeetingRecorder recorder, IMeetingPrompter prompter,
        IUiScheduler scheduler, Func<MeetingSettings> settings, Action<string, MeetingMode> saveProgramMode, ProcessLookup processes,
        TimeProvider? time = null, MeetingTimings? timings = null)
    {
        _sourceFactory = source;
        _capture = capture;
        _recorder = recorder;
        _prompter = prompter;
        _scheduler = scheduler;
        _settings = settings;
        _saveProgramMode = saveProgramMode;
        _processes = processes;
        _time = time ?? TimeProvider.System;
        Detector = new MeetingDetector(settings, _time, timings);
        _tick = scheduler.CreateOneShotTimer(TickInterval, OnTick);
        _prompter.Answered += answer => _scheduler.Post(() => Answer(answer));
        _recorder.RecordingChanged += OnRecordingChanged;
        _recorder.UserTookOver += () => Detector.UserTookOver();
        _recorder.SoundHeard += () => Detector.SoundHeard();
    }

    public MeetingDetector Detector { get; }

    public bool IsWatching => _source is not null;

    /// <summary>The program whose offer is open, or null.</summary>
    public MeetingProgram? OpenOffer => Detector.Stage == MeetingStage.Offered ? Detector.Program : null;

    /// <summary>A candidate, offer, offer withdrawal or recording changed what <see cref="OpenOffer"/> says.</summary>
    public event Action? Changed;

    /// <summary>A program name with its stream state, the first time it is seen (the debug log that corrects the catalog).</summary>
    public event Action<string>? Seen;

    /// <summary>The watcher or the early capture failed.</summary>
    public event Action<Exception>? Error;

    /// <summary>Starts or stops watching to match the settings.</summary>
    public async Task ApplyAsync()
    {
        if (_settings().Enabled && _source is null)
        {
            var source = _sourceFactory();
            _source = source;
            source.Changed += clients => _scheduler.Post(() => OnClients(source, clients));
            try
            {
                await source.StartAsync();
                _tick.Start();
            }
            catch (Exception ex)
            {
                _source = null;
                Error?.Invoke(ex);
                await source.DisposeAsync();
            }
        }
        else if (!_settings().Enabled && _source is { } running)
        {
            _source = null;
            _tick.Stop();
            Run(Detector.Shutdown());
            await running.DisposeAsync();
        }
    }

    public void Answer(MeetingAnswer answer)
    {
        if (OpenOffer is not { } program)
            return;
        if (answer == MeetingAnswer.Record)
        {
            Run(Detector.Accept());
            return;
        }

        if (answer == MeetingAnswer.Never)
            _saveProgramMode(program.Key, MeetingMode.Off);
        Run(Detector.Decline());
    }

    public async ValueTask DisposeAsync()
    {
        _tick.Stop();
        _early?.Discard();
        _early = null;
        if (_source is { } source)
        {
            _source = null;
            await source.DisposeAsync();
        }
    }

    private void OnClients(IAudioActivitySource source, IReadOnlyList<AudioClient> clients)
    {
        if (!ReferenceEquals(source, _source))
            return;
        _clients = clients;
        Run(Detector.Update(Programs(clients)));
    }

    private IReadOnlyList<ProgramActivity> Programs(IReadOnlyList<AudioClient> clients)
    {
        var programs = new Dictionary<string, ProgramActivity>();
        foreach (var client in clients)
        {
            var program = ProcessOwnerResolver.Resolve(client, _processes);
            if (client.IsActive)
            {
                var line = $"{client.Name} -> {program?.Key ?? "-"} {(client.IsCapture ? "capture" : "playback")}";
                if (_seen.Add(line))
                    Seen?.Invoke(line);
            }
            if (program is null)
                continue;
            var known = programs.GetValueOrDefault(program.Key) ?? new ProgramActivity(program, false, false);
            programs[program.Key] = known with
            {
                Capturing = known.Capturing || (client.IsCapture && client.IsActive),
                Playing = known.Playing || (!client.IsCapture && client.IsActive),
            };
        }
        return [.. programs.Values];
    }

    private void OnTick()
    {
        if (_source is null)
            return;
        Run(Detector.Tick());
        _tick.Start();
    }

    private void OnRecordingChanged()
    {
        if (_recorder.IsRecording)
        {
            if (!_starting && !_ours)
                Run(Detector.SetBusy(true));
            return;
        }

        if (_starting)
            return;
        if (_ours)
        {
            _ours = false;
            Detector.RecordingEnded();
            Changed?.Invoke();
        }
        else
        {
            Run(Detector.SetBusy(false));
        }
    }

    private void Run(IReadOnlyList<MeetingAction> actions)
    {
        foreach (var action in actions)
        {
            switch (action.Kind)
            {
                case MeetingActionKind.StartCapture:
                    if (_settings().KeepBeginning)
                        OpenCapture();
                    break;
                case MeetingActionKind.Discard:
                    _early?.Discard();
                    _early = null;
                    break;
                case MeetingActionKind.Trim:
                    _early?.PreRoll.KeepLast(action.Keep);
                    break;
                case MeetingActionKind.Offer:
                    _prompter.Offer(action.Program!);
                    break;
                case MeetingActionKind.WithdrawOffer:
                    _prompter.Withdraw();
                    break;
                case MeetingActionKind.StartRecording:
                    _ = StartAsync(action.Program!);
                    break;
                case MeetingActionKind.AskStillThere:
                    _prompter.AskStillThere(action.Program!);
                    break;
                case MeetingActionKind.StopRecording:
                    _recorder.Stop();
                    break;
            }
        }

        if (actions.Count > 0)
            Changed?.Invoke();
    }

    private void OpenCapture()
    {
        if (_early is not null || _recorder.IsRecording)
            return;
        try
        {
            _early = new EarlyCapture(_capture, CaptureMode.Mix, _time);
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex);
        }
    }

    private async Task StartAsync(MeetingProgram program)
    {
        OpenCapture(); // KeepBeginning is off, or the first try failed
        var capture = _early;
        _early = null;
        var started = false;
        _starting = true;
        try
        {
            if (capture is not null)
                started = await _recorder.StartAsync(program, capture);
        }
        catch (Exception ex)
        {
            capture?.Discard();
            Error?.Invoke(ex);
        }
        finally
        {
            _starting = false;
        }

        _ours = started && _recorder.IsRecording;
        if (!_ours)
            Detector.RecordingEnded();
        Changed?.Invoke();
    }
}
