using System.Security.Cryptography;
using SpeechLib.Diarization;
using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Voices;

public enum VoiceModelState { NotInstalled, Downloading, Installed, Active }

/// <summary>Which voice models are on disk or downloading, and which one the voice library uses.</summary>
public interface IVoiceModelService
{
    IReadOnlyList<VoiceCatalogModel> Models { get; }

    VoiceModelState StateOf(VoiceCatalogModel model);

    /// <summary>0 to 100 while downloading, null otherwise.</summary>
    double? DownloadPercent(VoiceCatalogModel model);

    /// <summary><c>42% · 11.9 / 28.3 MB</c> while downloading, null otherwise.</summary>
    string? DownloadProgressText(VoiceCatalogModel model);

    /// <summary>The model the voice library runs (<see cref="IVoiceEmbedderFactory.ActiveProfile"/>), null when none is installed.</summary>
    VoiceCatalogModel? Active { get; }

    /// <summary>Some voice model is on disk: a catalog download, a folder the user copied, or a TitaNet folder.</summary>
    bool IsAnyModelInstalled { get; }

    /// <summary>The model chosen in Settings (<c>Voices.ModelId</c>); the default when none is chosen or the choice is not in the catalog.</summary>
    VoiceCatalogModel Selected { get; }

    /// <summary>A model is queued or downloading.</summary>
    bool IsDownloading { get; }

    /// <summary>Why the last download failed; null when the last one did not.</summary>
    string? LastError { get; }

    /// <summary>Any state change (any thread).</summary>
    event Action? Changed;

    /// <summary>The user starts the download: queues it into the shared manager (the model becomes installed after the checks) and lifts a "deleted by hand" choice.</summary>
    void StartDownload(VoiceCatalogModel model);

    /// <summary>The app starts the download on its own (<see cref="SpeakerModelAutoDownloader"/>): the same job, but a failure stays quiet and a choice of the user is not touched.</summary>
    void StartAutomaticDownload(VoiceCatalogModel model);

    void CancelDownload(VoiceCatalogModel model);

    /// <summary>Makes an installed model the one the voice library uses; persisted in the settings.</summary>
    Task SelectAsync(VoiceCatalogModel model, CancellationToken cancellationToken = default);

    /// <summary>Removes the model folder (cancels its download first) and remembers that the user does not want it: it is not downloaded automatically again.</summary>
    void Delete(VoiceCatalogModel model);
}

/// <summary>
/// <see cref="IVoiceModelService"/> over the app-wide <see cref="ModelDownloadManager"/>. The download goes into
/// <c>diarization/&lt;folder&gt;.partial</c> (resumable), is checked there (every required file, size and SHA-256 of <c>model.onnx</c>) and only then
/// moved to <c>diarization/&lt;folder&gt;</c> in one step, so a folder that the locator finds is always a complete, checked model.
/// </summary>
public sealed class VoiceModelService : IVoiceModelService, IDisposable
{
    /// <summary>Suffix of the staging folder next to the final one.</summary>
    public const string PartialSuffix = ".partial";

    private readonly ModelDownloadManager _downloads;
    private readonly Func<ModelStorageLayout> _layout;
    private readonly IVoiceEmbedderFactory _factory;
    private readonly Func<string?> _selectedId;
    private readonly Func<string?, Task> _saveSelectedId;
    private readonly IReadOnlyList<VoiceCatalogModel> _catalog;
    private readonly ISpeakerModelChoices _choices;
    private readonly HashSet<string> _automatic = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    // Formatted when read, so the banner follows a change of the interface language.
    private Func<string>? _lastError;

    public VoiceModelService(
        ModelDownloadManager downloads,
        IVoiceEmbedderFactory factory,
        Func<ModelStorageLayout>? layout = null,
        Func<string?>? selectedId = null,
        Func<string?, Task>? saveSelectedId = null,
        IReadOnlyList<VoiceCatalogModel>? catalog = null,
        ISpeakerModelChoices? choices = null,
        bool isPhone = false)
    {
        _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _layout = layout ?? (() => ModelStorageLayout.Current);
        _selectedId = selectedId ?? (() => null);
        _saveSelectedId = saveSelectedId ?? (_ => Task.CompletedTask);
        _catalog = (catalog ?? VoiceModelCatalog.All).Where(m => !isPhone || m.PhoneSupported).ToList();
        _choices = choices ?? NoSpeakerModelChoices.Instance;

        _downloads.JobAdded += OnJob;
        _downloads.JobUpdated += OnJob;
        _downloads.JobFinished += OnJob;
        _downloads.JobRemoved += OnJob;
    }

    /// <summary>Wires the service to the settings store: the chosen model lives in <c>History.Speakers.Voices.ModelId</c>.</summary>
    public static VoiceModelService ForSettings(ModelDownloadManager downloads, SettingsStore settings, IVoiceEmbedderFactory factory, bool isPhone) =>
        new(downloads, factory,
            () => ModelStorageLayout.Resolve(settings.Current),
            () => settings.Current.History.Speakers.Voices.ModelId,
            id => settings.MutateAsync(s => s.History.Speakers.Voices.ModelId = id),
            choices: new SettingsSpeakerModelChoices(settings), isPhone: isPhone);

