using System.Globalization;
using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>Finds and loads the speaker-embedding model the library uses.</summary>
public interface IVoiceEmbedderFactory
{
    /// <summary>The model that is selected and installed (the default CAM++, the one chosen in Settings, else the first installed), or null.</summary>
    SpeakerModelProfile? ActiveProfile { get; }

    /// <summary>Every known model that is installed (CAM++ first).</summary>
    IReadOnlyList<SpeakerModelProfile> Installed { get; }

    /// <summary>Loads <see cref="ActiveProfile"/> for one job (the caller disposes it); null when none is installed.</summary>
    IVoiceEmbedder? Create();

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
public sealed record VoiceStatus(
    bool Enabled, SpeakerModelProfile? Model, int People, int Usable, int NeedReenrol, bool ModelMissing, bool ThresholdsMeasured);

/// <summary>What a re-enrolment from History did.</summary>
public sealed record VoiceReenrolReport(int People, int Recordings, int NoAudio, int Failed);

/// <summary>
/// The voice library for the app (spike phase 2): enrols a speaker of a History recording (the audio stays in History, only vectors are
/// kept), checks duplicates, recognises the speakers of a diarization run, confirms suggestions and forgets. Opt-in: every entry point
/// is inert while <see cref="IsEnabled"/> is false. Blocking calls; run them off the UI thread.
/// </summary>
public sealed class VoiceService
{
    /// <summary>Exclusive speech needed to remember a voice (spike 8.2; the centroid of about 15 s is the strong lever of section 11.4d).</summary>
    public const double MinEnrolSeconds = 10;

    private readonly RecordingStore _store;
    private readonly IVoiceEmbedderFactory _embedders;
    private readonly Func<VoiceLibrarySettings> _settings;
    private readonly Func<string, IVoiceAudioReader?> _audio;
    private readonly Func<DateTimeOffset> _now;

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
                model?.Thresholds.IsMeasured ?? true);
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
            var timeline = RunProbabilityCodec.Timeline(_store.LoadDiarizationRun(recordingId, run.Id));
            var ranges = VoiceSpeech.ExclusiveRanges(timeline, channels);
            var seconds = VoiceSpeech.Total(ranges);
            if (seconds < MinEnrolSeconds)
                return Fail(VoiceEnrolStatus.NotEnoughSpeech, name, seconds);

