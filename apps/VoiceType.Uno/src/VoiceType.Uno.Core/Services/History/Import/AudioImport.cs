using SpeechLib.AudioStorage;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.History;

/// <summary>Reads an audio file to mono float samples at a rate (the app uses the NAudio decoder: WAV and Ogg Opus everywhere, MP3/M4A/FLAC/WMA on Windows).</summary>
public interface IAudioFileReader
{
    float[] ReadMono(string path, int sampleRate);
}

/// <summary>A refusal the user can read (nothing to recognize with, a read-only queue); the import did not start.</summary>
public sealed class AudioImportException(string message) : Exception(message);

/// <summary>One file to import.</summary>
/// <param name="Path">Where to read it (a temporary copy of a picked file on a phone).</param>
/// <param name="DisplayName">The name the user knows it by (title, manifest); null = the file name of <paramref name="Path"/>.</param>
/// <param name="ModifiedAt">Last-modified time of the original when <paramref name="Path"/> is only a copy; null = read it from the file.</param>
public sealed record ImportCandidate(string Path, string? DisplayName = null, DateTimeOffset? ModifiedAt = null);

/// <summary>What the import needs to know about the app right now (read once per import).</summary>
/// <param name="History">Snapshot of the History settings (audio quality, import mode, speaker and title automation).</param>
/// <param name="ModelFolder">Folder name of the selected speech model; null = none installed.</param>
/// <param name="Language">Recognition language of the app (<c>auto</c> or a code).</param>
public sealed record ImportContext(
    HistorySettings History, string? ModelFolder, string? CatalogRepoId, string Language, bool SpeakerModelAvailable, bool GemmaInstalled, bool IsPhone);

/// <summary>An imported file: the History recording it became and the jobs that recognize it.</summary>
public sealed record ImportedFile(string Path, string FileName, string RecordingId, string Title, double DurationSeconds, IReadOnlyList<string> JobIds);

/// <summary>A file that was not imported, with a reason the user can read.</summary>
public sealed record ImportFailure(string Path, string FileName, string Reason);

public sealed record AudioImportResult(AudioImportMode Mode, IReadOnlyList<ImportedFile> Imported, IReadOnlyList<ImportFailure> Failed, string? BatchId);

public enum ImportStage
{
    /// <summary>Decoding the file.</summary>
    Reading,
    /// <summary>Writing the History audio and manifest.</summary>
    Saving,
    /// <summary>Saved (its jobs are queued in one-by-one mode).</summary>
    Done,
    Failed,
}

/// <param name="Index">1-based position of the file in this import.</param>
public sealed record AudioImportProgress(int Index, int Total, string FileName, ImportStage Stage, string? Error = null);

/// <summary>Which follow-up steps an imported file gets after its recognition, by the same settings a live recording follows.</summary>
public sealed record ImportFollowUps(bool Diarize, bool Analyze, bool Summarize)
{
    /// <summary>
    /// Speaker detection: <see cref="ReprocessSettings.AutoNew"/> runs the profile's speaker and analysis steps; otherwise "Detect speakers after a
    /// recording" = Best with the model installed. Both skip recordings shorter than <see cref="ReprocessSettings.MinDurationSec"/>. Summary (chat
    /// preparation): Gemma installed, the Gemma switch on, and the file longer than <see cref="HistoryLlmJobs.PrepareChatMinSeconds"/>. There is no
    /// title step: an imported file is titled by its name, and a typed title is never replaced by the generated one.
    /// </summary>
    public static ImportFollowUps Decide(ImportContext context, double durationSeconds)
    {
        ArgumentNullException.ThrowIfNull(context);
        var settings = context.History;
        var longEnough = durationSeconds >= settings.Reprocess.MinDurationSec;
        bool diarize, analyze;
        if (settings.Reprocess.AutoNew)
        {
            diarize = settings.Reprocess.Profile.Diarize && longEnough;
            analyze = settings.Reprocess.Profile.Analyze && longEnough;
        }
        else
        {
            diarize = longEnough && settings.Speakers.Effective(context.IsPhone, context.SpeakerModelAvailable) == SpeakerAutoMode.Best
                && context.SpeakerModelAvailable;
            analyze = false;
        }
        var summarize = HistoryLlmJobs.ShouldAutoTitle(settings, context.GemmaInstalled) && durationSeconds > HistoryLlmJobs.PrepareChatMinSeconds;
        return new ImportFollowUps(diarize, analyze, summarize);
    }
}

