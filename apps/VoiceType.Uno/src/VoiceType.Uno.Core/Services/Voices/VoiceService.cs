using System.Globalization;
using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>Finds and loads the speaker-embedding model the library uses.</summary>
public interface IVoiceEmbedderFactory
{
    /// <summary>The model that is selected and installed (the one chosen in Settings, else the first installed of the app's order), or null.</summary>
    SpeakerModelProfile? ActiveProfile { get; }

    /// <summary>Every known model that is installed, the preferred one first.</summary>
    IReadOnlyList<SpeakerModelProfile> Installed { get; }

    /// <summary>Loads <see cref="ActiveProfile"/> for one job (the caller disposes it); null when none is installed.</summary>
    IVoiceEmbedder? Create();

    /// <summary>Loads the installed model of a vector space (<see cref="SpeakerModelProfile.Space"/>), whichever is selected; null when it is not installed.</summary>
    IVoiceEmbedder? Create(string space);

    /// <summary>
    /// Loads <see cref="ActiveProfile"/> for the live recording: one thread on the CPU, or the graphics card when the speaker compute setting asks for it and the serialised GPU scheduler grants it (the ASR encoder goes first).
    /// The live probe disposes it. Null when none is installed.
    /// </summary>
    VoiceType.Uno.History.IChannelEmbedder? CreateLive();
}

public enum VoiceEnrolStatus
{
    /// <summary>The vectors are ready; <see cref="VoiceEnrolPreparation.Issues"/> may ask a question first.</summary>
    Ready,

    /// <summary>The voice library is switched off in Settings.</summary>
    VoicesOff,

    /// <summary>No speaker-embedding model is installed.</summary>
    NoModel,

    /// <summary>The recording has no audio any more (retention or the user deleted it): vectors cannot be computed.</summary>
    NoAudio,

    /// <summary>The recording has no speaker run, or the speaker is unknown to it.</summary>
    NoRun,

    /// <summary>Less than <see cref="VoiceService.MinEnrolSeconds"/> of exclusive speech: <see cref="VoiceEnrolPreparation.SpeechSeconds"/> says how much there is.</summary>
    NotEnoughSpeech,

    Failed,
}

/// <summary>The vectors of one speaker of a recording and the questions their enrolment raises.</summary>
public sealed class VoiceEnrolPreparation
{
    public VoiceEnrolStatus Status { get; init; }
    public string RecordingId { get; init; } = "";

    /// <summary>The recording's speaker.</summary>
    public string PersonId { get; init; } = "";

    /// <summary>The name the speaker carries (the one the library person is created or found by).</summary>
    public string Name { get; init; } = "";
    public VoiceProbe? Probe { get; init; }

    /// <summary>Exclusive speech the recording has for this speaker.</summary>
    public double SpeechSeconds { get; init; }
    public IReadOnlyList<VoiceIssue> Issues { get; init; } = [];

    /// <summary>The library person who already has <see cref="Name"/>, if any.</summary>
    public VoicePerson? Existing { get; init; }
    public string Space { get; init; } = "";
    public string? Message { get; init; }

    public VoiceIssue? DuplicateVoice => Issues.FirstOrDefault(i => i.Kind == VoiceIssueKind.SameVoiceOtherName);
    public VoiceIssue? DifferentVoice => Issues.FirstOrDefault(i => i.Kind == VoiceIssueKind.SameNameDifferentVoice);
}

public enum VoiceEnrolDecision
{
    /// <summary>Remember the voice under <see cref="VoiceEnrolPreparation.Name"/>: a new person, or ("same person, add this voice") the existing one. Against a duplicate voice this is "different person".</summary>
    Proceed,

    /// <summary>"Same person": the voice belongs to the person the duplicate check found; the speaker takes that name.</summary>
    MergeIntoOther,
}

public enum VoiceEnrolOutcome
{
    Remembered,

    /// <summary>Another speaker of the recording already has the name (rule c): nothing was changed.</summary>
    NameTakenInRecording,
    Failed,
}

