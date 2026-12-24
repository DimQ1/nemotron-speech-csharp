using SpeechLib.Audio;
using SpeechLib.Models;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Presentation.SettingsUi;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// A meeting recording (desktop heads): the same recording as the button's, but it continues a capture that already runs,
/// types nothing into other programs and records microphone and system audio, whatever the settings say. None of this is
/// ever written to the settings.
/// </summary>
public sealed partial class MainViewModel : IMeetingRecorder
{
    private static readonly TimeSpan MeetingModelWait = TimeSpan.FromMinutes(5);

    private bool _meetingStopRequested;
    private bool _meetingCatchingUp;
    private long _meetingHeardAt;
    private Task? _lastSaving;

    private Action? _meetingRecordingChanged;
    private Action? _meetingUserTookOver;
    private Action? _meetingSoundHeard;

    event Action? IMeetingRecorder.RecordingChanged
    {
        add => _meetingRecordingChanged += value;
        remove => _meetingRecordingChanged -= value;
    }

    event Action? IMeetingRecorder.UserTookOver
    {
        add => _meetingUserTookOver += value;
        remove => _meetingUserTookOver -= value;
    }

    event Action? IMeetingRecorder.SoundHeard
    {
        add => _meetingSoundHeard += value;
        remove => _meetingSoundHeard -= value;
    }

    bool IMeetingRecorder.IsRecording => IsRecording || MeetingStarting;

    /// <summary>
    /// The app waits in the background (no window was shown): a model loaded for a meeting is unloaded after it. Set by the
    /// app's startup.
    /// </summary>
    public bool UnloadModelAfterMeeting { get; set; }

    public void ReportMeetingWatchError(Exception error) => SetStatus(() => Loc.F("Meetings.Status.Watch", error.Message));

    /// <summary>Before quitting from the tray: ends a recording and waits until History has it.</summary>
    public async Task FinishForExitAsync()
    {
        if (IsRecording || MeetingStarting)
            ((IMeetingRecorder)this).Stop();
        var deadline = Task.Delay(TimeSpan.FromMinutes(2));
        while ((IsRecording || MeetingStarting) && !deadline.IsCompleted)
            await Task.Delay(100);
        if (_lastSaving is { } saving)
            await Task.WhenAny(saving, deadline);
    }

    void IMeetingRecorder.Stop()
    {
        if (MeetingStarting)
            _meetingStopRequested = true;
        else
            StopRecording();
    }

    async Task<bool> IMeetingRecorder.StartAsync(MeetingProgram program, EarlyCapture capture)
    {
        if (IsRecording || MeetingStarting)
        {
            capture.Discard();
            return false;
        }

        MeetingStarting = true;
        _meetingStopRequested = false;
        CaptureHandover? handover = null;
        LiveRecordingSession? history = null;
        LiveSpeakerSession? speakers = null;
        try
        {
            SetStatus(() => Loc.F("Meetings.Status.Loading", program.Name));
            var recognize = await EnsureModelForMeetingAsync();

            // The capture ran and was kept in memory all this time; from here on it is the recording.
            MeetingActive = true;
            _transcript.BeginRecordingSession(Settings.ClearTextOnModelOrSessionChange);
            _liveText.BeginSession();
            var taken = handover = capture.HandOver();
            history = await BeginHistorySessionAsync(taken.StartedAt);
            if (!recognize && history is null)
            {
                SetStatus(() => Loc.T("Meetings.Status.NotRecorded"));
                taken.Dispose();
                MeetingActive = false;
                return false;
            }

            Volatile.Write(ref _historySession, history);
            if (history is not null)
                NameMeetingRecording(history, program);
            speakers = recognize ? BeginLiveSpeakers() : null;
            Volatile.Write(ref _liveSpeakers, speakers);
            SetMeetingCatchUp(new CatchUpState(recognize, 0));

            var settings = _settingsStore.Snapshot();
            settings.AudioSource = taken.Capture.Mode.ToString();
            _sessionOffset = DateTimeOffset.Now - taken.StartedAt;
            await _recognition.StartMeetingAsync(
                settings, taken, history, speakers is null ? history : ComposeTap(history, speakers), recognize, HearMeeting,
                state => _scheduler.Post(() =>
                {
                    if (IsRecording && MeetingActive)
                        SetMeetingCatchUp(state);
                }));
            IsRecording = true;
            ShowSource(taken.Capture.Mode.ToString());
            RaiseSpeakerViewChanged();
            _tray.SetRecording(true);
            if (history?.AudioWarning is { } audioWarning)
                SetStatus(() => audioWarning);
            else if (!recognize)
                SetStatus(() => Loc.F("Meetings.Status.AudioOnly", program.Name));
            else
                SetStatus(() => Loc.F("Meetings.Status.Recording", program.Name), routine: true);
            if (_meetingStopRequested)
                StopRecording(); // the call ended while the model was loading: what was kept is still saved
            return true;
        }
        catch (Exception ex)
        {
            SetStatus(() => Loc.F("Meetings.Status.Failed", ex.Message));
            if (handover is null)
                capture.Discard();
            else
                handover.Dispose();
            if (history is not null && Interlocked.CompareExchange(ref _historySession, null, history) == history)
                _ = history.AbandonAsync();
            AbandonLiveSpeakers(speakers);
            MeetingActive = false;
            _sessionOffset = default;
            return false;
        }
        finally
        {
            MeetingStarting = false;
        }
    }