/// <summary>Pure rules of an import: the title and the times of the recording.</summary>
public static class ImportNaming
{
    /// <summary>The title of the recording: the file name without its extension; null when nothing is left.</summary>
    public static string? TitleOf(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName)?.Trim();
        return string.IsNullOrEmpty(stem) ? null : stem;
    }

    /// <summary>
    /// Start and end of the recording from the file's last-modified time, which is when a recorder finished writing it: the end is that
    /// time, the start is the end minus the duration. A missing, ancient (before 1990) or future time falls back to <paramref name="now"/>.
    /// </summary>
    public static (DateTimeOffset Started, DateTimeOffset Ended) RecordingTimes(DateTimeOffset? modifiedAt, double durationSeconds, DateTimeOffset now)
    {
        var ended = modifiedAt is { } m && m.Year >= 1990 && m <= now.AddDays(1) ? m.ToLocalTime() : now;
        return (ended - TimeSpan.FromSeconds(durationSeconds), ended);
    }

    /// <summary>Extension in lower case without the dot; null for none.</summary>
    public static string? FormatOf(string fileName)
    {
        var extension = Path.GetExtension(fileName)?.TrimStart('.').ToLowerInvariant();
        return string.IsNullOrEmpty(extension) ? null : extension;
    }
}

/// <summary>
/// Import audio files into History (design: Menu > Import audio files, MCP <c>import_audio_files</c>). Every file is decoded to 16 kHz mono, written
/// into a new recording folder in the app's own audio format (<see cref="HistorySettings.AudioQuality"/>, exactly like a live recording; the original
/// is never kept or referenced), titled by its name and queued for recognition through the ordinary job queue as a Reprocess chain
/// (re-recognize, then the speaker and summary steps the settings ask for). <see cref="AudioImportMode.Sequential"/> queues each file when it is
/// saved, <see cref="AudioImportMode.Batch"/> all files together as one batch. A file that cannot be read is reported and skipped, never a crash.
/// One import runs at a time (a second waits), so only one decoded file is in memory.
/// </summary>
public sealed class AudioImportService
{
    /// <summary>Files larger than this are refused (decoded audio would not fit in memory: 2 GB of PCM is about 3 hours at 16 kHz stereo float).</summary>
    public const long MaxFileBytes = 2L * 1024 * 1024 * 1024;

    private const int BlockSamples = RecordingAudioReader.RecognizerSampleRate; // one second per write

