using System.Text.Json;
using SpeechLib.ModelFormats;

namespace SpeechLib.GigaAm;

/// <summary>One cache tensor of the encoder step: the graph input <c>name</c> and its output <c>next_name</c>, with a fixed shape.</summary>
internal sealed record GigaAmCache(string Name, long[] Shape)
{
    public int Length
    {
        get
        {
            long n = 1;
            foreach (var d in Shape)
                n *= d;
            return checked((int)n);
        }
    }
}

/// <summary>The decoder and joint graphs, the vocabulary file and the search parameters of one head (e2e or raw).</summary>
internal sealed record GigaAmHeadConfig(
    string Name,
    string DecoderFile,
    string JointFile,
    string VocabFile,
    int Classes,
    int BlankId,
    int MaxSymbolsPerStep,
    int PredHidden,
    string EncoderOutput);

/// <summary>
/// The manifest of a GigaAM-Multilingual ONNX folder (<c>config.json</c>, written by <c>tools/converters/GigaAmMultilingual</c>):
/// front-end parameters, the encoder step graph with its cache tensors, the languages and the RNN-T heads. Parsed as plain JSON so
/// that nothing here depends on reflection.
/// </summary>
internal sealed class GigaAmModelConfig
{
    public const string ConfigFileName = "config.json";

    public int SampleRate { get; init; } = 16000;
    public int NumMels { get; init; } = 64;
    public int NFft { get; init; } = 320;
    public int WinLength { get; init; } = 320;
    public int HopLength { get; init; } = 160;
    public int SubsamplingFactor { get; init; } = 4;
    public int FrameMs { get; init; } = 40;
    public int LeftContextFrames { get; init; } = 32;

    /// <summary>Future contexts the encoder graph accepts, in milliseconds (160, 320, 640), and the chunk size in encoder frames for each.</summary>
    public IReadOnlyList<int> FutureContextMs { get; init; } = [];
    public IReadOnlyList<int> ChunkFrames { get; init; } = [];
    public int DefaultFutureContextMs { get; init; } = 640;

    public string EncoderFile { get; init; } = "encoder_step.onnx";
    public string MelInput { get; init; } = "mel";
    public string MelLengthInput { get; init; } = "mel_len";
    public string CacheValidInput { get; init; } = "cache_valid";
    public string LanguageInput { get; init; } = "language_vector";
    public string EncodedLengthOutput { get; init; } = "encoded_len";
    public IReadOnlyList<GigaAmCache> Caches { get; init; } = [];

