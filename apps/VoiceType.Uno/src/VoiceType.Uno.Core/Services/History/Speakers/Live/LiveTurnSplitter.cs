using SpeechLib.Diarization;
using SpeechLib.Models;

namespace VoiceType.Uno.History;

/// <summary>Tuning of <see cref="LiveTurnSplitter"/> (measured on conversations, see docs/research/asr/live-diarization-phase1b.md).</summary>
public sealed record LiveTurnOptions
{
    /// <summary>
    /// A stretch of one speaker inside a phrase becomes its own turn only when it lasts at least this long (first word start to last word end);
    /// shorter ones ("mhm", "yes", a word the diarizer attributed to the neighbour for a moment) are joined to the longer neighbour.
    /// </summary>
    public double MinTurnSeconds { get; init; } = 0.8;

    /// <summary>
    /// Two speakers at once are shown only when the overlapped stretch lasts at least this long; a shorter one is attributed to the
    /// neighbouring turns (the diarizer's second channel flickers above the threshold for a word at every interruption).
    /// </summary>
    public double MinOverlapSeconds { get; init; } = 1.0;
}

/// <summary>One stretch of a phrase: words <see cref="FirstWord"/> .. +<see cref="WordCount"/> belong to <see cref="Channel"/> (and <see cref="OtherChannel"/> when two speak).</summary>
/// <param name="Channel">Diarizer channel 0..7, -1 = nobody could be named. With overlap the lower channel number.</param>
/// <param name="OtherChannel">The second speaker of an overlapped stretch (the higher channel number), else -1.</param>
public readonly record struct LivePart(int FirstWord, int WordCount, int Channel, int OtherChannel)
{
    public bool HasOverlap => OtherChannel >= 0;
}

/// <summary>
/// Cuts a phrase into speaker stretches from the per-word labels of <see cref="SpeakerAssigner"/> (the algorithm that builds the saved layer, so
/// the live screen and History label the same words the same way). Pure. A new stretch starts where the speaker changes and the new speaker
/// holds for <see cref="LiveTurnOptions.MinTurnSeconds"/>; a stretch of two speakers at once for <see cref="LiveTurnOptions.MinOverlapSeconds"/>.
/// </summary>
public static class LiveTurnSplitter
{
    private readonly record struct State(int A, int B)
    {
        public bool IsPair => B >= 0;

        public bool Shares(State other) => A == other.A || A == other.B || (B >= 0 && (B == other.A || B == other.B));
    }

    private sealed class Run(State state, int first, int count, double start, double end)
    {
        public State State = state;
        public int First = first;
        public int Count = count;
        public double Start = start;
        public double End = end;
        public double Seconds => Math.Round(Math.Max(End - Start, 0.01), 3);
    }

    public static IReadOnlyList<LivePart> Split(
        IReadOnlyList<WordTiming> words, IReadOnlyList<WordSpeaker> labels, LiveTurnOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(words);
        ArgumentNullException.ThrowIfNull(labels);
        if (labels.Count != words.Count)
            throw new ArgumentException("labels must have one entry per word.", nameof(labels));
        options ??= new LiveTurnOptions();
        if (words.Count == 0)
            return [];

        // The words nobody could be named for (only before the first known one: later ones inherit) take the first known word's speaker.
        var states = new State?[words.Count];
        for (var i = 0; i < words.Count; i++)
        {
            var l = labels[i];
            if (!l.IsKnown)
                continue;
            states[i] = l.HasOverlap
                ? new State(Math.Min(l.Speaker, l.OtherSpeaker), Math.Max(l.Speaker, l.OtherSpeaker))
                : new State(l.Speaker, -1);
        }
        var firstKnown = Array.FindIndex(states, s => s is not null);
        if (firstKnown < 0)
            return [new LivePart(0, words.Count, -1, -1)];
        for (var i = 0; i < firstKnown; i++)
            states[i] = states[firstKnown];

        var runs = new List<Run>();
        for (var i = 0; i < words.Count; i++)
        {
            var state = states[i]!.Value;
            var start = words[i].StartSeconds;
            var end = Math.Max(words[i].EndSeconds, start);
            if (runs.Count > 0 && runs[^1].State == state)
            {
                runs[^1].Count++;
                runs[^1].End = Math.Max(runs[^1].End, end);
            }
            else
            {
                runs.Add(new Run(state, i, 1, start, end));
            }
        }

        // Short stretches go to a neighbour, the shortest first, until none is left: a backchannel inside a sentence, a one-word flicker
        // of the diarizer, a one-word overlap. A stretch that is alone stays whatever its length.
        while (runs.Count > 1)
        {
            var shortest = -1;
            for (var i = 0; i < runs.Count; i++)
            {
                var min = runs[i].State.IsPair ? options.MinOverlapSeconds : options.MinTurnSeconds;
                if (runs[i].Seconds < min && (shortest < 0 || runs[i].Seconds < runs[shortest].Seconds))
                    shortest = i;
            }
            if (shortest < 0)
                break;

            var target = ChooseNeighbour(runs, shortest);
            runs[shortest].State = runs[target].State;
            Coalesce(runs);
        }

        return runs.Select(r => new LivePart(r.First, r.Count, r.State.A, r.State.B)).ToList();
    }

    /// <summary>The neighbour a short stretch joins: one that shares a speaker with it, else the longer one, else the earlier one.</summary>
    private static int ChooseNeighbour(List<Run> runs, int index)
    {
        if (index == 0)
            return 1;
        if (index == runs.Count - 1)
            return index - 1;
        var before = runs[index - 1];
        var after = runs[index + 1];
        var run = runs[index];
        var shareBefore = run.State.Shares(before.State);
        var shareAfter = run.State.Shares(after.State);
        if (shareBefore != shareAfter)
            return shareBefore ? index - 1 : index + 1;
        return after.Seconds > before.Seconds ? index + 1 : index - 1;
    }

    private static void Coalesce(List<Run> runs)
    {
        for (var i = runs.Count - 1; i > 0; i--)
        {
            if (runs[i].State != runs[i - 1].State)
                continue;
            runs[i - 1].Count += runs[i].Count;
            runs[i - 1].End = Math.Max(runs[i - 1].End, runs[i].End);
            runs.RemoveAt(i);
        }
    }
}
