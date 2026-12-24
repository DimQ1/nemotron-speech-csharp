using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>What happened to a voice the user gave a name.</summary>
public enum VoiceNameOutcome
{
    /// <summary>The voice has the name now, in every recording it was heard in.</summary>
    Named,

    /// <summary>The library knew this person: the numbered voice joined them.</summary>
    Merged,

    /// <summary>The name belongs to somebody else (another voice, or a person who talks in the same recording): the voice was not changed.</summary>
    Taken,

    Failed,
}

/// <summary>Where a voice was heard: the number of recordings and the start of the newest one.</summary>
public sealed record VoiceHeard(int Recordings, DateTimeOffset Last);

/// <summary>
/// The people of the library and the recordings they were heard in: a name given once goes to every recording of the voice, two numbers that turn out to be one
/// person become one, a forgotten voice leaves the recordings.
/// </summary>
public sealed partial class VoiceService
{
    /// <summary>
    /// How long an unfamiliar voice is kept after it was last heard when no recording of it is left (deleted by the user, or by the retention time). While there is a
    /// recording that shows the number, the voice stays, however many there are.
    /// </summary>
    public static readonly TimeSpan UnknownKeptWithoutRecordings = TimeSpan.FromDays(90);

    /// <summary>
    /// "Yes" to "maybe Anna?": the speaker takes the name (rule c checked) and, when the recording's audio is still there and holds at least
    /// <see cref="MinEnrolSeconds"/> of the speaker, the vectors join Anna's: the library improves with use, bounded. The number the speaker had becomes Anna too.
    /// </summary>
    /// <returns>True when the name was applied.</returns>
    public bool ConfirmSuggestion(string recordingId, string personId, CancellationToken cancellationToken = default)
    {
        VoicePerson? libraryPerson;
        lock (_work)
        {
            var manifest = _store.Get(recordingId)?.Manifest;
            var suggestion = manifest?.Speakers?.VoiceSuggestions?.Find(s => s.Person == personId);
            libraryPerson = Library.Find(suggestion?.Voice);
            if (manifest is null || suggestion is null || libraryPerson is null
                || SpeakerNaming.FindConflict(manifest, personId, libraryPerson.Name, suggestion.Run) is not null)
                return false;
            var numbered = LinkedUnknown(recordingId, personId);

            _store.Update(recordingId, m =>
            {
                var person = m.Speakers?.People.Find(p => p.Id == personId);
                if (person is null)
                    return;
                person.Name = libraryPerson.Name;
                Link(person, libraryPerson.Id, number: null, auto: null); // confirmed by the user: theirs now
                DropSuggestions(m.Speakers!, s => s.Person == personId);
            });
            if (numbered is not null)
                Quietly("The number was not joined with the name", () => Absorb(libraryPerson.Id, numbered.Id));
        }

        // Learn from the confirmation (audio permitting). A failure here never undoes the name.
        Quietly("The confirmed voice was not added", () =>
        {
            var prep = PrepareEnrol(recordingId, personId, cancellationToken);
            if (prep is { Status: VoiceEnrolStatus.Ready, Probe: { } probe })
                Library.AddVectors(libraryPerson.Id, [VectorOf(probe, prep.Space, recordingId)]);
        });
        return true;
    }

    /// <summary>"No" to "maybe Anna?": the suggestion goes away, and the number of the speaker is never taken for Anna.</summary>
    public void RejectSuggestion(string recordingId, string personId)
    {
        lock (_work)
        {
            Quietly("The suggestion was not removed", () =>
            {
                var suggestion = _store.Get(recordingId)?.Manifest.Speakers?.VoiceSuggestions?.Find(s => s.Person == personId);
                if (suggestion is not null && LinkedUnknown(recordingId, personId) is { } numbered && Library.Find(suggestion.Voice) is not null)
                    Library.MarkNotSame(numbered.Id, suggestion.Voice);
                _store.Update(recordingId, m =>
                {
                    if (m.Speakers is { } directory)
                        DropSuggestions(directory, s => s.Person == personId);
                });
            });
        }
    }

