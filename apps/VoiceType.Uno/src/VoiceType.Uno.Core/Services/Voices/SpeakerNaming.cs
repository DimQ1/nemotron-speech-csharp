using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>Rule (c) of the maintainer: inside one recording two speakers never carry the same name, unless the user merges them.</summary>
public static class SpeakerNaming
{
    /// <summary>The OTHER speaker of the layer who already has <paramref name="name"/> (case and spacing ignored), or null.</summary>
    public static SpeakerPerson? FindConflict(SpeakerLayerView? layer, string personId, string? name)
    {
        var key = VoiceMath.NormalizeName(name);
        if (layer is null || key.Length == 0)
            return null;
        return layer.People.FirstOrDefault(p => p.Id != personId && VoiceMath.NormalizeName(p.Name) == key);
    }

    /// <summary>The people who appear in a run (the speakers of that layer); every person when <paramref name="runId"/> is null or unknown.</summary>
    public static IEnumerable<SpeakerPersonInfo> PeopleOf(RecordingManifest manifest, string? runId)
    {
        var people = manifest.Speakers?.People ?? [];
        if (runId is not null && manifest.Speakers!.Map.TryGetValue(runId, out var map))
        {
            var ids = map.Values.ToHashSet(StringComparer.Ordinal);
            return people.Where(p => ids.Contains(p.Id));
        }
        return people;
    }

    /// <summary>
    /// Same check on the manifest's people (named people only; default "Speaker N" names never conflict). With a <paramref name="runId"/> only
    /// the speakers of that run count: a person who exists only in an older run (live r1) is not on screen next to the new one.
    /// </summary>
    public static SpeakerPersonInfo? FindConflict(RecordingManifest manifest, string personId, string? name, string? runId = null)
    {
        var key = VoiceMath.NormalizeName(name);
        if (key.Length == 0)
            return null;
        return PeopleOf(manifest, runId).FirstOrDefault(p => p.Id != personId && VoiceMath.NormalizeName(p.Name) == key);
    }

    /// <summary>The names the user or the voice library already gave to people of the recording (of one run when given).</summary>
    public static IReadOnlyList<string> NamesInUse(RecordingManifest manifest, string? exceptPersonId = null, string? runId = null) =>
        PeopleOf(manifest, runId).Where(p => p.Id != exceptPersonId && !string.IsNullOrWhiteSpace(p.Name)).Select(p => p.Name!).ToList();
}