    public event Action? Changed;

    public IReadOnlyList<VoiceCatalogModel> Models => _catalog;

    public VoiceCatalogModel Selected => Find(_selectedId()) ?? _catalog.FirstOrDefault(m => m.IsRecommended) ?? _catalog[0];

    public string? LastError
    {
        get
        {
            Func<string>? error;
            lock (_lock)
                error = _lastError;
            return error?.Invoke();
        }
    }

    public bool IsDownloading => _catalog.Any(m => _downloads.FindActive(VoiceModelCatalog.DownloadKey(m)) is not null);

    public bool IsAnyModelInstalled => _factory.Installed.Count > 0;

    public VoiceCatalogModel? Active => _factory.ActiveProfile is { } profile ? _catalog.FirstOrDefault(m => m.Profile.Id == profile.Id) : null;

    public VoiceModelState StateOf(VoiceCatalogModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (IsInstalled(model))
            return Active is { } active && active.Id == model.Id ? VoiceModelState.Active : VoiceModelState.Installed;
        return _downloads.FindActive(VoiceModelCatalog.DownloadKey(model)) is not null ? VoiceModelState.Downloading : VoiceModelState.NotInstalled;
    }

    public double? DownloadPercent(VoiceCatalogModel model) =>
        _downloads.FindActive(VoiceModelCatalog.DownloadKey(model ?? throw new ArgumentNullException(nameof(model))))?.Percent;

    public string? DownloadProgressText(VoiceCatalogModel model)
    {
        var job = _downloads.FindActive(VoiceModelCatalog.DownloadKey(model ?? throw new ArgumentNullException(nameof(model))));
        if (job is null)
            return null;
        return job.TotalBytes > 0
            ? ModelsPageFormatter.DescribeProgress(job.Percent, job.DownloadedBytes, job.TotalBytes)
            : Loc.T("Models.Progress.Starting");
    }

    public void StartDownload(VoiceCatalogModel model) => Start(model, automatic: false);

    public void StartAutomaticDownload(VoiceCatalogModel model) => Start(model, automatic: true);

    private void Start(VoiceCatalogModel model, bool automatic)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!automatic)
        {
            // The user wants it: the "deleted by hand" choice is over, and a failure is reported again.
            _choices.SetDeclined(model.Id, false);
            lock (_lock)
                _automatic.Remove(model.Id);
        }
        if (IsInstalled(model) || _downloads.FindActive(VoiceModelCatalog.DownloadKey(model)) is not null)
            return;

        lock (_lock)
        {
            if (automatic)
                _automatic.Add(model.Id);
            else
                _lastError = null;
        }
        _downloads.Enqueue(CreateRequest(model, _layout()));
        RaiseChanged();
    }

    public void CancelDownload(VoiceCatalogModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_downloads.FindActive(VoiceModelCatalog.DownloadKey(model)) is { } job)
            _downloads.Cancel(job);
        RaiseChanged();
    }

    public async Task SelectAsync(VoiceCatalogModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!IsInstalled(model))
            throw new InvalidOperationException(Loc.F("Models.Error.NotDownloaded", model.Title));
        await _saveSelectedId(model.Id).ConfigureAwait(false);
        RaiseChanged();
    }

    public void Delete(VoiceCatalogModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        _choices.SetDeclined(model.Id, true);
        CancelDownload(model);
        var layout = _layout();
        try
        {
            foreach (var dir in new[] { layout.DiarizationModelPath(model.Folder), layout.DiarizationModelPath(model.Folder + PartialSuffix) })
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var message = ex.Message;
            lock (_lock)
                _lastError = () => Loc.F("Models.Error.CouldNotDelete", model.Title, message);
        }
        RaiseChanged();
    }

    /// <summary>The download of a model: the repo's root files and <c>licenses/</c> into the staging folder next to the final one.</summary>
    public static ModelDownloadRequest CreateRequest(VoiceCatalogModel model, ModelStorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(layout);
        return new ModelDownloadRequest(
            VoiceModelCatalog.DownloadKey(model),
            Loc.F("Models.Downloads.VoiceModelJob", model.Title),
            model.RepoId,
            layout.DiarizationModelPath(model.Folder + PartialSuffix))
        {
            Kind = ModelDownloadKind.Diarization,
            FileFilter = VoiceCatalogModel.IncludesFile,
            // A truncated, wrong or incomplete download fails the job instead of leaving a folder that looks installed.
            AfterDownload = staging => Install(model, staging, layout.DiarizationModelPath(model.Folder)),
        };
    }

    /// <summary>
    /// Checks the staged folder (required files, size and SHA-256 of <c>model.onnx</c>) and replaces <paramref name="finalFolder"/> with it.
    /// A model file that fails the check is deleted from the staging folder, so the next attempt fetches it again.
    /// </summary>
    internal static void Install(VoiceCatalogModel model, string staging, string finalFolder)
    {
        var modelFile = Path.Combine(staging, SpeakerEmbeddingModelLocator.ModelFile);
        foreach (var name in new[] { SpeakerEmbeddingModelLocator.ModelFile }.Concat(model.RequiredFiles))
        {
            if (!File.Exists(Path.Combine(staging, name)))
                throw new InvalidOperationException(Loc.F("Voices.Model.Error.MissingFile", model.Title, name));
        }

        var size = new FileInfo(modelFile).Length;
        if (size != model.SizeBytes || !string.Equals(Sha256Of(modelFile), model.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(modelFile);
            throw new InvalidOperationException(Loc.F("Voices.Model.Error.Checksum", model.Title));
        }

        if (!SpeakerEmbeddingModelLocator.TryValidate(staging, out _, out var error))
            throw new InvalidOperationException(Loc.F("Voices.Model.Error.NotUsable", model.Title, error));

        // The staging folder is the model folder of this very download; the final one (an older or broken copy) goes first.
        if (Directory.Exists(finalFolder))
            Directory.Delete(finalFolder, recursive: true);
        Directory.Move(staging, finalFolder);
    }

    internal static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public void Dispose()
    {
        _downloads.JobAdded -= OnJob;
        _downloads.JobUpdated -= OnJob;
        _downloads.JobFinished -= OnJob;
        _downloads.JobRemoved -= OnJob;
    }

    private VoiceCatalogModel? Find(string? id)
    {
        var profile = SpeakerModelProfiles.ById(id);
        return profile is null ? null : _catalog.FirstOrDefault(m => m.Profile.Id == profile.Id);
    }

    private bool IsInstalled(VoiceCatalogModel model) => _factory.Installed.Any(p => p.Id == model.Profile.Id);

    private void OnJob(DownloadJob job)
    {
        var model = _catalog.FirstOrDefault(m => string.Equals(VoiceModelCatalog.DownloadKey(m), job.Key, StringComparison.OrdinalIgnoreCase));
        if (model is null)
            return;

        if (job.State == DownloadJobState.Failed)
        {
            var error = job.Error;
            lock (_lock)
            {
                // A download the app started on its own fails quietly (the status line shows "not downloaded"); the next round tries again.
                if (!_automatic.Contains(model.Id))
                    _lastError = () => Loc.F("Models.Error.DownloadFailed", model.Title, error);
            }
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
            // A subscriber failure must not break downloads.
        }
    }
}

