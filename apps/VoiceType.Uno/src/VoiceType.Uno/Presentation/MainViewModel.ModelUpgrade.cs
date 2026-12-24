using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// The "better speech model" banner of the main screen (<see cref="ModelUpgrades"/>): offer, download in the shared queue, then the switch.
/// The model in use is never removed, and it comes back when the new one cannot be loaded.
/// </summary>
public sealed partial class MainViewModel
{
    private ModelUpgradeOffer? _modelUpgrade;

    /// <summary>A model that is ready and waits for the end of the recording.</summary>
    private ModelUpgradeOffer? _modelUpgradeAfterStop;

    /// <summary>The offer behind the banner (null = nothing to offer).</summary>
    public ModelUpgradeOffer? ModelUpgrade => _modelUpgrade;

    /// <summary>One thing at a time: not during a recording or the first download, and after the banners that matter more.</summary>
    public bool IsModelUpgradeBannerVisible =>
        _modelUpgrade is not null && !IsRecording && !IsAsrModelMissing && !IsModelDownloading && !IsUpdateBannerVisible;

    public string ModelUpgradeBannerText => _modelUpgrade is { } offer ? ModelUpgradeText.Banner(offer) : "";

    /// <summary>The user took the offer: download, then switch. A model that is on disk already is only switched to.</summary>
    public void AcceptModelUpgrade(ModelUpgradeOffer offer)
    {
        if (offer.IsInstalled)
        {
            SwitchToUpgrade(offer);
            return;
        }

        var job = _downloads.Enqueue(ModelDownloadRequest.ForCatalogModel(offer.To, ModelStorageLayout.Resolve(Settings).AsrDir));
        _ = job.Completion.ContinueWith(
            done =>
            {
                // A failed or cancelled download is shown by the Downloads page; the offer comes back with JobFinished.
                if (done.Exception is null && !done.IsCanceled)
                    _scheduler.Post(() => SwitchToUpgrade(offer));
            },
            TaskScheduler.Default);
        RefreshModelUpgrade();
    }

    /// <summary>The user told us their languages and there is nothing better for them.</summary>
    public void ReportBestModelInUse() => SetStatus(() => Loc.T("Models.Upgrade.AlreadyBest"));

    /// <summary>"Later": no offer for <see cref="ModelUpgrades.SnoozeTime"/>.</summary>
    public void SnoozeModelUpgrade()
    {
        _settingsStore.Post(s => s.ModelUpgradeSnoozedUntil = DateTimeOffset.UtcNow + ModelUpgrades.SnoozeTime);
        RefreshModelUpgrade();
    }

    /// <summary>"Don't offer again": this model stays away, a later one is offered.</summary>
    public void DeclineModelUpgrade(ModelUpgradeOffer offer)
    {
        _settingsStore.Post(s => ModelUpgrades.Decline(s, offer));
        RefreshModelUpgrade();
    }

    /// <summary>Looks at the model in use and the catalog again. UI thread; reads the model folders only when there is something to offer.</summary>
    private void RefreshModelUpgrade()
    {
        ModelUpgradeOffer? offer = null;
        try
        {
            var layout = ModelStorageLayout.Resolve(Settings);
            offer = ModelUpgrades.Find(ActiveModelFolder(), Settings, new ModelUpgradeContext(
                DictationLanguages,
                Device,
                folder => ModelPathResolver.CheckIntegrity(ModelPathResolver.LocateModelFolder(layout.Root, folder)) == ModelPathResolver.ModelIntegrity.Complete),
                DateTimeOffset.UtcNow);
            if (offer is not null && (_downloads.FindActive(offer.To.SubfolderName) is not null || _modelUpgradeAfterStop is not null))
                offer = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.WriteLine($"[VoiceType.Uno] Model offer not checked: {ex.Message}");
        }

        _modelUpgrade = offer;
        OnPropertyChanged(nameof(ModelUpgrade));
        OnPropertyChanged(nameof(ModelUpgradeBannerText));
        OnPropertyChanged(nameof(IsModelUpgradeBannerVisible));
    }

    /// <summary>Stop: a model that became ready during the recording is switched to now.</summary>
    private void OnModelUpgradeRecordingChanged(bool isRecording)
    {
        OnPropertyChanged(nameof(IsModelUpgradeBannerVisible));
        if (!isRecording && _modelUpgradeAfterStop is { } offer)
            SwitchToUpgrade(offer);
    }

    private string? ActiveModelFolder() =>
        ModelPathResolver.FindExistingModelPath(Settings) is { } path ? Path.GetFileName(path.TrimEnd('/', '\\')) : null;

    private void SwitchToUpgrade(ModelUpgradeOffer offer)
    {
        var decision = ModelUpgrades.WhenReady(offer, ActiveModelFolder(), IsRecording);
        _modelUpgradeAfterStop = decision == ModelUpgradeSwitch.AfterRecording ? offer : null;
        if (decision == ModelUpgradeSwitch.Now)
            _ = RunInBackgroundAsync(ApplyUpgradeAsync(offer), "Main.Status.SettingsError");
        RefreshModelUpgrade();
    }

    private async Task ApplyUpgradeAsync(ModelUpgradeOffer offer)
    {
        await SelectModelFolderAsync(offer.To.SubfolderName).ConfigureAwait(false);
        if (!string.Equals(Settings.SelectedModel, offer.To.SubfolderName, StringComparison.OrdinalIgnoreCase))
            return; // another choice came first

        if (_recognition.ModelState == ModelLifecycleState.Loaded)
        {
            _scheduler.Post(() => SetStatus(() => Loc.F("Models.Speech.NowUsing", ModelCatalogText.Title(offer.To))));
            return;
        }

        Console.WriteLine($"[VoiceType.Uno] '{offer.To.SubfolderName}' could not be loaded; back to '{offer.FromFolder}'");
        await SelectModelFolderAsync(offer.FromFolder).ConfigureAwait(false);
        _scheduler.Post(() =>
        {
            DeclineModelUpgrade(offer); // do not offer a model that does not start here
            SetStatus(() => Loc.F("Models.Upgrade.LoadFailed", ModelCatalogText.Title(offer.To)));
        });
    }

    private Task SelectModelFolderAsync(string folder)
    {
        var settings = CreateSettingsSnapshot();
        var root = ModelStorageLayout.Resolve(settings).Root;
        settings.ModelsRootPath = root;
        settings.SelectedModel = folder;
        settings.ModelPath = ModelPathResolver.LocateModelFolder(root, folder);
        return ApplySettingsAsync(settings);
    }
}
