using System.Collections.Concurrent;
using System.Diagnostics;
using SpeechLib.Diarization;

namespace VoiceType.Uno.History;

/// <summary>Where the live stage is.</summary>
public enum LiveStageState
{
    /// <summary>Created, not started.</summary>
    Idle,
    /// <summary>The model is being loaded; audio waits in the queue.</summary>
    Loading,
    /// <summary>Audio is being diarized.</summary>
    Running,
    /// <summary>The queue got longer than the limit: the stage stopped and unloaded the model; the offline run after Stop adds the labels.</summary>
    Paused,
    /// <summary>The diarizer was flushed at the end of the recording; the result is complete.</summary>
    Completed,
    /// <summary>The model could not be loaded or the diarizer threw.</summary>
    Failed,
}

/// <summary>What the stage produced.</summary>
/// <param name="State"><see cref="LiveStageState.Completed"/>, <see cref="LiveStageState.Paused"/> or <see cref="LiveStageState.Failed"/>.</param>
/// <param name="Turns">Finalized turns (all of them when completed; a prefix when paused).</param>
/// <param name="Timeline">The 10 ms probabilities (shared with the stage; the model is already unloaded).</param>
/// <param name="DurationSeconds">Audio the diarizer was fed.</param>
/// <param name="BusySeconds">Time the stage thread spent inside the diarizer.</param>
/// <param name="FellBehindAtSeconds">Recording position at which the queue got too long (paused only).</param>
/// <param name="MaxLagSeconds">The longest queue seen.</param>
public sealed record LiveDiarizationResult(
    LiveStageState State,
    IReadOnlyList<SpeakerTurn> Turns,
    SpeakerActivityTimeline Timeline,
    double DurationSeconds,
    double BusySeconds,
    DiarizationModeInfo? Mode,
    string? ExecutionProvider,
    double? FellBehindAtSeconds,
    double MaxLagSeconds,
    string? Error)
{
    public bool IsComplete => State == LiveStageState.Completed;
}

/// <summary>
/// The live diarization stage (design §10.7, spike §8.1): copies the 16 kHz batches of the recording into a queue, feeds them
/// from its own thread to a streaming diarizer, and exposes the growing speaker timeline. The model is loaded when the stage
/// starts and unloaded when it ends (completed, paused or failed).
/// <list type="bullet">
/// <item><b>Lag fallback.</b> When more than <see cref="LiveDiarizationOptions.MaxLagSeconds"/> of audio waits for the diarizer, the stage pauses
/// for good: the queue is dropped, the model unloaded, <see cref="State"/> becomes <see cref="LiveStageState.Paused"/>. The text goes on
/// without labels and the caller queues the offline run after Stop.</item>
/// <item><b>Failure never touches recognition.</b> Enqueueing is a copy and an atomic add; the diarizer runs elsewhere and its
/// exceptions end the stage only.</item>
/// </list>
/// </summary>
public sealed class LiveDiarizationStage : IDisposable
{
    private readonly DiarizerModelRef _model;
    private readonly ILiveDiarizerFactory _factory;
    private readonly LiveDiarizationOptions _options;
    private readonly BlockingCollection<float[]> _queue = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<LiveDiarizationResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();

    private Thread? _thread;
    private long _enqueuedSamples;
    private long _fedSamples;
    private long _queuedSamples;
    private long _maxQueuedSamples;
    private double? _fellBehindAt;
    private LiveStageState _state = LiveStageState.Idle;
    private SpeakerActivityTimeline _timeline = new();
    private ILiveDiarizerSession? _session;
    private string? _error;
    private double _busySeconds;
    private bool _flushRequested;
    private bool _disposed;
    private int[] _arrival = [];

    public LiveDiarizationStage(DiarizerModelRef model, ILiveDiarizerFactory factory, LiveDiarizationOptions? options = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _options = options ?? new LiveDiarizationOptions();
    }

    /// <summary>Raised (on the thread that changed it) when <see cref="State"/> changes.</summary>
    public event Action<LiveStageState>? StateChanged;

    /// <summary>Raised on the stage thread after the diarization frontier moved.</summary>
    public event Action? Advanced;

    public LiveStageState State
    {
        get { lock (_gate) return _state; }
    }

    /// <summary>The probability timeline (live; safe to read from any thread).</summary>
    public SpeakerActivityTimeline Timeline
    {
        get { lock (_gate) return _timeline; }
    }

    /// <summary>Everything before this time (recording seconds) is final.</summary>
    public double FrontierSeconds => Timeline.FrontierSeconds;

