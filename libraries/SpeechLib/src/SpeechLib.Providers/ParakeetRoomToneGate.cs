namespace SpeechLib.ParakeetTdt;

/// <summary>
/// Tells whether a stretch of the live stream is only room tone (a steady noise floor, digital silence, a fan, the hiss of a
/// microphone): the streaming recognizer then does not run its encoder over it. The peak rule the recognizer always had
/// (<c>ParakeetTdtRecognizer.IsNearSilent</c>, below -54 dBFS) never fires on a real microphone, whose noise floor sits at -50 to
/// -60 dBFS RMS with peaks above that line, so an idle recording ran the encoder as often as a speaking one.
/// </summary>
/// <remarks>
/// <para>The gate keeps the RMS of every 100 ms block of the stream and takes the noise floor from the block levels of the last
/// 30 seconds: their 10th percentile (the quiet pauses between words are always in there; speech without any pause for 3 of 30
/// seconds is not). A stretch is quiet when none of its blocks rises more than <see cref="MarginDb"/> above that floor. Speech
/// is at least 15 to 20 dB above room tone in its loud blocks, so a word always has a block over the line; steady noise has none.</para>
/// <para>It is conservative where it cannot tell: no verdict (not quiet, the encoder runs) until <see cref="MinFloorBlocks"/>
/// blocks have been seen, when the floor itself is above <see cref="FloorCeilingRms"/> (a noisy room or loud steady audio that
/// is not room tone), or when a block of the stretch has left the history. A digital-silence block (below
/// <see cref="DitherRms"/>) is always quiet. The recognizer treats a stretch the gate calls quiet exactly like one the peak
/// rule calls near-silent, so a missed soft word costs what a missed word under the old rule cost: nothing is dropped
/// but the audio is accounted as blank.</para>
/// </remarks>
internal sealed class ParakeetRoomToneGate
{
    /// <summary>Samples per block (100 ms at 16 kHz).</summary>
    public const int BlockSamples = 1600;

    /// <summary>Blocks the floor is estimated from (30 s).</summary>
    public const int FloorBlocks = 300;

    /// <summary>Blocks of history kept (about 2 minutes); a stretch older than that has no verdict.</summary>
    public const int RingBlocks = 1200;

    /// <summary>Blocks that must exist before the floor is trusted (3 s).</summary>
    public const int MinFloorBlocks = 30;

    /// <summary>How far above the floor a block must be to count as sound (dB).</summary>
    public const double MarginDb = 9.0;

    /// <summary>A floor above this is not room tone (-48 dBFS RMS): no verdict.</summary>
    public const float FloorCeilingRms = 0.004f;

    /// <summary>Blocks below this RMS (-80 dBFS) are silent whatever the floor says.</summary>
    public const float DitherRms = 1e-4f;

    /// <summary>Quantile of the block levels taken as the noise floor.</summary>
    public const double FloorQuantile = 0.10;

    private static readonly float MarginRatio = (float)Math.Pow(10, MarginDb / 20);

    private readonly float[] _rms = new float[RingBlocks];
    private readonly float[] _scratch = new float[FloorBlocks];
    private long _blocks;          // completed blocks since the reset
    private double _partialSquares;
    private int _partialCount;

    /// <summary>Samples seen since the reset.</summary>
    public long Samples => _blocks * BlockSamples + _partialCount;

    /// <summary>Completed blocks since the reset.</summary>
    public long Blocks => _blocks;

    public void Reset()
    {
        _blocks = 0;
        _partialSquares = 0;
        _partialCount = 0;
    }

    /// <summary>Adds the next samples of the stream (every sample must be passed, in order).</summary>
    public void Append(ReadOnlySpan<float> samples)
    {
        foreach (var s in samples)
        {
            var v = float.IsFinite(s) ? s : 0f;
            _partialSquares += (double)v * v;
            if (++_partialCount < BlockSamples)
                continue;
            _rms[_blocks % RingBlocks] = (float)Math.Sqrt(_partialSquares / BlockSamples);
            _blocks++;
            _partialSquares = 0;
            _partialCount = 0;
        }
    }

