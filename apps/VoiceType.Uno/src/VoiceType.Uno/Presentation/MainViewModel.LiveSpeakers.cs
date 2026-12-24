using CommunityToolkit.Mvvm.ComponentModel;
using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Presentation.SettingsUi;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// Live speaker labels (design voicetype-uno-history §10.7, spike §8.1): while recording, the transcript shows
/// "● Speaker N · mm:ss" above the turns. The Core <see cref="LiveSpeakerSession"/> does the work on its own thread; this part owns
/// the session of the running recording, the snapshot the page draws, and what happens after Stop (store run r1, queue the offline run).
/// Nothing is shown while typing into another app, and the model is loaded only while a recording runs with the switch on.
/// </summary>
public sealed partial class MainViewModel
{
    // Like _historySession: set on the UI thread before capture starts, taken by the Stopped handler on the decode thread.
    private LiveSpeakerSession? _liveSpeakers;
    private LiveSpeakerSession? _viewedSpeakers; // the session whose snapshots the page shows (it outlives Stop until its labels are final)
    private LiveDiarizerOptions _liveOptions = new();
    private DiarizerModelRef? _liveModel;
    private VoiceType.Uno.Voices.LiveVoiceSession? _liveVoices; // voice library names of the running recording (opt-in), null otherwise

    /// <summary>What the transcript draws (UI thread). <see cref="LiveSpeakerSnapshot.Empty"/> when labels are off.</summary>
    [ObservableProperty]
    private LiveSpeakerSnapshot _liveSnapshot = LiveSpeakerSnapshot.Empty;

    private bool IsInjectingText => !MeetingActive && IsTextInjectionEnabled && IsTextInjectionAvailable;

    // Live translation by speaker turns (phase 1b). The router decides what the translation follows: the turns of the labels while the
    // transcript card shows them, the plain transcript text in every other case (labels off, manual input, text injection).
    private LiveTranslationRouter _turnRouter = null!;
    private IReadOnlyList<SpeechLib.Translation.TranslatedTurn> _translatedTurns = [];
    private bool _flushTranslationAfterLabels;

    /// <summary>What the translation card draws while it follows the turns: the transcript's turns with their translated text.</summary>
    [ObservableProperty]
    private LiveSpeakerSnapshot _translationSnapshot = LiveSpeakerSnapshot.Empty;

    /// <summary>The translation card shows turns with speaker headers (same condition as the transcript card, with translation on).</summary>
    public bool IsTranslationTurnsVisible => IsTranslationEnabled && IsSpeakerViewVisible;

    public bool IsTranslationPlainVisible => !IsTranslationTurnsVisible;

    private void InitializeTurnTranslation()
    {
        _turnRouter = new LiveTranslationRouter(_translation, () => IsTranslationEnabled, () => IsManualInputEnabled, () => IsInjectingText);
        _translation.TurnsChanged += turns => _scheduler.Post(() =>
        {
            _translatedTurns = turns;
            RebuildTranslationView();
        });
    }

    private void RebuildTranslationView() =>
        TranslationSnapshot = _turnRouter.UsesTurns ? LiveTurnTranslation.ToView(LiveSnapshot, _translatedTurns) : LiveSpeakerSnapshot.Empty;

    /// <summary>Skips what is already in the transcript (translation switched on mid-session, the Clear button).</summary>
    private void StartTranslationFromCurrent()
    {
        if (_turnRouter.CurrentTurns() is { } turns)
            _translation.StartFromTurns(turns);
        else
            _translation.StartFrom(FloatingText ?? "");
    }

    /// <summary>The recording ended (final result): the translation finishes its last sentences, after the labels are final when it follows them.</summary>
    private void FlushTranslationAtEnd()
    {
        if (!IsTranslationEnabled)
            return;
        // The labels decide the last phrases only after Stop (the diarizer is flushed): flushing now would translate them as one pending turn.
        if (_turnRouter.UsesTurns && IsRecording)
            _flushTranslationAfterLabels = true;
        else
            _ = _translation.FlushAsync();
    }

