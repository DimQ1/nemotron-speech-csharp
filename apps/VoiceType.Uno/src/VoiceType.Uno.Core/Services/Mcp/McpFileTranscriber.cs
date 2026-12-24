using System.Diagnostics;
using System.Globalization;
using System.Text;
using SpeechLib;
using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Mcp;

/// <summary>A recognizer of the speech model the app has selected, for one file; the caller disposes it.</summary>
public interface IMcpRecognizerSource
{
    /// <summary>Title of the selected model; throws <see cref="McpToolException"/> when no model is installed.</summary>
    string ModelTitle { get; }

    /// <param name="language"><c>auto</c> or a language code.</param>
    IStreamingSpeechRecognizer Create(string language);
}

/// <summary>
/// "Transcribe this audio file": the offline path History re-recognition uses (<see cref="OfflineTranscriber"/> over a recognizer of the selected
/// model that is private to the call), plus speaker labels from the installed speaker-detection model when asked. Read-only on the file; nothing is
/// written to History (<c>import_audio_files</c> is the variant that saves). The work runs on the thread pool; one file at a time.
/// </summary>
public sealed class McpFileTranscriber
{
    /// <summary>Files larger than this are refused (decoded audio would not fit in memory: 2 GB of PCM is about 3 hours at 16 kHz stereo float).</summary>
    public const long MaxFileBytes = AudioImportService.MaxFileBytes;

    private const double DiarizationBlockSeconds = 5;

    private readonly IAudioFileReader _reader;
    private readonly IMcpRecognizerSource _recognizers;
    private readonly IDiarizerFactory? _diarizers;
    private readonly Func<HistorySettings> _settings;
    private readonly IVoiceEmbedderFactory? _voices;
    private readonly SemaphoreSlim _one = new(1, 1);

    public McpFileTranscriber(
        IAudioFileReader reader, IMcpRecognizerSource recognizers, IDiarizerFactory? diarizers, Func<HistorySettings> settings,
        IVoiceEmbedderFactory? voices = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _recognizers = recognizers ?? throw new ArgumentNullException(nameof(recognizers));
        _diarizers = diarizers;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _voices = voices;
    }

