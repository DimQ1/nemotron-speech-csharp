using System.Globalization;
using SpeechLib.Diarization;
using SpeechLib.Models;

namespace VoiceType.Uno.History;

/// <summary>A stretch of a committed phrase of the live transcript and the speaker(s) it was given. A phrase with a speaker change inside is several lines.</summary>
/// <param name="Index">Segment index (the same index the saved transcript and the speaker layer use).</param>
/// <param name="Channel">Diarizer channel 0..7; -1 = not labelled (yet, or the frames named nobody). With overlap the channel of the lower number.</param>
/// <param name="Number">Arrival number for "Speaker N" (1-based, in order of first appearance); 0 when <paramref name="Channel"/> is -1.</param>
/// <param name="Color">Palette index 0..7 (the arrival number minus one); -1 when unlabelled.</param>
/// <param name="OtherChannel">The second speaker while two talk at once (the one with the higher number), else -1.</param>
/// <param name="IsDecided">The diarizer has covered the phrase: an unlabelled line that is decided will never get a label (nobody was speaking).</param>
public sealed record LiveSpeakerLine(
    int Index, double Start, double End, string Text, int Channel, int Number, int Color,
    int OtherChannel = -1, int OtherNumber = 0, int OtherColor = -1, bool IsDecided = false)
{
    public bool IsLabelled => Channel >= 0;

    public bool HasOverlap => OtherChannel >= 0;
}

/// <summary>
/// Gives committed phrases a speaker once the diarization frontier has passed them (design §10.7: "a committed phrase gets its
/// speaker when the diarization frames cover its end"). The words of a phrase are labelled one by one by <see cref="SpeakerAssigner"/> (the
/// algorithm that builds the saved layer, so the live view and History agree) and cut into stretches by <see cref="LiveTurnSplitter"/>: a
/// speaker change inside a phrase makes two lines, two speakers at once one line with both. Decided once and never taken back, so what was
/// shown stays: the cut is stored as word counts, and a later edit at the end of the phrase text (a mark that moves in) joins the last stretch.
/// Not thread-safe; the session serializes calls.
/// </summary>
public sealed class LiveSpeakerLabeler
{
    private sealed record Stretch(int WordCount, double Start, int Channel, int OtherChannel);

    private readonly Dictionary<int, List<Stretch>> _stretchesByIndex = [];
    private readonly Dictionary<int, int> _numberByChannel = [];
    private readonly SpeakerAssignmentOptions _assign = new();
    private readonly LiveTurnOptions _turns;
    private int _lastChannel = -1; // the speaker of the last decided stretch: a phrase nobody could be named for inherits it, as in the saved layer

    public LiveSpeakerLabeler(LiveTurnOptions? turns = null) => _turns = turns ?? new LiveTurnOptions();

    /// <summary>Distinct channels labelled so far.</summary>
    public int SpeakerCount => _numberByChannel.Count;

    /// <summary>Palette index of an arrival number (numbers start at 1; eight colours repeat).</summary>
    public static int ColorOf(int number) => (number - 1) % SpeakerDirectory.PaletteSize;

    /// <summary>
    /// Labels every phrase whose end the frontier has reached; with <paramref name="final"/> (the diarizer was flushed) all of them.
    /// </summary>
    /// <param name="segments">The committed phrases so far (their text may still change at the edges: a leading mark moves to the previous one).</param>
    /// <param name="timeline">The probabilities so far; null before the model is loaded (nothing is labelled).</param>
    /// <returns>The lines in order: one per phrase, more for a phrase with a speaker change inside.</returns>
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
            if (timeline is not null && !_stretchesByIndex.ContainsKey(segment.Index) && (final || segment.End <= frontierSeconds))
                Decide(segment, timeline, arrival);