    private readonly RecordingStore _store;
    private readonly JobQueue _queue;
    private readonly ReprocessChain _chain;
    private readonly IAudioFileReader _reader;
    private readonly Func<ImportContext> _context;
    private readonly Func<Task>? _ready;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <param name="ready">Completes when startup recovery is done (a new folder would be mistaken for a crashed recording before); null = no wait.</param>
    public AudioImportService(
        RecordingStore store, JobQueue queue, ReprocessChain chain, IAudioFileReader reader, Func<ImportContext> context,
        Func<Task>? ready = null, TimeProvider? time = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _chain = chain ?? throw new ArgumentNullException(nameof(chain));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _ready = ready;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The mode the History setting asks for right now.</summary>
    public AudioImportMode CurrentMode => _context().History.ImportMode;

    /// <summary>
    /// Imports <paramref name="files"/> in order. Throws <see cref="AudioImportException"/> before anything is written when the import cannot work at
    /// all (no speech model, read-only queue); otherwise returns what was imported and what failed.
    /// </summary>
    /// <param name="mode">Null = the History setting.</param>
    /// <param name="language">Null = the app's language setting (<c>auto</c> by default).</param>
    public async Task<AudioImportResult> ImportAsync(
        IReadOnlyList<ImportCandidate> files, AudioImportMode? mode = null, string? language = null,
        IProgress<AudioImportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
            throw new AudioImportException(Loc.T("Import.Error.NoFiles"));
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunAsync(files, mode, language, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<AudioImportResult> RunAsync(
        IReadOnlyList<ImportCandidate> files, AudioImportMode? requestedMode, string? language, IProgress<AudioImportProgress>? progress, CancellationToken ct)
    {
        var context = _context();
        if (_queue.IsReadOnly)
            throw new AudioImportException(Loc.F("Import.Error.QueueReadOnly", _queue.FileSchema));
        if (string.IsNullOrWhiteSpace(context.ModelFolder))
            throw new AudioImportException(Loc.T("Import.Error.NoModel"));
        var mode = requestedMode ?? context.History.ImportMode;
        var lang = string.IsNullOrWhiteSpace(language) ? context.Language : language.Trim();
        if (_ready is not null)
            await _ready().ConfigureAwait(false);

        var imported = new List<(ImportedFile File, ReprocessOptions Options)>();
        var jobIds = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var failed = new List<ImportFailure>();
        var batchId = (string?)null;
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = files[i];
            var index = i + 1;
            var name = candidate.DisplayName ?? Path.GetFileName(candidate.Path);
            try
            {
                progress?.Report(new AudioImportProgress(index, files.Count, name, ImportStage.Reading));
                var file = await Task.Run(() => ImportOne(candidate, name, context, () =>
                    progress?.Report(new AudioImportProgress(index, files.Count, name, ImportStage.Saving)), ct), ct).ConfigureAwait(false);
                var options = OptionsFor(context, lang, file.DurationSeconds);
                imported.Add((file, options));
                if (mode == AudioImportMode.Sequential)
                {
                    var jobs = EnqueueFor([(file.RecordingId, options)], asBatch: false);
                    jobIds[file.RecordingId] = [.. jobs.Select(j => j.Id)];
                }
                progress?.Report(new AudioImportProgress(index, files.Count, name, ImportStage.Done));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Whatever a decoder throws for a file it cannot read (Media Foundation raises its own exception type, native codecs
                // raise COM and marshalling errors) is a problem of that file, never a crash of the import.
                failed.Add(new ImportFailure(candidate.Path, name, FailureText(ex)));
                progress?.Report(new AudioImportProgress(index, files.Count, name, ImportStage.Failed, FailureText(ex)));
            }
        }

        if (mode == AudioImportMode.Batch && imported.Count > 0)
        {
            var jobs = EnqueueFor(imported.Select(x => (x.File.RecordingId, x.Options)).ToList(), asBatch: true);
            batchId = jobs.Select(j => j.BatchId).FirstOrDefault(b => b is not null);
            foreach (var group in jobs.GroupBy(j => j.RecordingId))
                jobIds[group.Key] = [.. group.Select(j => j.Id)];
        }

        var result = imported
            .Select(x => x.File with { JobIds = jobIds.GetValueOrDefault(x.File.RecordingId) ?? [] })
            .ToList();
        return new AudioImportResult(mode, result, failed, batchId);
    }

    private IReadOnlyList<HistoryJob> EnqueueFor(IReadOnlyList<(string RecordingId, ReprocessOptions Options)> items, bool asBatch) =>
        _chain.Enqueue(items, asBatch);

    private static ReprocessOptions OptionsFor(ImportContext context, string language, double durationSeconds)
    {
        var follow = ImportFollowUps.Decide(context, durationSeconds);
        return new ReprocessOptions
        {
            Rerecognize = true,
            ModelFolder = context.ModelFolder,
            CatalogRepoId = context.CatalogRepoId,
            Language = language,
            Diarize = follow.Diarize,
            Analyze = follow.Analyze,
            Summarize = follow.Summarize,
            MakeCurrent = true,
            Origin = ReprocessOrigins.Import,
        };
    }

    private static string FailureText(Exception ex) => ex switch
    {
        AudioImportException => ex.Message,
        OutOfMemoryException => Loc.T("Import.Error.TooBig"),
        _ => Loc.F("Import.Error.Unreadable", ex.Message),
    };

    /// <summary>Decodes one file and writes its recording folder (no jobs). Runs on a pool thread.</summary>
    private ImportedFile ImportOne(ImportCandidate candidate, string fileName, ImportContext context, Action saving, CancellationToken ct)
    {
        var path = candidate.Path;
        if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path) || !File.Exists(path))
            throw new AudioImportException(Loc.F("Import.Error.NotFound", fileName));
        var info = new FileInfo(path);
        if (info.Length == 0)
            throw new AudioImportException(Loc.T("Import.Error.Empty"));
        if (info.Length > MaxFileBytes)
            throw new AudioImportException(Loc.F("Import.Error.TooLarge", info.Length / (1024 * 1024), MaxFileBytes / (1024 * 1024)));

        var rate = RecordingAudioReader.RecognizerSampleRate;
        var samples = _reader.ReadMono(path, rate);
        if (samples.Length == 0)
            throw new AudioImportException(Loc.T("Import.Error.NoAudio"));
        ct.ThrowIfCancellationRequested();
        saving();

        var duration = (double)samples.Length / rate;
        var now = _time.GetLocalNow();
        var modified = candidate.ModifiedAt ?? new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        var (startedAt, endedAt) = ImportNaming.RecordingTimes(modified, duration, now);
        var quality = context.History.AudioQuality;
        var title = ImportNaming.TitleOf(fileName);

        var entry = _store.CreateRecording(startedAt, new RecordingMode(), new AudioInfo
        {
            File = HistoryAudioFormats.FileName(quality),
            Codec = HistoryAudioFormats.Codec(quality),
            SampleRate = rate,
            Bitrate = HistoryAudioFormats.BitrateBps(quality),
            Source = ImportAudioSource,
        });
        try
        {
            AudioInfo audio;
            var writer = RecordingAudioWriterFactory.Create(
                Path.Combine(entry.FolderPath, "audio"), RecordingAudioFormat.Parse(HistoryAudioFormats.Spec(quality)), rate);
            try
            {
                for (var offset = 0; offset < samples.Length; offset += BlockSamples)
                {
                    ct.ThrowIfCancellationRequested();
                    writer.Append(samples.AsSpan(offset, Math.Min(BlockSamples, samples.Length - offset)));
                }
                var result = writer.CompleteAsync(ct).GetAwaiter().GetResult();
                audio = LiveRecordingMetadata.BuildAudioInfo(
                    Path.GetFileName(result.Path), quality, result.SampleRate, result.Samples, result.Bytes, ImportAudioSource, []);
            }
            finally
            {
                writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            _store.Update(entry.Id, m =>
            {
                m.Title = title;
                m.Import = new ImportInfo
                {
                    FileName = fileName,
                    Format = ImportNaming.FormatOf(fileName),
                    SourceBytes = info.Length,
                    SourceModifiedAt = modified,
                    ImportedAt = now,
                };
            });
            _store.FinishRecording(entry.Id, endedAt, audio);
        }
        catch
        {
            try { _store.DeleteRecording(entry.Id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException)
            {
                // The half-written folder is left for startup recovery.
            }
            throw;
        }
        return new ImportedFile(path, fileName, entry.Id, title ?? fileName, Math.Round(duration, 3), []);
    }

    /// <summary><see cref="AudioInfo.Source"/> of an imported recording.</summary>
    public const string ImportAudioSource = "File";
}