    /// <summary>The labels are final (UI thread): the translation takes the final turns and finishes.</summary>
    private void CompleteTurnTranslation()
    {
        _turnRouter.Refresh();
        RebuildTranslationView();
        if (!_flushTranslationAfterLabels)
            return;
        _flushTranslationAfterLabels = false;
        if (IsTranslationEnabled)
            _ = _translation.FlushAsync();
    }

    /// <summary>The switch exists on this platform (not on phones) and the app has a speaker service.</summary>
    public bool IsLiveSpeakerLabelsOffered =>
        SpeakerSettings.LiveLabelsAvailable(PlatformUi.IsAndroidLayout) && App.Services.GetService<ILiveDiarizerFactory>() is not null;

    /// <summary>Settings &gt; Speakers &gt; Live speaker labels; the same value the History settings page edits.</summary>
    public bool IsLiveSpeakerLabelsEnabled
    {
        get => Settings.History.Speakers.LiveLabels;
        set
        {
            if (Settings.History.Speakers.LiveLabels == value)
                return;
            Persist(s => s.History.Speakers.LiveLabels = value);
            OnPropertyChanged();
        }
    }

    /// <summary>Re-reads the switch (it may have been changed on the History settings page while this page was cached).</summary>
    public void RefreshLiveSpeakerLabelsSwitch() => OnPropertyChanged(nameof(IsLiveSpeakerLabelsEnabled));

    /// <summary>The transcript shows turns with speaker headers instead of the plain text field.</summary>
    public bool IsSpeakerViewVisible => LiveSnapshot.IsViewVisible(IsManualInputEnabled, IsInjectingText);

    public bool IsPlainTranscriptVisible => !IsSpeakerViewVisible;

    /// <summary>"Speaker labels paused…" banner of the lag fallback (and the failure variant).</summary>
    public bool IsSpeakerBannerVisible => IsSpeakerViewVisible && LiveSnapshot.State is LiveLabelState.Paused or LiveLabelState.Failed;

    public string SpeakerBannerText => LiveSnapshot.State switch
    {
        LiveLabelState.Paused => Loc.T("Main.Speakers.PausedBanner"),
        LiveLabelState.Failed => Loc.T("Main.Speakers.FailedBanner"),
        _ => "",
    };

    /// <summary>Title of the transcript card: "Transcript", or "Transcript · 3 speakers" while labels run.</summary>
    public string TranscriptTitle
    {
        get
        {
            if (!IsSpeakerViewVisible)
                return TranscriptHeader;
            return LiveSnapshot switch
            {
                { SpeakerCount: > 0 } s => Loc.Plural("Main.Transcript.HeaderSpeakers", s.SpeakerCount),
                { State: LiveLabelState.Loading } => Loc.T("Main.Transcript.HeaderSpeakersLoading"),
                _ => TranscriptHeader,
            };
        }
    }

    partial void OnLiveSnapshotChanged(LiveSpeakerSnapshot value)
    {
        _turnRouter?.OnSnapshot(value);
        RaiseSpeakerViewChanged();
    }

    private void RaiseSpeakerViewChanged()
    {
        if (_turnRouter is not null)
        {
            _turnRouter.Refresh();
            RebuildTranslationView();
        }
        OnPropertyChanged(nameof(IsTranslationTurnsVisible));
        OnPropertyChanged(nameof(IsTranslationPlainVisible));
        OnPropertyChanged(nameof(IsSpeakerViewVisible));
        OnPropertyChanged(nameof(IsPlainTranscriptVisible));
        OnPropertyChanged(nameof(IsSpeakerBannerVisible));
        OnPropertyChanged(nameof(SpeakerBannerText));
        OnPropertyChanged(nameof(TranscriptTitle));
    }

