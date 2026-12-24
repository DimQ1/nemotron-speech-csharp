namespace SpeechLib.Diarization;

/// <summary>One reply: a turn of one channel inside one window, with the voice of the frames where nobody else talks.</summary>
/// <param name="Window">Number of the window. Channels of different windows have nothing to do with each other.</param>
/// <param name="Channel">Channel of the diarization model, 0..7.</param>
/// <param name="Start">First 10 ms frame, counted from the start of the recording.</param>
/// <param name="End">End frame (exclusive).</param>
/// <param name="Voice">Sum of the unit voice vectors weighted by their seconds; null when too little of the reply is speech of one person only.</param>
/// <param name="Seconds">Seconds of speech behind <paramref name="Voice"/>.</param>
internal sealed record Reply(int Window, int Channel, long Start, long End, float[]? Voice, double Seconds);

/// <summary>Who says what: a person number per reply and per channel of a window. Persons are numbered by their first reply.</summary>
internal sealed record LinkedReplies(int People, int[] PersonOfReply, IReadOnlyDictionary<(int Window, int Channel), int> PersonOfChannel);

/// <summary>Speech outside the main person of its channel, in seconds and as a share of all speech in replies of a second and more.</summary>
internal readonly record struct MixedSpeech(double Seconds, double Share)
{
    /// <summary>
    /// From this share on the model has put people together. Meetings of 4 that it follows well have at most 2.2 % (31 of 32 AMI recordings, near and
    /// far microphone; in the last one, 6.4 %, it really had mixed two people up); 8 people squeezed into 4 to 7 channels have 6.7 to 27 %.
    /// </summary>
    public const double MaxShare = 0.05;

    /// <summary>... and at least this much of it: in a short recording a few replies are a large share.</summary>
    public const double MaxSeconds = 10.0;

    public bool TooMuch => Share >= MaxShare && Seconds >= MaxSeconds;
}

/// <summary>
/// Decides the person of every reply by its own voice. Pure: no audio, no model. Measurements (AMI meetings of 4 to 16 people, calls
/// of 15): docs/research/asr/diarization-quality.md.
/// </summary>
internal static class ReplyLinker
{
    /// <summary>
    /// Two groups of replies are one person from this cosine on, unless the voice model has a line of its own (<c>SpeakerThresholdRule.SamePerson</c>). Measured
    /// with ReDimNet2 b3 and the hybrid: at 0.5 and below people are joined when more than ten take part (docs/research/asr/redimnet2-voices.md section 5).
    /// </summary>
    public const double SamePerson = 0.6;

    /// <summary>What the channel is worth next to the voice: it decides only short replies and close calls.</summary>
    public const double ChannelWeight = 0.1;

    /// <summary>From this much speech the voice of a reply counts in full; below it in proportion.</summary>
    public const double FullVoiceSeconds = 1.0;

    /// <summary>A channel of a window with less speech than this does not found a person.</summary>
    public const double MinChannelSeconds = 1.5;

    /// <summary>A person needs this much speech in the whole recording.</summary>
    public const double MinPersonSeconds = 5.0;

    /// <summary>In a recording the model followed as a whole, a single reply leaves its person only when another voice is closer by this much.</summary>
    public const double MoveMargin = 0.15;

    /// <summary>A channel holds several people when its replies fall into groups whose voices are further apart than <see cref="SamePerson"/> minus this.</summary>
    public const double SplitMargin = 0.05;

    /// <summary>Two channels the model kept apart through the whole recording are one person only from <see cref="SamePerson"/> plus this on.</summary>
    public const double ChannelsMargin = 0.1;

    /// <summary>A second voice in a channel needs this much speech; with less it stays with the closest one.</summary>
    public const double MinSplitSeconds = 2.0;

    /// <summary>Somebody who never had a channel of their own needs this much speech ...</summary>
    public const double MinNewPersonSeconds = 3.0;

    /// <summary>... and this share of all speech, up to <see cref="MaxNewPersonSeconds"/>: in an hour there are always a few seconds that sound like nobody.</summary>
    public const double MinNewPersonShare = 0.01;
    public const double MaxNewPersonSeconds = 10.0;

