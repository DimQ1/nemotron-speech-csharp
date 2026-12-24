using SpeechLib;
using SpeechLib.Audio;
using SpeechLib.Models;
using SpeechLib.PostProcessing;
using SpeechLib.Providers;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Services;

/// <summary>
/// Cross-platform recognition pipeline: owns the capture loop and wires an
/// <see cref="IAudioSource"/> (platform capture) into an
/// <see cref="IStreamingSpeechRecognizer"/> (SpeechLib model session).
/// Free of Win32 dependencies; the model lifecycle is separated from capture lifecycle; the model stays loaded
/// across Start/Stop cycles.
/// </summary>
public sealed class RecognitionService : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Captured audio kept while recognition is behind: ten minutes. Recognition that falls behind for a while (the first
    /// run, a decision over two model branches, a busy phone) catches up from the queue and no audio is lost; only a
    /// recognizer slower than real time for ten minutes loses the oldest audio, and says so (<see cref="Error"/>).
    /// </summary>
    private const int MaxBacklogSeconds = 600;

    private readonly IAudioSourceFactory _audioSourceFactory;

    private IStreamingSpeechRecognizer? _recognizer;
    private SwitchableCapture? _capture;
    private ConcurrentQueueWrapper? _buffer;
    private ManualResetEventSlim? _signal;
    private bool _isRunning;
    private volatile bool _captureMuted;
    private Task? _processTask;
    private readonly object _recognizerOperationGate = new();
    private string? _loadedModelPath;
    private IReadOnlyList<string> _expectedLanguages = [];
    private string? _lastPartial;
    private string? _lastCommitted;
    private Exception? _captureException;
    private IRecognitionPipeline? _pipeline;
    private LiveRecognizerInfo? _recognizerInfo;

    public RecognitionService(IAudioSourceFactory audioSourceFactory)
    {
        _audioSourceFactory = audioSourceFactory;
    }

    public event Action<string>? PartialResult;

    /// <summary>
    /// The transcript the recognizer has settled on so far in this session (finished utterances plus the stable part
    /// of the current one, never revised), raised on the decode thread whenever it grows. This is what gets typed into
    /// other apps while recording.
    /// </summary>
    public event Action<string>? CommittedResult;

    /// <summary>The whole session text, once, after recording has stopped.</summary>
    public event Action<string>? FinalResult;
    public event Action<string>? UtteranceFinalized;
    public event Action? Stopped;
    public event Action<ModelLifecycleState>? ModelStateChanged;
    public event Action<Exception>? Error;

    public bool IsRunning => _isRunning;
    public bool IsMuted => _captureMuted;
    public string AccumulatedText => _pipeline?.CommittedText ?? "";
    public string? LoadedModelPath => Volatile.Read(ref _loadedModelPath);

    /// <summary>Facts about the loaded recognizer for History version metadata; null when unloaded.</summary>
    public LiveRecognizerInfo? RecognizerInfo => Volatile.Read(ref _recognizerInfo);

    private ModelLifecycleState _modelState = ModelLifecycleState.Unloaded;
    public ModelLifecycleState ModelState
    {
        get => _modelState;
        private set
        {
            if (_modelState == value) return;
            _modelState = value;
            ModelStateChanged?.Invoke(value);
        }
    }

    // ── Model lifecycle ────────────────────────────────────────

    public async Task LoadModelAsync(AppSettings settings)
    {
        if (ModelState is ModelLifecycleState.Loading or ModelLifecycleState.Loaded)
            return;

        ModelState = ModelLifecycleState.Loading;
        try
        {
            var recognizer = await Task.Run(() =>
            {
                var created = CreateRecognizer(settings);
                // One run on silence while the model loads, so the first words of the first session do not wait for
                // ONNX Runtime's lazy first run; the stream is left as new.
                RecognizerWarmup.Run(created);
                return created;
            }).ConfigureAwait(false);
            var info = await Task.Run(() => DescribeRecognizer(recognizer, settings.ModelPath)).ConfigureAwait(false);
            var previous = Interlocked.Exchange(ref _recognizer, recognizer);
            Volatile.Write(ref _recognizerInfo, info);
            // The pipeline owns the accumulated transcript and the per-batch rules, so it
            // is rebuilt together with the recognizer it drives.
            Volatile.Write(ref _pipeline, RecognitionPipelineFactory.Create(recognizer));
            lock (_recognizerOperationGate)
                previous?.Dispose();

            Volatile.Write(ref _loadedModelPath, settings.ModelPath);
            ModelState = ModelLifecycleState.Loaded;
        }
        catch
        {
            ModelState = ModelLifecycleState.Error;
            Volatile.Write(ref _loadedModelPath, null);
            Volatile.Write(ref _recognizerInfo, null);
            throw;
        }
    }

    private static IStreamingSpeechRecognizer CreateRecognizer(AppSettings settings) =>
        RecognizerFactory.Create(new RecognizerFactoryOptions
        {
            ModelPath = settings.ModelPath,
            ExecutionProvider = settings.ExecutionProvider,
            Language = settings.Language,
            ExpectedLanguages = settings.SpokenLanguages,
            UseVad = settings.UseVad,
            RepetitionPenalty = settings.RepetitionPenalty,
            NemotronPauseState = NemotronStreamPolicy.PauseState,
            NemotronFlushClosingChunks = NemotronStreamPolicy.FlushClosingChunks,
        });

    /// <summary>
    /// Recognizer family and the values that shape its output (step, contexts, end of
    /// utterance) — what a re-recognition needs to reproduce or explain the live text.
    /// </summary>
    private static LiveRecognizerInfo DescribeRecognizer(IStreamingSpeechRecognizer recognizer, string modelPath)
    {
        var values = new List<KeyValuePair<string, object?>>
        {
            new("chunkSamples", recognizer.ChunkSamples),
        };
        double commitLag = 0;
        if (recognizer is IUtteranceStreamingRecognizer utterance)
        {
            commitLag = utterance.StopHistoryEouSeconds;
            values.Add(new("stopHistoryEouSec", utterance.StopHistoryEouSeconds));
        }
        if (recognizer is SpeechLib.ParakeetTdt.ParakeetTdtRecognizer parakeet)
        {
            values.Add(new("chunkSec", parakeet.ChunkSeconds));
            values.Add(new("leftContextSec", parakeet.LeftContextSeconds));
            values.Add(new("rightContextSec", parakeet.RightContextSeconds));
            values.Add(new("silenceContextSec", parakeet.SilenceContextSeconds));
            values.Add(new("onsetContextSec", parakeet.OnsetContextSeconds));
        }
        // GigaAM sits behind its always-on pause gate, which reports every pause as the end of an utterance (GatedUtteranceRecognizer).
        if ((recognizer as SpeechLib.GigaAm.GigaAmRecognizer ?? (recognizer as SpeechLib.Audio.GatedUtteranceRecognizer)?.Inner as SpeechLib.GigaAm.GigaAmRecognizer) is { } gigaam)
        {
            values.Add(new("futureContextMs", gigaam.FutureContextMs));
            values.Add(new("head", gigaam.Head));
            values.Add(new("pauseGate", recognizer is SpeechLib.Audio.GatedUtteranceRecognizer));
        }
        if (recognizer is SpeechLib.Nemotron.NemotronUtteranceRecognizer nemotron)
        {
            values.Add(new("maxUtteranceSec", nemotron.MaxUtteranceSeconds));
            values.Add(new("autoGain", nemotron.Options.AutoGain));
            // only when they differ from GenAI's behaviour (NemotronStreamPolicy)
            if (nemotron.PauseState != SpeechLib.Nemotron.NemotronPauseState.Keep)
                values.Add(new("pauseState", nemotron.PauseState.ToString()));
            if (nemotron.FlushClosingChunks > 0)
                values.Add(new("flushClosingChunks", nemotron.FlushClosingChunks));
        }

        return new LiveRecognizerInfo(
            modelPath,
            LiveRecordingMetadata.DetectFamily(modelPath),
            recognizer.SampleRate,
            recognizer is IUtteranceStreamingRecognizer,
            commitLag,
            values);
    }

    public void UnloadModel()
    {
        if (_isRunning)
            Stop();

        var old = Interlocked.Exchange(ref _recognizer, null);
        Volatile.Write(ref _pipeline, null);
        Volatile.Write(ref _recognizerInfo, null);
        lock (_recognizerOperationGate)
            old?.Dispose();

        Volatile.Write(ref _loadedModelPath, null);
        ModelState = ModelLifecycleState.Unloaded;
    }

    // ── Capture lifecycle ──────────────────────────────────────

    /// <summary>
    /// Starts capture for a new session.
    /// A previous session is shut down first (await, not block): the decode loop and
    /// the capture thread share the session fields, so the cleanup has to complete
    /// before the new session claims them.
    /// </summary>
    /// <param name="tap">
    /// Optional per-session observer (History: audio tee + segment timing). It sees every
    /// batch on the decode thread; its failures never stop recognition.
    /// </param>
    public async Task StartAsync(AppSettings settings, IRecognitionTap? tap = null)
    {
        if (_recognizer is null || _pipeline is null || ModelState != ModelLifecycleState.Loaded)
            throw new InvalidOperationException("Model is not loaded. Call LoadModelAsync first.");

        if (_processTask is not null || _capture is not null)
            await StopAndCleanupAsync();

        var pipeline = _pipeline;
        ApplyRuntimeSettings(settings);
        pipeline.Reset();
        _lastPartial = null;
        _lastCommitted = null;
        _captureException = null;

        var buffer = new ConcurrentQueueWrapper((long)_recognizer.SampleRate * MaxBacklogSeconds);
        var signal = new ManualResetEventSlim(false);
        var capture = new SwitchableCapture(_audioSourceFactory, _recognizer.SampleRate, buffer, signal);
        capture.Failed += OnCaptureFailed;

        // Clear buffered audio/decoder state from a previous session so the new
        // stream starts fresh (Parakeet TDT buffers audio between chunks).
        lock (_recognizerOperationGate)
            _recognizer.ResetStreamingState();

        // Running before the source starts: a source that fails at once reports through OnCaptureFailed, which clears it.
        _isRunning = true;
        try
        {
            capture.Start(Enum.Parse<CaptureMode>(settings.AudioSource));
        }
        catch
        {
            _isRunning = false;
            capture.Dispose();
            signal.Dispose();
            throw;
        }

        _buffer = buffer;
        _signal = signal;
        _capture = capture;
        var sampleRate = _recognizer.SampleRate;
        _processTask = Task.Run(() => ProcessLoop(pipeline, tap, capture, buffer, signal, sampleRate));
    }

    /// <summary>The source capture runs on now (meaningful while <see cref="IsRunning"/>).</summary>
    public CaptureMode ActiveSource => _capture?.Mode ?? default;

    /// <summary>
    /// Changes the audio source of the running session without ending it: the old source is stopped and the new one
    /// started on the same queue, so the recognizer, the transcript and the History recording carry on (the stream
    /// has a gap of a few hundred milliseconds and a marker where the source changed). If the new source cannot be
    /// started the previous one is restored (<see cref="CaptureSwitchOutcome.Refused"/>); when nothing is recording the
    /// source simply applies at the next start (<see cref="CaptureSwitchOutcome.NotRunning"/>).
    /// </summary>
    public Task<CaptureSwitchResult> SwitchSourceAsync(CaptureMode mode)
    {
        var capture = _capture;
        return capture is null || !_isRunning
            ? Task.FromResult(new CaptureSwitchResult(CaptureSwitchOutcome.NotRunning, ActiveSource))
            : capture.SwitchToAsync(mode);
    }

    /// <summary>The current source died (device unplugged, driver error): the session cannot go on.</summary>
    private void OnCaptureFailed(Exception ex)
    {
        _captureException = ex;
        _isRunning = false;
        Error?.Invoke(ex);
    }

    public void Stop()
    {
        _isRunning = false;
        _capture?.Stop();
        _signal?.Set();
    }

    public void SetMuted(bool muted) => _captureMuted = muted;

    public void ApplyRuntimeSettings(AppSettings settings)
    {
        lock (_recognizerOperationGate)
        {
            if (_recognizer is IRuntimeConfigurable runtimeConfigurable)
            {
                runtimeConfigurable.TrySetVad(settings.UseVad);
                runtimeConfigurable.TrySetSearchOptions(1, settings.RepetitionPenalty);
            }

            _expectedLanguages = [.. settings.SpokenLanguages];
            SetLanguageCore(settings.Language);
        }
    }

    public void SetLanguage(string language)
    {
        lock (_recognizerOperationGate)
            SetLanguageCore(language);
    }

    /// <summary>
    /// Stops capture, waits until the audio still queued has been recognized and flushed, and releases session resources.
    /// There is no time limit: the decode loop owns the recognizer until it ends, so a new session, a model reload or a
    /// source restart that went ahead earlier would reset or dispose the recognizer under audio that was not yet heard.
    /// </summary>
    public async Task StopAndCleanupAsync()
    {
        Stop();

        var processTask = _processTask;
        if (processTask is not null)
        {
            try
            {
                await processTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Error?.Invoke(ex);
            }
            finally
            {
                _processTask = null;
            }
        }

        CleanupCaptureResources();
    }

    private void SetLanguageCore(string language)
    {
        if (_recognizer is { } recognizer && !string.IsNullOrWhiteSpace(language))
            RecognizerFactory.TrySetLanguage(recognizer, language, _expectedLanguages);
    }

    private Task ProcessLoop(
        IRecognitionPipeline pipeline, IRecognitionTap? tap, SwitchableCapture capture, ConcurrentQueueWrapper buffer, ManualResetEventSlim signal,
        int sampleRate)
    {
        var lost = new LostAudio(sampleRate);
        try
        {
            // IsActive stays true while the source is being exchanged, so a switch never ends the session.
            while (capture.IsActive || !buffer.IsEmpty)
            {
                var gotData = false;
                while (buffer.TryDequeue(out var batch))
                {
                    gotData = true;
                    AccountLostAudio(buffer, lost, ref tap);
                    if (capture.IsSwitchMarker(batch, out var newSource))
                    {
                        // Not audio: the place in the stream where the source changed.
                        InvokeTap(ref tap, t => t.OnSourceChanged(newSource.ToString()));
                        continue;
                    }

                    if (_captureMuted)
                    {
                        // Muted audio reaches neither the recognizer nor the file; the
                        // tap records the gap so wall-clock times can be rebuilt.
                        InvokeTap(ref tap, t => t.OnMuted(batch.Length));
                        continue;
                    }

                    InvokeTap(ref tap, t => t.OnAudio(batch));
                    RecognitionStep step;
                    lock (_recognizerOperationGate)
                        step = pipeline.Process(batch);
                    InvokeTap(ref tap, t => t.OnStep(batch.Length, step.Tail, step.Committed, step.CommittedWords, step.CommittedContinuesPrevious));
                    ApplyStep(step);
                    RaiseCommitted(pipeline);
                }

                if (!gotData)
                {
                    signal.Wait(50);
                    signal.Reset();
                }
            }

            AccountLostAudio(buffer, lost, ref tap, final: true);
            RecognitionStep tail;
            lock (_recognizerOperationGate)
                tail = pipeline.Flush();
            InvokeTap(ref tap, t => t.OnFlush(tail.Committed, tail.CommittedWords, tail.CommittedContinuesPrevious));
            ApplyStep(tail);
            RaiseCommitted(pipeline);

            // Final pass: strip language tags AND normalize whitespace for clean output.
            FinalResult?.Invoke(FinalPostProcessing.Execute(pipeline.CommittedText));
        }
        catch (Exception ex)
        {
            Error?.Invoke(_captureException ?? ex);
        }
        finally
        {
            Stopped?.Invoke();
            capture.Join(TimeSpan.FromSeconds(1));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Audio the queue gave up since the last call (recognition was more than <see cref="MaxBacklogSeconds"/> behind):
    /// the tap gets the gap so History keeps its timeline, the user gets the total, at most every 10 s (and once more at
    /// the end of the session when more was lost since).
    /// </summary>
    private void AccountLostAudio(ConcurrentQueueWrapper buffer, LostAudio lost, ref IRecognitionTap? tap, bool final = false)
    {
        var dropped = buffer.DroppedSamples;
        if (dropped > lost.Tapped)
        {
            var gap = dropped - lost.Tapped;
            lost.Tapped = dropped;
            InvokeTap(ref tap, t => t.OnAudioLost(gap));
        }

        if (lost.Tapped == lost.Shown)
            return;
        var now = Environment.TickCount64;
        if (!final && lost.ShownAt is { } shownAt && now - shownAt < 10_000)
            return;

        lost.Shown = lost.Tapped;
        lost.ShownAt = now;
        var seconds = Math.Round((double)lost.Shown / lost.SampleRate, 1);
        Error?.Invoke(new InvalidOperationException(Loc.F("Services.Recognition.AudioLost", seconds)));
    }

    /// <summary>Lost samples of one session: given to the tap, shown to the user, and when they were last shown.</summary>
    private sealed class LostAudio(int sampleRate)
    {
        public int SampleRate { get; } = sampleRate;
        public long Tapped { get; set; }
        public long Shown { get; set; }
        public long? ShownAt { get; set; }
    }

    /// <summary>Calls the tap; a failing tap is dropped for the rest of the session.</summary>
    private void InvokeTap(ref IRecognitionTap? tap, Action<IRecognitionTap> call)
    {
        if (tap is null)
            return;
        try
        {
            call(tap);
        }
        catch (Exception ex)
        {
            tap = null;
            Error?.Invoke(new InvalidOperationException(Loc.F("Services.Recognition.HistoryCaptureStopped", ex.Message), ex));
        }
    }

    private static readonly PostProcessingChain PartialPostProcessing =
        new PostProcessingChain().Add(new LanguageTagStripper());

    private static readonly PostProcessingChain FinalPostProcessing =
        new PostProcessingChain().Add(new LanguageTagStripper()).Add(new WhitespaceNormalizer());

    /// <summary>
    /// Surfaces one decoded step: committed text joins the transcript, the display text
    /// becomes the live partial.
    /// </summary>
    private void ApplyStep(RecognitionStep step)
    {
        if (!string.IsNullOrEmpty(step.Committed))
        {
            var finalized = PartialPostProcessing.Execute(step.Committed);
            if (step.IsUtteranceCommit && !string.IsNullOrEmpty(finalized))
                UtteranceFinalized?.Invoke(finalized);
        }

        if (!string.IsNullOrEmpty(step.Display))
            RaisePartial(PartialPostProcessing.Execute(step.Display));
    }

    /// <summary>
    /// Reports the stable transcript (finished utterances plus the settled part of the current one) whenever it grew.
    /// Raised on every decode step, so text typed into other apps follows speech by a fraction of a second.
    /// </summary>
    private void RaiseCommitted(IRecognitionPipeline pipeline)
    {
        var text = PartialPostProcessing.Execute(pipeline.StableText);
        if (text.Length == 0 || string.Equals(text, _lastCommitted, StringComparison.Ordinal))
            return;

        _lastCommitted = text;
        CommittedResult?.Invoke(text);
    }

    /// <summary>Reports a partial only when it differs from the previous one.</summary>
    private void RaisePartial(string text)
    {
        if (string.Equals(text, _lastPartial, StringComparison.Ordinal))
            return;
        _lastPartial = text;
        PartialResult?.Invoke(text);
    }

    private void CleanupCaptureResources()
    {
        _capture?.Dispose();
        _capture = null;

        _signal?.Dispose();
        _signal = null;

        _buffer = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAndCleanupAsync().ConfigureAwait(false);
        UnloadModel();
    }

    /// <summary>
    /// Signals shutdown without blocking the calling thread; the teardown continues in
    /// the background. Callers that can await should use <see cref="DisposeAsync"/>, which
    /// completes deterministically.
    /// </summary>
    public void Dispose() => _ = DisposeInBackgroundAsync();

    private async Task DisposeInBackgroundAsync()
    {
        try
        {
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex);
        }
    }
}

/// <summary>
/// Per-session observer of the decode loop (History: audio tee and segment timing).
/// All calls arrive on the decode thread, in order; <see cref="RecognitionService.Stopped"/>
/// is raised after the last one.
/// </summary>
public interface IRecognitionTap
{
    /// <summary>A batch about to be recognized (recognizer sample rate, mono).</summary>
    void OnAudio(float[] batch);

    /// <summary>A batch of <paramref name="samples"/> dropped because capture is muted.</summary>
    void OnMuted(int samples);

    /// <summary>
    /// <paramref name="samples"/> of captured audio that were never recognized: recognition fell so far behind that the
    /// capture queue gave them up. Like muted audio they are not in the file, but the time passed; the default records them
    /// as a muted stretch so the timeline stays continuous.
    /// </summary>
    void OnAudioLost(long samples) => OnMuted((int)Math.Min(samples, int.MaxValue));

    /// <summary>The batch was recognized: its uncommitted tail and the raw text it committed.</summary>
    void OnStep(int samples, string? tail, string? committed);

    /// <summary>The stream was flushed at the end of the session.</summary>
    void OnFlush(string? committed);

    /// <summary>
    /// <see cref="OnStep(int, string?, string?)"/> with the decoder's word timings of the committed
    /// text (recognizers that provide them, seconds on the session's sample timeline); null otherwise.
    /// </summary>
    void OnStep(int samples, string? tail, string? committed, IReadOnlyList<SpeechLib.Models.WordTiming>? committedWords) =>
        OnStep(samples, tail, committed);

    /// <summary><see cref="OnFlush(string?)"/> with the decoder's word timings of the committed text.</summary>
    void OnFlush(string? committed, IReadOnlyList<SpeechLib.Models.WordTiming>? committedWords) => OnFlush(committed);

    /// <summary>
    /// <see cref="OnStep(int, string?, string?, IReadOnlyList{SpeechLib.Models.WordTiming}?)"/> that also says whether the committed text
    /// starts with the rest of the previous utterance's last word (<see cref="SpeechLib.StreamingResult.FinalContinuesPrevious"/>).
    /// </summary>
    void OnStep(int samples, string? tail, string? committed, IReadOnlyList<SpeechLib.Models.WordTiming>? committedWords,
        bool committedContinuesPrevious) =>
        OnStep(samples, tail, committed, committedWords);

    /// <summary><see cref="OnFlush(string?, IReadOnlyList{SpeechLib.Models.WordTiming}?)"/> with the same flag.</summary>
    void OnFlush(string? committed, IReadOnlyList<SpeechLib.Models.WordTiming>? committedWords, bool committedContinuesPrevious) =>
        OnFlush(committed, committedWords);

    /// <summary>
    /// The audio source changed while recording (<c>Mic</c>, <c>Loopback</c> or <c>Mix</c>): everything delivered after
    /// this call comes from <paramref name="source"/>. In order with <see cref="OnAudio"/>.
    /// </summary>
    void OnSourceChanged(string source) { }
}

public enum ModelLifecycleState
{
    Unloaded,
    Loading,
    Loaded,
    Error
}
