namespace VoiceType.Uno.Voices;

/// <summary>
/// Keeps the voice library in order without the user: after the start, and whenever the voice model or the settings of the library change, the voices of another model
/// are computed again (<see cref="VoiceService.Reenrol"/>) and old unfamiliar voices are forgotten (<see cref="VoiceService.Prune"/>). One thing at a time, never while a
/// recording runs: a recording that starts stops the work, and it goes on after Stop.
/// </summary>
public sealed class VoiceUpkeep : IDisposable
{
    /// <summary>Wait after the start of the app, so the window, the recognizer and the model check come first.</summary>
    public static readonly TimeSpan DefaultStartDelay = TimeSpan.FromSeconds(40);

    /// <summary>Quiet time after a change, so a user who tries the models one after the other does not start a computation for each.</summary>
    public static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromSeconds(5);

    private readonly Func<VoiceService?> _voices;
    private readonly Func<bool> _isRecording;
    private readonly TimeSpan _startDelay;
    private readonly TimeSpan _settleDelay;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Lock _gate = new();
    private CancellationTokenSource? _round;
    private Task? _loop;
    private (bool Enabled, string? Space) _seen;

    public VoiceUpkeep(Func<VoiceService?> voices, Func<bool> isRecording, TimeSpan? startDelay = null, TimeSpan? settleDelay = null)
    {
        _voices = voices;
        _isRecording = isRecording;
        _startDelay = startDelay ?? DefaultStartDelay;
        _settleDelay = settleDelay ?? DefaultSettleDelay;
    }

    /// <summary>Rounds finished (tests).</summary>
    public int Rounds { get; private set; }

    /// <summary>Starts the background loop (once).</summary>
    public void Start()
    {
        _loop ??= Task.Run(() => LoopAsync(_stop.Token));
        Poke();
    }

    /// <summary>Something changed: the model, the settings, or a recording started or stopped.</summary>
    public void Poke()
    {
        if (_isRecording())
        {
            lock (_gate)
                _round?.Cancel();
        }
        if (_signal.CurrentCount == 0)
            _signal.Release();
    }

    /// <summary>
    /// <see cref="Poke"/> when the library was switched on or off or another voice model is in use now. For events that come often and say little: any change of
    /// the settings, the progress of a model download.
    /// </summary>
    public void PokeIfChanged()
    {
        var service = _voices();
        var now = (service?.IsEnabled == true, service?.ActiveModel?.Space);
        lock (_gate)
        {
            if (now == _seen)
                return;
            _seen = now;
        }
        Poke();
    }

    private async Task LoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_startDelay, token).ConfigureAwait(false);
            while (true)
            {
                await _signal.WaitAsync(token).ConfigureAwait(false);
                await Task.Delay(_settleDelay, token).ConfigureAwait(false);
                if (_isRecording())
                    continue; // Stop pokes again
                RunOnce(token);
                Rounds++;
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    private void RunOnce(CancellationToken token)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_gate)
            _round = round;
        try
        {
            if (_voices() is not { IsEnabled: true } service)
                return;
            if (service.NeedsRecompute)
            {
                var report = service.Reenrol(cancellationToken: round.Token, retryFailed: false);
                Console.WriteLine($"[VoiceType.Uno] Voices computed again: {report.People} people from {report.Recordings} recordings, {report.NoAudio} without audio, {report.Failed} failed.");
            }
            service.Prune();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // a recording started: Stop pokes again
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[VoiceType.Uno] The voice library was not checked: {ex.Message}");
        }
        finally
        {
            lock (_gate)
                _round = null;
        }
    }

    public void Dispose() => _stop.Cancel();
}