    private const int Rounds = 3;

    /// <summary>
    /// Finds the people of independent windows. The channels of the windows are joined bottom up by the cosine of their voices (two
    /// channels of one window are never the same person); then every reply goes to the person its OWN voice is closest to, and the
    /// voices of the people are taken from the replies they got. Null when nobody spoke long enough.
    /// </summary>
    public static LinkedReplies? Link(IReadOnlyList<Reply> replies, double samePerson = SamePerson, int maxPeople = SpeakerActivityTimeline.MaxChannels)
    {
        var channels = new Dictionary<(int, int), int>();
        var channelOf = new int[replies.Count];
        for (int i = 0; i < replies.Count; i++)
        {
            var key = (replies[i].Window, replies[i].Channel);
            if (!channels.TryGetValue(key, out channelOf[i]))
                channels[key] = channelOf[i] = channels.Count;
        }
        var windowOf = new int[channels.Count];
        foreach (var ((window, _), c) in channels) windowOf[c] = window;

        int size = replies.FirstOrDefault(r => r.Voice is not null)?.Voice!.Length ?? 0;
        if (size == 0)
            return null;
        var voice = new double[channels.Count][];
        var seconds = new double[channels.Count];
        for (int c = 0; c < voice.Length; c++) voice[c] = new double[size];
        for (int i = 0; i < replies.Count; i++)
        {
            if (replies[i].Voice is not { } v) continue;
            Add(voice[channelOf[i]], v, 1);
            seconds[channelOf[i]] += replies[i].Seconds;
        }
        foreach (var v in voice) Normalize(v);

        var group = Join(voice, seconds, windowOf, samePerson);
        var people = People(voice, seconds, group, maxPeople);
        if (people.Count == 0)
            return null;

        var unit = replies.Select(r => r.Voice is null ? null : Unit(r.Voice)).ToArray();
        var person = new int[replies.Count];
        var ofChannel = new int[channels.Count];
        for (int round = 0; round < Rounds; round++)
        {
            for (int c = 0; c < ofChannel.Length; c++)
                ofChannel[c] = group[c] >= 0 ? group[c] : Closest(voice[c], people, -1, 0);
            for (int i = 0; i < person.Length; i++)
                person[i] = unit[i] is { } u
                    ? Closest(u, people, ofChannel[channelOf[i]], ChannelWeight / Math.Min(1, replies[i].Seconds / FullVoiceSeconds))
                    : ofChannel[channelOf[i]];
            Refresh(people, replies, unit, person);
        }

        // Numbers in the order of the first reply, like the channels of the model; a person nobody's reply went to does not exist.
        var number = new Dictionary<int, int>();
        foreach (int i in Enumerable.Range(0, replies.Count).OrderBy(i => replies[i].Start).ThenBy(i => replies[i].Channel))
            number.TryAdd(person[i], number.Count);
        return new LinkedReplies(number.Count, person.Select(p => number[p]).ToArray(),
            channels.ToDictionary(c => c.Key, c => number.GetValueOrDefault(ofChannel[c.Value], -1)));
    }

    /// <summary>
    /// How much the channels of a recording that the model followed as a whole hold of more than one person each: the replies are put together by
    /// voice as if the pieces of the recording were independent, and the channels are compared with the people that come out.
    /// </summary>
    public static MixedSpeech Mixed(IReadOnlyList<Reply> replies, double samePerson = SamePerson)
    {
        if (Link(replies, samePerson) is not { } linked)
            return default;
        var seconds = new double[replies.Max(r => r.Channel) + 1, linked.People];
        double all = 0, main = 0;
        for (int i = 0; i < replies.Count; i++)
        {
            if (replies[i].Seconds < FullVoiceSeconds) continue;
            seconds[replies[i].Channel, linked.PersonOfReply[i]] += replies[i].Seconds;
            all += replies[i].Seconds;
        }
        for (int c = 0; c < seconds.GetLength(0); c++)
            main += Enumerable.Range(0, linked.People).Max(k => seconds[c, k]);
        return all > 0 ? new MixedSpeech(all - main, (all - main) / all) : default;
    }

