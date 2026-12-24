using SpeechLib.Diarization;
using SpeechLib.Models;

namespace VoiceType.Uno.History;

/// <summary>What the labels are doing, as the main screen reports it.</summary>
public enum LiveLabelState
{
    /// <summary>No labels in this recording.</summary>
    Off,
    /// <summary>The speaker model is loading.</summary>
    Loading,
    /// <summary>Phrases are labelled as the diarizer covers them.</summary>
    Active,
    /// <summary>The diarizer could not keep up: the labels stopped and the offline run after Stop adds them.</summary>
    Paused,
    /// <summary>The model failed; no labels in this recording (the offline run after Stop still tries).</summary>
    Failed,
}

/// <summary>What the main screen shows while labels are on.</summary>
/// <param name="Turns">Committed phrases grouped under their speakers.</param>
/// <param name="Preview">The text still being recognized (never labelled).</param>
/// <param name="SpeakerCount">Distinct speakers named so far.</param>
public sealed record LiveSpeakerSnapshot(LiveLabelState State, IReadOnlyList<LiveSpeakerTurn> Turns, string Preview, int SpeakerCount)
{
    public static LiveSpeakerSnapshot Empty { get; } = new(LiveLabelState.Off, [], "", 0);

    /// <summary>
    /// The transcript (and the translation) show turns with speaker headers instead of plain text: labels are on, nothing is typed by hand or
    /// into another app, and there is something to show (or the labels stopped, which the banner explains).
    /// </summary>
    public bool IsViewVisible(bool manualInput, bool injectingText) =>
        State != LiveLabelState.Off && !manualInput && !injectingText
        && (Turns.Count > 0 || Preview.Length > 0 || State is LiveLabelState.Paused or LiveLabelState.Failed);
}

/// <summary>What the labels left behind when the recording stopped.</summary>
/// <param name="Result">The diarizer's result (turns, timeline, state).</param>
/// <param name="Lines">The labelled phrases as the view last showed them.</param>
public sealed record LiveSpeakerOutcome(LiveDiarizationResult Result, IReadOnlyList<LiveSpeakerLine> Lines)
{
    /// <summary>True when the live run is a full diarization of the recording (it can be stored as run <c>r1</c>).</summary>
    public bool IsComplete => Result.IsComplete;

    /// <summary>True when the labels are missing or partial and the offline job after Stop has to add them.</summary>
    public bool NeedsOfflineRun => !Result.IsComplete;
}

/// <summary>What <see cref="LiveSpeakerSession"/> needs to know about the recognizer.</summary>
public sealed record LiveSpeakerSessionSettings(int SampleRate, bool UtteranceCommits, double CommitLagSeconds, double OnsetLeadSeconds = 0.5);

/// <summary>
/// The live speaker labels of one recording (design §10.7): a copy of the History segment timer (same input, so the same phrases
/// at the same times as the saved v1), the <see cref="LiveDiarizationStage"/> and the <see cref="LiveSpeakerLabeler"/>.
/// The app feeds it from the recognition tap on the decode thread; <see cref="Changed"/> fires on the decode thread or the stage
/// thread (post to the UI before touching controls). It never throws into the recognition loop: a failing stage only changes the state.
/// </summary>
public sealed class LiveSpeakerSession : IDisposable
{
    private readonly LiveDiarizationStage _stage;
    private readonly LiveSegmentTimer _timer;
    private readonly LiveSpeakerLabeler _labeler = new();
    private readonly LiveChannelEmbeddingProbe? _probe;
    private readonly Lock _gate = new();
    private readonly int _sampleRate;

    private LiveSpeakerSnapshot _snapshot = LiveSpeakerSnapshot.Empty;
    private IReadOnlyList<LiveSpeakerLine> _lines = [];
    private string _preview = "";
    private double? _lastLevelDb;
    private int _firstVisibleIndex;
    private bool _started;
    private bool _completed;

    public LiveSpeakerSession(LiveSpeakerSessionSettings settings, LiveDiarizationStage stage, LiveChannelEmbeddingProbe? probe = null)
    {
        _stage = stage ?? throw new ArgumentNullException(nameof(stage));
        _probe = probe;
        _sampleRate = settings.SampleRate;
        _timer = new LiveSegmentTimer(settings.SampleRate, settings.UtteranceCommits, settings.CommitLagSeconds,
            onsetLeadSeconds: settings.OnsetLeadSeconds);
        _stage.StateChanged += _ => Refresh(final: false);
        _stage.Advanced += () =>
        {
            if (_stage.State == LiveStageState.Running)
                _probe?.OnFrontier(_stage.Timeline);
            Refresh(final: false);
        };
    }

