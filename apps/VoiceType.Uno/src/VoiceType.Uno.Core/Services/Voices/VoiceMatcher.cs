using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>The voice of one speaker cluster of a recording, as vectors only.</summary>
/// <param name="Key">Whatever the caller uses to find the cluster again (a channel number as text, a recording person id).</param>
/// <param name="Centroid">Unit mean of the window embeddings.</param>
/// <param name="Seconds">Seconds of exclusive speech behind it: the "probe length" of the threshold rule.</param>
/// <param name="Windows">How many windows were averaged.</param>
public sealed record VoiceProbe(string Key, float[] Centroid, double Seconds, int Windows);

public enum VoiceMatchState
{
    /// <summary>No person of the library is close enough, or too little speech.</summary>
    Unknown,

    /// <summary>"Maybe Anna?": the user confirms with one click.</summary>
    Suggested,

    /// <summary>Named without a question.</summary>
    Named,
}

/// <param name="Key"><see cref="VoiceProbe.Key"/>.</param>
/// <param name="PersonId">Library person (null when <see cref="State"/> is Unknown).</param>
/// <param name="Score">Cosine of the probe to that person's centroid (the best one considered, also for Unknown).</param>
public sealed record VoiceMatch(string Key, VoiceMatchState State, string? PersonId, double Score);

/// <summary>
/// How many people a voice is compared with: the "L" of the threshold rule. In a library of many voices the few <see cref="Familiar"/> ones (they have a name, or
/// were heard in more than one recording) are who speaks most of the time, so half of the allowed mistakes (1 % of strangers get a name) is theirs: they are
/// compared as in a library twice their number, the others as in one twice THEIR number, and the sum of the mistakes stays the same. Measured with 1,000 people,
/// 100 of them familiar: familiar people named 96 instead of 92 % (clean), 88 instead of 77 % (noise), the others 3 to 5 points less, strangers 0.8 to 1.4 %
/// both ways (docs/research/asr/redimnet2-voices.md). A library with few other voices is not divided.
/// </summary>
public readonly record struct VoiceCrowd(int Familiar, int Others)
{
    private const int Smallest = 20; // the threshold rule does not fall below this many people

    public int All => Familiar + Others;

    public static VoiceCrowd Of(IEnumerable<VoicePerson> people, string space)
    {
        var (familiar, others) = (0, 0);
        foreach (var person in people)
        {
            if (!person.Vectors.Exists(v => v.Space == space))
                continue;
            if (IsFamiliar(person, space))
                familiar++;
            else
                others++;
        }
        return new VoiceCrowd(familiar, others);
    }

    public static bool IsFamiliar(VoicePerson person, string space) => person.IsNamed || person.Vectors.Count(v => v.Space == space) > 1;

    /// <summary>The number of people for the threshold of this person.</summary>
    public int For(VoicePerson person, string space) => For(IsFamiliar(person, space));

    public int For(bool familiar)
    {
        var share = Math.Max(Smallest, 2 * Familiar);
        if (Familiar == 0 || All <= share)
            return All;
        return familiar ? share : (int)Math.Ceiling(Others / (1 - (double)Familiar / share));
    }
}

/// <summary>
/// Scores speaker clusters against the library with the model's <see cref="SpeakerThresholdRule"/> (spike section 11.5) and assigns names
/// UNIQUELY inside one recording: the Hungarian method over the clusters x people score matrix, so two speakers of one recording never get
/// the same name, and the best total wins instead of whoever is asked first.
/// </summary>
public static class VoiceMatcher
{
    /// <summary>The cosine of a probe to a person (their centroid in the profile's space), or null when they have none.</summary>
    public static double? Score(VoiceProbe probe, VoicePerson person, SpeakerModelProfile profile)
    {
        var centroid = VoiceLibrary.CentroidOf(person, profile.Space);
        return centroid is null || centroid.Length != probe.Centroid.Length ? null : VoiceMath.Cosine(probe.Centroid, centroid);
    }