    // ── Names ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The user typed a name for a speaker of a recording (<see cref="SpeakerService.RenamePerson"/>). When the speaker has a number, the voice gets the name: every
    /// recording of "Voice 12" shows it, and later ones too. A name the library knows joins the two, unless the voices are clearly different. Changing the name again
    /// in the recording it was typed in corrects it everywhere; in another recording it only changes that recording ("this is not Anna"). Never throws.
    /// </summary>
    public void OnSpeakerNamed(string recordingId, string personId)
    {
        if (!IsEnabled || Library.IsReadOnly)
            return;
        lock (_work)
        {
            Quietly("The name was not given to the voice", () =>
            {
                var person = _store.Get(recordingId)?.Manifest.Speakers?.People.Find(p => p.Id == personId);
                if (person is null || string.IsNullOrWhiteSpace(person.Name) || Library.Find(person.VoiceId) is not { } voice)
                    return;
                if (!voice.IsNamed || (voice.NamedIn == recordingId && voice.Name != person.Name.Trim()))
                    NameVoice(voice, person.Name.Trim(), recordingId, correction: true);
            });
        }
    }

    /// <summary>A new name for a voice of the library (the voices sheet): every recording of the voice shows it.</summary>
    public VoiceNameOutcome RenameVoice(string libraryPersonId, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || Library.IsReadOnly)
            return VoiceNameOutcome.Failed;
        var outcome = VoiceNameOutcome.Failed;
        lock (_work)
        {
            Quietly("The voice was not renamed", () =>
            {
                if (Library.Find(libraryPersonId) is { } voice)
                    outcome = NameVoice(voice, trimmed, voice.NamedIn);
            });
        }
        return outcome;
    }

    /// <param name="correction">The user corrects the name they typed in this recording: the voice may join a person with a name although it has one itself.</param>
    private VoiceNameOutcome NameVoice(VoicePerson voice, string name, string? recordingId, bool correction = false)
    {
        if (Library.FindByName(name) is { } other && other.Id != voice.Id)
        {
            // Two people with names are never joined without a question ("Find duplicates" asks it).
            if ((voice.IsNamed && !correction) || Library.IsNotSame(voice.Id, other.Id) || ClearlyDifferent(voice, other) || AppearTogether(_store.LoadAll().Recordings, voice.Id, other.Id))
                return VoiceNameOutcome.Taken;
            MergeVoices(other.Id, voice.Id);
            return VoiceNameOutcome.Merged;
        }
        if (!Library.Rename(voice.Id, name, recordingId))
            return VoiceNameOutcome.Failed;
        if (Library.Find(voice.Id) is { } renamed)
            ShowEverywhere(voice.Id, renamed, voice.Name);
        return VoiceNameOutcome.Named;
    }

    /// <summary>
    /// The user made two speakers of a recording one person (<see cref="SpeakerService.MergePeople"/>): their numbers become one as well, or the kept speaker takes
    /// over the number of the other. Never throws.
    /// </summary>
    public void OnSpeakersMerged(string recordingId, string intoPersonId, string fromPersonId)
    {
        if (!IsEnabled || Library.IsReadOnly)
            return;
        lock (_work)
        {
            Quietly("The voices of the merged speakers were not joined", () =>
            {
                var into = _store.Get(recordingId)?.Manifest.Speakers?.People.Find(p => p.Id == intoPersonId);
                if (Library.Find(into?.Merged?.FindLast(m => m.Id == fromPersonId)?.VoiceId) is not { } fromVoice)
                    return;
                if (Library.Find(into!.VoiceId) is { } intoVoice)
                {
                    if (intoVoice.Id == fromVoice.Id || (intoVoice.IsNamed && fromVoice.IsNamed) || ClearlyDifferent(intoVoice, fromVoice))
                        return;
                    var (keep, drop) = Order(intoVoice, fromVoice);
                    MergeVoices(keep.Id, drop.Id);
                    return;
                }
                _store.Update(recordingId, m =>
                {
                    if (m.Speakers?.People.Find(p => p.Id == intoPersonId) is not { } person)
                        return;
                    if (string.IsNullOrWhiteSpace(person.Name))
                        Show(person, fromVoice);
                    else
                        Link(person, fromVoice.Id, fromVoice.IsNamed ? null : fromVoice.Number, person.VoiceAuto);
                });
                if (!string.IsNullOrWhiteSpace(into.Name) && !fromVoice.IsNamed)
                    NameVoice(fromVoice, into.Name.Trim(), recordingId);
            });
        }
    }

    // ── One person, two entries ───────────────────────────────────────────

    /// <summary>Joins two people of the library on the user's word ("Find duplicates"): the first one stays, the recordings of the second show them.</summary>
    public bool MergeVoices(string intoId, string fromId)
    {
        lock (_work)
        {
            if (Library.Find(fromId) is not { } from || !Library.Merge(intoId, fromId) || Library.Find(intoId) is not { } into)
                return false;
            ShowEverywhere(fromId, into, from.Name);
            return true;
        }
    }

    /// <summary>
    /// Joins numbers whose voices have grown alike with every recording (<see cref="SpeakerThresholdRule.MergeThreshold"/>, more among many people): the same person
    /// had a second number from a noisy call. The older number stays, a name stays before any number. Never two people with names, two the user called different, or
    /// two who talk in one recording. Only pairs with somebody who got new vectors are looked at unless <paramref name="everybody"/> is set: the others were compared before.
    /// </summary>
    private void MergeAlikeVoices(SpeakerModelProfile profile, bool everybody = false)
    {
        var changed = Library.TakeLearned();
        var library = Library.People;
        var crowd = VoiceCrowd.Of(library, profile.Space);
        var people = library.Where(p => VoiceLibrary.CentroidOf(p, profile.Space) is not null
            && VoiceLibrary.SecondsOf(p, profile.Space) >= SpeakerThresholdRule.LongEnrolmentSeconds).ToDictionary(p => p.Id, StringComparer.Ordinal);
        var refused = new HashSet<(string, string)>();
        var open = people.Keys.Where(id => everybody || changed.Contains(id)).ToHashSet(StringComparer.Ordinal);
        var partners = new Dictionary<string, (string Id, double Score)>(StringComparer.Ordinal); // for everybody asked: who is most alike
        while (true)
        {
            foreach (var id in open)
            {
                if (Partner(id) is { } partner)
                    partners[id] = partner;
                else
                    partners.Remove(id);
            }
            open.Clear();
            if (partners.Count == 0)
                return;
            var best = partners.MaxBy(p => p.Value.Score);
            var (a, b) = (people[best.Key], people[best.Value.Id]);
            var (keep, drop) = Order(a, b);
            if (AppearTogether(_store.LoadAll().Recordings, keep.Id, drop.Id) || !MergeVoices(keep.Id, drop.Id))
            {
                refused.Add((a.Id, b.Id));
                refused.Add((b.Id, a.Id));
            }
            else
            {
                people.Remove(drop.Id);
                partners.Remove(drop.Id);
                people[keep.Id] = Library.Find(keep.Id)!;
                open.Add(keep.Id);
            }
            open.UnionWith(partners.Where(p => p.Key == a.Id || p.Key == b.Id || p.Value.Id == a.Id || p.Value.Id == b.Id).Select(p => p.Key));
        }

        (string Id, double Score)? Partner(string id)
        {
            var x = people[id];
            var centroid = VoiceLibrary.CentroidOf(x, profile.Space)!;
            (string Id, double Score)? found = null;
            foreach (var y in people.Values)
            {
                double score = VoiceMath.Cosine(centroid, VoiceLibrary.CentroidOf(y, profile.Space)!);
                if (score < profile.Thresholds.MergeThreshold || !(score > (found?.Score ?? 0)) || y.Id == id || (x.IsNamed && y.IsNamed)
                    || refused.Contains((id, y.Id)) || Library.IsNotSame(id, y.Id))
                    continue;
                // The threshold of a name, or of the more familiar of two numbers: with many people somebody is this much alike by chance.
                var (known, other) = y.IsNamed || (!x.IsNamed && VoiceCrowd.IsFamiliar(y, profile.Space)) ? (y, x) : (x, y);
                if (score >= profile.Thresholds.Accept(
                    crowd.For(known, profile.Space), VoiceLibrary.SecondsOf(other, profile.Space), null, VoiceLibrary.SecondsOf(known, profile.Space)))
                    found = (y.Id, score);
            }
            return found;
        }
    }

    /// <summary>Which of two entries of one person stays: the one with a name, else the older number.</summary>
    internal static (VoicePerson Keep, VoicePerson Drop) Order(VoicePerson a, VoicePerson b) =>
        a.IsNamed != b.IsNamed ? (a.IsNamed ? (a, b) : (b, a)) : (a.Number ?? 0) <= (b.Number ?? 0) ? (a, b) : (b, a);

    /// <summary>The number a speaker had when the user said who they are: it joins that person, unless both talk in one recording.</summary>
    private void Absorb(string personId, string numberedId)
    {
        if (personId != numberedId && !Library.IsNotSame(personId, numberedId) && !AppearTogether(_store.LoadAll().Recordings, personId, numberedId))
            MergeVoices(personId, numberedId);
    }

    private VoicePerson? LinkedUnknown(string recordingId, string personId) =>
        Library.Find(_store.Get(recordingId)?.Manifest.Speakers?.People.Find(p => p.Id == personId)?.VoiceId) is { IsNamed: false } voice ? voice : null;

    /// <summary>True when the vectors say that two people are different (below the "same name, different voice" threshold); false when there is nothing to compare.</summary>
    private bool ClearlyDifferent(VoicePerson a, VoicePerson b)
    {
        foreach (var space in a.Vectors.Select(v => v.Space).Intersect(b.Vectors.Select(v => v.Space)))
        {
            var profile = _embedders.ActiveProfile is { } active && active.Space == space ? active : SpeakerModelProfiles.ById(space);
            if (profile is null || VoiceLibrary.CentroidOf(a, space) is not { } x || VoiceLibrary.CentroidOf(b, space) is not { } y)
                continue;
            return VoiceMath.Cosine(x, y) < profile.Thresholds.SameName(Math.Min(VoiceLibrary.SecondsOf(a, space), VoiceLibrary.SecondsOf(b, space)));
        }
        return false;
    }

    /// <summary>Two voices are two speakers of one detection: they are two people, however alike they sound.</summary>
    private static bool AppearTogether(IReadOnlyList<RecordingEntry> recordings, string a, string b) =>
        recordings.Any(e => e.Manifest.Speakers is { } directory && directory.Map.Values.Any(run =>
        {
            var voices = directory.People.Where(p => run.ContainsValue(p.Id)).Select(p => p.VoiceId).ToHashSet(StringComparer.Ordinal);
            return voices.Contains(a) && voices.Contains(b);
        }));

    /// <summary>
    /// Every speaker linked to <paramref name="voiceId"/> shows <paramref name="libraryPerson"/> from now on. A name the user typed for one recording stays when it is not
    /// <paramref name="oldName"/>; so does the label where another speaker of the recording already has the new name.
    /// </summary>
    private void ShowEverywhere(string voiceId, VoicePerson libraryPerson, string oldName)
    {
        var old = VoiceMath.NormalizeName(oldName);
        foreach (var entry in _store.LoadAll().Recordings)
        {
            if (entry.Manifest.Speakers is not { } d || !(d.People.Any(p => p.VoiceId == voiceId || p.Merged?.Any(x => x.VoiceId == voiceId) == true)
                                                          || d.VoiceSuggestions?.Any(s => s.Voice == voiceId) == true))
                continue;
            _store.Update(entry.Id, m =>
            {
                var directory = m.Speakers!;
                foreach (var person in directory.People)
                {
                    if (voiceId != libraryPerson.Id)
                    {
                        foreach (var merged in person.Merged?.Where(x => x.VoiceId == voiceId) ?? [])
                            (merged.VoiceId, merged.VoiceNumber, merged.VoiceAuto) = (null, null, null);
                    }
                    if (person.VoiceId != voiceId)
                        continue;
                    var name = VoiceMath.NormalizeName(person.Name);
                    var typed = name.Length > 0 && person.VoiceAuto != true;
                    var isNew = name == VoiceMath.NormalizeName(libraryPerson.Name);
                    if (typed && name != old && !isNew)
                    {
                        person.VoiceId = libraryPerson.Id;   // the user's word for this recording; the link says whose voice it was taken for
                        continue;
                    }
                    if (libraryPerson.IsNamed && directory.Map.Any(run => run.Value.ContainsValue(person.Id)
                                                                          && SpeakerNaming.FindConflict(m, person.Id, libraryPerson.Name, run.Key) is not null))
                    {
                        if (voiceId != libraryPerson.Id)
                            Link(person, null, null, null);
                        continue;
                    }
                    Show(person, libraryPerson);
                    if (typed)
                        person.VoiceAuto = null;
                }
                foreach (var suggestion in directory.VoiceSuggestions?.Where(s => s.Voice == voiceId) ?? [])
                    (suggestion.Voice, suggestion.Name) = (libraryPerson.Id, libraryPerson.Name);
            });
        }
    }

    // ── Where a voice was heard ───────────────────────────────────────────

    /// <summary>For every person of the library with recordings: how many, and when the newest one started. Reads all manifests; call it off the UI thread.</summary>
    public IReadOnlyDictionary<string, VoiceHeard> HeardIn()
    {
        var result = new Dictionary<string, VoiceHeard>(StringComparer.Ordinal);
        foreach (var entry in _store.LoadAll().Recordings)
        {
            foreach (var voice in entry.Manifest.Speakers?.People.Where(p => p.VoiceId is not null).Select(p => p.VoiceId!).Distinct() ?? [])
            {
                var at = entry.Manifest.StartedAt;
                result[voice] = result.TryGetValue(voice, out var h) ? new VoiceHeard(h.Recordings + 1, h.Last > at ? h.Last : at) : new VoiceHeard(1, at);
            }
        }
        return result;
    }

    // ── Forget ────────────────────────────────────────────────────────────

    /// <summary>"Forget voice": the person's vectors are deleted; recordings keep the name that was typed there but lose the link, the number and suggestions.</summary>
    public bool Forget(string libraryPersonId)
    {
        lock (_work)
        {
            var forgotten = Library.Forget(libraryPersonId);
            SweepRecordings(voiceId => voiceId == libraryPersonId);
            return forgotten;
        }
    }

    /// <summary>"Delete all voices": the library file is deleted; recordings lose every voice link, number and suggestion (names stay).</summary>
    public int DeleteAll()
    {
        lock (_work)
        {
            var count = Library.DeleteAll();
            SweepRecordings(_ => true);
            return count;
        }
    }

    /// <summary>
    /// Forgets unfamiliar voices that nobody needs any more: no recording of them is left and they were not heard for <see cref="UnknownKeptWithoutRecordings"/>.
    /// Their number does not matter: the library has no limit. People with names always stay.
    /// </summary>
    /// <returns>How many went.</returns>
    public int Prune()
    {
        var removed = 0;
        lock (_work)
        {
            Quietly("Old voices were not removed", () =>
            {
                var now = _now();
                var old = Library.People.Where(p => !p.IsNamed && now - (p.HeardAt ?? p.UpdatedAt) > UnknownKeptWithoutRecordings).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
                if (old.Count == 0)
                    return;
                old.ExceptWith(HeardIn().Keys);
                removed = Library.DropUnknown(old);
            });
        }
        return removed;
    }

    /// <summary>Removes links, numbers and suggestions (and the names recognition gave and the user never typed) of matching library people from every recording.</summary>
    private void SweepRecordings(Func<string, bool> matches)
    {
        // "" = a number whose voice was forgotten (no recording was left, then one came back): only "Delete all voices" matches it.
        bool Of(SpeakerPersonInfo p) => (p.VoiceId is not null || p.VoiceNumber is not null) && matches(p.VoiceId ?? "");
        bool OfMerged(MergedPersonInfo p) => (p.VoiceId is not null || p.VoiceNumber is not null) && matches(p.VoiceId ?? "");
        Quietly("Voice links were not cleared everywhere", () =>
        {
            foreach (var entry in _store.LoadAll().Recordings)
            {
                if (entry.Manifest.Speakers is not { } d
                    || !(d.People.Any(p => Of(p) || p.Merged?.Any(OfMerged) == true) || d.VoiceSuggestions?.Any(s => matches(s.Voice)) == true))
                    continue;
                _store.Update(entry.Id, m =>
                {
                    foreach (var person in m.Speakers!.People)
                    {
                        foreach (var merged in person.Merged?.Where(OfMerged) ?? [])
                            (merged.VoiceId, merged.VoiceNumber, merged.VoiceAuto) = (null, null, null);
                        if (!Of(person))
                            continue;
                        // A name the voice gave, and the user never confirmed, goes with the voice: "Speaker N" again.
                        if (person.VoiceAuto == true)
                            person.Name = null;
                        Link(person, null, null, null);
                    }
                    DropSuggestions(m.Speakers, s => matches(s.Voice));
                });
            }
        });
    }

    private static void Quietly(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Console.WriteLine($"[VoiceType.Uno] {what}: {ex.Message}");
        }
    }
}