    /// <summary>The noise floor (RMS) now, or null while there is too little to estimate it from.</summary>
    public float? Floor()
    {
        if (_blocks < MinFloorBlocks)
            return null;
        var count = (int)Math.Min(_blocks, FloorBlocks);
        var span = _scratch.AsSpan(0, count);
        for (var i = 0; i < count; i++)
            span[i] = _rms[(_blocks - 1 - i) % RingBlocks];
        span.Sort();
        return span[Math.Min(count - 1, (int)(count * FloorQuantile))];
    }

    /// <summary>
    /// True when the stretch [<paramref name="startSample"/>, <paramref name="endSample"/>) of the stream (absolute sample positions)
    /// is room tone: no completed block it touches is above the line. A stretch the gate cannot judge is not quiet.
    /// </summary>
    public bool IsQuiet(long startSample, long endSample)
    {
        if (endSample <= startSample)
            return true;
        if (Floor() is not { } floor || floor > FloorCeilingRms)
            return false;

        var first = Math.Max(0, startSample) / BlockSamples;
        var last = Math.Min(endSample - 1, _blocks * BlockSamples - 1) / BlockSamples; // completed blocks only
        if (last < first || _blocks - first > RingBlocks)
            return false; // no completed block to judge, or the stretch has left the history

        var limit = Math.Max(floor * MarginRatio, DitherRms);
        for (var b = first; b <= last; b++)
            if (_rms[b % RingBlocks] >= limit)
                return false;
        return true;
    }

    /// <summary>How far below the level of the speech before the pause the next sentence may start (dB) when something is heard in the pauses.</summary>
    public const double SpeechRangeDb = 10.0;

    /// <summary>The same in a quiet room (dB): nothing else is there that could be taken for the next sentence.</summary>
    public const double QuietSpeechRangeDb = 25.0;

    /// <summary>How far the next sentence rises above the noise floor (dB); people in the background vary by about 8 dB.</summary>
    public const double SpeechOverFloorDb = 15.0;

    /// <summary>Blocks in a row the shortest word fills (0.3 s: "two", "no", "да"); a click or a key fills one or two.</summary>
    public const int WordBlocks = 3;

    /// <summary>Quantile of the block levels taken as the level of speech.</summary>
    public const double SpeechQuantile = 0.90;

    private static readonly float SpeechRatio = (float)Math.Pow(10, -SpeechRangeDb / 20);
    private static readonly float QuietSpeechRatio = (float)Math.Pow(10, -QuietSpeechRangeDb / 20);
    private static readonly float SpeechOverFloor = (float)Math.Pow(10, SpeechOverFloorDb / 20);

    /// <summary>The level (RMS) people spoke at in the last 30 seconds; 0 before there is a block.</summary>
    public float SpeechLevel()
    {
        var count = (int)Math.Min(_blocks, FloorBlocks);
        if (count == 0)
            return 0;
        var span = _scratch.AsSpan(0, count);
        for (var i = 0; i < count; i++)
            span[i] = _rms[(_blocks - 1 - i) % RingBlocks];
        span.Sort();
        return span[Math.Min(count - 1, (int)(count * SpeechQuantile))];
    }

    /// <summary>
    /// Where somebody starts to speak in the stretch [<paramref name="startSample"/>, <paramref name="endSample"/>) after others spoke at
    /// <paramref name="level"/>: the start of the first <see cref="WordBlocks"/> blocks in a row that are loud enough. How loud depends on the room: within
    /// <see cref="QuietSpeechRangeDb"/> of the level when it is quiet, within <see cref="SpeechRangeDb"/> when people talk in the background (15 to 20 dB
    /// below in a cafe or an open office), <see cref="SpeechOverFloorDb"/> above the noise floor in between. Null when nobody speaks: a pause, a click.
    /// </summary>
    public long? FindSpeech(long startSample, long endSample, float level)
    {
        var first = Math.Max(Math.Max(0, startSample) / BlockSamples, _blocks - RingBlocks);
        var last = Math.Min(endSample - 1, _blocks * BlockSamples - 1) / BlockSamples;
        var loudest = level * SpeechRatio;
        var limit = Math.Max(Floor() is { } floor ? Math.Clamp(floor * SpeechOverFloor, level * QuietSpeechRatio, loudest) : loudest, DitherRms);
        var run = 0;
        for (var b = first; b <= last; b++)
        {
            run = _rms[b % RingBlocks] >= limit ? run + 1 : 0;
            if (run == WordBlocks)
                return (b - WordBlocks + 1) * BlockSamples;
        }
        return null;
    }
}