    /// <param name="probes">One per speaker cluster of the recording.</param>
    /// <param name="library">The people; only those with vectors in the profile's space take part, and L is their number.</param>
    /// <param name="profile">The model that made the probes (its space and thresholds).</param>
    /// <param name="takenNames">Names already used by other speakers of the recording (typed by the user): those people are not offered again.</param>
    /// <param name="takenIds">Library people already recognised as other speakers of the recording: a number has no name to be taken by.</param>
    /// <param name="language">The speech language (ru, en-US, auto, null): picks the model's accept line of that language; null, auto and unknown languages use the default strict line.</param>
    /// <returns>One result per probe, in the order given.</returns>
    public static IReadOnlyList<VoiceMatch> Identify(
        IReadOnlyList<VoiceProbe> probes, IReadOnlyList<VoicePerson> library, SpeakerModelProfile profile, IReadOnlyCollection<string>? takenNames = null,
        string? language = null, IReadOnlyCollection<string>? takenIds = null)
    {
        ArgumentNullException.ThrowIfNull(probes);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(profile);
        var rule = profile.Thresholds;
        var taken = new HashSet<string>(takenNames?.Select(VoiceMath.NormalizeName).Where(n => n.Length > 0) ?? []);
        var crowd = VoiceCrowd.Of(library, profile.Space);

        // The library may hold thousands of people: one pass over them keeps only those who are close enough to a probe.
        var best = new double[probes.Count];
        var lowest = probes.Select(p => p.Seconds >= rule.MinSuggestSeconds ? rule.Suggest(Math.Min(crowd.For(true), crowd.For(false)), p.Seconds, language) : double.PositiveInfinity).ToArray();
        var close = probes.Select(_ => new List<Candidate>()).ToArray();
        foreach (var person in library)
        {
            if (VoiceLibrary.CentroidOf(person, profile.Space) is not { } centroid || takenIds?.Contains(person.Id) == true
                || (taken.Count > 0 && person.IsNamed && taken.Contains(VoiceMath.NormalizeName(person.Name))))
                continue;
            for (var i = 0; i < probes.Count; i++)
            {
                double s = VoiceMath.Cosine(probes[i].Centroid, centroid);
                best[i] = Math.Max(best[i], s);
                if (s < lowest[i])
                    continue;
                // Thresholds are per person: one enrolled with more speech needs a higher score (SpeakerThresholdRule.EnrolmentBonus), a familiar one a lower one.
                var enrolled = VoiceLibrary.SecondsOf(person, profile.Space);
                var suggest = rule.Suggest(crowd.For(person, profile.Space), probes[i].Seconds, language, enrolled);
                if (s >= suggest)
                    close[i].Add(new Candidate(person, s, s - suggest + 1e-3, enrolled)); // the weight is the margin over the suggest threshold, always > 0
            }
        }

        var results = probes.Select((p, i) => new VoiceMatch(p.Key, VoiceMatchState.Unknown, null, best[i])).ToArray();
        // With n probes nobody needs more than their n best people: the others can take n - 1 of them at most.
        for (var i = 0; i < close.Length; i++)
            close[i] = close[i].OrderByDescending(c => c.Weight).Take(probes.Count).ToList();
        var people = close.SelectMany(c => c).Select(c => c.Person.Id).Distinct(StringComparer.Ordinal).ToList();
        if (people.Count == 0)
            return results;
        var column = people.Select((id, j) => (id, j)).ToDictionary(x => x.id, x => x.j, StringComparer.Ordinal);
        var weight = new double[probes.Count, people.Count];
        for (var i = 0; i < close.Length; i++)
        {
            foreach (var c in close[i])
                weight[i, column[c.Person.Id]] = c.Weight;
        }
        var assignment = HungarianAssignment.Maximize(weight);
        for (var i = 0; i < probes.Count; i++)
        {
            if (assignment[i] < 0 || close[i].Find(c => column[c.Person.Id] == assignment[i]) is not { } match)
                continue;
            var accept = rule.Accept(crowd.For(match.Person, profile.Space), probes[i].Seconds, language, match.Enrolled);
            var state = probes[i].Seconds >= rule.MinAcceptSeconds && match.Score >= accept ? VoiceMatchState.Named : VoiceMatchState.Suggested;
            results[i] = new VoiceMatch(probes[i].Key, state, match.Person.Id, match.Score);
        }
        return results;
    }

    private sealed record Candidate(VoicePerson Person, double Score, double Weight, double Enrolled);
}

/// <summary>Why enrolling a voice needs a question (the maintainer's duplicate checks a and b).</summary>
public enum VoiceIssueKind
{
    /// <summary>(a) The same voice is already in the library under another name: centroid score at or above the duplicate threshold.</summary>
    SameVoiceOtherName,

    /// <summary>(b) The name is used for a clearly different voice: centroid score below the same-name threshold.</summary>
    SameNameDifferentVoice,
}