public sealed record VoiceEnrolResult(VoiceEnrolOutcome Outcome, VoicePerson? Person, string? Message = null);

/// <summary>Counts of the library for the Settings page and the model-switch note.</summary>
/// <param name="People">Everybody, with and without a name.</param>
/// <param name="Usable">Those with vectors of the model in use.</param>
/// <param name="NeedReenrol">Those with vectors of another model only.</param>
/// <param name="Unknown">Of <paramref name="Usable"/>: unfamiliar people under a number.</param>
public sealed record VoiceStatus(
    bool Enabled, SpeakerModelProfile? Model, int People, int Usable, int NeedReenrol, bool ModelMissing, bool ThresholdsMeasured, int Unknown = 0);

/// <summary>What computing the voices again from the recordings of History did.</summary>
public sealed record VoiceReenrolReport(int People, int Recordings, int NoAudio, int Failed);

/// <summary>
/// The voice library for the app (spike phase 2): enrols a speaker of a History recording (the audio stays in History, only vectors are
/// kept), checks duplicates, recognises the speakers of a diarization run, confirms suggestions and forgets. Opt-in: every entry point
/// is inert while <see cref="IsEnabled"/> is false. Blocking calls; run them off the UI thread.
/// <para>
/// With <see cref="VoiceLibrarySettings.RememberUnknown"/> the unfamiliar speakers are remembered too, under a number that never changes ("Voice 12"), until the user
/// gives a name: then every recording of that voice shows the name (<c>VoiceService.People.cs</c>). When the voice model changes, the vectors are computed again
/// from the audio History still keeps (<c>VoiceService.Recompute.cs</c>).
/// </para>
/// </summary>
public sealed partial class VoiceService
{
    /// <summary>Exclusive speech needed to remember a voice (spike 8.2; the centroid of about 15 s is the strong lever of section 11.4d).</summary>
    public const double MinEnrolSeconds = 10;

    private readonly RecordingStore _store;
    private readonly IVoiceEmbedderFactory _embedders;
    private readonly Func<VoiceLibrarySettings> _settings;
    private readonly Func<string, IVoiceAudioReader?> _audio;
    private readonly Func<DateTimeOffset> _now;

    /// <summary>One change of the library and the links in the recordings at a time (the job after a recording, a name the user typed, the recomputation).</summary>
    private readonly Lock _work = new();