    public int LanguageSlots { get; init; } = 32;
    public IReadOnlyList<string> Languages { get; init; } = [];
    public IReadOnlyDictionary<string, string> LanguageAliases { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, GigaAmHeadConfig> Heads { get; init; } = new Dictionary<string, GigaAmHeadConfig>();
    public string DefaultHead { get; init; } = "e2e";

    /// <summary>Precision of the shipped encoder (<c>fp32</c>, <c>int8</c>, <c>int4</c>...), for display only.</summary>
    public string Precision { get; init; } = "fp32";

    public static bool IsGigaAmModel(string? modelDirectory) => GigaAmModelDetector.IsGigaAmModel(modelDirectory);

    public int SamplesPerChunk(int chunkFrames) => chunkFrames * SubsamplingFactor * HopLength;

    /// <summary>Encoder frames of the smallest chunk the graph supports that holds at least <paramref name="futureContextMs"/>.</summary>
    public int ChunkFramesFor(int futureContextMs)
    {
        for (var i = 0; i < FutureContextMs.Count; i++)
            if (FutureContextMs[i] >= futureContextMs)
                return ChunkFrames[i];
        return ChunkFrames[^1];
    }

    public static GigaAmModelConfig Load(string modelDirectory)
    {
        var path = Path.Combine(modelDirectory, ConfigFileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"{ConfigFileName} not found in {modelDirectory}.", path);
        using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var root = doc.RootElement;
        if (!root.TryGetProperty("model_type", out var type) || type.GetString() != GigaAmModelDetector.GigaAmModelType)
            throw new InvalidDataException($"{path} is not a GigaAM-Multilingual manifest (model_type {GigaAmModelDetector.GigaAmModelType}).");

        var encoder = Require(root, "encoder");
        var caches = new List<GigaAmCache>();
        foreach (var cache in Require(encoder, "caches").EnumerateArray())
            caches.Add(new GigaAmCache(Str(cache, "name"), cache.GetProperty("shape").EnumerateArray().Select(e => e.GetInt64()).ToArray()));

        var language = Require(root, "language");
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (language.TryGetProperty("aliases", out var aliasElement))
            foreach (var alias in aliasElement.EnumerateObject())
                aliases[alias.Name] = alias.Value.GetString() ?? "";

        var heads = new Dictionary<string, GigaAmHeadConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var head in Require(root, "heads").EnumerateObject())
        {
            var h = head.Value;
            heads[head.Name] = new GigaAmHeadConfig(
                head.Name, Str(h, "decoder"), Str(h, "joint"), Str(h, "vocab"), Int(h, "classes"), Int(h, "blank_id"),
                Int(h, "max_symbols_per_step"), Int(h, "pred_hidden"), Str(h, "enc_output"));
        }

        var defaults = root.TryGetProperty("streaming_defaults", out var d) && d.TryGetProperty("future_context_ms", out var dc) ? dc.GetInt32() : 640;
        var config = new GigaAmModelConfig
        {
            SampleRate = Int(root, "sample_rate"),
            NumMels = Int(root, "num_mels"),
            NFft = Int(root, "n_fft"),
            WinLength = Int(root, "win_length"),
            HopLength = Int(root, "hop_length"),
            SubsamplingFactor = Int(root, "subsampling_factor"),
            FrameMs = Int(root, "frame_ms"),
            LeftContextFrames = Int(root, "left_context_frames"),
            FutureContextMs = Require(root, "future_context_ms").EnumerateArray().Select(e => e.GetInt32()).ToArray(),
            ChunkFrames = Require(root, "chunk_frames").EnumerateArray().Select(e => e.GetInt32()).ToArray(),
            DefaultFutureContextMs = defaults,
            EncoderFile = Str(encoder, "file"),
            MelInput = Str(encoder, "mel"),
            MelLengthInput = Str(encoder, "mel_length"),
            CacheValidInput = Str(encoder, "cache_valid"),
            LanguageInput = Str(encoder, "language"),
            EncodedLengthOutput = Str(encoder, "encoded_length"),
            Caches = caches,
            LanguageSlots = Int(language, "slots"),
            Languages = Require(language, "languages").EnumerateArray().Select(e => e.GetString() ?? "").ToArray(),
            LanguageAliases = aliases,
            Heads = heads,
            DefaultHead = root.TryGetProperty("default_head", out var dh) ? dh.GetString() ?? "e2e" : "e2e",
            Precision = root.TryGetProperty("precision", out var p) ? p.GetString() ?? "fp32" : "fp32",
        };
        config.Validate();
        return config;
    }

    private void Validate()
    {
        if (FutureContextMs.Count == 0 || FutureContextMs.Count != ChunkFrames.Count)
            throw new InvalidDataException("future_context_ms and chunk_frames must list the same, non-empty set of chunk sizes.");
        for (var i = 0; i < ChunkFrames.Count; i++)
            if (ChunkFrames[i] <= 0 || ChunkFrames[i] % 2 != 0 || ChunkFrames[i] * FrameMs != FutureContextMs[i])
                throw new InvalidDataException($"chunk_frames[{i}] = {ChunkFrames[i]} does not match future_context_ms[{i}] = {FutureContextMs[i]} (frame {FrameMs} ms, even).");
        if (SubsamplingFactor * HopLength * 1000 != FrameMs * SampleRate)
            throw new InvalidDataException("frame_ms does not follow from subsampling_factor, hop_length and sample_rate.");
        if (Heads.Count == 0 || !Heads.ContainsKey(DefaultHead))
            throw new InvalidDataException($"default_head \"{DefaultHead}\" is not among the heads.");
        if (Caches.Count == 0)
            throw new InvalidDataException("The encoder lists no cache tensors.");
        if (Languages.Count + 1 > LanguageSlots)
            throw new InvalidDataException("More languages than language slots.");
    }

    private static JsonElement Require(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value : throw new InvalidDataException($"{ConfigFileName} has no \"{name}\".");

    private static string Str(JsonElement element, string name) =>
        Require(element, name).GetString() ?? throw new InvalidDataException($"{ConfigFileName}: \"{name}\" is null.");

    private static int Int(JsonElement element, string name) => Require(element, name).GetInt32();
}