            if (_stretchesByIndex.TryGetValue(segment.Index, out var stretches))
                AddLines(lines, segment, stretches);
            else
                lines.Add(new LiveSpeakerLine(segment.Index, segment.Start, segment.End, segment.Text, -1, 0, -1));
        }
        return lines;
    }

    private void AddLines(List<LiveSpeakerLine> lines, TranscriptSegment segment, List<Stretch> stretches)
    {
        var words = TextTokens.SplitWords(segment.Text);
        var next = 0;
        for (var i = 0; i < stretches.Count; i++)
        {
            var stretch = stretches[i];
            var count = i == stretches.Count - 1 ? words.Count - next : Math.Min(stretch.WordCount, words.Count - next);
            if (count <= 0)
            {
                if (lines.Count == 0 || lines[^1].Index != segment.Index)
                    lines.Add(new LiveSpeakerLine(segment.Index, segment.Start, segment.End, segment.Text, -1, 0, -1, IsDecided: true));
                continue;
            }
            var text = string.Join(' ', words.Skip(next).Take(count));
            next += count;
            var end = i + 1 < stretches.Count ? stretches[i + 1].Start : segment.End;
            var start = i == 0 ? segment.Start : stretch.Start;
            lines.Add(Line(segment.Index, start, Math.Max(end, start), text, stretch));
        }
    }

    private LiveSpeakerLine Line(int index, double start, double end, string text, Stretch stretch)
    {
        if (stretch.Channel < 0)
            return new LiveSpeakerLine(index, start, end, text, -1, 0, -1, IsDecided: true);
        var number = _numberByChannel[stretch.Channel];
        if (stretch.OtherChannel < 0)
            return new LiveSpeakerLine(index, start, end, text, stretch.Channel, number, ColorOf(number), IsDecided: true);

        // Two speakers: the one with the lower number first, so "Speaker 1 + Speaker 2" reads the same wherever it appears.
        var otherNumber = _numberByChannel[stretch.OtherChannel];
        return number <= otherNumber
            ? new LiveSpeakerLine(index, start, end, text, stretch.Channel, number, ColorOf(number), stretch.OtherChannel, otherNumber, ColorOf(otherNumber), true)
            : new LiveSpeakerLine(index, start, end, text, stretch.OtherChannel, otherNumber, ColorOf(otherNumber), stretch.Channel, number, ColorOf(number), true);
    }

    private void Decide(TranscriptSegment segment, SpeakerActivityTimeline timeline, IReadOnlyList<int>? arrival)
    {
        var textWords = TextTokens.SplitWords(segment.Text);
        var timed = segment.Words.Count == textWords.Count && textWords.Count > 0
            ? segment.Words
            : TranscriptTimings.Distribute(textWords, segment.Start, Math.Max(segment.End, segment.Start));
        var words = new List<WordTiming>(textWords.Count);
        for (var i = 0; i < textWords.Count; i++)
            words.Add(new WordTiming { Word = textWords[i], StartSeconds = timed[i].Start, EndSeconds = timed[i].End });

        var labels = SpeakerAssigner.AssignWords(timeline, words, _assign);
        var parts = words.Count == 0 ? [new LivePart(0, 0, -1, -1)] : LiveTurnSplitter.Split(words, labels, _turns);
        if (parts.Count == 1 && parts[0].Channel < 0 && _lastChannel >= 0)
            parts = [parts[0] with { Channel = _lastChannel }]; // History's word labels inherit the previous speaker; so does the live screen

        var stretches = new List<Stretch>(parts.Count);
        foreach (var part in parts)
        {
            var start = part.FirstWord == 0 ? segment.Start : words[part.FirstWord].StartSeconds;
            stretches.Add(new Stretch(part.WordCount, start, part.Channel, part.OtherChannel));
            Number(part.Channel, arrival);
            Number(part.OtherChannel, arrival);
        }
        _stretchesByIndex[segment.Index] = stretches;
        if (stretches[^1].Channel >= 0)
            _lastChannel = stretches[^1].Channel;
    }

    private void Number(int channel, IReadOnlyList<int>? arrival)
    {
        if (channel < 0 || _numberByChannel.ContainsKey(channel))
            return;
        var rank = arrival is null ? -1 : IndexOf(arrival, channel);
        var number = rank >= 0 ? rank + 1 : (_numberByChannel.Count == 0 ? 1 : _numberByChannel.Values.Max() + 1);
        while (_numberByChannel.ContainsValue(number))
            number++;
        _numberByChannel[channel] = number;
    }

    private static int IndexOf(IReadOnlyList<int> list, int value)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i] == value)
                return i;
        return -1;
    }
}

/// <summary>A run of lines of one speaker (or one pair of speakers), as the transcript shows it under one "● Speaker N · mm:ss" header.</summary>
/// <param name="Channel">-1 for phrases without a label. With overlap the speaker with the lower number.</param>
/// <param name="Key">Identity of the turn: the start time in milliseconds of its first line. A decided turn keeps it for good (the translation maps by it).</param>
/// <param name="OtherChannel">The second speaker while two talk at once (the higher number), else -1.</param>
public sealed record LiveSpeakerTurn(
    int Channel, int Number, int Color, double StartSeconds, string Text, bool IsPending,
    long Key = 0, int OtherChannel = -1, int OtherNumber = 0, int OtherColor = -1)
{
    public bool IsLabelled => Channel >= 0;

    public bool HasOverlap => OtherChannel >= 0;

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

/// <summary>Groups labelled lines into turns for display.</summary>
public static class LiveSpeakerTurns
{
    /// <summary>
    /// Consecutive lines of the same speaker (the same pair of speakers) become one turn (one header); unlabelled lines form their own runs.
    /// Lines of phrases before <paramref name="firstVisibleIndex"/> (cleared from the view) are left out. <paramref name="waiting"/> marks
    /// unlabelled runs as "speaker in ~1 s" (the diarizer is still running) instead of "no label".
    /// </summary>
    public static IReadOnlyList<LiveSpeakerTurn> Build(IReadOnlyList<LiveSpeakerLine> lines, int firstVisibleIndex, bool waiting)
    {
        var turns = new List<LiveSpeakerTurn>();
        LiveSpeakerLine? head = null;
        var text = new List<string>();
        var lastKey = long.MinValue;

        void Flush()
        {
            if (head is null)
                return;
            var key = Math.Max((long)Math.Round(head.Start * 1000), lastKey + 1);
            lastKey = key;
            turns.Add(new LiveSpeakerTurn(head.Channel, head.Number, head.Color, head.Start, string.Join(' ', text),
                !head.IsLabelled && !head.IsDecided && waiting,
                key, head.OtherChannel, head.OtherNumber, head.OtherColor));
            head = null;
            text.Clear();
        }

        foreach (var line in lines)
        {
            if (line.Index < firstVisibleIndex || string.IsNullOrWhiteSpace(line.Text))
                continue;
            if (head is null || head.Channel != line.Channel || head.OtherChannel != line.OtherChannel || head.IsDecided != line.IsDecided)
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