    /// <summary>The file is acceptable to try: an absolute local path to an existing, non-empty file of a sane size. Throws <see cref="McpToolException"/> otherwise.</summary>
    public static string ValidatePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new McpToolException("path is required: an absolute path of an audio file on this machine.");
        var trimmed = path.Trim().Trim('"');
        // A UNC path would make Windows authenticate to whatever host the string names; a device path reaches things that are not files.
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            throw new McpToolException("Network and device paths (\\\\host\\share, \\\\.\\...) are not accepted; use a path on a local drive.");
        if (!Path.IsPathRooted(trimmed))
            throw new McpToolException($"path must be absolute (got '{trimmed}').");
        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new McpToolException($"path is not valid: {ex.Message}");
        }
        if (Directory.Exists(full))
            throw new McpToolException($"'{full}' is a folder, not a file.");
        if (!File.Exists(full))
            throw new McpToolException($"File not found: {full}");
        var length = new FileInfo(full).Length;
        if (length == 0)
            throw new McpToolException($"File is empty: {full}");
        if (length > MaxFileBytes)
            throw new McpToolException($"File is too large ({length / (1024 * 1024)} MB; the limit is {MaxFileBytes / (1024 * 1024)} MB).");
        return full;
    }

    /// <param name="language"><c>auto</c> (default) or a language code (<c>en</c>, <c>ru</c>…).</param>
    /// <param name="speakers">Label who speaks (needs the speaker-detection model; skipped with a note when it is not installed).</param>
    /// <param name="progress">0..1; the recognition is the first 85 %, speaker detection the rest.</param>
    public async Task<string> TranscribeAsync(
        string? path, string? language, bool speakers, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var full = ValidatePath(path);
        if (!await _one.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new McpToolException("Another file is being transcribed right now; wait for it to finish.");
        try
        {
            return await Task.Run(() => Run(full, string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim(), speakers, progress, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    private string Run(string path, string language, bool wantSpeakers, IProgress<double>? progress, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var title = _recognizers.ModelTitle;

        using var recognizer = _recognizers.Create(language);
        float[] samples;
        try
        {
            samples = _reader.ReadMono(path, recognizer.SampleRate);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException
            or System.Runtime.InteropServices.ExternalException)
        {
            throw new McpToolException($"The audio file could not be read: {ex.Message}");
        }
        if (samples.Length == 0)
            throw new McpToolException("The file holds no audio.");
        ct.ThrowIfCancellationRequested();

        var audioSeconds = samples.Length / (double)recognizer.SampleRate;
        var recognitionShare = wantSpeakers ? 0.85 : 1.0;
        var result = OfflineTranscriber.Run(recognizer, samples, new OfflineTranscriptionOptions
        {
            Progress = p => progress?.Report(p.Fraction * recognitionShare),
        }, ct);
        var document = result.Document;

        IReadOnlyDictionary<int, string>? names = null;
        string? note = null;
        if (wantSpeakers)
        {
            (document, names, note) = LabelSpeakers(document, samples, recognizer.SampleRate, path, progress, ct);
        }
        progress?.Report(1);

        return Format(path, audioSeconds, title, result.DetectedLanguage ?? (language == "auto" ? null : language), watch.Elapsed.TotalSeconds,
            document, names, note);
    }

    private (TranscriptDocument Document, IReadOnlyDictionary<int, string>? Names, string? Note) LabelSpeakers(
        TranscriptDocument document, float[] samples, int sampleRate, string path, IProgress<double>? progress, CancellationToken ct)
    {
        if (_diarizers is null)
            return (document, null, "Speakers were not labelled: this app has no speaker detection.");
        var model = _diarizers.Find(_settings().Speakers.ModelFolder);
        if (model is null)
            return (document, null, "Speakers were not labelled: the speaker-detection model is not installed (Models > Speakers in the app).");
        if (document.Segments.Count == 0)
            return (document, null, null);

        var rate = DiarizationConfig.SampleRate;
        var audio = sampleRate == rate ? samples : _reader.ReadMono(path, rate);
        var options = new DiarizerRunOptions("offline", _settings().Speakers.EffectiveThreads(isPhone: false), ExecutionProvider: null, PostProcessingOptions.Default);
        using var diarizer = _diarizers.Create(model, options);
        var total = audio.Length / (double)rate;
        using var voice = JobVoices.TryCreate(_voices);
        var run = diarizer.Diarize(() => Blocks(audio, rate, ct), total, voice.ForReplies(), new Progress<double>(f => progress?.Report(0.85 + 0.14 * Math.Clamp(f, 0, 1))), ct);

        var layer = SpeakerLayerBuilder.Build(run.Timeline, "r1", document, "v1").Document;
        var (turns, names) = SpeakerTurns.Cut(document, SpeakerNames(layer));
        return (turns, names, null);
    }

    /// <summary>Channel of each segment and word → "Speaker 1", "Speaker 2"… in the order the speakers first talk.</summary>
    private static Dictionary<int, (string? Speaker, List<string?> Words)> SpeakerNames(SpeakerLayerDocument layer)
    {
        var numbers = new Dictionary<int, int>();
        string? Name(int channel)
        {
            if (channel < 0)
                return null;
            if (!numbers.TryGetValue(channel, out var number))
                numbers[channel] = number = numbers.Count + 1;
            return "Speaker " + number.ToString(CultureInfo.InvariantCulture);
        }
        var names = new Dictionary<int, (string? Speaker, List<string?> Words)>();
        foreach (var segment in layer.Segments.OrderBy(s => s.Start))
        {
            var words = segment.Words.Select(Name).ToList();
            names[segment.Index] = (Name(segment.Speaker), words);
        }
        return names;
    }

    private static IEnumerable<ReadOnlyMemory<float>> Blocks(float[] audio, int rate, CancellationToken ct)
    {
        var block = (int)(DiarizationBlockSeconds * rate);
        for (var i = 0; i < audio.Length; i += block)
        {
            ct.ThrowIfCancellationRequested();
            yield return audio.AsMemory(i, Math.Min(block, audio.Length - i));
        }
    }

    private static string Format(
        string path, double audioSeconds, string model, string? language, double elapsedSeconds, TranscriptDocument document,
        IReadOnlyDictionary<int, string>? names, string? note)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(Path.GetFileName(path)).Append('\n');
        sb.Append("Audio ").Append(HistoryUiFormat.Duration(audioSeconds)).Append(" · model ").Append(model);
        if (!string.IsNullOrWhiteSpace(language))
            sb.Append(" · language ").Append(language);
        sb.Append(" · transcribed in ").Append(elapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture)).Append(" s");
        if (names is { Count: > 0 })
            sb.Append(" · speakers: ").Append(string.Join(", ", names.Values.Distinct().OrderBy(n => n, StringComparer.Ordinal)));
        sb.Append('\n');
        if (note is not null)
            sb.Append(note).Append('\n');
        sb.Append('\n');

        var text = TranscriptExport.ToText(document, translation: null, names);
        sb.Append(text.Length == 0 ? "[No speech recognized.]\n" : text);
        return sb.ToString();
    }
}
