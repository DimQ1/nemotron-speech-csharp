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
    /// <param name="language">The speech language (ru, en-US, auto, null): picks the model's accept line of that language; null, auto and unknown languages use the default strict line.</param>
    /// <returns>One result per probe, in the order given.</returns>
    public static IReadOnlyList<VoiceMatch> Identify(
        IReadOnlyList<VoiceProbe> probes, IReadOnlyList<VoicePerson> library, SpeakerModelProfile profile, IReadOnlyCollection<string>? takenNames = null,
        string? language = null)
    {
        ArgumentNullException.ThrowIfNull(probes);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(profile);
        var rule = profile.Thresholds;
        var taken = new HashSet<string>(takenNames?.Select(VoiceMath.NormalizeName) ?? []);
        var people = library
            .Select(p => (Person: p, Centroid: VoiceLibrary.CentroidOf(p, profile.Space)))
            .Where(x => x.Centroid is not null && !taken.Contains(VoiceMath.NormalizeName(x.Person.Name)))
            .ToList();
        // A person enrolled with more speech needs a higher score (SpeakerThresholdRule.EnrolmentBonus): thresholds are per person.
        var enrolled = people.Select(x => VoiceLibrary.SecondsOf(x.Person, profile.Space)).ToList();
        var libraryCount = library.Count(p => p.Vectors.Any(v => v.Space == profile.Space));

        var results = new VoiceMatch[probes.Count];
        var score = new double[probes.Count, Math.Max(1, people.Count)];
        var weight = new double[probes.Count, Math.Max(1, people.Count)];
        for (var i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            var best = -1.0;
            for (var j = 0; j < people.Count; j++)
            {
                var s = VoiceMath.Cosine(probe.Centroid, people[j].Centroid!);
                score[i, j] = s;
                best = Math.Max(best, s);
                // Eligible only with enough speech for a suggestion; the weight is the margin over the suggest threshold, always > 0.
                var suggest = rule.Suggest(libraryCount, probe.Seconds, language, enrolled[j]);
                if (probe.Seconds >= rule.MinSuggestSeconds && s >= suggest)
                    weight[i, j] = s - suggest + 1e-3;
            }
            results[i] = new VoiceMatch(probe.Key, VoiceMatchState.Unknown, null, Math.Max(best, 0));
        }

        if (people.Count == 0)
            return results;
        var assignment = HungarianAssignment.Maximize(weight);
        for (var i = 0; i < probes.Count; i++)
        {
            var j = assignment[i];
            if (j < 0 || j >= people.Count || weight[i, j] <= 0)
                continue;
            var probe = probes[i];
            var accept = rule.Accept(libraryCount, probe.Seconds, language, enrolled[j]);
            var state = probe.Seconds >= rule.MinAcceptSeconds && score[i, j] >= accept ? VoiceMatchState.Named : VoiceMatchState.Suggested;
            results[i] = new VoiceMatch(probe.Key, state, people[j].Person.Id, score[i, j]);
        }
        return results;
    }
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
    /// vectors in the space. Both may apply. Nothing is merged or refused here: the caller asks the user.
    /// </summary>
    /// <param name="seconds">Speech the new centroid was made from: from <see cref="SpeakerThresholdRule.LongEnrolmentSeconds"/> on the long-enrolment thresholds
    /// apply (the app enrols from at least 10 s), a shorter one gets the lower one-clip thresholds; the library person's own speech counts too (the shorter of the two).</param>
    public static IReadOnlyList<VoiceIssue> Check(
        VoiceLibrary library, SpeakerModelProfile profile, string name, float[] centroid, double seconds = SpeakerThresholdRule.LongEnrolmentSeconds)
    {
        var rule = profile.Thresholds;
        var issues = new List<VoiceIssue>();
        var named = library.FindByName(name);

        VoiceIssue? duplicate = null;
        foreach (var person in library.People)
        {
            if (named is not null && person.Id == named.Id)
                continue;
            if (named is not null && library.IsNotSame(named.Id, person.Id))
                continue;
            if (VoiceLibrary.CentroidOf(person, profile.Space) is not { } c)
                continue;
            var s = VoiceMath.Cosine(centroid, c);
            if (s >= rule.Duplicate(Math.Min(seconds, VoiceLibrary.SecondsOf(person, profile.Space))) && (duplicate is null || s > duplicate.Score))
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

    /// <summary>Pairs of people whose centroids reach the duplicate threshold ("Find duplicates"), best first.</summary>
    public static IReadOnlyList<(VoicePerson A, VoicePerson B, double Score)> FindPairs(VoiceLibrary library, SpeakerModelProfile profile)
    {
        var people = library.People
            .Select(p => (Person: p, Centroid: VoiceLibrary.CentroidOf(p, profile.Space)))
            .Where(x => x.Centroid is not null).ToList();
        var pairs = new List<(VoicePerson, VoicePerson, double)>();
        for (var a = 0; a < people.Count; a++)
        {
            for (var b = a + 1; b < people.Count; b++)
            {
                var s = VoiceMath.Cosine(people[a].Centroid!, people[b].Centroid!);
                var seconds = Math.Min(VoiceLibrary.SecondsOf(people[a].Person, profile.Space), VoiceLibrary.SecondsOf(people[b].Person, profile.Space));
                if (s >= profile.Thresholds.Duplicate(seconds) && !library.IsNotSame(people[a].Person.Id, people[b].Person.Id))
                    pairs.Add((people[a].Person, people[b].Person, s));
            }
        }
        return pairs.OrderByDescending(p => p.Item3).ToList();
    }
}