/// <summary>Everything a voice-model card shows, computed from the service state (no UI types).</summary>
public sealed record VoiceModelUiCard(
    VoiceCatalogModel Model,
    VoiceModelState State,
    IReadOnlyList<LlmUiChip> Chips,
    string StatusText,
    LlmUiAction Action,
    string ActionText,
    bool ActionVisible,
    bool ShowProgress,
    double Percent,
    string ProgressText,
    bool CanDelete);

public static class VoiceModelUiCardBuilder
{
    public static VoiceModelUiCard Build(VoiceCatalogModel model, VoiceModelState state, double? percent, string? progressText)
    {
        ArgumentNullException.ThrowIfNull(model);
        var chips = new List<LlmUiChip> { new(VoiceModelCatalog.SizeText(model), LlmUiChipKind.Plain) };
        if (model.IsRecommended)
            chips.Add(new(Loc.T("Models.Chip.Recommended"), LlmUiChipKind.Recommended));
        if (state == VoiceModelState.Active)
            chips.Add(new(Loc.T("Models.Chip.InUse"), LlmUiChipKind.InUse));
        else if (state == VoiceModelState.Installed)
            chips.Add(new(Loc.T("Models.Chip.Installed"), LlmUiChipKind.Plain));

        var status = state switch
        {
            VoiceModelState.Downloading => Loc.T("Models.Card.Status.Downloading"),
            VoiceModelState.Active => Loc.T("Models.Voices.Status.Active"),
            VoiceModelState.Installed => Loc.T("Models.Card.Status.Installed"),
            _ => Loc.T("Models.Card.Status.NotDownloaded"),
        };
        var (action, text) = state switch
        {
            VoiceModelState.Downloading => (LlmUiAction.Cancel, Loc.T("Models.Card.Action.Cancel")),
            VoiceModelState.Installed => (LlmUiAction.Use, Loc.T("Models.Card.Action.Use")),
            VoiceModelState.Active => (LlmUiAction.InUse, Loc.T("Models.Card.Action.InUse")),
            _ => (LlmUiAction.Download, Loc.T("Models.Card.Action.Download")),
        };
        return new VoiceModelUiCard(model, state, chips, status, action, text,
            ActionVisible: action != LlmUiAction.InUse,
            ShowProgress: state == VoiceModelState.Downloading,
            Percent: Math.Clamp(percent ?? 0, 0, 100),
            ProgressText: progressText ?? "",
            CanDelete: state is VoiceModelState.Installed or VoiceModelState.Active);
    }
}