            using var audio = _audio(recordingId);
            if (audio is null)
                return Fail(VoiceEnrolStatus.NoAudio, name, seconds);
            var probe = VoiceProbeBuilder.Build(personId, ranges, VoiceProbeBuilder.EnrolBudgetSeconds, audio, embedder, cancellationToken);
            if (probe is null || probe.Seconds < MinEnrolSeconds)
                return Fail(VoiceEnrolStatus.NotEnoughSpeech, name, probe?.Seconds ?? 0);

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
        catch (Exception ex) when (ex is IOException or InvalidOperationException or DiarizationModelException or System.Text.Json.JsonException
                                       or KeyNotFoundException or UnauthorizedAccessException or NotSupportedException)
        {
            return Fail(VoiceEnrolStatus.Failed, name, message: ex.Message);
        }
    }

    /// <summary>Stores the prepared vectors according to the user's answer and links the speaker to the library person.</summary>
    public VoiceEnrolResult CommitEnrol(VoiceEnrolPreparation prep, VoiceEnrolDecision decision)
    {
        ArgumentNullException.ThrowIfNull(prep);
        if (prep.Status != VoiceEnrolStatus.Ready || prep.Probe is null)
            return new VoiceEnrolResult(VoiceEnrolOutcome.Failed, null, prep.Message);
        try
        {
            var vector = new VoiceVector
            {
                Space = prep.Space,
                Data = VoiceMath.Encode(prep.Probe.Centroid),
                Seconds = prep.Probe.Seconds,
                AddedAt = _now(),
                Source = prep.RecordingId,
            };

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
                if (prep.DuplicateVoice is { } other)
                    Library.MarkNotSame(target.Id, other.Other.Id);
            }

            _store.Update(prep.RecordingId, m =>
            {
                var person = m.Speakers?.People.Find(p => p.Id == prep.PersonId);
                if (person is null)
                    return;
                person.Name = recordingName;
                person.VoiceId = target.Id;
                person.VoiceAuto = null;
                m.Speakers!.VoiceSuggestions?.RemoveAll(s => s.Person == prep.PersonId);
                if (m.Speakers.VoiceSuggestions is { Count: 0 })
                    m.Speakers.VoiceSuggestions = null;
            });
            return new VoiceEnrolResult(VoiceEnrolOutcome.Remembered, Library.Find(target.Id));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException)
        {
            return new VoiceEnrolResult(VoiceEnrolOutcome.Failed, null, ex.Message);
        }
    }

    // ── Recognition of a run ─────────────────────────────────────────────

    /// <summary>
    /// Matches the unnamed speakers of a diarization run against the library (after Stop, on the offline run, with all of a speaker's
    /// speech): a clear match names the speaker (<see cref="SpeakerPersonInfo.VoiceAuto"/>), a weaker one becomes a suggestion, the rest
    /// stays "Speaker N". Names are assigned uniquely inside the recording and never over a name somebody already gave. Never throws.
    /// </summary>
    /// <returns>The matches (empty when nothing could be done).</returns>
    public IReadOnlyList<VoiceMatch> IdentifyRun(string recordingId, string runId, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!IsEnabled || Library.Count == 0)
                return [];
            var manifest = _store.Get(recordingId)?.Manifest;
            if (manifest?.Speakers is not { } directory || !manifest.HasAudio || manifest.FindRun(runId) is null)
                return [];
            var unnamed = directory.People
                .Where(p => string.IsNullOrWhiteSpace(p.Name) && ChannelsOf(manifest, runId, p.Id).Count > 0).ToList();
            if (unnamed.Count == 0)
                return [];

            using var embedder = _embedders.Create();
            if (embedder is null || Library.CountUsable(embedder.Profile.Space) == 0)
                return [];
            var timeline = RunProbabilityCodec.Timeline(_store.LoadDiarizationRun(recordingId, runId));
            using var audio = _audio(recordingId);
            if (audio is null)
                return [];

            var probes = new List<VoiceProbe>();
            foreach (var person in unnamed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ranges = VoiceSpeech.ExclusiveRanges(timeline, ChannelsOf(manifest, runId, person.Id));
                if (VoiceSpeech.Total(ranges) < embedder.Profile.Thresholds.MinSuggestSeconds)
                    continue;
                if (VoiceProbeBuilder.Build(person.Id, ranges, VoiceProbeBuilder.IdentifyBudgetSeconds, audio, embedder, cancellationToken) is { } probe)
                    probes.Add(probe);
            }
            if (probes.Count == 0)
                return [];

            var matches = VoiceMatcher.Identify(probes, Library.People, embedder.Profile, SpeakerNaming.NamesInUse(manifest, runId: runId), LanguageOf(manifest));
            Apply(recordingId, runId, matches);
            return matches;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or DiarizationModelException or System.Text.Json.JsonException
                                       or KeyNotFoundException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine($"[VoiceType.Uno] Voice recognition of {recordingId} failed: {ex.Message}");
            return [];
        }
    }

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

    private void Apply(string recordingId, string runId, IReadOnlyList<VoiceMatch> matches)
    {
        _store.Update(recordingId, m =>
        {
            var directory = m.Speakers;
            if (directory is null)
                return;
            foreach (var match in matches)
            {
                var person = directory.People.Find(p => p.Id == match.Key);
                // Re-check on the fresh manifest: the user may have typed a name since.
                if (person is null || !string.IsNullOrWhiteSpace(person.Name))
                    continue;
                directory.VoiceSuggestions?.RemoveAll(s => s.Person == person.Id);
                var libraryPerson = match.PersonId is null ? null : Library.Find(match.PersonId);
                if (libraryPerson is null || match.State == VoiceMatchState.Unknown)
                    continue;
                if (SpeakerNaming.FindConflict(m, person.Id, libraryPerson.Name, runId) is not null)
                    continue;
                if (match.State == VoiceMatchState.Named)
                {
                    if (!AdoptEarlierPerson(m, runId, person, libraryPerson))
                    {
                        person.Name = libraryPerson.Name;
                        person.VoiceId = libraryPerson.Id;
                        person.VoiceAuto = true;
                    }
                }
                else
                {
                    (directory.VoiceSuggestions ??= []).Add(new VoiceSuggestionInfo
                    {
                        Person = person.Id, Voice = libraryPerson.Id, Name = libraryPerson.Name,
                        Score = Math.Round(match.Score, 3), Run = runId, At = _now(),
                    });
                }
            }
            if (directory.VoiceSuggestions is { Count: 0 })
                directory.VoiceSuggestions = null;
        });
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
    /// The names the live screen gave to channels (named: a name; suggested: "maybe") go into the saved live run: after Stop the recording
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
                        person.Name = libraryPerson.Name;
                        person.VoiceId = libraryPerson.Id;
                        person.VoiceAuto = true;
                    }
                    else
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

    /// <summary>
    /// "Yes" to "maybe Anna?": the speaker takes the name (rule c checked) and, when the recording's audio is still there and holds at least
    /// <see cref="MinEnrolSeconds"/> of the speaker, the vectors join Anna's: the library improves with use, bounded.
    /// </summary>
    /// <returns>True when the name was applied.</returns>
    public bool ConfirmSuggestion(string recordingId, string personId, CancellationToken cancellationToken = default)
    {
        var manifest = _store.Get(recordingId)?.Manifest;
        var suggestion = manifest?.Speakers?.VoiceSuggestions?.Find(s => s.Person == personId);
        if (manifest is null || suggestion is null || Library.Find(suggestion.Voice) is not { } libraryPerson)
            return false;
        if (SpeakerNaming.FindConflict(manifest, personId, libraryPerson.Name, suggestion.Run) is not null)
            return false;

        _store.Update(recordingId, m =>
        {
            var person = m.Speakers?.People.Find(p => p.Id == personId);
            if (person is null)
                return;
            person.Name = libraryPerson.Name;
            person.VoiceId = libraryPerson.Id;
            person.VoiceAuto = null; // confirmed by the user: theirs now
            m.Speakers!.VoiceSuggestions?.RemoveAll(s => s.Person == personId);
            if (m.Speakers.VoiceSuggestions is { Count: 0 })
                m.Speakers.VoiceSuggestions = null;
        });

        // Learn from the confirmation (audio permitting). A failure here never undoes the name.
        try
        {
            var prep = PrepareEnrol(recordingId, personId, cancellationToken);
            if (prep is { Status: VoiceEnrolStatus.Ready, Probe: { } probe })
            {
                Library.AddVectors(libraryPerson.Id, [new VoiceVector
                {
                    Space = prep.Space, Data = VoiceMath.Encode(probe.Centroid), Seconds = probe.Seconds, AddedAt = _now(), Source = recordingId,
                }]);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[VoiceType.Uno] The confirmed voice was not added: {ex.Message}");
        }
        return true;
    }

    /// <summary>"No" to "maybe Anna?": the suggestion goes away.</summary>
    public void RejectSuggestion(string recordingId, string personId)
    {
        try
        {
            _store.Update(recordingId, m =>
            {
                m.Speakers?.VoiceSuggestions?.RemoveAll(s => s.Person == personId);
                if (m.Speakers is { VoiceSuggestions.Count: 0 })
                    m.Speakers.VoiceSuggestions = null;
            });
        }
        catch (KeyNotFoundException)
        {
            // the recording is gone
        }
    }

    // ── Forget ────────────────────────────────────────────────────────────

    /// <summary>"Forget voice": the person's vectors are deleted; recordings keep the name that was typed there but lose the link and suggestions.</summary>
    public bool Forget(string libraryPersonId)
    {
        var forgotten = Library.Forget(libraryPersonId);
        SweepRecordings(voiceId => voiceId == libraryPersonId);
        return forgotten;
    }

    /// <summary>"Delete all voices": the library file is deleted; recordings lose every voice link and suggestion (names stay).</summary>
    public int DeleteAll()
    {
        var count = Library.DeleteAll();
        SweepRecordings(_ => true);
        return count;
    }

    /// <summary>Removes links and suggestions (and the names recognition gave and the user never typed) of matching library people from every recording.</summary>
    private void SweepRecordings(Func<string, bool> matches)
    {
        try
        {
            foreach (var entry in _store.LoadAll().Recordings)
            {
                var directory = entry.Manifest.Speakers;
                if (directory is null)
                    continue;
                if (!directory.People.Any(p => p.VoiceId is { } v && matches(v)) && directory.VoiceSuggestions?.Any(s => matches(s.Voice)) != true)
                    continue;
                _store.Update(entry.Id, m =>
                {
                    foreach (var person in m.Speakers!.People.Where(p => p.VoiceId is { } v && matches(v)))
                    {
                        // A name the voice gave, and the user never confirmed, goes with the voice: "Speaker N" again.
                        if (person.VoiceAuto == true)
                            person.Name = null;
                        person.VoiceId = null;
                        person.VoiceAuto = null;
                    }
                    m.Speakers.VoiceSuggestions?.RemoveAll(s => matches(s.Voice));
                    if (m.Speakers.VoiceSuggestions is { Count: 0 })
                        m.Speakers.VoiceSuggestions = null;
                });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            Console.WriteLine($"[VoiceType.Uno] Voice links were not cleared everywhere: {ex.Message}");
        }
    }

    // ── Re-enrolment after a model switch ─────────────────────────────────

    /// <summary>
    /// Makes the people whose vectors are of another model usable again: for each, every recording in History that has the audio and a
    /// speaker linked to them (<see cref="SpeakerPersonInfo.VoiceId"/>) gets its vectors recomputed with the model now in use.
    /// </summary>
    public VoiceReenrolReport Reenrol(string? libraryPersonId = null, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var model = _embedders.ActiveProfile;
        if (model is null || !IsEnabled)
            return new VoiceReenrolReport(0, 0, 0, 0);
        var targets = Library.NeedingReenrol(model.Space).Where(p => libraryPersonId is null || p.Id == libraryPersonId).ToList();
        var entries = _store.LoadAll().Recordings;
        int recordings = 0, noAudio = 0, failed = 0, done = 0, people = 0;
        foreach (var target in targets)
        {
            var gained = false;
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var person in entry.Manifest.Speakers?.People.Where(p => p.VoiceId == target.Id) ?? [])
                {
                    if (!entry.Manifest.HasAudio)
                    {
                        noAudio++;
                        continue;
                    }
                    var prep = PrepareEnrol(entry.Id, person.Id, cancellationToken);
                    if (prep is not { Status: VoiceEnrolStatus.Ready, Probe: { } probe })
                    {
                        if (prep.Status == VoiceEnrolStatus.NoAudio)
                            noAudio++;
                        else
                            failed++;
                        continue;
                    }
                    Library.AddVectors(target.Id, [new VoiceVector
                    {
                        Space = prep.Space, Data = VoiceMath.Encode(probe.Centroid), Seconds = probe.Seconds, AddedAt = _now(), Source = entry.Id,
                    }]);
                    recordings++;
                    gained = true;
                }
            }
            if (gained)
                people++;
            progress?.Report(++done / (double)Math.Max(1, targets.Count));
        }
        return new VoiceReenrolReport(people, recordings, noAudio, failed);
    }
}
