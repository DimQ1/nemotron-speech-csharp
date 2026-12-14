using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoiceType.Uno.Voices;

// The voice library (spike section 8.2): people with voice vectors, kept in ONE file in the app data root
// (<data root>/voices/library.json), OUTSIDE the History recording folders, so no export, backup or share of a recording can
// contain it. Vectors only, never audio. Every class keeps [JsonExtensionData] so a newer app's fields round-trip.

/// <summary>One enrolment vector: the mean of the 2 to 3 s window embeddings of one recording (or one confirmed suggestion).</summary>
public sealed class VoiceVector
{
    /// <summary>The vector space (<c>SpeakerModelProfile.Space</c>, e.g. <c>campplus-zh-en-advanced@1</c>): vectors of another space are never compared.</summary>
    public string Space { get; set; } = "";

    /// <summary>Unit-length float32 vector, little endian, base64.</summary>
    public string Data { get; set; } = "";

    /// <summary>Seconds of speech the vector was made from.</summary>
    public double Seconds { get; set; }

    public DateTimeOffset AddedAt { get; set; }

    /// <summary>The recording it came from (a back-reference for the user's own "where from"); gone with the vector.</summary>
    public string? Source { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public VoiceVector Clone() => new() { Space = Space, Data = Data, Seconds = Seconds, AddedAt = AddedAt, Source = Source };
}

/// <summary>A person of the library: a name and the vectors of their voice (a bounded number per model).</summary>
public sealed class VoicePerson
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<VoiceVector> Vectors { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public VoicePerson Clone() => new()
    {
        Id = Id, Name = Name, CreatedAt = CreatedAt, UpdatedAt = UpdatedAt, Vectors = Vectors.Select(v => v.Clone()).ToList(),
    };
}

/// <summary><c>voices/library.json</c>.</summary>
public sealed class VoiceLibraryDocument
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; } = CurrentSchema;
    public List<VoicePerson> People { get; set; } = [];

    /// <summary>Pairs of person ids the user said are different people although their voices are alike (not asked again).</summary>
    public List<string[]> NotSame { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(VoiceLibraryDocument))]
internal partial class VoiceJsonContext : JsonSerializerContext;