    public VoiceService(
        VoiceLibrary library, RecordingStore store, IVoiceEmbedderFactory embedders, Func<VoiceLibrarySettings> settings,
        Func<string, IVoiceAudioReader?>? audio = null, Func<DateTimeOffset>? now = null)
    {
        Library = library;
        _store = store;
        _embedders = embedders;
        _settings = settings;
        _audio = audio ?? OpenAudio;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public VoiceLibrary Library { get; }

    public bool IsEnabled => _settings().Enabled;

    /// <summary>The model in use, or null.</summary>
    public SpeakerModelProfile? ActiveModel => _embedders.ActiveProfile;

    public VoiceStatus Status
    {
        get
        {
            var model = _embedders.ActiveProfile;
            return new VoiceStatus(
                IsEnabled, model, Library.Count, model is null ? 0 : Library.CountUsable(model.Space),
                model is null ? 0 : Library.NeedingReenrol(model.Space).Count, model is null,
                model?.Thresholds.IsMeasured ?? true, model is null ? 0 : Library.CountUsableUnknown(model.Space));
        }
    }

    private IVoiceAudioReader? OpenAudio(string recordingId) =>
        _store.GetAudioPath(recordingId) is { } path ? new RecordingVoiceAudio(path) : null;

    // ── Which run and which channels ──────────────────────────────────────

    /// <summary>The run to take speech from: the run of the current version's speaker layer, else the newest run.</summary>
    private static DiarizationRunInfo? PickRun(RecordingManifest manifest) =>
        (manifest.CurrentVersion is { } v ? manifest.CurrentSpeakerLayer(v) is { } layer ? manifest.FindRun(layer.Run) : null : null)
        ?? manifest.DiarizationRuns.LastOrDefault(r => manifest.Speakers?.Map.ContainsKey(r.Id) == true);

    private static List<int> ChannelsOf(RecordingManifest manifest, string runId, string personId) =>
        manifest.Speakers is { } d && d.Map.TryGetValue(runId, out var map)
            ? map.Where(kv => kv.Value == personId).Select(kv => int.Parse(kv.Key, CultureInfo.InvariantCulture)).ToList()
            : [];

    // ── Enrolment ─────────────────────────────────────────────────────────

    /// <summary>
    /// Computes the vectors of a named speaker from the recording's audio (their exclusive speech over ALL their turns, speech frames
    /// only, spread over the recording) and runs the duplicate checks. Nothing is stored yet.
    /// </summary>
    public VoiceEnrolPreparation PrepareEnrol(string recordingId, string personId, CancellationToken cancellationToken = default)
    {
        VoiceEnrolPreparation Fail(VoiceEnrolStatus status, string name = "", double seconds = 0, string? message = null) => new()
        {
            Status = status, RecordingId = recordingId, PersonId = personId, Name = name, SpeechSeconds = seconds, Message = message,
        };

        if (!IsEnabled)
            return Fail(VoiceEnrolStatus.VoicesOff);
        var manifest = _store.Get(recordingId)?.Manifest;
        var person = manifest?.Speakers?.People.Find(p => p.Id == personId);
        if (manifest is null || person is null || string.IsNullOrWhiteSpace(person.Name))
            return Fail(VoiceEnrolStatus.NoRun);
        var name = person.Name!.Trim();
        var run = PickRun(manifest);
        if (run is null)
            return Fail(VoiceEnrolStatus.NoRun, name);
        var channels = ChannelsOf(manifest, run.Id, personId);
        if (channels.Count == 0)
            return Fail(VoiceEnrolStatus.NoRun, name);
        if (!manifest.HasAudio || _store.GetAudioPath(recordingId) is null)
            return Fail(VoiceEnrolStatus.NoAudio, name);

        try
        {
            using var embedder = _embedders.Create();
            if (embedder is null)
                return Fail(VoiceEnrolStatus.NoModel, name);
            var (status, probe, seconds) = EnrolProbe(recordingId, run.Id, personId, channels, embedder, cancellationToken);
            if (probe is null)
                return Fail(status, name, seconds);

            var profile = embedder.Profile;
            return new VoiceEnrolPreparation
            {
                Status = VoiceEnrolStatus.Ready,
                RecordingId = recordingId,
                PersonId = personId,
                Name = name,
                Probe = probe,
                SpeechSeconds = seconds,
                Space = profile.Space,
                Existing = Library.FindByName(name),
                Issues = VoiceDuplicates.Check(Library, profile, name, probe.Centroid, probe.Seconds),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail(VoiceEnrolStatus.Failed, name, message: ex.Message);
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is IOException or InvalidOperationException or DiarizationModelException or System.Text.Json.JsonException
            or KeyNotFoundException or UnauthorizedAccessException or NotSupportedException;

    /// <summary>The voice of one speaker of a recording for the library: at least <see cref="MinEnrolSeconds"/> of their own speech, or the reason why there is none.</summary>
    private (VoiceEnrolStatus Status, VoiceProbe? Probe, double Seconds) EnrolProbe(
        string recordingId, string runId, string personId, IReadOnlyCollection<int> channels, IVoiceEmbedder embedder, CancellationToken cancellationToken)
    {
        var timeline = RunProbabilityCodec.Timeline(_store.LoadDiarizationRun(recordingId, runId));
        var ranges = VoiceSpeech.ExclusiveRanges(timeline, channels);
        var seconds = VoiceSpeech.Total(ranges);
        if (seconds < MinEnrolSeconds)
            return (VoiceEnrolStatus.NotEnoughSpeech, null, seconds);
        using var audio = _audio(recordingId);
        if (audio is null)
            return (VoiceEnrolStatus.NoAudio, null, seconds);
        var probe = VoiceProbeBuilder.Build(personId, ranges, VoiceProbeBuilder.EnrolBudgetSeconds, audio, embedder, cancellationToken);
        return probe is null || probe.Seconds < MinEnrolSeconds
            ? (VoiceEnrolStatus.NotEnoughSpeech, null, probe?.Seconds ?? 0)
            : (VoiceEnrolStatus.Ready, probe, seconds);
    }

    private VoiceVector VectorOf(VoiceProbe probe, string space, string recordingId) => new()
    {
        Space = space, Data = VoiceMath.Encode(probe.Centroid), Seconds = probe.Seconds, AddedAt = _now(), Source = recordingId,
    };

    /// <summary>Stores the prepared vectors according to the user's answer and links the speaker to the library person.</summary>
    public VoiceEnrolResult CommitEnrol(VoiceEnrolPreparation prep, VoiceEnrolDecision decision)
    {
        ArgumentNullException.ThrowIfNull(prep);
        if (prep.Status != VoiceEnrolStatus.Ready || prep.Probe is null)
            return new VoiceEnrolResult(VoiceEnrolOutcome.Failed, null, prep.Message);
        lock (_work)
            return CommitEnrolLocked(prep, prep.Probe, decision);
    }

    private VoiceEnrolResult CommitEnrolLocked(VoiceEnrolPreparation prep, VoiceProbe probe, VoiceEnrolDecision decision)
    {
        try
        {
            var vector = VectorOf(probe, prep.Space, prep.RecordingId);
            var numbered = LinkedUnknown(prep.RecordingId, prep.PersonId);

            VoicePerson target;
            string recordingName = prep.Name;
            if (decision == VoiceEnrolDecision.MergeIntoOther && prep.DuplicateVoice is { } duplicate)
            {
                target = duplicate.Other;
                recordingName = target.Name;
                var manifest = _store.Get(prep.RecordingId)?.Manifest;
                if (manifest is not null && SpeakerNaming.FindConflict(manifest, prep.PersonId, recordingName, PickRun(manifest)?.Id) is not null)
                    return new VoiceEnrolResult(VoiceEnrolOutcome.NameTakenInRecording, target);
                Library.AddVectors(target.Id, [vector]);
            }
            else if (Library.FindByName(prep.Name) is { } existing)
            {
                target = existing;
                Library.AddVectors(existing.Id, [vector]);
                if (prep.DuplicateVoice is { } other)
                    Library.MarkNotSame(existing.Id, other.Other.Id);
            }
            else
            {
                target = Library.AddPerson(prep.Name, [vector]);
                Library.SetNamedIn(target.Id, prep.RecordingId);
                if (prep.DuplicateVoice is { } other)
                    Library.MarkNotSame(target.Id, other.Other.Id);
            }

            _store.Update(prep.RecordingId, m =>
            {
                var person = m.Speakers?.People.Find(p => p.Id == prep.PersonId);
                if (person is null)
                    return;
                person.Name = recordingName;
                Link(person, target.Id, number: null, auto: null);
                DropSuggestions(m.Speakers!, s => s.Person == prep.PersonId);
            });
            if (numbered is not null)
                Absorb(target.Id, numbered.Id);
            return new VoiceEnrolResult(VoiceEnrolOutcome.Remembered, Library.Find(target.Id));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException)
        {
            return new VoiceEnrolResult(VoiceEnrolOutcome.Failed, null, ex.Message);
        }
    }

    // ── Recognition of a run ─────────────────────────────────────────────

    /// <summary>
    /// Recognises the unnamed speakers of a diarization run (after Stop, on the offline run, with all of a speaker's speech). A clear match with somebody who has a
    /// name names the speaker (<see cref="SpeakerPersonInfo.VoiceAuto"/>), a weaker one becomes a suggestion. With <see cref="VoiceLibrarySettings.RememberUnknown"/> a
    /// speaker nobody has named gets the number their voice has in the library ("Voice 12"), or a new one from <see cref="MinEnrolSeconds"/> of speech on. The rest stays
    /// "Speaker N". Names and numbers are unique inside the recording and never replace a name somebody already gave. Never throws.
    /// </summary>
    /// <returns>The matches with people the library knew (empty when nothing could be done).</returns>
    public IReadOnlyList<VoiceMatch> IdentifyRun(string recordingId, string runId, CancellationToken cancellationToken = default)
    {
        try
        {
            lock (_work)
                return IdentifyLocked(recordingId, runId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Console.WriteLine($"[VoiceType.Uno] Voice recognition of {recordingId} failed: {ex.Message}");
            return [];
        }
    }

    private IReadOnlyList<VoiceMatch> IdentifyLocked(string recordingId, string runId, CancellationToken cancellationToken)
    {
        var remember = _settings().RememberUnknown && !Library.IsReadOnly;
        if (!IsEnabled || (Library.Count == 0 && !remember))
            return [];
        var manifest = _store.Get(recordingId)?.Manifest;
        if (manifest?.Speakers is not { } directory || !manifest.HasAudio || manifest.FindRun(runId) is null)
            return [];
        var speakers = SpeakerNaming.PeopleOf(manifest, runId).ToList();
        var unnamed = speakers.Where(p => string.IsNullOrWhiteSpace(p.Name)).ToList();
        if (unnamed.Count == 0)
            return [];

        using var embedder = _embedders.Create();
        if (embedder is null || (!remember && Library.CountUsable(embedder.Profile.Space) == 0 && !CanReadOldVectors(embedder.Profile)))
            return [];
        var profile = embedder.Profile;
        var timeline = RunProbabilityCodec.Timeline(_store.LoadDiarizationRun(recordingId, runId));
        using var audio = _audio(recordingId);
        if (audio is null)
            return [];

        var speech = new Dictionary<string, IReadOnlyList<SpeechRange>>(StringComparer.Ordinal);
        foreach (var person in unnamed)
        {
            var ranges = VoiceSpeech.ExclusiveRanges(timeline, ChannelsOf(manifest, runId, person.Id));
            if (VoiceSpeech.Total(ranges) >= profile.Thresholds.MinSuggestSeconds)
                speech[person.Id] = ranges;
        }
        // What is remembered gets the longer budget: the better the vector, the surer the person is found again.
        var budget = remember ? VoiceProbeBuilder.EnrolBudgetSeconds : VoiceProbeBuilder.IdentifyBudgetSeconds;
        List<VoiceProbe> Probes(IVoiceEmbedder model, IEnumerable<string> people)
        {
            var probes = new List<VoiceProbe>();
            foreach (var id in people)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (VoiceProbeBuilder.Build(id, speech[id], budget, audio, model, cancellationToken) is { } probe)
                    probes.Add(probe);
            }
            return probes;
        }

        var probes = Probes(embedder, speech.Keys);
        if (probes.Count == 0)
            return [];
        var byKey = probes.ToDictionary(p => p.Key, StringComparer.Ordinal);
        var language = LanguageOf(manifest);
        var names = SpeakerNaming.NamesInUse(manifest, runId: runId);
        var people = Library.People;
        var known = people.ToDictionary(p => p.Id, StringComparer.Ordinal);

        // Who is taken: the people of the named speakers, and of those who said too little to be compared.
        var taken = speakers.Where(p => p.VoiceId is not null && !byKey.ContainsKey(p.Id)).Select(p => p.VoiceId!).ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, VoiceMatch>(StringComparer.Ordinal);

        // 1. Clear matches with everybody the library knows.
        foreach (var match in VoiceMatcher.Identify(probes, people, profile, names, language, taken))
        {
            if (match.State == VoiceMatchState.Named)
                result[match.Key] = match;
        }

        // 2. A number the speaker already has (from the live labels, or an earlier detection of this recording) stays unless the voice speaks against it.
        foreach (var person in unnamed.Where(p => p.VoiceId is not null && byKey.ContainsKey(p.Id) && !result.ContainsKey(p.Id)))
        {
            if (!known.TryGetValue(person.VoiceId!, out var own) || own.IsNamed || result.Values.Any(r => r.PersonId == own.Id)
                || VoiceMatcher.Score(byKey[person.Id], own, profile) is not { } score)
                continue;
            if (score >= profile.Thresholds.Suggest(VoiceCrowd.Of(people, profile.Space).For(own, profile.Space), byKey[person.Id].Seconds, language, VoiceLibrary.SecondsOf(own, profile.Space)))
                result[person.Id] = new VoiceMatch(person.Id, VoiceMatchState.Named, own.Id, score);
        }

        // 3. People whose vectors are still of the model before (their audio is gone, or they were not computed again yet): asked with that model while it is installed.
        foreach (var old in OldSpaces(profile))
        {
            var open = byKey.Keys.Where(k => !result.ContainsKey(k)).ToList();
            var waiting = people.Where(p => p.Vectors.All(v => v.Space != profile.Space)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            if (open.Count == 0 || waiting.Count == 0)
                break;
            using var oldModel = _embedders.Create(old);
            if (oldModel is null)
                continue;
            var others = people.Where(p => !waiting.Contains(p.Id)).Select(p => p.Id).Concat(taken).Concat(result.Values.Select(r => r.PersonId!)).ToHashSet(StringComparer.Ordinal);
            foreach (var match in VoiceMatcher.Identify(Probes(oldModel, open), people, oldModel.Profile, names, language, others))
            {
                if (match.State == VoiceMatchState.Named)
                    result[match.Key] = match;
            }
        }

        // 4. "Maybe Anna?" for the others: only people with a name are worth a question.
        var suggested = new List<VoiceMatch>();
        var rest = probes.Where(p => !result.ContainsKey(p.Key)).ToList();
        if (rest.Count > 0)
        {
            var out4 = people.Where(p => !p.IsNamed).Select(p => p.Id).Concat(taken).Concat(result.Values.Select(r => r.PersonId!)).ToHashSet(StringComparer.Ordinal);
            suggested.AddRange(VoiceMatcher.Identify(rest, people, profile, names, language, out4).Where(m => m.State != VoiceMatchState.Unknown)
                .Select(m => m with { State = VoiceMatchState.Suggested }));
        }

        // 5. The voices learn from the recording: a number every time, a person with a name only when they have no vector of this model.
        var changed = false;
        foreach (var match in result.Values)
        {
            var person = known[match.PersonId!];
            Library.Heard(person.Id, manifest.StartedAt);
            if (person.IsNamed ? person.Vectors.Any(v => v.Space == profile.Space) || byKey[match.Key].Seconds < MinEnrolSeconds : !remember)
                continue;
            changed |= Library.AddVectors(person.Id, [VectorOf(byKey[match.Key], profile.Space, recordingId)]);
        }

        // 6. New numbers. Two speakers of one recording with the same voice are one person the detection has split: only the first gets a number.
        var fresh = new Dictionary<string, VoicePerson>(StringComparer.Ordinal);
        if (remember)
        {
            foreach (var person in unnamed)
            {
                if (result.ContainsKey(person.Id) || !byKey.TryGetValue(person.Id, out var probe) || probe.Seconds < MinEnrolSeconds
                    || byKey.Values.Any(p => p.Key != person.Id && (result.ContainsKey(p.Key) || fresh.ContainsKey(p.Key))
                        && VoiceMath.Cosine(p.Centroid, probe.Centroid) >= profile.Thresholds.MergeThreshold))
                    continue;
                if (Library.AddUnknown([VectorOf(probe, profile.Space, recordingId)]) is { } added)
                    fresh[person.Id] = added;
            }
            foreach (var added in fresh.Values)
                Library.Heard(added.Id, manifest.StartedAt);
        }

        Apply(recordingId, runId, byKey.Keys, result, suggested, fresh);
        if (changed || fresh.Count > 0)
            MergeAlikeVoices(profile);
        return probes.Select(p => result.GetValueOrDefault(p.Key) ?? suggested.Find(m => m.Key == p.Key) ?? new VoiceMatch(p.Key, VoiceMatchState.Unknown, null, 0)).ToList();
    }

    /// <summary>The spaces of people who have no vector of the model in use, newest model first.</summary>
    private IReadOnlyList<string> OldSpaces(SpeakerModelProfile active)
    {
        var installed = _embedders.Installed.Select(p => p.Space).ToHashSet(StringComparer.Ordinal);
        return Library.NeedingReenrol(active.Space).SelectMany(p => p.Vectors).OrderByDescending(v => v.AddedAt).Select(v => v.Space)
            .Distinct(StringComparer.Ordinal).Where(installed.Contains).ToList();
    }

    private bool CanReadOldVectors(SpeakerModelProfile active) => OldSpaces(active).Count > 0;

    /// <summary>The speech language of a recording for the threshold rule: the language the recognizer detected, else the one requested; null for auto or unknown.</summary>
    public static string? LanguageOf(RecordingManifest manifest)
    {
        var language = manifest.Current?.Language;
        foreach (var code in new[] { language?.Detected, language?.Requested })
        {
            if (SpeakerThresholdRule.NormalizeLanguage(code) is { } normalized)
                return normalized;
        }
        return null;
    }

    private void Apply(
        string recordingId, string runId, IEnumerable<string> asked, IReadOnlyDictionary<string, VoiceMatch> matches, IReadOnlyList<VoiceMatch> suggested,
        IReadOnlyDictionary<string, VoicePerson> fresh)
    {
        _store.Update(recordingId, m =>
        {
            var directory = m.Speakers;
            if (directory is null)
                return;
            foreach (var key in asked)
            {
                var person = directory.People.Find(p => p.Id == key);
                if (person is null)
                    continue;
                var libraryPerson = matches.TryGetValue(key, out var match) ? Library.Find(match.PersonId) : fresh.GetValueOrDefault(key);
                // Re-check on the fresh manifest: the user may have typed a name since. The link stays, so the name can go to the voice (OnSpeakerNamed).
                if (!string.IsNullOrWhiteSpace(person.Name))
                {
                    if (person.VoiceId is null && libraryPerson is { IsNamed: false })
                        person.VoiceId = libraryPerson.Id;
                    continue;
                }
                DropSuggestions(directory, s => s.Person == person.Id);
                if (libraryPerson is null || SpeakerNaming.FindConflict(m, person.Id, libraryPerson.Name, runId) is not null)
                    Link(person, null, null, null);
                else if (!AdoptEarlierPerson(m, runId, person, libraryPerson))
                    Show(person, libraryPerson);
            }
            foreach (var match in suggested)
            {
                if (directory.People.Find(p => p.Id == match.Key) is not { } person || !string.IsNullOrWhiteSpace(person.Name)
                    || Library.Find(match.PersonId) is not { } libraryPerson || SpeakerNaming.FindConflict(m, person.Id, libraryPerson.Name, runId) is not null)
                    continue;
                (directory.VoiceSuggestions ??= []).Add(new VoiceSuggestionInfo
                {
                    Person = person.Id, Voice = libraryPerson.Id, Name = libraryPerson.Name,
                    Score = Math.Round(match.Score, 3), Run = runId, At = _now(),
                });
            }
        });
    }

    /// <summary>The speaker of a recording is this person of the library: their name, or their number.</summary>
    private static void Show(SpeakerPersonInfo person, VoicePerson libraryPerson)
    {
        if (libraryPerson.IsNamed)
            person.Name = libraryPerson.Name;
        Link(person, libraryPerson.Id, libraryPerson.IsNamed ? null : libraryPerson.Number, auto: true);
    }

    private static void Link(SpeakerPersonInfo person, string? voiceId, int? number, bool? auto)
    {
        person.VoiceId = voiceId;
        person.VoiceNumber = number;
        person.VoiceAuto = auto;
    }

    private static void DropSuggestions(SpeakerDirectoryInfo directory, Predicate<VoiceSuggestionInfo> which)
    {
        directory.VoiceSuggestions?.RemoveAll(which);
        if (directory.VoiceSuggestions is { Count: 0 })
            directory.VoiceSuggestions = null;
    }

    /// <summary>
    /// The same human may already be a person of an earlier run (the live run r1 named him by voice, the offline run could not carry him over).
    /// Then the channel of this run is given to THAT person, so name, number and colour stay the same across the live and the offline run,
    /// and the fresh "Speaker N" is dropped when no other channel uses it.
    /// </summary>
    private static bool AdoptEarlierPerson(RecordingManifest m, string runId, SpeakerPersonInfo fresh, VoicePerson libraryPerson)
    {
        var directory = m.Speakers!;
        if (!directory.Map.TryGetValue(runId, out var map))
            return false;
        var inThisRun = map.Values.ToHashSet(StringComparer.Ordinal);
        // Both names are empty for a number.
        var earlier = directory.People.FirstOrDefault(p =>
            p.Id != fresh.Id && !inThisRun.Contains(p.Id) && p.VoiceId == libraryPerson.Id
            && VoiceMath.NormalizeName(p.Name) == VoiceMath.NormalizeName(libraryPerson.Name));
        if (earlier is null)
            return false;
        foreach (var key in map.Where(kv => kv.Value == fresh.Id).Select(kv => kv.Key).ToList())
            map[key] = earlier.Id;
        var used = directory.Map.Values.Any(r => r.Values.Contains(fresh.Id)) || directory.Overrides.Any(o => o.Person == fresh.Id);
        if (!used && fresh.Merged is null)
            directory.People.Remove(fresh);
        return true;
    }

    /// <summary>
    /// The names the live screen gave to channels (named: a name or a number; suggested: "maybe") go into the saved live run: after Stop the recording
    /// keeps what the user saw. Same rules as <see cref="IdentifyRun"/>: nobody is renamed, names are unique inside the run.
    /// </summary>
    public void ApplyLiveNames(string recordingId, string runId, IReadOnlyList<LiveVoiceResult> results)
    {
        if (!IsEnabled || results.Count == 0)
            return;
        try
        {
            _store.Update(recordingId, m =>
            {
                var directory = m.Speakers;
                if (directory is null || !directory.Map.TryGetValue(runId, out var map))
                    return;
                foreach (var result in results)
                {
                    if (!map.TryGetValue(result.Channel.ToString(CultureInfo.InvariantCulture), out var personId)
                        || directory.People.Find(p => p.Id == personId) is not { } person || !string.IsNullOrWhiteSpace(person.Name)
                        || Library.Find(result.VoiceId) is not { } libraryPerson
                        || SpeakerNaming.FindConflict(m, personId, libraryPerson.Name, runId) is not null)
                        continue;
                    if (result.State == VoiceMatchState.Named)
                    {
                        Show(person, libraryPerson);
                    }
                    else if (libraryPerson.IsNamed)
                    {
                        (directory.VoiceSuggestions ??= []).Add(new VoiceSuggestionInfo
                        {
                            Person = personId, Voice = libraryPerson.Id, Name = libraryPerson.Name,
                            Score = Math.Round(result.Score, 3), Seconds = Math.Round(result.Seconds, 1), Run = runId, At = _now(),
                        });
                    }
                }
            });
        }
        catch (Exception ex) when (ex is IOException or KeyNotFoundException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[VoiceType.Uno] Live voice names were not saved: {ex.Message}");
        }
    }
}
