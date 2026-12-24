using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Voices;

public enum VoiceRowKind
{
    /// <summary>Nothing to show: voices are off, no model, or the speaker has neither a name nor a number yet.</summary>
    Hidden,

    /// <summary>An unfamiliar voice under a number that stays the same in every recording ("Voice 12"): a hint that a name typed once goes everywhere.</summary>
    Numbered,

    /// <summary>A named speaker whose voice is not remembered: the "Remember this voice" button.</summary>
    CanRemember,

    /// <summary>The voice is in the library under this name.</summary>
    Remembered,

    /// <summary>The name came from recognising the voice and the user has not confirmed it.</summary>
    Recognised,

    /// <summary>"Maybe Anna?" with Yes / No.</summary>
    Suggested,
}

/// <param name="Name">
/// The library name for <see cref="VoiceRowKind.Suggested"/>, <see cref="VoiceRowKind.Remembered"/>, <see cref="VoiceRowKind.Recognised"/>; "Voice 12" for <see cref="VoiceRowKind.Numbered"/>.
/// </param>
public sealed record VoiceRowState(VoiceRowKind Kind, string? Name = null)
{
    public static VoiceRowState Hidden { get; } = new(VoiceRowKind.Hidden);
}

/// <summary>Wording and row states of the voice library in History and Settings. No UI types, so it is unit-tested.</summary>
public static class VoiceUi
{
    /// <summary>What the Speakers sheet shows under the speaker <paramref name="personId"/> of a recording.</summary>
    public static VoiceRowState Describe(VoiceService? service, RecordingManifest? manifest, string personId)
    {
        if (service is null || manifest is null || !service.IsEnabled || service.ActiveModel is not { } model
            || manifest.Speakers?.People.Find(p => p.Id == personId) is not { } person)
            return VoiceRowState.Hidden;
        return Describe(service, model, manifest, person);
    }

    /// <summary>
    /// <see cref="Describe(VoiceService?, RecordingManifest?, string)"/> for every speaker of a recording, by person id; empty while voices are off or have no model.
    /// Call it off the UI thread: it looks at the model folders, and the library may be busy with a write.
    /// </summary>
    public static IReadOnlyDictionary<string, VoiceRowState> DescribeAll(VoiceService? service, RecordingManifest? manifest)
    {
        var rows = new Dictionary<string, VoiceRowState>(StringComparer.Ordinal);
        if (service is { IsEnabled: true } && manifest?.Speakers is { } directory && service.ActiveModel is { } model)
        {
            foreach (var person in directory.People.ToArray())
                rows[person.Id] = Describe(service, model, manifest, person);
        }
        return rows;
    }

    private static VoiceRowState Describe(VoiceService service, SpeakerModelProfile model, RecordingManifest manifest, SpeakerPersonInfo person)
    {
        if (string.IsNullOrWhiteSpace(person.Name))
        {
            // The question first: its answer also decides whose number this is.
            if (manifest.Speakers?.VoiceSuggestions?.Find(s => s.Person == person.Id) is { } suggestion && service.Library.Find(suggestion.Voice) is { } suggested)
                return new VoiceRowState(VoiceRowKind.Suggested, DisplayName(suggested));
            // A number whose voice was forgotten is only a label: a name typed for it goes nowhere else.
            return person.VoiceId is { } numberedId && service.Library.Find(numberedId) is { IsNamed: false } numbered
                ? new VoiceRowState(VoiceRowKind.Numbered, DisplayName(numbered))
                : VoiceRowState.Hidden;
        }

        // The link counts only while the name still is the library's (a renamed speaker is somebody else) and the vectors are usable.
        if (person.VoiceId is { } id && service.Library.Find(id) is { } linked
            && VoiceMath.NormalizeName(linked.Name) == VoiceMath.NormalizeName(person.Name)
            && linked.Vectors.Any(v => v.Space == model.Space))
            return new VoiceRowState(person.VoiceAuto == true ? VoiceRowKind.Recognised : VoiceRowKind.Remembered, linked.Name);

        return new VoiceRowState(VoiceRowKind.CanRemember);
    }

    /// <summary>What the app calls a person of the library: the name, or "Voice 12".</summary>
    public static string DisplayName(VoicePerson person) =>
        person.IsNamed ? person.Name : person.Number is { } number ? SpeakerDirectory.VoiceName(number) : Loc.T("Speakers.Directory.Unknown");

    /// <summary>"0:45 of speech", the line under a person of the library.</summary>
    public static string PersonLine(VoicePerson person, string space) =>
        PersonLine(person.Vectors.Any(v => v.Space == space) ? VoiceLibrary.SecondsOf(person, space) : null);

