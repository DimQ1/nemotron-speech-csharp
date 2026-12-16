namespace VoiceType.Uno.History;

/// <summary>What the Queue page shows about imports: the file being saved, and what finished or failed since the user last dismissed it.</summary>
/// <param name="Progress">The file being read or saved right now; null when no import runs (or one waits for the one before it).</param>
/// <param name="Imported">Files saved since the last <see cref="AudioImportCoordinator.Dismiss"/>.</param>
/// <param name="Failures">Files that could not be imported since then.</param>
/// <param name="Notice">A refusal of a whole import (no speech model, read-only queue); null when none.</param>
public sealed record AudioImportSnapshot(
    bool IsRunning, AudioImportProgress? Progress, int Imported, IReadOnlyList<ImportFailure> Failures, string? Notice)
{
    /// <summary>Something to show: a running import or a result not dismissed yet.</summary>
    public bool HasContent => IsRunning || Imported > 0 || Failures.Count > 0 || Notice is not null;
}

/// <summary>
/// The one entry point of the menu and of the MCP tool for importing audio files: runs <see cref="AudioImportService"/> and keeps the state the Queue
/// page shows (progress of the file being saved, failures with their reasons) so an import started from MCP is as visible as one from the menu.
/// </summary>
public sealed class AudioImportCoordinator
{
    private readonly AudioImportService _service;
    private readonly Lock _gate = new();
    private int _active;
    private AudioImportProgress? _progress;
    private int _imported;
    private readonly List<ImportFailure> _failures = [];
    private string? _notice;

    public AudioImportCoordinator(AudioImportService service) => _service = service ?? throw new ArgumentNullException(nameof(service));

    /// <summary>Raised (any thread) when the snapshot changed.</summary>
    public event Action? Changed;

    public AudioImportService Service => _service;

    public AudioImportSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return new AudioImportSnapshot(_active > 0, _progress, _imported, [.. _failures], _notice);
        }
    }

    /// <summary>Imports the files (see <see cref="AudioImportService.ImportAsync"/>); the outcome also lands in <see cref="Snapshot"/>.</summary>
    public async Task<AudioImportResult> ImportAsync(
        IReadOnlyList<ImportCandidate> files, AudioImportMode? mode = null, string? language = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _active++;
            _notice = null;
        }
        Changed?.Invoke();
        try
        {
            var result = await _service.ImportAsync(files, mode, language, new Inline(OnProgress), cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _imported += result.Imported.Count;
                _failures.AddRange(result.Failed);
            }
            return result;
        }
        catch (AudioImportException ex)
        {
            lock (_gate)
                _notice = ex.Message;
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _active--;
                if (_active == 0)
                    _progress = null;
            }
            Changed?.Invoke();
        }
    }

    /// <summary>The user closed the report: forgets the finished count, the failures and the notice.</summary>
    public void Dismiss()
    {
        lock (_gate)
        {
            _imported = 0;
            _failures.Clear();
            _notice = null;
        }
        Changed?.Invoke();
    }

    private void OnProgress(AudioImportProgress progress)
    {
        lock (_gate)
            _progress = progress.Stage is ImportStage.Reading or ImportStage.Saving ? progress : _progress;
        Changed?.Invoke();
    }

    private sealed class Inline(Action<AudioImportProgress> report) : IProgress<AudioImportProgress>
    {
        public void Report(AudioImportProgress value) => report(value);
    }
}
