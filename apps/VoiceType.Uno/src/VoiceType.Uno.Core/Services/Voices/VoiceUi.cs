using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Voices;

public enum VoiceRowKind
{
    /// <summary>Nothing to show: voices are off, no model, or the speaker has no name yet.</summary>
    Hidden,

    /// <summary>A named speaker whose voice is not remembered: the "Remember this voice" button.</summary>
    CanRemember,

    /// <summary>The voice is in the library under this name.</summary>
    Remembered,

    /// <summary>The name came from recognising the voice and the user has not confirmed it.</summary>
    Recognised,

    /// <summary>"Maybe Anna?" with Yes / No.</summary>
    Suggested,
}

/// <param name="Name">The library name for <see cref="VoiceRowKind.Suggested"/>, <see cref="VoiceRowKind.Remembered"/>, <see cref="VoiceRowKind.Recognised"/>.</param>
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
        if (service is null || manifest is null || !service.IsEnabled || service.ActiveModel is not { } model)
            return VoiceRowState.Hidden;
        var person = manifest.Speakers?.People.Find(p => p.Id == personId);
        if (person is null)
            return VoiceRowState.Hidden;

        if (manifest.Speakers?.VoiceSuggestions?.Find(s => s.Person == personId) is { } suggestion
            && string.IsNullOrWhiteSpace(person.Name) && service.Library.Find(suggestion.Voice) is { } suggested)
            return new VoiceRowState(VoiceRowKind.Suggested, suggested.Name);

        if (string.IsNullOrWhiteSpace(person.Name))
            return VoiceRowState.Hidden;

        // The link counts only while the name still is the library's (a renamed speaker is somebody else) and the vectors are usable.
        if (person.VoiceId is { } id && service.Library.Find(id) is { } linked
            && VoiceMath.NormalizeName(linked.Name) == VoiceMath.NormalizeName(person.Name)
            && linked.Vectors.Any(v => v.Space == model.Space))
            return new VoiceRowState(person.VoiceAuto == true ? VoiceRowKind.Recognised : VoiceRowKind.Remembered, linked.Name);

        return new VoiceRowState(VoiceRowKind.CanRemember);
    }

    /// <summary>"Anna · 0:45 of speech", the line under a person of the library.</summary>
    public static string PersonLine(VoicePerson person, string space) =>
        person.Vectors.Any(v => v.Space == space)
            ? Loc.F("Voices.Person.Line", SpeakersUi.Duration(VoiceLibrary.SecondsOf(person, space)))
            : Loc.T("Voices.Person.OtherModel");

    /// <summary>The status line of Settings: how many people, and how many wait for a new enrolment after a model switch.</summary>
    public static string StatusLine(VoiceStatus status)
    {
        if (status.ModelMissing)
            return Loc.T("Voices.Settings.ModelMissing");
        var people = Loc.F("Voices.Settings.People", status.Usable);
        return status.NeedReenrol > 0 ? people + " " + Loc.F("Voices.Settings.NeedReenrol", status.NeedReenrol) : people;
    }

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
    /// One sentence under the model choice: what the model is good for and what it costs (from the spike's measurements; CAM++ is the default, the
    /// hybrid is the "more accurate, about twice the CPU" choice). Empty for a model this app does not know.
    /// </summary>
    public static string ModelNote(SpeakerModelProfile? profile) => profile?.Id switch
    {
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
