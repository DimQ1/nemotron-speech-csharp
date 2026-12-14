using System.Globalization;
using SpeechLib.Diarization;

namespace VoiceType.Uno.History;

/// <summary>A committed phrase of the live transcript and the speaker it was given.</summary>
/// <param name="Index">Segment index (the same index the saved transcript and the speaker layer use).</param>
/// <param name="Channel">Diarizer channel 0..7; -1 = not labelled (yet, or the frames named nobody).</param>
/// <param name="Number">Arrival number for "Speaker N" (1-based, in order of first appearance); 0 when <paramref name="Channel"/> is -1.</param>
/// <param name="Color">Palette index 0..7 (the arrival number minus one); -1 when unlabelled.</param>
public sealed record LiveSpeakerLine(int Index, double Start, double End, string Text, int Channel, int Number, int Color)
{
    public bool IsLabelled => Channel >= 0;
}

/// <summary>
/// Gives committed phrases a speaker once the diarization frontier has passed them (design §10.7: "a committed phrase gets its
/// speaker when the diarization frames cover its end"). One label per phrase, decided once and never taken back: the
/// channel with the largest share of the phrase's words, by <see cref="SpeakerLayerBuilder"/> (the same algorithm that builds the
/// saved layer, so the live view and History agree). Not thread-safe; the session serializes calls.
/// </summary>
public sealed class LiveSpeakerLabeler
{
    private readonly Dictionary<int, int> _channelByIndex = [];
    private readonly Dictionary<int, int> _numberByChannel = [];
    private readonly HashSet<int> _decided = [];
    private readonly SpeakerAssignmentOptions _assign = new();

    /// <summary>Distinct channels labelled so far.</summary>
    public int SpeakerCount => _numberByChannel.Count;

    /// <summary>Palette index of an arrival number (numbers start at 1; eight colours repeat).</summary>
    public static int ColorOf(int number) => (number - 1) % SpeakerDirectory.PaletteSize;

    /// <summary>
    /// Labels every phrase whose end the frontier has reached; with <paramref name="final"/> (the diarizer was flushed) all of them.
    /// </summary>
    /// <param name="segments">The committed phrases so far (their text may still change at the edges: a leading mark moves to the previous one).</param>
    /// <param name="timeline">The probabilities so far; null before the model is loaded (nothing is labelled).</param>
    /// <returns>One line per phrase, in order.</returns>
    /// <param name="arrival">
    /// Channels in order of their first turn (<see cref="LiveDiarizationStage.ArrivalOrder"/>); a speaker's number is his place in it, as in
    /// the stored run. Null or a channel not in it yet: the next free number.
    /// </param>
    public IReadOnlyList<LiveSpeakerLine> Update(
        IReadOnlyList<TranscriptSegment> segments, SpeakerActivityTimeline? timeline, double frontierSeconds, bool final,
        IReadOnlyList<int>? arrival = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var lines = new List<LiveSpeakerLine>(segments.Count);
        foreach (var segment in segments)
        {
            if (timeline is not null && !_decided.Contains(segment.Index) && (final || segment.End <= frontierSeconds))
                Decide(segment, timeline, arrival);

            if (_channelByIndex.TryGetValue(segment.Index, out var channel) && channel >= 0)
            {
                var number = _numberByChannel[channel];
                lines.Add(new LiveSpeakerLine(segment.Index, segment.Start, segment.End, segment.Text, channel, number, ColorOf(number)));
            }
            else
            {
                lines.Add(new LiveSpeakerLine(segment.Index, segment.Start, segment.End, segment.Text, -1, 0, -1));
            }
        }
        return lines;
    }

    private static int IndexOf(IReadOnlyList<int> list, int value)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i] == value)
                return i;
        return -1;
    }

    private void Decide(TranscriptSegment segment, SpeakerActivityTimeline timeline, IReadOnlyList<int>? arrival)
    {
        _decided.Add(segment.Index);
        var one = new TranscriptDocument { Segments = [segment] };
        var layer = SpeakerLayerBuilder.Build(timeline, "live", one, "live", _assign).Document;
        var channel = layer.Segments.Count > 0 ? layer.Segments[0].Speaker : -1;
        _channelByIndex[segment.Index] = channel;
        if (channel >= 0 && !_numberByChannel.ContainsKey(channel))
        {
            var rank = arrival is null ? -1 : IndexOf(arrival, channel);
            var number = rank >= 0 ? rank + 1 : (_numberByChannel.Count == 0 ? 1 : _numberByChannel.Values.Max() + 1);
            while (_numberByChannel.ContainsValue(number))
                number++;
            _numberByChannel[channel] = number;
        }
    }
}

/// <summary>A run of phrases of one speaker, as the transcript shows it under one "● Speaker N · mm:ss" header.</summary>
/// <param name="Channel">-1 for phrases without a label.</param>
public sealed record LiveSpeakerTurn(int Channel, int Number, int Color, double StartSeconds, string Text, bool IsPending)
{
    public bool IsLabelled => Channel >= 0;

    /// <summary>"03:20" (hours appear from one hour: "1:03:20").</summary>
    public string Stamp => FormatStamp(StartSeconds);

    public static string FormatStamp(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{t.Minutes:00}:{t.Seconds:00}");
    }
}

/// <summary>Groups labelled phrases into turns for display.</summary>
public static class LiveSpeakerTurns
{
    /// <summary>
    /// Consecutive phrases of the same speaker become one turn (one header); unlabelled phrases form their own runs. Phrases
    /// before <paramref name="firstVisibleIndex"/> (cleared from the view) are left out. <paramref name="waiting"/> marks unlabelled
    /// runs as "speaker in ~1 s" (the diarizer is still running) instead of "no label".
    /// </summary>
    public static IReadOnlyList<LiveSpeakerTurn> Build(IReadOnlyList<LiveSpeakerLine> lines, int firstVisibleIndex, bool waiting)
    {
        var turns = new List<LiveSpeakerTurn>();
        LiveSpeakerLine? head = null;
        var text = new List<string>();

        void Flush()
        {
            if (head is null)
                return;
            turns.Add(new LiveSpeakerTurn(head.Channel, head.Number, head.Color, head.Start, string.Join(' ', text), !head.IsLabelled && waiting));
            head = null;
            text.Clear();
        }

        foreach (var line in lines)
        {
            if (line.Index < firstVisibleIndex || string.IsNullOrWhiteSpace(line.Text))
                continue;
            if (head is null || head.Channel != line.Channel)
            {
                Flush();
                head = line;
            }
            text.Add(line.Text.Trim());
        }
        Flush();
        return turns;
    }
}