    /// <summary>
    /// The channels in order of their first turn (closed or still open): the order <see cref="SpeakerDirectory.ApplyRun"/> numbers the people of
    /// the stored run in, so "Speaker N" on the live screen is the same "Speaker N" in History.
    /// </summary>
    public IReadOnlyList<int> ArrivalOrder => Volatile.Read(ref _arrival);

    /// <summary>
    /// The audio comes faster than real time (a meeting recording catching up): <see cref="TryEnqueue"/> then waits for room
    /// instead of pausing the stage for good.
    /// </summary>
    public bool Backpressure
    {
        get => _backpressure;
        set => _backpressure = value;
    }

    private volatile bool _backpressure;

    /// <summary>Audio waiting for the diarizer, in seconds.</summary>
    public double LagSeconds => Interlocked.Read(ref _queuedSamples) / (double)_options.SampleRate;

    /// <summary>Audio handed to the stage so far, in seconds.</summary>
    public double EnqueuedSeconds => Interlocked.Read(ref _enqueuedSamples) / (double)_options.SampleRate;

    /// <summary>Error text of a failed stage.</summary>
    public string? Error
    {
        get { lock (_gate) return _error; }
    }

    /// <summary>Starts the stage thread, which loads the model. Call once, before the first <see cref="TryEnqueue"/>.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != LiveStageState.Idle)
                throw new InvalidOperationException("The stage was already started.");
            _state = LiveStageState.Loading;
            _thread = new Thread(Run) { IsBackground = true, Name = "LiveDiarization" };
        }
        StateChanged?.Invoke(LiveStageState.Loading);
        _thread!.Start();
    }

    /// <summary>
    /// Copies <paramref name="batch"/> into the queue (the caller keeps and may reuse its array). Returns false when the stage does
    /// not take audio any more (paused, failed, completed, disposed). Pauses the stage when the queue is too long.
    /// </summary>
    public bool TryEnqueue(float[] batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        lock (_gate)
        {
            if (_disposed || _flushRequested || _state is not (LiveStageState.Loading or LiveStageState.Running))
                return false;
        }
        if (batch.Length == 0)
            return true;

        if (_backpressure)
            WaitForRoom(batch.Length);

        var copy = new float[batch.Length];
        Array.Copy(batch, copy, batch.Length);
        var queued = Interlocked.Add(ref _queuedSamples, copy.Length);
        Interlocked.Add(ref _enqueuedSamples, copy.Length);
        InterlockedMax(ref _maxQueuedSamples, queued);
        try
        {
            _queue.Add(copy);
        }
        catch (InvalidOperationException)
        {
            return false; // completed concurrently
        }

        var limit = State == LiveStageState.Loading ? _options.LoadGraceSeconds : _options.MaxLagSeconds;
        if (queued > limit * _options.SampleRate)
        {
            Pause();
            return false;
        }
        return true;
    }

    /// <summary>Blocks until the queue is half empty, the stage stopped, or a minute passed (a stuck diarizer: the lag rule then applies).</summary>
    private void WaitForRoom(int samples)
    {
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed < TimeSpan.FromMinutes(1))
        {
            var state = State;
            if (state is not (LiveStageState.Loading or LiveStageState.Running))
                return;
            var limit = state == LiveStageState.Loading ? _options.LoadGraceSeconds : _options.MaxLagSeconds;
            if (Interlocked.Read(ref _queuedSamples) + samples <= limit * _options.SampleRate / 2)
                return;
            Thread.Sleep(10);
        }
    }

    /// <summary>
    /// Ends the stream: the audio still queued is diarized, the diarizer flushed, the model unloaded. Call after the last
    /// <see cref="TryEnqueue"/> (the recognition loop has ended). A paused or failed stage returns its result at once.
    /// </summary>
    public Task<LiveDiarizationResult> CompleteAsync()
    {
        lock (_gate)
        {
            if (_state == LiveStageState.Idle)
                return Task.FromResult(MakeResult(LiveStageState.Failed, "The stage was never started."));
            _flushRequested = true;
        }
        try { _queue.CompleteAdding(); }
        catch (ObjectDisposedException) { }
        return _done.Task;
    }

    /// <summary>Drops everything and unloads the model without a result (the recording was abandoned).</summary>
    public void Abort()
    {
        _cts.Cancel();
        try { _queue.CompleteAdding(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Abort();
        _thread?.Join(TimeSpan.FromSeconds(5));
    }

    // ── stage thread ─────────────────────────────────────────────────────────────────────────────

    private void Pause()
    {
        lock (_gate)
        {
            if (_state is not (LiveStageState.Loading or LiveStageState.Running))
                return;
            _fellBehindAt = Interlocked.Read(ref _enqueuedSamples) / (double)_options.SampleRate;
            _state = LiveStageState.Paused;
        }
        StateChanged?.Invoke(LiveStageState.Paused);
        _cts.Cancel();
        try { _queue.CompleteAdding(); }
        catch (ObjectDisposedException) { }
    }

    private void Run()
    {
        ILiveDiarizerSession? session = null;
        var token = _cts.Token;
        try
        {
            session = _factory.CreateLive(_model, _options.Diarizer);
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _session = session;
                _timeline = session.Timeline;
                if (_state == LiveStageState.Loading)
                    _state = LiveStageState.Running;
            }
            StateChanged?.Invoke(LiveStageState.Running);

            while (_queue.TryTake(out var batch, Timeout.Infinite, token))
            {
                var sw = Stopwatch.StartNew();
                session.Feed(batch, token);
                _busySeconds += sw.Elapsed.TotalSeconds;
                Interlocked.Add(ref _fedSamples, batch.Length);
                Interlocked.Add(ref _queuedSamples, -batch.Length);
                RefreshArrival(session);
                RaiseAdvanced();
            }
        }
        catch (OperationCanceledException)
        {
            // paused, aborted or disposed
        }
        catch (Exception ex)
        {
            Fail(ex);
        }

        // The loop ends when the queue was completed and drained (normal), or the token cancelled (pause / abort).
        FinishThread(session, token.IsCancellationRequested);
    }

    private long _arrivalFrames = -1;

    private void RefreshArrival(ILiveDiarizerSession session)
    {
        // Turns change only when a step ran (every 0.7 to 1 s of audio); the batches in between add nothing.
        var frames = session.Timeline.FrameCount;
        if (frames == _arrivalFrames)
            return;
        _arrivalFrames = frames;
        var order = session.GetTurns().Concat(session.GetOpenTurns())
            .Where(t => t.Speaker >= 0).OrderBy(t => t.Start).Select(t => t.Speaker).Distinct().ToArray();
        Volatile.Write(ref _arrival, order);
    }

    private void RaiseAdvanced()
    {
        try { Advanced?.Invoke(); }
        catch (Exception) { /* a listener must not end the stage */ }
    }

    private void Fail(Exception ex)
    {
        lock (_gate)
        {
            if (_state is LiveStageState.Paused or LiveStageState.Completed)
                return;
            _error = ex.Message;
            _state = LiveStageState.Failed;
        }
        StateChanged?.Invoke(LiveStageState.Failed);
        _cts.Cancel();
        try { _queue.CompleteAdding(); }
        catch (ObjectDisposedException) { }
    }

    private void FinishThread(ILiveDiarizerSession? session, bool cancelled)
    {
        LiveDiarizationResult result;
        try
        {
            if (!cancelled && session is not null && State == LiveStageState.Running)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    session.Flush();
                    _busySeconds += sw.Elapsed.TotalSeconds;
                    RefreshArrival(session);
                    lock (_gate)
                        _state = LiveStageState.Completed;
                    StateChanged?.Invoke(LiveStageState.Completed);
                    RaiseAdvanced();
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
            }
            result = MakeResult(State, Error, session);
        }
        finally
        {
            lock (_gate)
                _session = null;
            try { session?.Dispose(); }
            catch (Exception) { /* unloading must not throw into the recording */ }
        }
        _done.TrySetResult(result);
    }

    private LiveDiarizationResult MakeResult(LiveStageState state, string? error, ILiveDiarizerSession? session = null)
    {
        IReadOnlyList<SpeakerTurn> turns = [];
        try
        {
            if (session is not null && state is LiveStageState.Completed or LiveStageState.Paused)
                turns = session.GetTurns();
        }
        catch (Exception) { /* the session may be unusable after a failure */ }
        double? behind;
        lock (_gate)
            behind = _fellBehindAt;
        return new LiveDiarizationResult(
            state, turns, Timeline,
            Interlocked.Read(ref _fedSamples) / (double)_options.SampleRate, _busySeconds,
            session?.Mode, session?.ExecutionProvider, behind,
            Interlocked.Read(ref _maxQueuedSamples) / (double)_options.SampleRate, error);
    }

    private static void InterlockedMax(ref long target, long value)
    {
        long current;
        while ((current = Interlocked.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