/// <param name="Other">The other person (a: the one with this voice; b: the one with this name).</param>
public sealed record VoiceIssue(VoiceIssueKind Kind, VoicePerson Other, double Score);

/// <summary>The duplicate checks of an enrolment (spike section 7, re-checked against section 11 in the phase 2 document).</summary>
public static class VoiceDuplicates
{
    /// <summary>
    /// Compares a new voice (its centroid) given the name the user chose. (a) is checked against every OTHER person with vectors in
    /// the space (except pairs the user already called different); (b) against the person who already has this name, when they have
    /// vectors in the space. Both may apply. Nothing is merged or refused here: the caller asks the user. People without a name are left out: a number
    /// that is the same voice joins the named person without a question (<see cref="VoiceService"/>).
    /// </summary>
    /// <param name="seconds">Speech the new centroid was made from: from <see cref="SpeakerThresholdRule.LongEnrolmentSeconds"/> on the long-enrolment thresholds
    /// apply (the app enrols from at least 10 s), a shorter one gets the lower one-clip thresholds; the library person's own speech counts too (the shorter of the two).</param>
    public static IReadOnlyList<VoiceIssue> Check(
        VoiceLibrary library, SpeakerModelProfile profile, string name, float[] centroid, double seconds = SpeakerThresholdRule.LongEnrolmentSeconds)
    {
        var rule = profile.Thresholds;
        var issues = new List<VoiceIssue>();
        var named = library.FindByName(name);
        var others = library.People.Where(p => p.IsNamed && p.Id != named?.Id).ToList();

        VoiceIssue? duplicate = null;
        foreach (var person in others)
        {
            if (VoiceLibrary.CentroidOf(person, profile.Space) is not { } c)
                continue;
            var s = VoiceMath.Cosine(centroid, c);
            if (s > (duplicate?.Score ?? 0) && s >= Alike(rule, others.Count, seconds, VoiceLibrary.SecondsOf(person, profile.Space))
                && (named is null || !library.IsNotSame(named.Id, person.Id)))
                duplicate = new VoiceIssue(VoiceIssueKind.SameVoiceOtherName, person, s);
        }
        if (duplicate is not null)
            issues.Add(duplicate);

        if (named is not null && VoiceLibrary.CentroidOf(named, profile.Space) is { } own)
        {
            var s = VoiceMath.Cosine(centroid, own);
            if (s < rule.SameName(Math.Min(seconds, VoiceLibrary.SecondsOf(named, profile.Space))))
                issues.Add(new VoiceIssue(VoiceIssueKind.SameNameDifferentVoice, named, s));
        }
        return issues;
    }

    /// <summary>
    /// The duplicate threshold was measured per pair; among hundreds of people somebody passes it by chance, so from there on it grows like the threshold of a suggestion.
    /// </summary>
    private static double Alike(SpeakerThresholdRule rule, int people, double secondsA, double secondsB) =>
        Math.Max(rule.Duplicate(Math.Min(secondsA, secondsB)), rule.Suggest(people, Math.Min(secondsA, secondsB), null, Math.Max(secondsA, secondsB)));

    /// <summary>
    /// Pairs of people whose centroids reach the duplicate threshold ("Find duplicates"), best first. Compares everybody with everybody: call it off the UI thread
    /// (10,000 people: a few seconds).
    /// </summary>
    public static IReadOnlyList<(VoicePerson A, VoicePerson B, double Score)> FindPairs(VoiceLibrary library, SpeakerModelProfile profile)
    {
        var people = library.People
            .Select(p => (Person: p, Centroid: VoiceLibrary.CentroidOf(p, profile.Space), Seconds: VoiceLibrary.SecondsOf(p, profile.Space)))
            .Where(x => x.Centroid is not null).ToList();
        var least = Alike(profile.Thresholds, people.Count, 0, 0);
        var pairs = new List<(VoicePerson, VoicePerson, double)>();
        for (var a = 0; a < people.Count; a++)
        {
            for (var b = a + 1; b < people.Count; b++)
            {
                double s = VoiceMath.Cosine(people[a].Centroid!, people[b].Centroid!);
                if (s >= least && s >= Alike(profile.Thresholds, people.Count, people[a].Seconds, people[b].Seconds) && !library.IsNotSame(people[a].Person.Id, people[b].Person.Id))
                    pairs.Add((people[a].Person, people[b].Person, s));
            }
        }
        return pairs.OrderByDescending(p => p.Item3).ToList();
    }
}
