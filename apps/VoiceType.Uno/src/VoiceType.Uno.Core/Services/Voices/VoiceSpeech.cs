using SpeechLib.Diarization;

namespace VoiceType.Uno.Voices;

/// <summary>A stretch of a recording, in seconds.</summary>
public readonly record struct SpeechRange(double Start, double End)
{
    public double Length => End - Start;
}

/// <summary>A window of about <see cref="VoiceSpeech.WindowSeconds"/> of one person's exclusive speech: the pieces it is cut from, in time order.</summary>
public sealed record SpeechWindow(IReadOnlyList<SpeechRange> Pieces)
{
    public double Seconds => Pieces.Sum(p => p.Length);
}

/// <summary>
/// Picks the speech of a person out of a diarization run (speech frames only: silence is not in the run, and frames where somebody else
/// talks too are left out) and cuts it into windows. Pure: no audio, no model.
/// </summary>
public static class VoiceSpeech
{
    public const double WindowSeconds = 3;

    /// <summary>A shorter window is dropped (the embedder needs half a second at least; a stub of one word says little).</summary>
    public const double MinWindowSeconds = 1.5;

    /// <summary>Gaps shorter than this between frames of the person are bridged (breath, a stop consonant).</summary>
    public const double BridgeSeconds = 0.2;

    /// <summary>Ranges shorter than this are noise of the activity probabilities.</summary>
    public const double MinRangeSeconds = 0.4;

    private const float Active = 0.5f;

    /// <summary>
    /// Time ranges where one of <paramref name="channels"/> speaks and no channel outside the set does (a person may hold several channels
    /// after a merge). A channel counts as speaking at probability 0.5 or more, like the diarizer's own threshold.
    /// </summary>
    public static IReadOnlyList<SpeechRange> ExclusiveRanges(SpeakerActivityTimeline timeline, IReadOnlyCollection<int> channels)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        const int n = SpeakerActivityTimeline.Speakers;
        var mine = new bool[n];
        foreach (var c in channels)
        {
            if ((uint)c < n)
                mine[c] = true;
        }
        var first = timeline.FirstFrame;
        var count = timeline.FrameCount;
        var rows = timeline.CopyRange(first, count);
        var ranges = new List<SpeechRange>();
        long? start = null;
        long lastGood = 0;
        var bridge = (long)Math.Round(BridgeSeconds / SpeakerActivityTimeline.FrameSeconds);
        for (long f = 0; f < count - first; f++)
        {
            var own = false;
            var other = false;
            for (var k = 0; k < n; k++)
            {
                if (rows[f * n + k] < Active)
                    continue;
                if (mine[k])
                    own = true;
                else
                    other = true;
            }
            var good = own && !other;
            if (good)
            {
                start ??= f;
                lastGood = f;
            }
            else if (start is not null && f - lastGood > bridge)
            {
                Close();
            }
        }
        Close();
        return ranges;

        void Close()
        {
            if (start is null)
                return;
            var from = (first + start.Value) * SpeakerActivityTimeline.FrameSeconds;
            var to = (first + lastGood + 1) * SpeakerActivityTimeline.FrameSeconds;
            if (to - from >= MinRangeSeconds)
                ranges.Add(new SpeechRange(from, to));
            start = null;
        }
    }

    /// <summary>Total seconds of <paramref name="ranges"/>.</summary>
    public static double Total(IEnumerable<SpeechRange> ranges) => ranges.Sum(r => r.Length);

    /// <summary>
    /// Cuts the speech into windows of <see cref="WindowSeconds"/> (the last one may be shorter, at least <see cref="MinWindowSeconds"/>).
    /// With more speech than <paramref name="budgetSeconds"/> the windows are spread evenly over the whole recording (a person is not
    /// enrolled from the first minute only: several turns, different moments).
    /// </summary>
    public static IReadOnlyList<SpeechWindow> Windows(IReadOnlyList<SpeechRange> ranges, double budgetSeconds)
    {
        var all = new List<SpeechWindow>();
        var pieces = new List<SpeechRange>();
        double filled = 0;
        foreach (var r in ranges)
        {
            var start = r.Start;
            while (start < r.End - 1e-6)
            {
                var take = Math.Min(WindowSeconds - filled, r.End - start);
                pieces.Add(new SpeechRange(start, start + take));
                filled += take;
                start += take;
                if (filled >= WindowSeconds - 1e-6)
                {
                    all.Add(new SpeechWindow(pieces));
                    pieces = [];
                    filled = 0;
                }
            }
        }
        if (filled >= MinWindowSeconds)
            all.Add(new SpeechWindow(pieces));

        var maxWindows = Math.Max(1, (int)Math.Floor(budgetSeconds / WindowSeconds));
        if (all.Count <= maxWindows)
            return all;
        var picked = new List<SpeechWindow>(maxWindows);
        for (var i = 0; i < maxWindows; i++)
            picked.Add(all[(int)((i + 0.5) * all.Count / maxWindows)]);
        return picked;
    }
}