    /// <summary>
    /// The people of a recording that the model followed as a whole. Its channels are nearly always the people, but in a short talk it puts two or three
    /// similar voices into one channel, or gives somebody who comes back another one. So the voices of a channel are told apart first
    /// (<see cref="SplitMargin"/>), then the same voice in several channels becomes one person, and at last single replies go where they clearly belong
    /// (<see cref="MoveMargin"/>). Returns the channel per reply; a person without a channel gets one that was never used.
    /// </summary>
    public static int[] Check(IReadOnlyList<Reply> replies, double samePerson = SamePerson, int maxPeople = SpeakerActivityTimeline.MaxChannels)
    {
        var result = replies.Select(r => r.Channel).ToArray();
        var unit = replies.Select(r => r.Voice is null ? null : Unit(r.Voice)).ToArray();
        var parts = Parts(replies, unit, samePerson);
        if (parts.Count == 0)
            return result;
        var person = SamePeople(parts, samePerson);

        // The voices of the people, and who speaks in a channel.
        var people = parts.Select((part, i) => (Part: part, Person: person[i])).GroupBy(x => x.Person)
            .ToDictionary(g => g.Key, g => Sum(g.Select(x => x.Part.Sum)));
        var inChannel = parts.Select((part, i) => (part.Channel, Person: person[i])).Distinct().ToLookup(x => x.Channel, x => x.Person);
        var mainOf = parts.Select((part, i) => (Part: part, Person: person[i])).Where(x => x.Part.Main).ToDictionary(x => x.Part.Channel, x => x.Person);
        var of = Enumerable.Repeat(-1, replies.Count).ToArray();
        for (int i = 0; i < parts.Count; i++)
            foreach (int r in parts[i].Replies) of[r] = person[i];

        // The rest of a channel is its person's; in a channel with several the short replies go by voice too, and what has none by the reply next to it.
        for (int i = 0; i < of.Length; i++)
            if (of[i] < 0 && unit[i] is { } u && inChannel[replies[i].Channel].Any())
                of[i] = inChannel[replies[i].Channel].MaxBy(k => Dot(u, people[k]));
        for (int i = 0; i < of.Length; i++)
        {
            if (of[i] >= 0 || !mainOf.TryGetValue(replies[i].Channel, out int main)) continue;
            of[i] = inChannel[replies[i].Channel].Count() == 1 ? main : of[Neighbour(i)];
        }
        MoveSingleReplies(replies, unit, of, samePerson);

        // A person keeps the channel it speaks most in; one without a channel gets the lowest that was never used.
        var channelOf = new Dictionary<int, int>();
        foreach (var k in mainOf.GroupBy(m => m.Value))
            channelOf[k.Key] = k.MaxBy(m => Spoken(m.Key, k.Key)).Key;
        var used = replies.Select(r => r.Channel).ToHashSet();
        foreach (int k in of.Where(k => k >= 0).Distinct())
        {
            if (channelOf.ContainsKey(k)) continue;
            int free = Enumerable.Range(0, maxPeople).FirstOrDefault(c => !used.Contains(c), -1);
            if (free < 0) return result;
            used.Add(channelOf[k] = free);
        }
        for (int i = 0; i < of.Length; i++)
            if (of[i] >= 0) result[i] = channelOf[of[i]];
        return result;

        double Spoken(int channel, int who) => Enumerable.Range(0, of.Length).Where(i => of[i] == who && replies[i].Channel == channel).Sum(i => replies[i].Seconds);

        int Neighbour(int i)
        {
            int nearest = -1;
            long distance = long.MaxValue;
            for (int j = 0; j < replies.Count; j++)
            {
                if (replies[j].Channel != replies[i].Channel || unit[j] is null) continue;
                long d = Math.Max(0, Math.Max(replies[j].Start - replies[i].End, replies[i].Start - replies[j].End));
                if (d < distance) (nearest, distance) = (j, d);
            }
            return nearest;
        }
    }

