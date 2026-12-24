using System.Runtime.InteropServices;

namespace SpeechLib;

/// <summary>
/// The log-mel frames of a stream's current window. A frame is computed once, when all the audio it covers has arrived; a window
/// reuses the frames of the one before it, so a step costs the features of its new audio and not of the whole window.
/// The frames are not normalised: the statistics depend on the window, the encoder graph takes them itself.
/// </summary>
/// <param name="channels">Feature channels.</param>
/// <param name="compute">Features [channels, samples / 160 + 1] of a piece of audio, padded at both ends.</param>
internal sealed class LogMelStream(int channels, Func<float[], float[]> compute)
{
    /// <summary>Samples from one frame to the next (10 ms).</summary>
    internal const int HopSamples = 160;

    /// <summary>Samples a frame looks at on either side of its centre (half the 512-sample analysis window).</summary>
    private const int ReachSamples = 256;

    /// <summary>Frames whose window a piece of audio cuts off at its start, with the sample the pre-emphasis looks back.</summary>
    private const int EdgeFrames = 2;

    private readonly List<float> _rows = new();   // finished frames, one row of channels per frame
    private long _firstFrame;                      // absolute frame of the first row
    private float[] _window = [];

    /// <summary>Audio the last call computed features of, in samples.</summary>
    internal int ComputedSamples { get; private set; }

    internal void Clear() => _rows.Clear();

    /// <summary>Features [channels, frames] of the window from <paramref name="windowStart"/> to the end of the audio; valid until the next call.</summary>
    /// <param name="audio">The buffered audio.</param>
    /// <param name="audioStart">Absolute position of its first sample, on the frame grid.</param>
    /// <param name="windowStart">Absolute first sample of the window, on the frame grid, inside the buffered audio.</param>
    /// <param name="frames">Frames of the window: one every 10 ms, the last one centred at most a hop before the end of the audio.</param>
    internal Memory<float> Window(ReadOnlySpan<float> audio, long audioStart, long windowStart, out int frames)
    {
        long first = windowStart / HopSamples;
        long next = _firstFrame + _rows.Count / channels;
        if (first < _firstFrame || first > next)
        {
            _rows.Clear();   // the window does not continue the last one
            _firstFrame = next = first;
        }

        // The audio starts early enough for the first missing frame to see its real past (where there is one).
        long from = Math.Max(audioStart / HopSamples, next - EdgeFrames);
        var piece = audio[(int)(from * HopSamples - audioStart)..].ToArray();
        ComputedSamples = piece.Length;
        var fresh = compute(piece);
        int freshFrames = fresh.Length / channels;
        int skipped = (int)(next - from);

        frames = (int)(from + freshFrames - first);
        int size = frames * channels;
        if (_window.Length < size)
            _window = new float[size + size / 4];

        _rows.RemoveRange(0, (int)(first - _firstFrame) * channels);
        _firstFrame = first;
        int held = _rows.Count / channels;
        long final = (audioStart + audio.Length - ReachSamples) / HopSamples + 1;   // frames before this one will not change any more
        int added = (int)Math.Clamp(final - next, 0, freshFrames - skipped);
        CollectionsMarshal.SetCount(_rows, (held + added) * channels);
        var rows = CollectionsMarshal.AsSpan(_rows);
        for (int channel = 0; channel < channels; channel++)
        {
            var source = fresh.AsSpan(channel * freshFrames + skipped, freshFrames - skipped);
            var target = _window.AsSpan(channel * frames, frames);
            for (int frame = 0, i = channel; frame < held; frame++, i += channels)
                target[frame] = rows[i];
            source.CopyTo(target[held..]);
            for (int frame = 0, i = held * channels + channel; frame < added; frame++, i += channels)
                rows[i] = source[frame];
        }

        return _window.AsMemory(0, size);
    }
}
