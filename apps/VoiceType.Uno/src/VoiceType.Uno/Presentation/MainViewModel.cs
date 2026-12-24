using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using SpeechLib.ModelDownload;
using SpeechLib.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VoiceType.Hotkeys;
using VoiceType.Hotkeys.XdgPortal;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Presentation.SettingsUi;
using VoiceType.Uno.Services;
using VoiceType.Uno.Services.Platform;
using VoiceType.Uno.Services.Platform.Linux;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// Main dictation ViewModel (start/stop, mute, model lifecycle, text injection
/// toggle, language); depends on platform abstractions instead of Win32 services.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly RecognitionService _recognition;
    private readonly SettingsStore _settingsStore;
    private readonly ModelDownloadManager _downloads;
    private IGlobalHotkeyService _hotkeys;
    private readonly IPlatformTextInjector _textInjector;
    private readonly ITrayIndicator _tray;
    private readonly TranslationService _translation;
    private readonly IUiScheduler _scheduler;
    private readonly IRecordingKeepAlive _keepAlive;
    private readonly RecordingStore _recordings;
    private readonly JobQueue _jobs;
    private readonly HistoryMaintenance _historyMaintenance;

    // The History recording of the running session. Set on the UI thread before capture
    // starts; taken (exchanged to null) by the Stopped handler on the decode thread.
    private LiveRecordingSession? _historySession;

    // "Saved to History · Open" snackbar: hides itself after a few seconds.
    private static readonly TimeSpan SavedSnackbarDuration = TimeSpan.FromSeconds(8);
    private readonly IUiTimer _savedSnackbarTimer;

    // Session timer: drives the "Rec mm:ss" pill and the recording notification. The
    // scheduler only offers one-shot timers, so each tick re-arms it while recording.
    private static readonly TimeSpan SessionTickInterval = TimeSpan.FromSeconds(1);
    private readonly IUiTimer _sessionTimer;
    private readonly Stopwatch _sessionClock = new();
    private bool _isKeepAliveStarted;

    private static string ReadyStatus() => Loc.T("Main.Status.Ready");
    private static string ListeningStatus() => Loc.T("Main.Status.Listening");
    private static string MutedStatus() => Loc.T("Main.Status.Muted");

    // Status lines that only echo the recording state, which the pill already shows, are "routine";
    // anything else (errors, "download a model" hints) is surfaced under the top bar.
    private bool _isRoutineStatus = true;

    // The singleton outlives a language change: each formatted text keeps how it was made, so
    // OnUiLanguageChanged can produce it again in the new language.
    private Func<string>? _statusSource = ReadyStatus;
    private Func<string>? _modelStatusSource = () => Loc.T("Main.Model.NoneLoaded");
    private Func<string>? _translationStatusSource = () => Loc.T("Main.Translation.Off");
    private Func<string> _historySummarySource = () => Loc.T("Main.Menu.HistorySummary");

    // Speech-to-transcript merging (throttled partials, manual-input hand-off, "speech
    // continues after the text already in the field") lives in the coordinator; this
    // class only projects its result into FloatingText.
    private readonly TranscriptCoordinator _transcript;

    /// <summary>
    /// The live settings instance. Always read through the store so a replaced instance
    /// can never be observed here.
    /// </summary>
    private AppSettings Settings => _settingsStore.Current;

    private int _toggleHotkeyId;
    private int _muteHotkeyId;
    private int _injectTextHotkeyId;

    // Applying a settings snapshot is serialized (one at a time, newest wins) by the
    // gate plus the version counter; _isProjectingSettingsSnapshot suppresses the
    // per-property persistence handlers while the snapshot is written onto the
    // observable properties, because the snapshot path persists once.
    private readonly SemaphoreSlim _settingsApplyGate = new(1, 1);
    private int _settingsApplyVersion;
    private bool _isProjectingSettingsSnapshot;

    private Task? _modelInitializationTask;

    // A meeting recording (MainViewModel.Meetings.cs, desktop heads): its overrides hold while it is starting or running.
    private bool MeetingStarting { get; set; }
    private bool MeetingActive { get; set; }
    private TimeSpan _sessionOffset;

    partial void OnMeetingSessionStopped(Task<LiveRecordingOutcome?> saving);
    partial void OnMeetingRecordingChanged();
    partial void OnMeetingUserTookOver();

    // "Loading model" is derived from the jobs that prepare the model (open scopes) and the recognizer's own state, never
    // stored: a job that ends early or throws can no longer leave Record dead (see ModelPreparationTracker).
    private readonly ModelPreparationTracker _modelPreparation = new();

    public MainViewModel(
        RecognitionService recognition,
        SettingsStore settingsStore,
        ModelDownloadManager downloads,
        IGlobalHotkeyService hotkeys,
        IPlatformTextInjector textInjector,
        ITrayIndicator tray,
        TranslationService translation,
        IUiScheduler scheduler,
        IRecordingKeepAlive keepAlive,
        RecordingStore recordings,
        JobQueue jobs,
        HistoryMaintenance historyMaintenance)
    {
        _recognition = recognition;
        _settingsStore = settingsStore;
        _downloads = downloads;
        _hotkeys = hotkeys;
        _textInjector = textInjector;
        _tray = tray;
        _translation = translation;
        _scheduler = scheduler;
        _keepAlive = keepAlive;
        _recordings = recordings;
        _jobs = jobs;
        _historyMaintenance = historyMaintenance;
        _sessionTimer = scheduler.CreateOneShotTimer(SessionTickInterval, OnSessionTick);
        _savedSnackbarTimer = scheduler.CreateOneShotTimer(SavedSnackbarDuration, () => IsSavedSnackbarVisible = false);
        _transcript = new TranscriptCoordinator(scheduler, () => FloatingText ?? "");

        InitializeTurnTranslation();
        _selectedLanguage = Settings.Language;
        _audioSource = SettingsText.NormalizeAudioSource(Settings.AudioSource, PlatformUi.IsAndroidLayout);
        ConfigureTextInjector(Settings);
        IsTextInjectionEnabled = Settings.IsTextInjectionEnabled;
        IsAutoScrollEnabled = Settings.IsAutoScrollEnabled;
        AlwaysOnTop = Settings.AlwaysOnTop;
        IsTranslationEnabled = Settings.TranslationEnabled;
        _translationTargetLanguage = Settings.TranslationTargetLanguage;
        _translation.SetTargetLanguage(Settings.TranslationTargetLanguage);
        _translation.SetAdditionalSystemPrompt(Settings.TranslationSystemPrompt);
        _translation.SetComputeBackend(Settings.TranslationComputeBackend);
        _translation.SetSourceLanguage(Settings.Language);

        // The coordinator owns the ordering rules; this class mirrors the composed text
        // and reacts to a committed final result.
        _transcript.TextChanged += text =>
        {
            FloatingText = text;
            _turnRouter.OnText(text); // plain text, unless the translation follows the speaker turns
        };
        _transcript.FinalCommitted += text =>
        {
            // Committed text was typed while recording; this pass only adds what is still missing
            // (the words flushed when recording stopped), never the whole text again.
            if (!string.IsNullOrEmpty(text))
                TypeStableText(text);

            FlushTranslationAtEnd();
        };

        _recognition.PartialResult += _transcript.OnPartialResult;
        _recognition.CommittedResult += text => _scheduler.Post(() => TypeStableText(text));
        _recognition.FinalResult += _transcript.OnFinalResult;
        _recognition.Stopped += () =>
        {
            // Raised on the decode thread after the last batch; the session is taken here
            // so a session started right after cannot be mistaken for this one.
            var historySession = Interlocked.Exchange(ref _historySession, null);
            var liveSpeakers = Interlocked.Exchange(ref _liveSpeakers, null);
            _scheduler.Post(() =>
            {
                IsRecording = false;
                SetStatus(ReadyStatus, routine: true);
                _tray.SetRecording(false);

                // The final result was posted before this, so the field holds the
                // finished text (plus whatever the user typed).
                var saving = historySession is not null
                    ? SaveHistorySessionAsync(historySession, FloatingText ?? "", liveLabels: liveSpeakers is not null)
                    : Task.FromResult<LiveRecordingOutcome?>(null);
                if (liveSpeakers is not null)
                    _ = FinishLiveSpeakersAsync(liveSpeakers, saving);
                OnMeetingSessionStopped(saving);
            });
        };
        _modelPreparation.Changed += () => _scheduler.Post(RefreshModelFlags);
        _recognition.ModelStateChanged += state => _scheduler.Post(() =>
        {
            RefreshModelFlags();
            SetModelStatus(() => state switch
            {
                ModelLifecycleState.Unloaded => Loc.T("Main.Model.NoneLoaded"),
                ModelLifecycleState.Loading => Loc.T("Main.Model.Loading"),
                ModelLifecycleState.Loaded => Loc.F("Main.Model.ReadyNamed", ModelDisplayName),
                ModelLifecycleState.Error => Loc.T("Main.Model.LoadError"),
                _ => ""
            });
            OnPropertyChanged(nameof(RecordButtonText));
        });
        _recognition.Error += exception => _scheduler.Post(() =>
            SetStatus(() => Loc.F("Main.Status.RecognitionError", exception.Message)));

        // Aggregated progress for the whole download queue (ASR + translation in
        // parallel) comes from the shared manager; the same events drive the
        // per-model status line under the model banner.
        _downloads.JobAdded += _ => _scheduler.Post(RefreshQueueProgress);
        _downloads.JobUpdated += job => _scheduler.Post(() =>
        {
            RefreshQueueProgress();
            ReportModelDownloadProgress(job);
        });
        _downloads.JobFinished += job => _scheduler.Post(() =>
        {
            RefreshQueueProgress();
            ReportModelDownloadProgress(job);
            RefreshModelUpgrade();
        });
        _downloads.JobRemoved += _ => _scheduler.Post(RefreshQueueProgress);

        // Global hotkeys: presses arrive via the HotkeyPressed event. On Linux
        // the XDG portal is swapped in asynchronously (consent dialog on first
        // run); on Windows RegisterHotKey is wired in the composition root.
        _hotkeys.HotkeyPressed += OnHotkeyPressed;

        // Tray indicator: register with the desktop environment; activation
        // (icon click) toggles recording like the main button.
        _tray.Activated += () => _scheduler.Post(() => _ = ToggleAsync());
        _ = RunInBackgroundAsync(_tray.InitializeAsync(), "Main.Status.TrayError");

        // Recording notification actions (Android foreground service; no-op elsewhere).
        // Raised on any thread, so both hop onto the UI thread first.
        _keepAlive.StopRequested += () => _scheduler.Post(StopRecording);
        _keepAlive.MuteToggleRequested += () => _scheduler.Post(ToggleMute);

        // Live translation: stream transcript deltas through the LiteRT-LM
        // server; translated text is displayed (and injectable) alongside the
        // original transcript.
        _translation.TranslationChanged += text => _scheduler.Post(() => TranslatedText = text);
        _translation.StatusChanged += status => _scheduler.Post(() => SetTranslationStatus(() => status));

        _ = RunInBackgroundAsync(InitializeHotkeysAsync(), "Main.Status.HotkeysError");

        RefreshModelBanners();
        SubscribeLlmModels();
        RefreshQueueProgress();

        // Recordings history: queue badge and the menu summary.
        PendingJobCount = _jobs.PendingCount;
        _jobs.Changed += () => _scheduler.Post(() => PendingJobCount = _jobs.PendingCount);
        _historyMaintenance.Problem += message => _scheduler.Post(() => SetStatus(() => message));
        _ = RunInBackgroundAsync(RefreshHistorySummaryAfterStartupAsync(), "Main.Status.HistoryError");

        if (StartInBackground)
        {
            SetModelStatus(() => Loc.T("Main.Model.NoneLoaded"));
        }
        else
        {
            IsModelLoading = true;
            SetModelStatus(() => Loc.T("Main.Model.Checking"));
            _modelInitializationTask = InitializeModelAsync();
        }

        // Raised on the UI thread; the pages are rebuilt, this singleton re-computes its texts.
        Loc.LanguageChanged += OnUiLanguageChanged;
    }

    /// <summary>Shows a status line; <paramref name="text"/> is kept so a language change can produce it again.</summary>
    private void SetStatus(Func<string> text, bool routine = false)
    {
        _statusSource = text;
        _isRoutineStatus = routine;
        StatusText = text();
        // The routine flag may change while the text stays the same.
        OnPropertyChanged(nameof(StatusNotice));
        OnPropertyChanged(nameof(IsStatusNoticeVisible));
    }

    /// <summary>Shows the model status line; <paramref name="text"/> is kept for a language change.</summary>
    private void SetModelStatus(Func<string> text)
    {
        _modelStatusSource = text;
        ModelStatusText = text();
    }

    /// <summary>Shows the translation status line; <paramref name="text"/> is kept for a language change.</summary>
    private void SetTranslationStatus(Func<string> text)
    {
        _translationStatusSource = text;
        TranslationStatusText = text();
    }

    /// <summary>
    /// The interface language changed (UI thread): every text this long-lived view model formatted is produced again
    /// in the new language, and the computed texts are re-read by their bindings.
    /// </summary>
    private void OnUiLanguageChanged()
    {
        if (_statusSource is { } status)
            StatusText = status();
        if (_modelStatusSource is { } model)
            ModelStatusText = model();
        if (_translationStatusSource is { } translation)
            TranslationStatusText = translation();
        HistorySummary = _historySummarySource();
        SavedSnackbarText = Loc.T("Main.Snackbar.Saved");
        RefreshQueueProgress();
        RefreshModelBanners();

        OnPropertyChanged(nameof(RecordButtonText));
        OnPropertyChanged(nameof(RecordCaption));
        OnPropertyChanged(nameof(StatePillText));
        OnPropertyChanged(nameof(ModeSummary));
        OnPropertyChanged(nameof(TranscriptHeader));
        OnPropertyChanged(nameof(TranscriptTitle));
        OnPropertyChanged(nameof(QueueSummary));
        OnPropertyChanged(nameof(StatusNotice));
        OnPropertyChanged(nameof(AudioSourceLabel));
        OnPropertyChanged(nameof(AudioSourceChipName));
        OnPropertyChanged(nameof(AudioSourceOptions));
        UpdateKeepAliveNotice();
    }

    private async Task InitializeHotkeysAsync()
    {
        var service = _hotkeys;

        // On Linux, connect the XDG GlobalShortcuts portal in the background and
        // swap it in place of the startup Null object.
        if (!service.IsAvailable && OperatingSystem.IsLinux())
        {
            var xdg = await XdgGlobalShortcutsService.TryCreateAsync().ConfigureAwait(false);
            if (xdg is not null)
            {
                _hotkeys = xdg;
                xdg.HotkeyPressed += OnHotkeyPressed;
                service = xdg;
            }
        }

        if (!service.IsAvailable)
            return;

        if (!string.IsNullOrWhiteSpace(Settings.ToggleHotkey))
            _toggleHotkeyId = await service.RegisterAsync(Settings.ToggleHotkey).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(Settings.MuteHotkey))
            _muteHotkeyId = await service.RegisterAsync(Settings.MuteHotkey).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(Settings.InjectTextHotkey))
            _injectTextHotkeyId = await service.RegisterAsync(Settings.InjectTextHotkey).ConfigureAwait(false);

        // A chord another app already owns (or one the OS refuses) comes back as 0: Settings › Keyboard shortcuts shows it.
        var failed = new List<(HotkeyAction, string)>();
        if (!string.IsNullOrWhiteSpace(Settings.ToggleHotkey) && _toggleHotkeyId <= 0)
            failed.Add((HotkeyAction.ToggleRecording, Settings.ToggleHotkey.Trim()));
        if (!string.IsNullOrWhiteSpace(Settings.MuteHotkey) && _muteHotkeyId <= 0)
            failed.Add((HotkeyAction.ToggleMute, Settings.MuteHotkey.Trim()));
        if (!string.IsNullOrWhiteSpace(Settings.InjectTextHotkey) && _injectTextHotkeyId <= 0)
            failed.Add((HotkeyAction.InjectText, Settings.InjectTextHotkey.Trim()));
        FailedHotkeys = failed;
        _scheduler.Post(() => HotkeyRegistrationChanged?.Invoke());
    }

    /// <summary>Shortcuts that could not be registered at the last registration (taken by another app, or refused by the OS).</summary>
    public IReadOnlyList<(HotkeyAction Action, string Chord)> FailedHotkeys { get; private set; } = [];

    /// <summary>Raised on the UI thread after the global hotkeys were (re)registered.</summary>
    public event Action? HotkeyRegistrationChanged;

    private static bool HotkeysEqual(AppSettings a, AppSettings b) =>
        string.Equals(a.ToggleHotkey, b.ToggleHotkey, StringComparison.Ordinal)
        && string.Equals(a.MuteHotkey, b.MuteHotkey, StringComparison.Ordinal)
        && string.Equals(a.InjectTextHotkey, b.InjectTextHotkey, StringComparison.Ordinal);

    /// <summary>
    /// Runs a fire-and-forget startup task, reporting failures on the status line
    /// instead of leaving an unobserved task exception behind.
    /// </summary>
    /// <param name="errorKey">The status text of a failure, one placeholder for the message ("Tray indicator error: {0}").</param>
    private async Task RunInBackgroundAsync(Task task, string errorKey)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _scheduler.Post(() => SetStatus(() => Loc.F(errorKey, ex.Message)));
        }
    }

    // Registrations run one at a time: two interleaved unregister/register rounds would register a chord twice and report it as taken.
    private readonly SemaphoreSlim _hotkeyGate = new(1, 1);

    private async Task ReregisterHotkeysAsync()
    {
        await _hotkeyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_hotkeys.IsAvailable)
                await _hotkeys.UnregisterAllAsync().ConfigureAwait(false);

            _toggleHotkeyId = 0;
            _muteHotkeyId = 0;
            _injectTextHotkeyId = 0;

            await InitializeHotkeysAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _scheduler.Post(() => SetStatus(() => Loc.F("Main.Status.HotkeyError", ex.Message)));
        }
        finally
        {
            _hotkeyGate.Release();
        }
    }

    /// <summary>
    /// Settings › Keyboard shortcuts records a new combination: while it listens, the global shortcuts are released so pressing
    /// a combination that is registered right now reaches the field instead of running its action. Resuming registers them again.
    /// </summary>
    public async Task SetHotkeysSuspendedAsync(bool suspended)
    {
        if (!suspended)
        {
            await ReregisterHotkeysAsync().ConfigureAwait(false);
            return;
        }

        await _hotkeyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_hotkeys.IsAvailable)
                await _hotkeys.UnregisterAllAsync().ConfigureAwait(false);
            _toggleHotkeyId = 0;
            _muteHotkeyId = 0;
            _injectTextHotkeyId = 0;
        }
        catch (Exception ex)
        {
            _scheduler.Post(() => SetStatus(() => Loc.F("Main.Status.HotkeyError", ex.Message)));
        }
        finally
        {
            _hotkeyGate.Release();
        }
    }

    /// <summary>
    /// Persists a single settings change. Every write goes through the store, which owns
    /// the live settings instance and serializes the file writes.
    /// </summary>
    private void Persist(Action<AppSettings> mutate) =>
        _settingsStore.Post(mutate, ex => _scheduler.Post(() => SetStatus(() => Loc.F("Main.Status.SettingsError", ex.Message))));

    // Tail of the injection queue: every Inject continues the previous one.
    private Task _injectTail = Task.CompletedTask;

    private readonly LiveTextFeed _liveText = new();

    /// <summary>
    /// Types what is new in the recognizer's committed text into the focused window. Runs on the UI thread, in the
    /// order the text was committed. Nothing is typed (and the text is not typed later) while injection is off, manual
    /// input is on, or the focus is inside VoiceType itself: a typed space or Enter would press its focused button.
    /// </summary>
    private void TypeStableText(string stableText)
    {
        var canType = !MeetingActive
            && IsTextInjectionEnabled
            && IsTextInjectionAvailable
            && !_transcript.IsManualInputEnabled
            && _textInjector.IsFocusedWindowForeign();

        var delta = _liveText.Next(stableText, canType);
        if (delta.Length > 0)
            InjectOffUiThread(delta);
    }

    /// <summary>
    /// Text is typed key by key into the focused window, which takes a while for a long
    /// sentence. Run it off the UI thread so the transcript stays responsive, and chain
    /// the calls so consecutive sentences reach the target in the order they were
    /// recognized instead of racing on the thread pool.
    /// </summary>
    private void InjectOffUiThread(string text) =>
        _injectTail = _injectTail.ContinueWith(_ =>
        {
            try
            {
                _textInjector.Inject(text);
            }
            catch (Exception ex)
            {
                _scheduler.Post(() => SetStatus(() => Loc.F("Main.Status.InjectionError", ex.Message)));
            }
        }, TaskScheduler.Default);

    private void OnHotkeyPressed(int id)
    {
        if (id > 0 && id == _toggleHotkeyId)
            _scheduler.Post(() => _ = ToggleAsync());
        else if (id > 0 && id == _muteHotkeyId)
            _scheduler.Post(ToggleMute);
        else if (id > 0 && id == _injectTextHotkeyId)
            _scheduler.Post(() =>
            {
                // Pressed with another app focused: type the whole current transcript there.
                if (!string.IsNullOrEmpty(FloatingText) && _textInjector.IsFocusedWindowForeign())
                    InjectOffUiThread(FloatingText);
            });
    }

    [ObservableProperty]
    private string _statusText = Loc.T("Main.Status.Ready");

    [ObservableProperty]
    private string _floatingText = "";

    /// <summary>
    /// Manual keyboard input mode for the transcript field. Off by default
    /// (read-only transcript driven by speech). When on, the field is editable
    /// and typed text is fed to the translator instead of speech results.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTranscriptReadOnly))]
    private bool _isManualInputEnabled;

    /// <summary>Transcript field is read-only unless manual input mode is on.</summary>
    public bool IsTranscriptReadOnly => !IsManualInputEnabled;

    /// <summary>
    /// While manual input is on, feed the typed transcript to the translator so
    /// text entered by hand can be translated without dictation. When speech
    /// drives the transcript, PartialResult/FinalResult already feed it.
    /// </summary>
    partial void OnFloatingTextChanged(string value)
    {
        // Typed text continues the translation of what is already there; an emptied
        // field is fed too, so text typed afterwards is picked up from the start.
        if (IsManualInputEnabled && IsTranslationEnabled)
            _translation.Feed(value ?? "");
    }

    partial void OnIsManualInputEnabledChanged(bool value)
    {
        if (value)
            OnMeetingUserTookOver();

        // Typing during a recording makes the saved text an edit of what was recognized.
        if (value && Volatile.Read(ref _historySession) is { } historySession)
            historySession.UserTouched = true;

        // Switching between speech and typing keeps the translation: the text fed so
        // far is finished (its unfinished tail is translated as final) and whatever is
        // typed or dictated next is appended after it. Resetting here re-translated the
        // whole transcript from the beginning.
        if (IsTranslationEnabled)
            _ = _translation.FlushAsync();

        // Leaving manual input: dictation continues after the (possibly edited) text,
        // speech recognized while typing is not pasted in. Entering it keeps the text,
        // and the next recording appends to it instead of starting a clean field.
        _transcript.SetManualInput(value);
    }

    [ObservableProperty]
    private bool _isRecording;

    [ObservableProperty]
    private bool _isCaptureMuted;

    [ObservableProperty]
    private bool _isModelLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAsrModelBannerVisible), nameof(IsModelUpgradeBannerVisible))]
    private bool _isModelDownloading;

    [ObservableProperty]
    private bool _isModelReady;

    [ObservableProperty]
    private string _modelStatusText = Loc.T("Main.Model.NoneLoaded");

    /// <summary>
    /// Friendly name of the model the app is configured with: the catalog title
    /// ("Parakeet TDT 0.6B v3 — 4-bit (INT4)") when the folder is a known variant,
    /// otherwise the raw folder name.
    /// </summary>
    public string ModelDisplayName => DefaultAsrModel.Describe(Settings.SelectedModel);

    /// <summary>
    /// False while Parakeet is the active model: it detects the language itself, so the Recognition
    /// language choice would be silently ignored and is disabled.
    /// </summary>
    public bool IsLanguageChoiceAvailable =>
        ReprocessPlan.SupportsLanguageChoice(LiveRecordingMetadata.DetectFamily(Settings.ModelPath));

    public bool IsLanguageChoiceHintVisible => !IsLanguageChoiceAvailable;

    [ObservableProperty]
    private double _downloadProgress;

    // ── Download queue (parallel downloads, aggregate progress) ─────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQueueProgressVisible))]
    private bool _isQueueActive;

    [ObservableProperty]
    private double _queueProgressPercent;

    [ObservableProperty]
    private string _queueProgressText = "";

    public bool IsQueueProgressVisible => IsQueueActive;

    private int _activeDownloadCount;

    /// <summary>Badge on the menu's Downloads row.</summary>
    public int ActiveDownloadCount
    {
        get => _activeDownloadCount;
        private set => SetProperty(ref _activeDownloadCount, value);
    }

    // ── Model availability banners ──────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAsrModelBannerVisible), nameof(IsModelUpgradeBannerVisible))]
    private bool _isAsrModelMissing;

    [ObservableProperty]
    private string _asrModelBannerText = Loc.T("Main.Banner.AsrMissing");

    // While the model is already downloading, the queue progress row says so —
    // offering "Download" again would only confuse.
    public bool IsAsrModelBannerVisible => IsAsrModelMissing && !IsModelDownloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTranslationModelBannerVisible))]
    private bool _isTranslationModelMissing;

    [ObservableProperty]
    private string _translationModelBannerText = Loc.T("Main.Banner.GemmaMissing");

    [ObservableProperty]
    private bool _isAsrModelPartial;

    [ObservableProperty]
    private bool _isTranslationModelPartial;

    public bool IsTranslationModelBannerVisible => IsTranslationModelMissing && IsTranslationEnabled;

    private void RefreshQueueProgress()
    {
        var progress = DownloadProgressFormatter.DescribeQueue(_downloads.Totals);
        IsQueueActive = progress.IsActive;
        ActiveDownloadCount = _downloads.Totals.Active;
        QueueProgressPercent = progress.Percent;
        QueueProgressText = progress.Text;
    }

    /// <summary>Mirrors the running download into the model status line.</summary>
    private void ReportModelDownloadProgress(DownloadJob job)
    {
        var status = DownloadProgressFormatter.DescribeJob(job);
        if (status is null)
            return;

        DownloadProgress = job.Percent;
        SetModelStatus(() => DownloadProgressFormatter.DescribeJob(job) ?? status);
        OnPropertyChanged(nameof(RecordButtonText));
    }

    /// <summary>
    /// Re-reads which models are on disk and updates the "model missing" banners; called
    /// on return from the Models page, where models can be downloaded or deleted.
    /// </summary>
    public void RefreshModelBanners()
    {
        // Check the configured/asr path integrity so a broken or partially
        // downloaded model is reported as "re-download" rather than "missing".
        var asrPath = ModelPathResolver.FindExistingModelPath(Settings);
        var asrIntegrity = asrPath is not null
            ? ModelPathResolver.ModelIntegrity.Complete
            : ModelPathResolver.CheckIntegrity(Settings.ModelPath);
        IsAsrModelPartial = asrIntegrity == ModelPathResolver.ModelIntegrity.Broken;
        IsAsrModelMissing = asrIntegrity != ModelPathResolver.ModelIntegrity.Complete;
        AsrModelBannerText = asrIntegrity switch
        {
            ModelPathResolver.ModelIntegrity.Broken => Loc.T("Main.Banner.AsrBroken"),
            ModelPathResolver.ModelIntegrity.Missing => Loc.T("Main.Banner.AsrMissing"),
            _ => AsrModelBannerText
        };

        if (LlmModels is { } llm)
        {
            // The banner is about the language model that is selected, whichever size it is.
            var active = llm.Active;
            var partial = !active.IsInstalled
                && (File.Exists(active.LocalPath + ".part") || File.Exists(active.LocalPath + ".download"));
            IsTranslationModelPartial = partial;
            IsTranslationModelMissing = !active.IsInstalled;
            TranslationModelBannerText = partial
                ? LlmUiText.BannerPartial(active.Title)
                : LlmUiText.BannerMissing(active.Title);
            LlmSubtitle = LlmUiText.SideMenuSubtitle(active.Title);
        }
        else
        {
            IsTranslationModelPartial = !TranslationModelInfo.IsDownloaded && TranslationModelInfo.HasPartialDownload;
            IsTranslationModelMissing = !TranslationModelInfo.IsDownloaded;
            TranslationModelBannerText = IsTranslationModelPartial
                ? Loc.T("Main.Banner.GemmaPartial")
                : Loc.T("Main.Banner.GemmaMissing");
            LlmSubtitle = Loc.T("Main.Menu.LlmSubtitle");
        }

        OnPropertyChanged(nameof(IsTranslationModelBannerVisible));
        RefreshModelUpgrade();

        // A download adopted into the settings changes the configured model.
        OnPropertyChanged(nameof(ModelDisplayName));
        OnPropertyChanged(nameof(IsLanguageChoiceAvailable));
        OnPropertyChanged(nameof(IsLanguageChoiceHintVisible));
    }

    /// <summary>Enqueues the ASR model download into the shared queue (force re-download when partial).</summary>
    public void EnqueueAsrModelDownload()
    {
        var layout = ModelStorageLayout.Resolve(Settings);
        var request = CreateAsrModelRequest(layout);

        if (IsAsrModelPartial)
        {
            DeleteModelFolder(request.TargetDirectory);
            if (string.Equals(Settings.SelectedModel, DefaultAsrModel.FolderName, StringComparison.OrdinalIgnoreCase))
                DeleteModelFolder(DefaultAsrModel.FolderPath(layout)); // damaged, and another model takes its place
        }

        var job = _downloads.Enqueue(request);
        _ = job.Completion.ContinueWith(
            _ => _scheduler.Post(() => _ = AdoptDownloadedModelAsync(job, layout.Root)),
            TaskScheduler.Default);
    }

    /// <summary>
    /// Points the app at a freshly downloaded model. Runs on the UI thread and hands the
    /// change to the settings store, so it cannot be lost to a concurrent write.
    /// </summary>
    private async Task AdoptDownloadedModelAsync(DownloadJob job, string modelsRoot)
    {
        if (job.State != DownloadJobState.Completed || job.ResultPath is null)
            return;

        try
        {
            await _settingsStore.MutateAsync(s =>
            {
                s.ModelsRootPath = modelsRoot;
                s.SelectedModel = Path.GetFileName(job.ResultPath);
                s.ModelPath = job.ResultPath;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _scheduler.Post(() => SetStatus(() => Loc.F("Main.Status.SettingsError", ex.Message)));
            return;
        }

        _scheduler.Post(RefreshModelBanners);
    }

    /// <summary>The language-model service, or null when this build has none (E2B-only behaviour).</summary>
    private static ILlmModelService? LlmModels => App.Services.GetService<ILlmModelService>();

    /// <summary>Side-menu subtitle under "Live translation": the active language model.</summary>
    [ObservableProperty]
    private string _llmSubtitle = Loc.T("Main.Menu.LlmSubtitle");

    private bool _llmSubscribed;

    /// <summary>Keeps the banners and the subtitle in step when the model changes or a download finishes.</summary>
    private void SubscribeLlmModels()
    {
        if (_llmSubscribed || LlmModels is not { } llm)
            return;

        _llmSubscribed = true;
        var wasMissing = !llm.Active.IsInstalled;
        llm.Changed += () => _scheduler.Post(() =>
        {
            RefreshModelBanners();
            var missing = !llm.Active.IsInstalled;
            if (wasMissing && !missing)
                _translation.UpdateBackend(TranslationService.BackendKind.Native);
            wasMissing = missing;
        });
    }

    /// <summary>Downloads the active language model (the shared queue; force re-download when partial).</summary>
    public void EnqueueTranslationModelDownload()
    {
        if (LlmModels is { } llm)
        {
            llm.StartDownload(llm.Active);
            return;
        }

        if (IsTranslationModelPartial)
            TranslationModelInfo.DeleteDownloaded();

        var job = _downloads.Enqueue(TranslationModelInfo.CreateRequest());
        _ = job.Completion.ContinueWith(
            _ => _scheduler.Post(() =>
            {
                RefreshModelBanners();
                if (job.State == DownloadJobState.Completed)
                    _translation.UpdateBackend(TranslationService.BackendKind.Native);
            }),
            TaskScheduler.Default);
    }

    /// <summary>Removes an installed model folder (repair of a broken download).</summary>
    private static void DeleteModelFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort — the download reports the real problem.
        }
    }

    [ObservableProperty]
    private bool _isTextInjectionEnabled;

    [ObservableProperty]
    private bool _isAutoScrollEnabled;

    [ObservableProperty]
    private string _selectedLanguage;

    [ObservableProperty]
    private bool _alwaysOnTop;

    /// <summary>What is captured: <c>Mic</c>, <c>Loopback</c> or <c>Mix</c> (the stored value, normalized for the platform).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AudioSourceLabel))]
    [NotifyPropertyChangedFor(nameof(AudioSourceGlyph))]
    [NotifyPropertyChangedFor(nameof(AudioSourceChipName))]
    private string _audioSource;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTranslationVisible))]
    private bool _isTranslationEnabled;

    [ObservableProperty]
    private string _translatedText = "";

    [ObservableProperty]
    private string _translationStatusText = Loc.T("Main.Translation.Off");

    [ObservableProperty]
    private string _translationTargetLanguage = "ru";

    public bool IsTranslationVisible => IsTranslationEnabled;

    // ── Audio source chip (main screen): shows the source and, where there is a choice, switches it ──

    /// <summary>The sources the platform offers (Android: the microphone only).</summary>
    public IReadOnlyList<SettingsOption> AudioSourceOptions => SettingsText.AudioSourceOptions(PlatformUi.IsAndroidLayout);

    /// <summary>False where only one source exists: the chip then just says what is captured.</summary>
    public bool IsAudioSourceSwitchable => SettingsText.HasAudioSourceChoice(PlatformUi.IsAndroidLayout);

    public string AudioSourceLabel => SettingsText.AudioSourceChipTitle(AudioSource, PlatformUi.IsAndroidLayout);

    public string AudioSourceChipName => SettingsText.AudioSourceChipName(AudioSource, PlatformUi.IsAndroidLayout);

    /// <summary>Which icon the chip shows; <c>AudioSourceIcons</c> draws it (microphone, speaker, or both side by side).</summary>
    public AudioSourceGlyph AudioSourceGlyph => SettingsText.AudioSourceGlyphOf(AudioSource, PlatformUi.IsAndroidLayout);

    /// <summary>
    /// A pick in the chip menu. Saved like a Settings change; while recording the capture moves to the new source on the
    /// fly (<see cref="SwitchLiveSourceAsync"/>): same recording, same transcript, no stop.
    /// </summary>
    public void SelectAudioSource(string value)
    {
        var normalized = SettingsText.NormalizeAudioSource(value, PlatformUi.IsAndroidLayout);
        if (string.Equals(AudioSource, normalized, StringComparison.Ordinal))
            return;
        AudioSource = normalized;
        OnMeetingUserTookOver();
    }

    partial void OnAudioSourceChanged(string value)
    {
        if (_isProjectingSettingsSnapshot)
            return;

        Persist(s => s.AudioSource = value);
        if (_recognition.IsRunning)
            _ = SwitchLiveSourceAsync(value);
    }

    /// <summary>
    /// Moves the running capture to <paramref name="source"/> without stopping the recording. A source that cannot be started
    /// leaves capture where it was: the choice is taken back and the reason is shown. When nothing records, the source
    /// is just used at the next start.
    /// </summary>
    private async Task SwitchLiveSourceAsync(string source)
    {
        if (!Enum.TryParse<CaptureMode>(source, out var mode))
            return;

        CaptureSwitchResult result;
        try
        {
            result = await _recognition.SwitchSourceAsync(mode).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = new CaptureSwitchResult(CaptureSwitchOutcome.Refused, _recognition.ActiveSource, ex);
        }

        if (result.Outcome != CaptureSwitchOutcome.Refused)
            return;

        var active = result.Active.ToString();
        var android = PlatformUi.IsAndroidLayout;
        _scheduler.Post(() =>
        {
            // The choice is only taken back if the user has not picked something else in the meantime. Setting the
            // property saves the old source; the switch back is a no-op, that source is the one running.
            if (string.Equals(AudioSource, source, StringComparison.Ordinal))
                AudioSource = active;
            var reason = result.Error?.Message;
            SetStatus(() => Loc.F("Main.Status.SourceSwitchFailed",
                SettingsText.AudioSourceTitle(source, android), reason, SettingsText.AudioSourceTitle(active, android)));
        });
    }

    partial void OnIsTranslationEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsTranslationModelBannerVisible));
        if (_isProjectingSettingsSnapshot)
            return;

        Persist(s => s.TranslationEnabled = value);
        if (!value)
        {
            _translation.Reset();
            TranslatedText = "";
            return;
        }

        // Translate from now on only; "Translate all" covers the text already on screen.
        StartTranslationFromCurrent();

        // Warm up the translation engine in the background as soon as it's enabled.
        _ = _translation.EnsureConnectedAsync();
    }

    partial void OnTranslationTargetLanguageChanged(string value)
    {
        if (_isProjectingSettingsSnapshot)
            return;

        Persist(s => s.TranslationTargetLanguage = value);
        _translation.SetTargetLanguage(value);
    }

    public IReadOnlyList<string> LanguageOptions => SettingsText.LanguageCodes;

    /// <summary>Translation targets: real languages only ("auto" is a recognition option, not a target).</summary>
    public IReadOnlyList<string> TranslationLanguageOptions { get; } =
        SpeechLib.Translation.TranslationLanguages.All.Select(l => l.Code).ToList();

    // ── Main screen projections (formatting rules live in VoiceType.Uno.Core) ──

    public RecordingPhase RecordingPhase => RecordingStatusFormatter.GetPhase(
        IsModelDownloading, IsModelLoading, IsRecording, IsCaptureMuted);

    /// <summary>Accessible name of the Record button (it shows an icon only).</summary>
    public string RecordButtonText => RecordingStatusFormatter.GetButtonName(RecordingPhase);

    /// <summary>Caption under the Record button.</summary>
    public string RecordCaption => RecordingStatusFormatter.GetCaption(RecordingPhase);

    public Symbol RecordSymbol => RecordingStatusFormatter.GetGlyph(RecordingPhase) == RecordGlyph.Stop
        ? Symbol.Stop
        : Symbol.Microphone;

    /// <summary>State pill in the top bar: "Ready", "Rec 12:34", "Muted 12:34", …</summary>
    public string StatePillText => RecordingStatusFormatter.GetPillText(RecordingPhase, SessionElapsed);

    /// <summary>Subtitle under the title: model · language · → target · Inject.</summary>
    public string ModeSummary => ModeSummaryFormatter.Format(
        ModelDisplayName,
        SelectedLanguage,
        IsTranslationEnabled ? TranslationTargetLanguage : null,
        IsTextInjectionEnabled && IsTextInjectionAvailable);

    /// <summary>False on platforms that cannot type into other apps; hides the mode.</summary>
    public bool IsTextInjectionAvailable => _textInjector.CanInject;

    public string TranscriptHeader => IsManualInputEnabled ? Loc.T("Main.Transcript.HeaderEditing") : Loc.T("Main.Transcript.Header");

    /// <summary>Errors and hints from <see cref="StatusText"/>; empty for routine recording states.</summary>
    public string StatusNotice => _isRoutineStatus ? "" : StatusText;

    public bool IsStatusNoticeVisible => StatusNotice.Length > 0;

    /// <summary>Keeps the derived display properties in step with their inputs.</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(IsRecording):
            case nameof(IsCaptureMuted):
            case nameof(IsModelLoading):
            case nameof(IsModelDownloading):
                OnPropertyChanged(nameof(RecordingPhase));
                OnPropertyChanged(nameof(RecordButtonText));
                OnPropertyChanged(nameof(RecordCaption));
                OnPropertyChanged(nameof(RecordSymbol));
                OnPropertyChanged(nameof(StatePillText));
                break;
            case nameof(ModelDisplayName):
            case nameof(SelectedLanguage):
            case nameof(IsTranslationEnabled):
            case nameof(TranslationTargetLanguage):
            case nameof(IsTextInjectionEnabled):
                OnPropertyChanged(nameof(ModeSummary));
                UpdateKeepAliveNotice();
                if (e.PropertyName is nameof(IsTextInjectionEnabled) or nameof(IsTranslationEnabled))
                    RaiseSpeakerViewChanged();
                break;
            case nameof(IsManualInputEnabled):
                OnPropertyChanged(nameof(TranscriptHeader));
                RaiseSpeakerViewChanged();
                break;
            case nameof(StatusText):
                OnPropertyChanged(nameof(StatusNotice));
                OnPropertyChanged(nameof(IsStatusNoticeVisible));
                break;
        }
    }

    [RelayCommand]
    private async Task ToggleAsync()
    {
        if (IsRecording && IsCaptureMuted)
        {
            _recognition.SetMuted(false);
            IsCaptureMuted = false;
            SetStatus(ListeningStatus, routine: true);
            return;
        }

        if (IsRecording)
        {
            _recognition.Stop();
            return;
        }

        if (IsModelLoading || IsModelDownloading || MeetingStarting)
            return;

        if (_recognition.ModelState != ModelLifecycleState.Loaded)
        {
            try
            {
                await EnsureModelReadyAsync();
            }
            catch (Exception ex)
            {
                SetStatus(() => Loc.F("Main.Status.ModelLoadError", ex.Message));
                return;
            }
        }

        // A new recording starts with an empty field only when the setting asks for it
        // and the user has not been in manual input since the last recording; text typed
        // or kept in manual mode stays and the new speech is appended after it. The
        // coordinator clears the field through TextChanged, which also feeds the
        // translator with the emptied text.
        _transcript.BeginRecordingSession(Settings.ClearTextOnModelOrSessionChange);
        _liveText.BeginSession();

        var historySession = await BeginHistorySessionAsync();
        Volatile.Write(ref _historySession, historySession);
        var liveSpeakers = BeginLiveSpeakers();
        Volatile.Write(ref _liveSpeakers, liveSpeakers);
        try
        {
            await _recognition.StartAsync(Settings, ComposeTap(historySession, liveSpeakers));
            IsRecording = true;
            if (historySession?.AudioWarning is { } audioWarning)
                SetStatus(() => audioWarning);
            else
                SetStatus(ListeningStatus, routine: true);
            _tray.SetRecording(true);
        }
        catch (Exception ex)
        {
            SetStatus(() => Loc.F("Main.Status.Error", ex.Message));
            IsRecording = false;
            if (Interlocked.CompareExchange(ref _historySession, null, historySession) == historySession && historySession is not null)
                _ = historySession.AbandonAsync();
            AbandonLiveSpeakers(liveSpeakers);
        }
    }

    // ── Recordings history ──────────────────────────────────────────────────

    /// <summary>
    /// Opens the History recording for a session that is about to start, or returns null
    /// when History is off for it (disabled, or an Inject dictation that is excluded).
    /// Modes are taken now: the save decision follows the session START (design §5.7).
    /// </summary>
    private async Task<LiveRecordingSession?> BeginHistorySessionAsync(DateTimeOffset? meetingStart = null)
    {
        var settings = _settingsStore.Snapshot();
        if (meetingStart is not null)
            settings.AudioSource = nameof(CaptureMode.Mix); // the snapshot only: what the meeting capture records
        var plan = LiveRecordingPlan.Decide(
            settings.History,
            injectText: IsInjectingText,
            translation: IsTranslationEnabled);
        // A meeting whose model did not load is still recorded (16 kHz, as captured).
        var recognizer = _recognition.RecognizerInfo ?? (meetingStart is null ? null : new LiveRecognizerInfo(
            settings.ModelPath, LiveRecordingMetadata.DetectFamily(settings.ModelPath), VoiceType.Uno.Meetings.EarlyCapture.SampleRate, false, 0, []));
        if (!plan.Save || recognizer is null)
            return null;

        var fieldAtStart = FloatingText ?? "";
        var manualInput = IsManualInputEnabled;
        try
        {
            // Startup recovery must have finished, or it would finalize this new folder.
            await _historyMaintenance.Recovered;
            var session = await Task.Run(() => LiveRecordingSession.Start(_recordings, settings, recognizer, plan, meetingStart, meetingStart is not null));
            session.FieldAtStart = fieldAtStart;
            session.UserTouched = manualInput;
            return session;
        }
        catch (Exception ex)
        {
            _scheduler.Post(() => SetStatus(() => Loc.F("Main.Status.HistoryNotSaving", ex.Message)));
            return null;
        }
    }

    /// <summary>Writes the finished session to History off the UI thread, then shows the snackbar.</summary>
    private async Task<LiveRecordingOutcome?> SaveHistorySessionAsync(LiveRecordingSession session, string fieldAtEnd, bool liveLabels = false)
    {
        LiveRecordingOutcome outcome;
        try
        {
            outcome = await Task.Run(() => session.FinishAsync(fieldAtEnd)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _scheduler.Post(() => SetStatus(() => Loc.F("Main.Status.HistorySaveError", ex.Message)));
            return null;
        }

        // Gemma title as a low-priority job (only with History › Titles by Gemma on and the model installed).
        if (outcome.RecordingId is { } savedId)
            HistoryLlmJobs.TryEnqueueAutoTitleAfterSave(_jobs, savedId, _settingsStore.Current.History, Services.Jobs.GemmaAvailability.IsInstalled);
        // Chat preparation: map-reduce summaries of a long recording, shared with chat (same toggle).
        if (outcome.RecordingId is { } preparedId)
            HistoryLlmJobs.TryEnqueueSummarizeAfterSave(_jobs, _recordings, preparedId, _settingsStore.Current.History, Services.Jobs.GemmaAvailability.IsInstalled);
        // [speakers] Speaker detection in the background (Speakers.AutoAfterStop = Best; the model must be installed), or the
        // whole Reprocess chain when Reprocess.AutoNew is on. Never throws; does nothing when the model is missing.
        // With live labels the follow-up (store r1, offline run or not) is decided after the live stage has finished (FinishLiveSpeakersAsync).
        if (!liveLabels && outcome.RecordingId is { } labelledId && App.Services.GetService<ISpeakerService>() is { } speakers)
            SpeakerAutomation.TryEnqueueAfterSave(speakers, App.Services.GetService<ReprocessChain>(), _recordings, labelledId,
                _settingsStore.Current.History, OperatingSystem.IsAndroid());

        _scheduler.Post(() =>
        {
            if (outcome.Warning is { } warning)
                SetStatus(() => warning);
            if (outcome.RecordingId is { } id)
                ShowSavedSnackbar(id);
        });
        await RefreshHistorySummaryAsync().ConfigureAwait(false);
        return outcome;
    }

    [ObservableProperty]
    private bool _isSavedSnackbarVisible;

    [ObservableProperty]
    private string _savedSnackbarText = Loc.T("Main.Snackbar.Saved");

    /// <summary>Recording the snackbar's Open button navigates to.</summary>
    public string? LastSavedRecordingId { get; private set; }

    private void ShowSavedSnackbar(string recordingId)
    {
        LastSavedRecordingId = recordingId;
        SavedSnackbarText = Loc.T("Main.Snackbar.Saved");
        IsSavedSnackbarVisible = true;
        _savedSnackbarTimer.Stop();
        _savedSnackbarTimer.Start();
    }

    /// <summary>Hides the snackbar and returns the recording to open (Open button).</summary>
    public string? TakeSavedRecordingToOpen()
    {
        _savedSnackbarTimer.Stop();
        IsSavedSnackbarVisible = false;
        return LastSavedRecordingId;
    }

    [RelayCommand]
    private void DismissSavedSnackbar()
    {
        _savedSnackbarTimer.Stop();
        IsSavedSnackbarVisible = false;
    }

    /// <summary>Queued / waiting / running / paused history jobs (menu badge).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQueueBadgeVisible))]
    [NotifyPropertyChangedFor(nameof(QueueSummary))]
    private int _pendingJobCount;

    public bool IsQueueBadgeVisible => PendingJobCount > 0;

    /// <summary>Menu > Import audio files exists on this head (desktop heads: the service is registered there only).</summary>
    public bool IsAudioImportAvailable => VoiceType.Uno.Presentation.Import.AudioImportUi.IsAvailable;

    public string QueueSummary => PendingJobCount == 0
        ? Loc.T("Main.Menu.QueueSummary.None")
        : Loc.Plural("Main.Menu.QueueSummary.Count", PendingJobCount);

    /// <summary>Second line of the History menu entry ("12 recordings").</summary>
    [ObservableProperty]
    private string _historySummary = Loc.T("Main.Menu.HistorySummary");

    private async Task RefreshHistorySummaryAfterStartupAsync()
    {
        await _historyMaintenance.Recovered.ConfigureAwait(false);
        await RefreshHistorySummaryAsync().ConfigureAwait(false);
    }

    /// <summary>Recounts the recordings in the background (menu opened, recording saved).</summary>
    public async Task RefreshHistorySummaryAsync()
    {
        try
        {
            var count = await Task.Run(() => _recordings.LoadAll().Recordings.Count).ConfigureAwait(false);
            Func<string> text = () => count == 0
                ? Loc.T("Main.Menu.HistorySummary.None")
                : Loc.Plural("Main.Menu.HistorySummary.Count", count);
            _scheduler.Post(() => SetHistorySummary(text));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _scheduler.Post(() => SetHistorySummary(() => Loc.T("Main.Menu.HistorySummary.Unavailable")));
        }
    }

    private void SetHistorySummary(Func<string> text)
    {
        _historySummarySource = text;
        HistorySummary = text();
    }

    /// <summary>Stops the session outright (notification Stop), even while muted.</summary>
    private void StopRecording()
    {
        if (IsRecording)
            _recognition.Stop();
    }

    [RelayCommand]
    private void ToggleMute()
    {
        if (!IsRecording) return;
        var muted = !IsCaptureMuted;
        _recognition.SetMuted(muted);
        IsCaptureMuted = muted;
        OnMeetingUserTookOver();
        SetStatus(muted ? MutedStatus : ListeningStatus, routine: true);
    }

    /// <summary>Translates the whole current transcript (live translation otherwise starts when it is switched on).</summary>
    [RelayCommand]
    private async Task TranslateAll()
    {
        if (!IsTranslationEnabled || string.IsNullOrWhiteSpace(FloatingText))
            return;

        try
        {
            if (_turnRouter.CurrentTurns() is { } turns)
                await _translation.TranslateAllTurnsAsync(turns);
            else
                await _translation.TranslateAllAsync(FloatingText);
        }
        catch (Exception ex)
        {
            SetTranslationStatus(() => Loc.F("Main.Translation.Error", ex.Message));
        }
    }

    [RelayCommand]
    private void Copy()
    {
        if (!string.IsNullOrEmpty(FloatingText))
            _textInjector.CopyToClipboard(FloatingText);
    }

    /// <summary>
    /// Empties the transcript through the coordinator, like a manual edit, so a running
    /// session continues into the empty field. The translation of the cleared text goes too.
    /// </summary>
    [RelayCommand]
    private void Clear()
    {
        if (Volatile.Read(ref _historySession) is { } historySession)
            historySession.UserTouched = true;
        OnMeetingUserTookOver();
        ClearLiveSpeakerView();
        _transcript.Clear();
        if (!IsTranslationEnabled)
            return;

        _translation.Reset();
        TranslatedText = "";
        StartTranslationFromCurrent();
    }

    // ── Recording session: timer + keep-alive ───────────────────────────────
    // Every stop path (button, notification, hotkey, capture error, model reload)
    // ends in IsRecording = false, so the session is tied to that property.

    partial void OnIsRecordingChanged(bool value)
    {
        if (value)
            BeginSession();
        else
            EndSession();
        OnModelUpgradeRecordingChanged(value);
        OnMeetingRecordingChanged();
    }

    partial void OnIsCaptureMutedChanged(bool value) => UpdateKeepAliveNotice();

    private void BeginSession()
    {
        _sessionClock.Restart();
        _sessionTimer.Start();

        try
        {
            _keepAlive.Start(CreateRecordingNotice());
            _isKeepAliveStarted = true;
        }
        catch (Exception ex)
        {
            // Recording still works in the foreground; only background capture is lost.
            SetStatus(() => Loc.F("Main.Status.BackgroundUnavailable", ex.Message));
        }
    }

    private void EndSession()
    {
        _sessionTimer.Stop();
        _sessionClock.Reset();

        // A new session starts unmuted; the recognizer would keep its mute flag otherwise.
        if (IsCaptureMuted)
        {
            _recognition.SetMuted(false);
            IsCaptureMuted = false;
        }

        if (!_isKeepAliveStarted)
            return;

        _isKeepAliveStarted = false;
        try
        {
            _keepAlive.Stop();
        }
        catch (Exception ex)
        {
            SetStatus(() => Loc.F("Main.Status.NotificationError", ex.Message));
        }
    }

    private void OnSessionTick()
    {
        if (!IsRecording)
            return;

        OnPropertyChanged(nameof(StatePillText));
        UpdateKeepAliveNotice();
        _sessionTimer.Start();
    }

    private void UpdateKeepAliveNotice()
    {
        if (!_isKeepAliveStarted)
            return;

        try
        {
            _keepAlive.Update(CreateRecordingNotice());
        }
        catch (Exception ex)
        {
            SetStatus(() => Loc.F("Main.Status.NotificationError", ex.Message));
        }
    }

    private RecordingNotice CreateRecordingNotice() => new(
        RecordingStatusFormatter.GetNoticeTitle(IsCaptureMuted),
        ModeSummary,
        IsCaptureMuted);

    partial void OnIsTextInjectionEnabledChanged(bool value) =>
        Persist(s => s.IsTextInjectionEnabled = value);

    partial void OnIsAutoScrollEnabledChanged(bool value) =>
        Persist(s => s.IsAutoScrollEnabled = value);

    partial void OnAlwaysOnTopChanged(bool value) =>
        Persist(s => s.AlwaysOnTop = value);

    partial void OnSelectedLanguageChanged(string value)
    {
        if (_isProjectingSettingsSnapshot)
            return;

        Persist(s => s.Language = value);
        _translation.SetSourceLanguage(value);
        if (_recognition.ModelState == ModelLifecycleState.Loaded)
            _ = Task.Run(() => _recognition.SetLanguage(value));
    }

    public AppSettings CreateSettingsSnapshot() => _settingsStore.Snapshot();

    public async Task ApplySettingsAsync(AppSettings newSettings)
    {
        var version = Interlocked.Increment(ref _settingsApplyVersion);
        await _settingsApplyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (version != Volatile.Read(ref _settingsApplyVersion))
                return;

            var previousSettings = Settings;
            ModelPathResolver.ApplyExistingModelPath(newSettings);
            await _settingsStore.ReplaceAsync(newSettings).ConfigureAwait(false);

            // The snapshot mutates observable properties and the banners read the same
            // state, so both run on the UI thread.
            _scheduler.Post(() =>
            {
                ProjectSettingsSnapshot(newSettings);
                RefreshModelBanners();
                OnPropertyChanged(nameof(ModelDisplayName));
                OnPropertyChanged(nameof(IsLanguageChoiceAvailable));
                OnPropertyChanged(nameof(IsLanguageChoiceHintVisible));
            });
            // Settings apply at once now, so only a real shortcut change re-registers the global hotkeys.
            if (!HotkeysEqual(previousSettings, newSettings))
                _ = ReregisterHotkeysAsync();
            // The MCP server (desktop heads) follows its switch and port at once; a no-op while they are unchanged.
            ApplyMcpSettings(newSettings);
            MeetingSettingsApplied?.Invoke(newSettings);

            var previousModelPath = _recognition.LoadedModelPath;
            var newModelPath = ModelPathResolver.FindExistingModelPath(newSettings) ?? newSettings.ModelPath;
            // A compute change (CPU / graphics card) reloads the model too: the provider is chosen when the session is created.
            var modelChanged = !PathsEqual(previousModelPath, newModelPath)
                || (_recognition.ModelState == ModelLifecycleState.Loaded
                    && !string.Equals(
                        SettingsText.NormalizeCompute(previousSettings.ExecutionProvider),
                        SettingsText.NormalizeCompute(newSettings.ExecutionProvider),
                        StringComparison.Ordinal));
            var audioSourceChanged = !string.Equals(
                previousSettings.AudioSource,
                newSettings.AudioSource,
                StringComparison.OrdinalIgnoreCase);

            if (modelChanged)
            {
                await ReloadModelAsync(newSettings, newModelPath, version).ConfigureAwait(false);
                return;
            }

            await Task.Run(() => _recognition.ApplyRuntimeSettings(newSettings)).ConfigureAwait(false);
            // The source changes on the fly: no stop, the recording carries on.
            if (audioSourceChanged && _recognition.IsRunning)
                await SwitchLiveSourceAsync(SettingsText.NormalizeAudioSource(newSettings.AudioSource, PlatformUi.IsAndroidLayout)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _scheduler.Post(() => SetStatus(() => Loc.F("Main.Status.SettingsError", ex.Message)));
        }
        finally
        {
            _settingsApplyGate.Release();
        }
    }

    private async Task InitializeModelAsync()
    {
        try
        {
            await EnsureModelReadyAsync().ConfigureAwait(false);
            if (!Settings.FirstRunCompleted)
                await _settingsStore.MutateAsync(s => s.FirstRunCompleted = true).ConfigureAwait(false);

            _scheduler.Post(() =>
            {
                RefreshModelFlags();
                SetModelStatus(() => Loc.T("Main.Model.Ready"));
                if (Settings.AutoStartRecognition && !StartInBackground && !IsRecording && !MeetingStarting)
                    _ = ToggleAsync();
            });
        }
        catch (Exception ex)
        {
            _scheduler.Post(() =>
            {
                RefreshModelFlags();
                SetModelStatus(() => Loc.F("Main.Model.Unavailable", ex.Message));
                SetStatus(() => Loc.T("Main.Status.ReadyNoModel"));
            });
        }
    }

    /// <summary>
    /// Recomputes "model loading" and "model ready" from the open preparation jobs and the recognizer's state. UI thread.
    /// </summary>
    private void RefreshModelFlags()
    {
        var state = _recognition.ModelState;
        var (loading, ready) = ModelPreparationTracker.Flags(
            _modelPreparation.IsActive, state == ModelLifecycleState.Loading, state == ModelLifecycleState.Loaded);
        IsModelLoading = loading;
        IsModelReady = ready;
    }

    private async Task EnsureModelReadyAsync()
    {
        // Open for the whole job, so a download that fails or a load that throws cannot leave Record disabled.
        using var preparation = _modelPreparation.Begin();
        try
        {
            var modelPath = ModelPathResolver.FindExistingModelPath(Settings);
            if (modelPath is null)
            {
                // First start: the answer to the language question decides which model is the best one.
                await Task.WhenAny(Localization.LanguagePrompt.Answered, Task.Delay(LanguageAnswerWait)).ConfigureAwait(false);
                SetModelPreparationState(true, () => Loc.T("Main.Download.Job"));
                var layout = ModelStorageLayout.Resolve(Settings);

                // Enqueue into the shared download manager and await this job's
                // completion. Aggregate progress shows on the main window.
                var job = _downloads.Enqueue(CreateAsrModelRequest(layout));
                modelPath = await job.Completion.ConfigureAwait(false);

                await _settingsStore.MutateAsync(s =>
                {
                    s.ModelsRootPath = layout.Root;
                    s.SelectedModel = Path.GetFileName(modelPath);
                    s.ModelPath = modelPath;
                }).ConfigureAwait(false);
            }
            else if (ModelPathResolver.ApplyExistingModelPath(Settings))
            {
                // The discovered path differed from the stored one; persist it so the next
                // start is a plain read.
                await _settingsStore.SaveAsync().ConfigureAwait(false);
            }

            _scheduler.Post(RefreshModelBanners);
            SetModelPreparationState(false, () => Loc.T("Main.Model.Loading"));
            await _recognition.LoadModelAsync(Settings).ConfigureAwait(false);
            if (_recognition.ModelState != ModelLifecycleState.Loaded)
                throw new InvalidOperationException(Loc.T("Main.Model.NotLoaded"));
        }
        finally
        {
            _scheduler.Post(() => IsModelDownloading = false);
        }
    }

    private async Task ReloadModelAsync(AppSettings settings, string? modelPath, int version)
    {
        // Open until this method returns by any path (superseded by a newer change, no model, a failed load).
        using var preparation = _modelPreparation.Begin();
        _scheduler.Post(() => SetModelStatus(() => Loc.T("Main.Model.Reloading")));

        await _recognition.StopAndCleanupAsync().ConfigureAwait(false);
        if (version != Volatile.Read(ref _settingsApplyVersion))
            return;

        _scheduler.Post(() => IsRecording = false);
        _recognition.UnloadModel();
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            _scheduler.Post(() => SetModelStatus(() => Loc.T("Main.Model.NoneSelected")));
            return;
        }

        settings.ModelPath = modelPath;
        await _recognition.LoadModelAsync(settings).ConfigureAwait(false);
        // The recognizer call takes the operation gate; keep it off the calling thread.
        await Task.Run(() => _recognition.ApplyRuntimeSettings(settings)).ConfigureAwait(false);
    }

    private async Task RestartCaptureAsync(AppSettings settings, int version)
    {
        var wasRecording = _recognition.IsRunning;
        await _recognition.StopAndCleanupAsync().ConfigureAwait(false);
        if (version != Volatile.Read(ref _settingsApplyVersion))
            return;

        _scheduler.Post(() =>
        {
            IsRecording = false;
            IsCaptureMuted = false;
        });

        if (!wasRecording)
            return;

        // The restarted recognizer begins a new session text; queued before Start so it
        // runs ahead of the first result, which is dispatched the same way. The previous
        // capture was saved to History on Stopped; the restarted one is a new recording.
        _scheduler.Post(() =>
        {
            _transcript.StartNewSpeechSegment();
            _liveText.BeginSession();
        });
        var historySession = await BeginHistorySessionAsync().ConfigureAwait(false);
        Volatile.Write(ref _historySession, historySession);
        var liveSpeakers = BeginLiveSpeakers();
        Volatile.Write(ref _liveSpeakers, liveSpeakers);
        try
        {
            await _recognition.StartAsync(settings, ComposeTap(historySession, liveSpeakers));
        }
        catch
        {
            if (Interlocked.CompareExchange(ref _historySession, null, historySession) == historySession && historySession is not null)
                _ = historySession.AbandonAsync();
            AbandonLiveSpeakers(liveSpeakers);
            throw;
        }
        _scheduler.Post(() =>
        {
            IsRecording = true;
            SetStatus(ListeningStatus, routine: true);
            _tray.SetRecording(true);
        });
    }

    /// <summary>
    /// Writes a whole settings snapshot onto the observable properties. Runs on the UI
    /// thread; the per-property persistence handlers are suppressed because the snapshot
    /// path persists once (see <see cref="_isProjectingSettingsSnapshot"/>).
    /// </summary>
    private void ProjectSettingsSnapshot(AppSettings settings)
    {
        _isProjectingSettingsSnapshot = true;
        try
        {
            if (!string.Equals(SelectedLanguage, settings.Language, StringComparison.Ordinal))
                SelectedLanguage = settings.Language;
            IsTextInjectionEnabled = settings.IsTextInjectionEnabled;
            IsAutoScrollEnabled = settings.IsAutoScrollEnabled;
            AlwaysOnTop = settings.AlwaysOnTop;
            AudioSource = MeetingActive && _recognition.IsRunning
                ? _recognition.ActiveSource.ToString()
                : SettingsText.NormalizeAudioSource(settings.AudioSource, PlatformUi.IsAndroidLayout);
            IsTranslationEnabled = settings.TranslationEnabled;
            TranslationTargetLanguage = settings.TranslationTargetLanguage;
            _translation.SetTargetLanguage(settings.TranslationTargetLanguage);
            _translation.SetSourceLanguage(settings.Language);
            _translation.SetAdditionalSystemPrompt(settings.TranslationSystemPrompt);
            _translation.UpdateServerUrl(settings.TranslationServerUrl);
            _translation.UpdateBackend(string.Equals(settings.TranslationBackend, "http", StringComparison.OrdinalIgnoreCase)
                ? TranslationService.BackendKind.Http
                : TranslationService.BackendKind.Native);
            _translation.SetComputeBackend(settings.TranslationComputeBackend);
            if (settings.TranslationEnabled)
                _ = _translation.EnsureConnectedAsync();

            ConfigureTextInjector(settings);
        }
        finally
        {
            _isProjectingSettingsSnapshot = false;
        }
    }

    /// <summary>Hands the Typing options (type or paste, paste shortcut) to the platform injector.</summary>
    private void ConfigureTextInjector(AppSettings settings)
    {
        _textInjector.Mode = SettingsText.InjectionModeOf(settings.TextInjectionMethod);
        _textInjector.PasteChord = SettingsText.NormalizePasteChord(settings.PasteChord);
    }

    private void SetModelPreparationState(bool downloading, Func<string> status)
    {
        _scheduler.Post(() =>
        {
            IsModelDownloading = downloading;
            SetModelStatus(status);
        });
    }

    private static bool PathsEqual(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
