using SpeechLib.Models;
using SpeechLib;
using SpeechLib.Audio;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Meetings;

/// <summary>Capture that keeps running, handed from <see cref="EarlyCapture"/> to a recording without a stop in between.</summary>
/// <param name="Kept">What was captured before the hand-over, oldest first.</param>
/// <param name="StartedAt">When the first kept sample was captured.</param>
public sealed record CaptureHandover(
    SwitchableCapture Capture, ConcurrentQueueWrapper Buffer, ManualResetEventSlim Signal, IReadOnlyList<short[]> Kept, int SampleRate,
    DateTimeOffset StartedAt) : IDisposable
{
    public long KeptSamples => Kept.Sum(c => (long)c.Length);

    public void Dispose()
    {
        Capture.Dispose();
        Signal.Dispose();
    }
}

/// <summary>
/// Our own capture from the moment a meeting program turns the microphone on: the sound goes into a
/// <see cref="MeetingPreRoll"/> and nowhere else. Then either <see cref="Discard"/> (false start: erased) or
/// <see cref="HandOver"/> (the same capture goes on into the recording).
/// </summary>
public sealed class EarlyCapture : IDisposable
{
    public const int SampleRate = 16000; // every speech model of the app takes 16 kHz

    private readonly SwitchableCapture _capture;
    private readonly ConcurrentQueueWrapper _buffer = new();
    private readonly ManualResetEventSlim _signal = new(false);
    private readonly MeetingPreRoll _preRoll;
    private readonly TimeProvider _time;
    private readonly Thread _drain;
    private volatile bool _stopDraining;
    private bool _done;

    public EarlyCapture(IAudioSourceFactory factory, CaptureMode mode, TimeProvider? time = null, TimeSpan? limit = null)
    {
        _time = time ?? TimeProvider.System;
        _preRoll = new MeetingPreRoll(SampleRate, limit);
        _capture = new SwitchableCapture(factory, SampleRate, _buffer, _signal);
        _capture.Failed += ex => Failed?.Invoke(ex);
        _capture.Start(mode);
        _drain = new Thread(Drain) { IsBackground = true, Name = "VoiceType meeting buffer" };
        _drain.Start();
    }

    /// <summary>The source stopped with an error. Raised on the capture thread.</summary>
    public event Action<Exception>? Failed;

    public MeetingPreRoll PreRoll => _preRoll;

    /// <summary>Stops the capture, overwrites what was kept and releases everything.</summary>
    public void Discard()
    {
        if (!Finish())
            return;
        _preRoll.Erase();
        _capture.Dispose();
        while (_buffer.TryDequeue(out var batch))
            Array.Clear(batch);
        _signal.Dispose();
    }

    /// <summary>Stops buffering (not capturing) and gives the running capture and the kept sound to the caller.</summary>
    public CaptureHandover HandOver()
    {
        if (!Finish())
            throw new InvalidOperationException("The capture was already discarded or handed over.");
        var samples = _preRoll.Samples + _buffer.QueuedSamples;
        var startedAt = _time.GetLocalNow() - TimeSpan.FromSeconds(samples / (double)SampleRate);
        // What still waits in the queue is read by the new owner, after the kept sound: nothing is lost or doubled.
        return new CaptureHandover(_capture, _buffer, _signal, _preRoll.Take(), SampleRate, startedAt);
    }

    public void Dispose() => Discard();

    private bool Finish()
    {
        if (_done)
            return false;
        _done = true;
        _stopDraining = true;
        _drain.Join();
        return true;
    }

    private void Drain()
    {
        while (!_stopDraining)
        {
            if (_buffer.TryDequeue(out var batch))
            {
                if (!_capture.IsSwitchMarker(batch, out _))
                    _preRoll.Add(batch);
                Array.Clear(batch);
                continue;
            }
            Thread.Sleep(20); // the signal is left to the next owner of the capture
        }
    }
}
