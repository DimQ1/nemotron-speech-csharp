using System.Collections.Concurrent;
using SpeechLib.Audio;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Meetings;

/// <summary>Receives a meeting's sound as soon as it is captured, before (and however slowly) it is recognised: the audio file.</summary>
public interface IWriteAheadSink
{
    void Append(float[] batch);

    void Muted(int samples);

    void SourceChanged(string source);
}

/// <summary>One thing for the recogniser, in the order it happened: audio, or a change of the source.</summary>
public readonly record struct FeedItem(float[]? Audio, string? Source);

/// <summary>
/// The capture side of a meeting recording: first the kept sound, then the live capture of the same source, in one order and
/// without a gap or a repeat. Each batch goes to the audio file at once and then into the queue the recogniser drains at its
/// own pace, so a slow computer never costs audio.
/// </summary>
public sealed class MeetingFeed : IDisposable
{
    private readonly CaptureHandover _handover;
    private readonly IWriteAheadSink? _sink;
    private readonly Func<bool> _muted;
    private readonly Action<float[]>? _heard;
    private readonly ConcurrentQueue<FeedItem> _items = new();
    private readonly Thread _thread;
    private long _queued;
    private long _captured;
    private volatile bool _completed;
    private volatile bool _recognitionDropped;

    public MeetingFeed(CaptureHandover handover, IWriteAheadSink? sink, Func<bool>? muted = null, Action<float[]>? heard = null)
    {
        _handover = handover;
        _sink = sink;
        _muted = muted ?? (() => false);
        _heard = heard;
        _thread = new Thread(Run) { IsBackground = true, Name = "VoiceType meeting feed" };
        _thread.Start();
    }

    public SwitchableCapture Capture => _handover.Capture;

    public ManualResetEventSlim Signal => _handover.Signal;

    public int SampleRate => _handover.SampleRate;

    /// <summary>Audio waiting for the recogniser, in seconds: how far it is behind.</summary>
    public double BehindSeconds => Interlocked.Read(ref _queued) / (double)SampleRate;

    /// <summary>Audio taken from the capture so far (kept and live), in seconds.</summary>
    public double CapturedSeconds => Interlocked.Read(ref _captured) / (double)SampleRate;

    /// <summary>The capture ended and everything it delivered is in the queue or taken.</summary>
    public bool IsCompleted => _completed;

    public bool TryTake(out FeedItem item)
    {
        if (!_items.TryDequeue(out item))
            return false;
        if (item.Audio is { } audio)
            Interlocked.Add(ref _queued, -audio.Length);
        return true;
    }

    /// <summary>Recognition gave up (too slow): from now on the sound only goes to the file.</summary>
    public void DropRecognition()
    {
        _recognitionDropped = true;
        while (TryTake(out _))
        {
        }
    }

    public void Dispose()
    {
        _handover.Capture.Stop();
        _thread.Join(TimeSpan.FromSeconds(10));
        _handover.Dispose();
    }

    private void Run()
    {
        foreach (var chunk in _handover.Kept)
        {
            Deliver(MeetingPreRoll.ToFloat(chunk), muted: false);
            Array.Clear(chunk);
        }

        while (_handover.Capture.IsActive || !_handover.Buffer.IsEmpty)
        {
            if (!_handover.Buffer.TryDequeue(out var batch))
            {
                Thread.Sleep(20);
                continue;
            }

            if (_handover.Capture.IsSwitchMarker(batch, out var mode))
            {
                _sink?.SourceChanged(mode.ToString());
                _items.Enqueue(new FeedItem(null, mode.ToString()));
                Signal.Set();
                continue;
            }

            Deliver(batch, _muted());
        }

        _completed = true;
        Signal.Set();
    }

    private void Deliver(float[] batch, bool muted)
    {
        Interlocked.Add(ref _captured, batch.Length);
        if (muted)
        {
            _sink?.Muted(batch.Length);
            return;
        }

        _sink?.Append(batch);
        _heard?.Invoke(batch);
        if (_recognitionDropped)
            return;
        Interlocked.Add(ref _queued, batch.Length);
        _items.Enqueue(new FeedItem(batch, null));
        Signal.Set();
    }
}