    /// <summary>Raised when the snapshot changed.</summary>
    public event Action<LiveSpeakerSnapshot>? Changed;

    public LiveSpeakerSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public LiveStageState StageState => _stage.State;

    /// <summary>The audio comes faster than real time: the diarizer is waited for, not given up (<see cref="LiveDiarizationStage.Backpressure"/>).</summary>
    public bool CatchingUp
    {
        set => _stage.Backpressure = value;
    }

    /// <summary>Measurements of the embedding probe; null when it is off (always, for users).</summary>
    public LiveEmbeddingProbeStats? ProbeStats => _probe?.Stats;

    /// <summary>Starts loading the model (off the calling thread).</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started)
                return;
            _started = true;
        }
        _stage.Start();
    }

    // ── fed by the recognition tap (decode thread) ───────────────────────────────────────────────

    public void OnAudio(float[] batch)
    {
        _lastLevelDb = LiveSegmentTimer.LevelDb(batch);
        _probe?.OnAudio(batch);
        _stage.TryEnqueue(batch); // a refusal (paused, failed) shows through the stage state
    }

    public void OnStep(int samples, string? tail, string? committed, IReadOnlyList<WordTiming>? committedWords, bool continuesPrevious)
    {
        lock (_gate)
        {
            _timer.OnBatch(samples, tail, committed, _lastLevelDb, committedWords, continuesPrevious);
            _preview = LiveSegmentTimer.CleanText(tail);
        }
        Refresh(final: false);
    }

    public void OnFlush(string? committed, IReadOnlyList<WordTiming>? committedWords, bool continuesPrevious)
    {
        lock (_gate)
        {
            _timer.OnFlush(committed, committedWords, continuesPrevious);
            _preview = "";
        }
        Refresh(final: false);
    }

    /// <summary>Hides the phrases so far from the view (the Clear button); the saved recording is not affected.</summary>
    public void ClearView()
    {
        lock (_gate)
            _firstVisibleIndex = _timer.Segments.Count;
        Refresh(final: false);
    }

    /// <summary>
    /// The recognition loop ended: diarizes what is queued, flushes the diarizer, unloads the model, labels the remaining phrases.
    /// </summary>
    public async Task<LiveSpeakerOutcome> CompleteAsync()
    {
        var result = await _stage.CompleteAsync().ConfigureAwait(false);
        lock (_gate)
            _completed = true;
        Refresh(final: result.IsComplete);
        lock (_gate)
            return new LiveSpeakerOutcome(result, _lines);
    }

    /// <summary>The finished transcript of the live timer (the same segments the History version v1 gets).</summary>
    public IReadOnlyList<TranscriptSegment> Segments
    {
        get { lock (_gate) return _timer.Segments.ToList(); }
    }

    private void Refresh(bool final)
    {
        LiveSpeakerSnapshot snapshot;
        lock (_gate)
        {
            var stageState = _stage.State;
            var timeline = stageState is LiveStageState.Running or LiveStageState.Completed or LiveStageState.Paused
                ? _stage.Timeline
                : null;
            _lines = _labeler.Update(_timer.Segments, timeline, _stage.FrontierSeconds, final || stageState == LiveStageState.Completed,
                _stage.ArrivalOrder);

            var waiting = stageState is LiveStageState.Loading or LiveStageState.Running && !_completed;
            snapshot = new LiveSpeakerSnapshot(
                StateOf(stageState),
                LiveSpeakerTurns.Build(_lines, _firstVisibleIndex, waiting),
                _preview,
                _labeler.SpeakerCount);
            _snapshot = snapshot;
        }
        try { Changed?.Invoke(snapshot); }
        catch (Exception) { /* a listener must not break recognition */ }
    }

    private static LiveLabelState StateOf(LiveStageState state) => state switch
    {
        LiveStageState.Idle or LiveStageState.Loading => LiveLabelState.Loading,
        LiveStageState.Running or LiveStageState.Completed => LiveLabelState.Active,
        LiveStageState.Paused => LiveLabelState.Paused,
        LiveStageState.Failed => LiveLabelState.Failed,
        _ => LiveLabelState.Off,
    };

    public void Dispose()
    {
        _probe?.Dispose();
        _stage.Dispose();
    }
}
