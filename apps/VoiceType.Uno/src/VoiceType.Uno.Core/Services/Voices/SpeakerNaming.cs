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

    /// <summary>Same check on the manifest's people (named people only; default "Speaker N" names never conflict).</summary>
    public static SpeakerPersonInfo? FindConflict(RecordingManifest manifest, string personId, string? name)
    {
        var key = VoiceMath.NormalizeName(name);
        if (key.Length == 0)
            return null;
        return manifest.Speakers?.People.FirstOrDefault(p => p.Id != personId && VoiceMath.NormalizeName(p.Name) == key);
    }

    /// <summary>The names the user or the voice library already gave to people of the recording.</summary>
    public static IReadOnlyList<string> NamesInUse(RecordingManifest manifest, string? exceptPersonId = null) =>
        manifest.Speakers?.People.Where(p => p.Id != exceptPersonId && !string.IsNullOrWhiteSpace(p.Name)).Select(p => p.Name!).ToList() ?? [];
}
