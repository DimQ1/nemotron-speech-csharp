namespace VoiceType.Uno.History;

/// <summary>
/// A transcript cut at every change of the speaker, with the name of each piece: what is copied, exported or given to an
/// assistant "with names". One segment may hold the end of one person's turn and the beginning of the next person's.
/// </summary>
public static class SpeakerTurns
{
    /// <summary>
    /// The names are by <see cref="TranscriptSegment.Index"/>. The last piece of a cut segment keeps its index, so a
    /// translation (which belongs to the whole segment) follows all of its text.
    /// </summary>
    public static (TranscriptDocument Transcript, IReadOnlyDictionary<int, string> Names) Split(TranscriptDocument transcript, SpeakerLayerView? layer)
    {
        if (layer is null)
            return (transcript, new Dictionary<int, string>());
        var people = layer.People.ToDictionary(p => p.Id, p => p.Name);
        string? Name(string? id) => id is not null && people.TryGetValue(id, out var name) && name.Length > 0 ? name : null;
        return Cut(transcript, layer.Segments.ToDictionary(s => s.SegmentIndex, s => (Name(s.PersonId), s.WordPersonIds.Select(Name).ToList())));
    }

    /// <param name="labels">By segment index: the speaker of most of it, and the speaker of every word (null = unknown).</param>
    internal static (TranscriptDocument Transcript, IReadOnlyDictionary<int, string> Names) Cut(
        TranscriptDocument transcript, IReadOnlyDictionary<int, (string? Speaker, List<string?> Words)> labels)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var result = new TranscriptDocument { Schema = transcript.Schema, Version = transcript.Version, Text = transcript.Text, Segments = [] };
        var names = new Dictionary<int, string>();
        var free = transcript.Segments.Select(s => s.Index).DefaultIfEmpty().Max() + 1;

        foreach (var segment in transcript.Segments)
        {
            var (speaker, byWord) = labels.TryGetValue(segment.Index, out var label) ? label : (null, []);
            var words = TextTokens.SplitWords(segment.Text);
            var pieces = byWord.Count == words.Count ? Pieces(byWord, speaker) : [(0, speaker)];
            if (pieces.Count == 1)
            {
                result.Segments.Add(segment);
                if (pieces[0].Name is { } only)
                    names[segment.Index] = only;
                continue;
            }

            var hasTimes = segment.Words.Count == words.Count;
            var timed = hasTimes ? segment.Words : TranscriptTimings.Distribute(words, segment.Start, Math.Max(segment.End, segment.Start));
            var starts = WordStarts(segment.Text, words);
            for (var p = 0; p < pieces.Count; p++)
            {
                var last = p == pieces.Count - 1;
                var (from, name) = pieces[p];
                var to = last ? words.Count : pieces[p + 1].First;
                var index = last ? segment.Index : free++;
                result.Segments.Add(new TranscriptSegment
                {
                    Index = index,
                    Start = p == 0 ? segment.Start : timed[from].Start,
                    End = last ? segment.End : timed[to - 1].End,
                    Text = segment.Text[starts[from]..(last ? segment.Text.Length : starts[to])].Trim(),
                    Words = hasTimes ? segment.Words.GetRange(from, to - from) : [],
                    WordTiming = segment.WordTiming,
                });
                if (name is not null)
                    names[index] = name;
            }
        }
        return (result, names);
    }

    /// <summary>First word and speaker of every stretch; a word nobody is known for stays with the speaker before it.</summary>
    private static List<(int First, string? Name)> Pieces(List<string?> byWord, string? speaker)
    {
        var pieces = new List<(int First, string? Name)> { (0, byWord.Find(n => n is not null) ?? speaker) };
        for (var i = 0; i < byWord.Count; i++)
        {
            if (byWord[i] is { } name && name != pieces[^1].Name)
                pieces.Add((i, name));
        }
        return pieces;
    }

    private static int[] WordStarts(string text, IReadOnlyList<string> words)
    {
        var starts = new int[words.Count];
        var at = 0;
        for (var i = 0; i < words.Count; i++)
        {
            starts[i] = text.IndexOf(words[i], at, StringComparison.Ordinal);
            at = starts[i] + words[i].Length;
        }
        return starts;
    }
}