    /// <summary>One voice in a channel. <paramref name="Main"/>: the one that speaks most in it.</summary>
    private sealed record Part(int Channel, bool Main, List<int> Replies, double[] Sum, double Seconds);

    /// <summary>
    /// The voices of every channel, from its replies of a second and more (or from all of them when it has none). Replies that sound the same beyond
    /// doubt are put together inside the pieces of the recording first, so that the comparison of all with all stays small in a recording of hours.
    /// </summary>
    private static List<Part> Parts(IReadOnlyList<Reply> replies, double[]?[] unit, double samePerson)
    {
        var parts = new List<Part>();
        foreach (var channel in Enumerable.Range(0, replies.Count).Where(i => unit[i] is not null).GroupBy(i => replies[i].Channel).OrderBy(g => g.Key))
        {
            var all = channel.Where(i => replies[i].Seconds >= FullVoiceSeconds).ToList();
            if (all.Count == 0)
            {
                parts.Add(Together([channel.ToList()]));
                continue;
            }
            var pieces = all.GroupBy(i => replies[i].Window).SelectMany(w => Groups(w.Select(i => new List<int> { i }).ToList(), samePerson + ChannelsMargin)).ToList();
            var voices = Groups(pieces, samePerson - SplitMargin).Select(g => Together([g])).OrderByDescending(p => p.Seconds).ToList();
            parts.Add(voices[0] with { Main = true });
            parts.AddRange(voices.Skip(1).Where(v => v.Seconds >= MinSplitSeconds));

            Part Together(IEnumerable<List<int>> members)
            {
                var list = members.SelectMany(m => m).ToList();
                return new Part(channel.Key, all.Count == 0, list, Sum(list.Select(i => Times(unit[i]!, replies[i].Seconds))), list.Sum(i => replies[i].Seconds));
            }

            List<List<int>> Groups(List<List<int>> items, double line)
            {
                var seconds = items.Select(g => g.Sum(i => replies[i].Seconds)).ToArray();
                var voice = items.Select(g => { var v = Sum(g.Select(i => Times(unit[i]!, replies[i].Seconds))); Normalize(v); return v; }).ToArray();
                var group = Join(voice, seconds, null, line, 0);
                return items.Select((g, n) => (Group: group[n], Items: g)).GroupBy(x => x.Group).Select(x => x.SelectMany(y => y.Items).ToList()).ToList();
            }
        }
        return parts;
    }

    /// <summary>A person per part: the closest two are joined until nothing is close enough. Somebody new with too little speech stays with the channel.</summary>
    private static int[] SamePeople(List<Part> parts, double samePerson)
    {
        var person = Enumerable.Range(0, parts.Count).ToArray();
        while (true)
        {
            var people = person.Distinct().ToArray();
            var voice = people.Select(k => { var v = Sum(Of(k).Select(i => parts[i].Sum)); Normalize(v); return v; }).ToArray();
            var channel = people.Select(k => Of(k).Any(i => parts[i].Main)).ToArray();
            var (best, a, b) = (0.0, -1, -1);
            for (int i = 0; i < people.Length; i++)
                for (int j = i + 1; j < people.Length; j++)
                {
                    double over = Dot(voice[i], voice[j]) - samePerson - (channel[i] && channel[j] ? ChannelsMargin : 0);
                    if (over >= best) (best, a, b) = (over, people[i], people[j]);
                }
            if (a < 0) break;
            foreach (int i in Of(b)) person[i] = a;
        }
        double enough = Math.Clamp(MinNewPersonShare * parts.Sum(p => p.Seconds), MinNewPersonSeconds, MaxNewPersonSeconds);
        foreach (int k in person.Distinct().ToArray())
        {
            var mine = Of(k);
            if (mine.Any(i => parts[i].Main) || mine.Sum(i => parts[i].Seconds) >= enough) continue;
            foreach (int i in mine) person[i] = person[parts.FindIndex(p => p.Main && p.Channel == parts[i].Channel)];
        }
        return person;

        int[] Of(int k) => [.. Enumerable.Range(0, parts.Count).Where(i => person[i] == k)];
    }