    /// <summary>
    /// Starts the labels of a recording that is about to begin: when the switch is on, the model is installed and nothing is typed
    /// into another app. Returns null otherwise (and also when the model cannot be found: no labels, never an error for dictation).
    /// </summary>
    private LiveSpeakerSession? BeginLiveSpeakers()
    {
        try
        {
            var settings = _settingsStore.Snapshot();
            var speakers = settings.History.Speakers;
            if (!speakers.LiveLabels || !SpeakerSettings.LiveLabelsAvailable(PlatformUi.IsAndroidLayout)
                || IsInjectingText || _recognition.RecognizerInfo is not { } recognizer
                || recognizer.SampleRate != DiarizationConfig.SampleRate
                || App.Services.GetService<IDiarizerFactory>() is not { } finder || App.Services.GetService<ILiveDiarizerFactory>() is not { } live
                || finder.Find(speakers.ModelFolder) is not { } model)
            {
                _viewedSpeakers = null;
                _scheduler.Post(() => LiveSnapshot = LiveSpeakerSnapshot.Empty);
                return null;
            }

            _liveModel = model;
            _liveOptions = new LiveDiarizerOptions { Threads = speakers.EffectiveThreads(isPhone: false) };
            var embedder = LiveEmbeddingProbeSwitch.TryCreate(settings);
            // Voice library names (opt-in): its probe replaces the internal measurement probe, and the live view reads the names.
            VoiceType.Uno.Voices.LiveSpeakerNames.Current = null;
            _liveVoices = VoiceType.Uno.Voices.LiveVoiceSession.TryStart(
                App.Services.GetService<VoiceType.Uno.Voices.VoiceService>(),
                App.Services.GetRequiredService<VoiceType.Uno.Voices.IVoiceEmbedderFactory>(), speakers.Voices, settings.Language);
            var stage = new LiveDiarizationStage(model, live, new LiveDiarizationOptions { Diarizer = _liveOptions });
            var session = new LiveSpeakerSession(
                new LiveSpeakerSessionSettings(recognizer.SampleRate, recognizer.UtteranceCommits, recognizer.CommitLagSeconds),
                stage, _liveVoices?.Probe ?? (embedder is null ? null : new LiveChannelEmbeddingProbe(embedder)));
            _viewedSpeakers = session;
            session.Changed += snapshot => _scheduler.Post(() =>
            {
                if (ReferenceEquals(_viewedSpeakers, session))
                    LiveSnapshot = snapshot;
            });
            _scheduler.Post(() => LiveSnapshot = new LiveSpeakerSnapshot(LiveLabelState.Loading, [], "", 0));
            session.Start();
            return session;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] Live speaker labels did not start: {ex.Message}");
            return null;
        }
    }

    /// <summary>The recording's taps: the History session and the live labels, each optional.</summary>
    private IRecognitionTap? ComposeTap(LiveRecordingSession? history, LiveSpeakerSession? live)
    {
        if (live is null)
            return history;
        var taps = new List<IRecognitionTap>();
        if (history is not null)
            taps.Add(history);
        taps.Add(new LiveSpeakerTap(live));
        return new CompositeRecognitionTap(taps, (tap, ex) =>
        {
            if (tap is LiveRecordingSession)
                _scheduler.Post(() => SetStatus(() => Loc.F("Services.Recognition.HistoryCaptureStopped", ex.Message)));
            else
                _scheduler.Post(() => SetStatus(() => Loc.F("Main.Speakers.Stopped", ex.Message)));
        });
    }

    /// <summary>Clears the labelled view together with the text (the Clear button).</summary>
    private void ClearLiveSpeakerView()
    {
        if (Volatile.Read(ref _liveSpeakers) is { } running)
            running.ClearView();
        else
            LiveSnapshot = LiveSpeakerSnapshot.Empty;
    }

    /// <summary>The recording did not start after all: drops the labels without a result.</summary>
    private void AbandonLiveSpeakers(LiveSpeakerSession? session)
    {
        if (session is null || Interlocked.CompareExchange(ref _liveSpeakers, null, session) != session)
            return;
        _viewedSpeakers = null;
        _scheduler.Post(() => LiveSnapshot = LiveSpeakerSnapshot.Empty);
        _ = Task.Run(session.Dispose);
    }

    /// <summary>
    /// After Stop: waits for the diarizer to finish, stores the live run (r1) with the layer of v1 when the recording was saved, queues the
    /// offline run when the labels were partial or the settings ask for it, and unloads the model. Runs off the UI thread.
    /// </summary>
    private async Task FinishLiveSpeakersAsync(LiveSpeakerSession live, Task<LiveRecordingOutcome?> saving)
    {
        LiveSpeakerOutcome? outcome = null;
        try
        {
            var liveTask = live.CompleteAsync();
            var saved = await saving.ConfigureAwait(false);
            outcome = await liveTask.ConfigureAwait(false);

            SavedLiveRun? run = null;
            if (saved?.RecordingId is { } recordingId && _liveModel is { } model)
            {
                run = await Task.Run(() =>
                {
                    try
                    {
                        var saved = LiveRunSaver.Save(_recordings, recordingId, outcome, model, _liveOptions, DiarizeJobWorker.CurrentApp());
                        if (saved is not null)
                            _liveVoices?.SaveInto(recordingId, saved.RunId); // the names the screen showed (voice library, opt-in)
                        return saved;
                    }
                    catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or KeyNotFoundException or UnauthorizedAccessException)
                    {
                        Console.WriteLine($"[VoiceType.Uno] The live speaker run was not saved: {ex.Message}");
                        return null;
                    }
                }).ConfigureAwait(false);
            }

            if (saved?.RecordingId is { } id)
                QueueAfterLiveLabels(id, outcome, run is not null);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] Live speaker labels ended with an error: {ex.Message}");
        }
        finally
        {
            live.Dispose(); // the model is unloaded by now (the stage unloads it when it completes)
            _scheduler.Post(CompleteTurnTranslation); // after the final snapshot, which was posted by CompleteAsync
        }
    }

    /// <summary>The rule of <see cref="LiveFollowUpPolicy"/>: the offline run, the ordinary automation, or nothing.</summary>
    private void QueueAfterLiveLabels(string recordingId, LiveSpeakerOutcome? outcome, bool runSaved)
    {
        if (App.Services.GetService<ISpeakerService>() is not { } speakers)
            return;
        var history = _settingsStore.Current.History;
        switch (LiveFollowUpPolicy.Decide(outcome, runSaved, history.Speakers, history.Reprocess))
        {
            case LiveFollowUp.OfflineRun:
                if (_recordings.Get(recordingId)?.Manifest.CurrentVersion is { } version)
                    speakers.EnqueueDiarize(recordingId, version, runNow: false);
                break;
            case LiveFollowUp.Automation:
                SpeakerAutomation.TryEnqueueAfterSave(speakers, App.Services.GetService<ReprocessChain>(), _recordings, recordingId, history,
                    OperatingSystem.IsAndroid());
                break;
        }
    }
}

/// <summary>INTERNAL measurement switch of phase 3: <c>VOICETYPE_LIVE_EMBED_PROBE=1</c> also embeds each channel's speech while labels run. Never on for users.</summary>
internal static class LiveEmbeddingProbeSwitch
{
    public static IChannelEmbedder? TryCreate(AppSettings settings)
    {
        if (Environment.GetEnvironmentVariable("VOICETYPE_LIVE_EMBED_PROBE") != "1")
            return null;
        try
        {
            var found = DiarizationModels.FindEmbeddingModel(settings);
            return found is null ? null : new SpeakerEmbedderAdapter(SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = found.Folder }));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] Embedding probe unavailable: {ex.Message}");
            return null;
        }
    }
}