    /// <param name="seconds">Speech behind the vectors of the model in use; null when there are none.</param>
    internal static string PersonLine(double? seconds) =>
        seconds is { } s ? Loc.F("Voices.Person.Line", SpeakersUi.Duration(s)) : Loc.T("Voices.Person.OtherModel");

    /// <summary>"3 recordings, last on 24 Dec 12:10".</summary>
    public static string HeardLine(VoiceHeard heard, DateTimeOffset now) =>
        Loc.F("Voices.Person.Heard", Loc.Plural("Chat.Sources.Count", heard.Recordings), HistoryUiFormat.ShortDateTime(heard.Last, now));

    /// <summary>The status line of Settings: how many people with a name and without one, and how many the model in use cannot recognise.</summary>
    public static string StatusLine(VoiceStatus status)
    {
        if (status.ModelMissing)
            return Loc.T("Voices.Settings.ModelMissing");
        var line = Loc.F("Voices.Settings.People", status.Usable - status.Unknown);
        if (status.Unknown > 0)
            line += " " + Loc.F("Voices.Settings.UnknownCount", status.Unknown);
        if (status.NeedReenrol > 0)
            line += " " + Loc.F("Voices.Settings.NeedReenrol", status.NeedReenrol);
        return line;
    }

    /// <summary>
    /// The note under the status line: the progress while the voices are computed for a new model, and afterwards why some people are still not usable.
    /// Empty while the computation has not begun: nobody knows yet whom it will miss.
    /// </summary>
    /// <param name="waiting"><see cref="VoiceService.NeedsRecompute"/>.</param>
    public static string StatusNote(VoiceStatus status, VoiceRecomputeState? running, bool waiting) =>
        running is not null ? RecomputeText(running)
        : status is { Enabled: true, ModelMissing: false, NeedReenrol: > 0 } && !waiting ? Loc.T("Voices.Settings.NeedReenrolHint")
        : "";

    /// <summary>"Computing the voices for the new voice model: 3 of 12…"</summary>
    public static string RecomputeText(VoiceRecomputeState state) => Loc.F("Voices.Settings.Recompute", state.Done, state.Total);

    /// <summary>Why enrolment did not happen (an information dialog), or null for <see cref="VoiceEnrolStatus.Ready"/>.</summary>
    public static string? NotReadyText(VoiceEnrolPreparation prep) => prep.Status switch
    {
        VoiceEnrolStatus.VoicesOff => Loc.T("Voices.Remember.Off"),
        VoiceEnrolStatus.NoModel => Loc.T("Voices.Remember.NoModel"),
        VoiceEnrolStatus.NoAudio => Loc.T("Voices.Remember.NoAudio"),
        VoiceEnrolStatus.NoRun => Loc.T("Voices.Remember.NoRun"),
        VoiceEnrolStatus.NotEnoughSpeech => Loc.F("Voices.Remember.NotEnough",
            // Rounded down: 9.8 s must not read "only 10 s, at least 10 s needed".
            SpeakersUi.Duration(Math.Floor(prep.SpeechSeconds)), SpeakersUi.Duration(VoiceService.MinEnrolSeconds)),
        VoiceEnrolStatus.Failed => Loc.F("Voices.Remember.Failed", prep.Message ?? ""),
        _ => null,
    };

    /// <summary>
    /// One sentence under the model choice: what the model is good for and what it costs (from the measurements). Empty for a model this app does not know.
    /// </summary>
    public static string ModelNote(SpeakerModelProfile? profile) => profile?.Id switch
    {
        "redimnet2-plus" => Loc.T("Voices.Model.ReDimNet2Plus.Note"),
        "redimnet2-b3" => Loc.T("Voices.Model.ReDimNet2B3.Note"),
        "campplus-zh-en-advanced" => Loc.T("Voices.Model.CamPlus.Note"),
        "campp-titanet-s-hybrid" => Loc.T("Voices.Model.Hybrid.Note"),
        "titanet-small" => Loc.T("Voices.Model.TitaNetSmall.Note"),
        "titanet-large" => Loc.T("Voices.Model.TitaNetLarge.Note"),
        _ => "",
    };

    /// <summary>The note of <paramref name="profile"/>, plus the "thresholds not measured yet" sentence for a model nobody measured.</summary>
    public static string ModelDetail(SpeakerModelProfile? profile)
    {
        var note = ModelNote(profile);
        return profile is { Thresholds.IsMeasured: false } ? (note + " " + Loc.T("Voices.Settings.Unverified")).Trim() : note;
    }

    /// <summary>The report of a re-enrolment.</summary>
    public static string ReenrolText(VoiceReenrolReport report) =>
        Loc.F("Voices.Reenrol.Done", report.People, report.Recordings, report.NoAudio);
}