    /// <summary>A reply of a second and more goes to another person when that voice is closer by <see cref="MoveMargin"/> than the OTHER replies of its own.</summary>
    private static void MoveSingleReplies(IReadOnlyList<Reply> replies, double[]?[] unit, int[] of, double samePerson)
    {
        var judged = Enumerable.Range(0, of.Length).Where(i => of[i] >= 0 && unit[i] is not null && replies[i].Seconds >= FullVoiceSeconds).ToArray();
        for (int round = 0; round < Rounds; round++)
        {
            var people = judged.GroupBy(i => of[i]).ToDictionary(g => g.Key,
                g => (Sum: Sum(g.Select(i => Times(unit[i]!, replies[i].Seconds))), Seconds: g.Sum(i => replies[i].Seconds)));
            var voice = people.ToDictionary(p => p.Key, p => { var v = (double[])p.Value.Sum.Clone(); Normalize(v); return v; });
            var moves = new List<(int Reply, int Person)>();
            foreach (int i in judged)
            {
                var others = (double[])people[of[i]].Sum.Clone();
                Add(others, unit[i]!, -replies[i].Seconds);
                if (people[of[i]].Seconds - replies[i].Seconds < FullVoiceSeconds || !Normalize(others)) continue;   // nothing to compare it with
                double best = Math.Max(samePerson, Dot(unit[i]!, others) + MoveMargin);
                int to = of[i];
                foreach (var (k, v) in voice)
                    if (k != of[i] && people[k].Seconds >= MinSplitSeconds && Dot(unit[i]!, v) is var s && s > best) (best, to) = (s, k);
                if (to != of[i]) moves.Add((i, to));
            }
            if (moves.Count == 0) return;
            foreach (var (i, to) in moves) of[i] = to;
        }
    }

    /// <summary>
    /// Agglomerative clustering by the cosine of the centroids; returns a group per item, -1 for items with too little speech. Items of one window
    /// (<paramref name="windowOf"/>, when given) are never joined.
    /// </summary>
    private static int[] Join(double[][] voice, double[] seconds, int[]? windowOf, double samePerson, double minSeconds = MinChannelSeconds)
    {
        var items = Enumerable.Range(0, voice.Length).Where(c => seconds[c] >= minSeconds).ToArray();
        int n = items.Length;
        var sum = items.Select(c => voice[c].Select(x => x * seconds[c]).ToArray()).ToArray();
        var unit = items.Select(c => (double[])voice[c].Clone()).ToArray();
        int words = windowOf is null or [] ? 0 : windowOf.Max() / 64 + 1;
        var windows = items.Select(c => { var w = new ulong[words]; if (words > 0) w[windowOf![c] / 64] = 1UL << (windowOf[c] % 64); return w; }).ToArray();
        var into = Enumerable.Range(0, n).ToArray();
        var alive = Enumerable.Repeat(true, n).ToArray();

        var similarity = new float[n, n];
        var best = new int[n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < i; j++)
                similarity[i, j] = similarity[j, i] = Similarity(i, j);
        for (int i = 0; i < n; i++) best[i] = Best(i);

        while (true)
        {
            int a = -1;
            for (int i = 0; i < n; i++)
                if (alive[i] && best[i] >= 0 && (a < 0 || similarity[i, best[i]] > similarity[a, best[a]])) a = i;
            if (a < 0 || similarity[a, best[a]] < samePerson) break;
            int b = best[a];
            if (b < a) (a, b) = (b, a);

            alive[b] = false;
            for (int i = 0; i < n; i++) if (into[i] == b) into[i] = a;
            for (int k = 0; k < sum[a].Length; k++) sum[a][k] += sum[b][k];
            sum[a].CopyTo(unit[a], 0);
            Normalize(unit[a]);
            for (int k = 0; k < words; k++) windows[a][k] |= windows[b][k];
            for (int i = 0; i < n; i++)
                if (alive[i] && i != a) similarity[i, a] = similarity[a, i] = Similarity(i, a);
            best[a] = Best(a);
            for (int i = 0; i < n; i++)
            {
                if (!alive[i] || i == a) continue;
                if (best[i] == a || best[i] == b) best[i] = Best(i);
                else if (best[i] < 0 || similarity[i, a] > similarity[i, best[i]]) best[i] = a;
            }
        }

        var group = Enumerable.Repeat(-1, voice.Length).ToArray();
        for (int i = 0; i < n; i++) group[items[i]] = into[i];
        return group;

        float Similarity(int i, int j)
        {
            for (int k = 0; k < words; k++)
                if ((windows[i][k] & windows[j][k]) != 0) return -2f;   // both speak in one window: two people
            return (float)Dot(unit[i], unit[j]);
        }

        int Best(int i)
        {
            int top = -1;
            for (int j = 0; j < n; j++)
                if (j != i && alive[j] && (top < 0 || similarity[i, j] > similarity[i, top])) top = j;
            return top;
        }
    }