    private async Task<bool> EnsureModelForMeetingAsync()
    {
        try
        {
            var deadline = Task.Delay(MeetingModelWait);
            if (_modelInitializationTask is { } starting)
                await Task.WhenAny(starting, deadline);
            while ((IsModelLoading || IsModelDownloading) && !deadline.IsCompleted)
                await Task.Delay(200);
            if (_recognition.ModelState == ModelLifecycleState.Loaded)
                return true;
            // A meeting never starts a download: without a model on disk the sound is recorded and recognized later.
            if (ModelPathResolver.FindExistingModelPath(Settings) is null || deadline.IsCompleted)
                return false;
            await EnsureModelReadyAsync();
            return _recognition.ModelState == ModelLifecycleState.Loaded;
        }
        catch (Exception)
        {
            return false; // the model banner already says why
        }
    }

    private void NameMeetingRecording(LiveRecordingSession history, MeetingProgram program)
    {
        try
        {
            _recordings.Update(history.RecordingId, manifest =>
            {
                manifest.Title = $"{program.Name}, {history.StartedAt.LocalDateTime.ToString("d MMM HH:mm", Loc.Culture)}";
                manifest.MeetingProgram = program.Key;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            // The recording keeps its default name.
        }
    }

    // Feed thread: tell the detector now and then that the call can be heard.
    private void HearMeeting(float[] batch)
    {
        var now = Environment.TickCount64;
        if (now - _meetingHeardAt < 1000 || LiveSegmentTimer.LevelDb(batch) < -50)
            return;
        _meetingHeardAt = now;
        _scheduler.Post(() => _meetingSoundHeard?.Invoke());
    }

    private void SetMeetingCatchUp(CatchUpState state)
    {
        var was = _meetingCatchingUp;
        _meetingCatchingUp = state.CatchingUp;
        _translation.DraftsPaused = state.CatchingUp;
        if (Volatile.Read(ref _liveSpeakers) is { } speakers)
            speakers.CatchingUp = state.CatchingUp;

        if (state.CatchingUp && state.BehindSeconds > 0)
        {
            var behind = TimeSpan.FromSeconds(state.BehindSeconds);
            SetStatus(() => Loc.F("Meetings.Status.CatchingUp", $"{(int)behind.TotalMinutes}:{behind.Seconds:00}"));
        }
        else if (was && !state.CatchingUp && IsRecording && !IsCaptureMuted)
        {
            SetStatus(ListeningStatus, routine: true);
        }
    }

    /// <summary>Shows what is captured now without changing the setting.</summary>
    private void ShowSource(string source)
    {
        _isProjectingSettingsSnapshot = true;
        try
        {
            AudioSource = source;
        }
        finally
        {
            _isProjectingSettingsSnapshot = false;
        }
    }

    /// <summary>Recording stopped (UI thread): the overrides end, and missing text is left to History.</summary>
    partial void OnMeetingSessionStopped(Task<LiveRecordingOutcome?> saving)
    {
        _lastSaving = saving;
        if (!MeetingActive)
            return;
        var incomplete = _recognition.IsMeetingTextIncomplete;
        SetMeetingCatchUp(new CatchUpState(false, 0));
        MeetingActive = false;
        _sessionOffset = default;
        ShowSource(SettingsText.NormalizeAudioSource(Settings.AudioSource, PlatformUi.IsAndroidLayout));
        RaiseSpeakerViewChanged();
        if (incomplete)
            _ = RecognizeLaterAsync(saving);
        if (UnloadModelAfterMeeting)
            _ = UnloadAfterMeetingAsync(saving);
    }

    partial void OnMeetingRecordingChanged() => _meetingRecordingChanged?.Invoke();

    partial void OnMeetingUserTookOver()
    {
        if (MeetingActive)
            _meetingUserTookOver?.Invoke();
    }

    private async Task RecognizeLaterAsync(Task<LiveRecordingOutcome?> saving)
    {
        var outcome = await saving;
        var queued = false;
        if (outcome?.RecordingId is { } id && App.Services.GetService<ReprocessChain>() is { } chain)
        {
            try
            {
                chain.Enqueue([id], new ReprocessOptions { Rerecognize = true });
                queued = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or KeyNotFoundException)
            {
                Console.WriteLine($"[VoiceType.Uno] The meeting was not queued for recognition: {ex.Message}");
            }
        }

        _scheduler.Post(() => SetStatus(() => Loc.T(queued ? "Meetings.Status.TextLater" : "Meetings.Status.TextIncomplete")));
    }

    private async Task UnloadAfterMeetingAsync(Task<LiveRecordingOutcome?> saving)
    {
        await saving;
        await _recognition.StopAndCleanupAsync();
        _scheduler.Post(() =>
        {
            if (UnloadModelAfterMeeting && !IsRecording && !MeetingStarting)
                _recognition.UnloadModel();
        });
    }
}
