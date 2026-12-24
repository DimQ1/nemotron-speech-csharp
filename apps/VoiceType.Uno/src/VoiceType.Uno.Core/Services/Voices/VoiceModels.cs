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

    /// <summary>Unit-length float32 vector, little endian (base64 in the file). Never changed in place: copies of a person share the array.</summary>
    [JsonConverter(typeof(VectorDataConverter))]
    public byte[] Data { get; set; } = [];

    /// <summary>Seconds of speech the vector was made from.</summary>
    public double Seconds { get; set; }

    public DateTimeOffset AddedAt { get; set; }

    /// <summary>The recording it came from (a back-reference for the user's own "where from"); gone with the vector.</summary>
    public string? Source { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public VoiceVector Clone() => new() { Space = Space, Data = Data, Seconds = Seconds, AddedAt = AddedAt, Source = Source };
}

/// <summary>
/// A person of the library: a name, or a number while nobody has named them, and the vectors of their voice (a bounded number per model).
/// </summary>
public sealed class VoicePerson
{
    public string Id { get; set; } = "";

    /// <summary>Empty for an unfamiliar person the app remembers under <see cref="Number"/> ("Voice 12").</summary>
    public string Name { get; set; } = "";

    /// <summary>The number of an unfamiliar person: given once, never given to anybody else, the same in every recording.</summary>
    public int? Number { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>When the voice was last recognised in a recording (null: not since it was remembered).</summary>
    public DateTimeOffset? HeardAt { get; set; }

    /// <summary>The recording in which the user typed the name: typing another one there corrects the name everywhere, not only in that recording.</summary>
    public string? NamedIn { get; set; }

    [JsonIgnore]
    public bool IsNamed => !string.IsNullOrWhiteSpace(Name);
    public List<VoiceVector> Vectors { get; set; } = [];

    /// <summary>The centroid computed last, shared by all copies of the person (<see cref="VoiceLibrary.CentroidOf"/>).</summary>
    [JsonIgnore]
    internal VoiceCentroidCache Centroids { get; private init; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public VoicePerson Clone() => new()
    {
        Id = Id, Name = Name, Number = Number, CreatedAt = CreatedAt, UpdatedAt = UpdatedAt, HeardAt = HeardAt, NamedIn = NamedIn,
        Vectors = Vectors.Select(v => v.Clone()).ToList(), Centroids = Centroids,
    };
}

/// <summary>
/// The last centroid of a person. An entry knows the very arrays it was made from, so it is never used for other vectors, whoever changed them; thread-safe.
/// </summary>
internal sealed class VoiceCentroidCache
{
    private sealed record Entry(string Space, byte[][] Data, double[] Seconds, float[]? Centroid);

    private volatile Entry? _last;

    public float[]? Of(List<VoiceVector> vectors, string space)
    {
        if (_last is { } last && last.Space == space && IsFrom(last, vectors))
            return last.Centroid;
        var own = vectors.Where(v => v.Space == space).ToList();
        var centroid = VoiceMath.Centroid(own.Select(v => (VoiceMath.Decode(v.Data) ?? [], Math.Max(v.Seconds, 0.1))));
        _last = new Entry(space, own.Select(v => v.Data).ToArray(), own.Select(v => v.Seconds).ToArray(), centroid);
        return centroid;
    }

    private static bool IsFrom(Entry entry, List<VoiceVector> vectors)
    {
        var k = 0;
        foreach (var v in vectors)
        {
            if (v.Space != entry.Space)
                continue;
            if (k == entry.Data.Length || !ReferenceEquals(entry.Data[k], v.Data) || entry.Seconds[k] != v.Seconds)
                return false;
            k++;
        }
        return k == entry.Data.Length;
    }
}

/// <summary>Base64; a damaged value becomes an empty vector (ignored everywhere) instead of making the whole library unreadable.</summary>
internal sealed class VectorDataConverter : JsonConverter<byte[]>
{
    public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.TryGetBytesFromBase64(out var bytes) ? bytes : [];
        reader.Skip();
        return [];
    }

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) => writer.WriteBase64StringValue(value);
}

/// <summary><c>voices/library.json</c>.</summary>
public sealed class VoiceLibraryDocument
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; } = CurrentSchema;
    public List<VoicePerson> People { get; set; } = [];

    /// <summary>The number the next unfamiliar person gets; it only grows, so an old recording never shows the number of somebody else.</summary>
    public int NextNumber { get; set; } = 1;

    /// <summary>Pairs of person ids the user said are different people although their voices are alike (not asked again).</summary>
    public List<string[]> NotSame { get; set; } = [];

    /// <summary>Which <c>library.changes.jsonl</c> continues this file (<see cref="VoiceLibraryChange.Journal"/>); any other one is older than the file.</summary>
    public int? Journal { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// One line of <c>voices/library.changes.jsonl</c>: what changed since <c>library.json</c> was written. A large library is not written again for every voice that
/// was heard: the line holds the whole new state of one person, so reading a line twice does no harm.
/// </summary>
public sealed class VoiceLibraryChange
{
    /// <summary>First line only: the <see cref="VoiceLibraryDocument.Journal"/> of the file it continues.</summary>
    public int? Journal { get; set; }
    public VoicePerson? Person { get; set; }
    public string? Removed { get; set; }
    public int? NextNumber { get; set; }
    public string[]? NotSame { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(VoiceLibraryDocument))]
[JsonSerializable(typeof(VoiceLibraryChange))]
internal partial class VoiceJsonContext : JsonSerializerContext;