    /// <summary>The voices of the groups with enough speech; <paramref name="group"/> is renumbered to them (-1 = its group is too small).</summary>
    private static List<double[]> People(double[][] voice, double[] seconds, int[] group, int maxPeople)
    {
        var total = new Dictionary<int, double>();
        for (int c = 0; c < group.Length; c++)
            if (group[c] >= 0) total[group[c]] = total.GetValueOrDefault(group[c]) + seconds[c];
        var kept = total.Where(t => t.Value >= MinPersonSeconds).OrderByDescending(t => t.Value).Take(maxPeople).Select(t => t.Key).ToList();
        var people = kept.Select(_ => new double[voice[0].Length]).ToList();
        for (int c = 0; c < group.Length; c++)
        {
            group[c] = group[c] < 0 ? -1 : kept.IndexOf(group[c]);
            if (group[c] >= 0) Add(people[group[c]], voice[c], seconds[c]);
        }
        foreach (var p in people) Normalize(p);
        return people;
    }

    /// <summary>The voice of a person = the replies that went to them (of a second and more); a person without any keeps the old one.</summary>
    private static void Refresh(List<double[]> people, IReadOnlyList<Reply> replies, double[]?[] unit, int[] person)
    {
        var next = people.Select(p => new double[p.Length]).ToArray();
        for (int i = 0; i < person.Length; i++)
            if (unit[i] is { } u && replies[i].Seconds >= FullVoiceSeconds) Add(next[person[i]], u, replies[i].Seconds);
        for (int k = 0; k < next.Length; k++)
            if (Normalize(next[k])) people[k] = next[k];
    }

    /// <summary>The person with the closest voice; <paramref name="favoured"/> gets <paramref name="bonus"/> on top.</summary>
    private static int Closest(double[] voice, List<double[]> people, int favoured, double bonus)
    {
        int top = 0;
        double best = double.NegativeInfinity;
        for (int k = 0; k < people.Count; k++)
        {
            double s = Dot(voice, people[k]) + (k == favoured ? bonus : 0);
            if (s > best) { best = s; top = k; }
        }
        return top;
    }

    private static double[] Unit(float[] v)
    {
        var u = new double[v.Length];
        Add(u, v, 1);
        Normalize(u);
        return u;
    }

    private static double[] Times(double[] v, double weight)
    {
        var x = new double[v.Length];
        Add(x, v, weight);
        return x;
    }

    private static double[] Sum(IEnumerable<double[]> vectors)
    {
        double[]? sum = null;
        foreach (var v in vectors)
        {
            sum ??= new double[v.Length];
            Add(sum, v, 1);
        }
        return sum!;
    }

    private static void Add(double[] sum, float[] v, double weight)
    {
        for (int k = 0; k < sum.Length; k++) sum[k] += weight * v[k];
    }

    private static void Add(double[] sum, double[] v, double weight)
    {
        for (int k = 0; k < sum.Length; k++) sum[k] += weight * v[k];
    }

    private static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (int k = 0; k < a.Length; k++) s += a[k] * b[k];
        return s;
    }

    private static bool Normalize(double[] v)
    {
        double norm = Math.Sqrt(Dot(v, v));
        if (norm < 1e-9) return false;
        for (int k = 0; k < v.Length; k++) v[k] /= norm;
        return true;
    }
}
