using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Automation;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Presentation.SettingsUi;
using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;
using VirtualKey = Windows.System.VirtualKey;

namespace VoiceType.Uno.Presentation.History;

/// <summary>
/// Settings › History and storage. Opened with <c>Frame.Navigate(typeof(HistorySettingsPage))</c>.
/// Each control writes its key at once through <see cref="VoiceType.Uno.Services.SettingsStore"/>.
/// </summary>
public sealed partial class HistorySettingsPage : Page
{
    private IReadOnlyList<HistoryUiOption<int>> _retention = HistoryUiStorage.RetentionChoices;
    private IReadOnlyList<HistoryUiOption<int>> _caps = HistoryUiStorage.StorageCapChoices;
    private readonly IReadOnlyList<HistoryUiOption<AudioQuality>> _qualities = HistoryUiStorage.QualityChoices;
    private bool _loading;
#if !VOICE_TYPE_WINDOWS
    private Windows.UI.Core.SystemNavigationManager? _systemNavigation;
#endif

    public HistorySettingsPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        LoadValues();
        SubscribeVoiceModels();
#if !VOICE_TYPE_WINDOWS
        try
        {
            _systemNavigation = Windows.UI.Core.SystemNavigationManager.GetForCurrentView();
            _systemNavigation.BackRequested += OnSystemBackRequested;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] System back is not available: {ex.Message}");
        }
#endif
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        UnsubscribeVoiceModels();
#if !VOICE_TYPE_WINDOWS
        if (_systemNavigation is not null)
            _systemNavigation.BackRequested -= OnSystemBackRequested;
        _systemNavigation = null;
#endif
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        BackButton.Focus(FocusState.Programmatic);
        await RefreshUsageAsync();
    }

    private void LoadValues()
    {
        _loading = true;
        try
        {
            var h = HistoryServices.HistorySettings;
            EnabledSwitch.IsOn = h.Enabled;
            InjectSwitch.IsOn = h.SaveInjectDictations;
            ConfirmSwitch.IsOn = h.ConfirmDelete;
            JobsSwitch.IsOn = h.AllowJobsDuringRecording;
            TitlesSwitch.IsOn = h.AutoTitles;
            ImportCard.Visibility = VoiceType.Uno.Presentation.Import.AudioImportUi.IsAvailable ? Visibility.Visible : Visibility.Collapsed;
            Fill(ImportModeCombo, ImportModes.Select(m => ImportModeLabel(m)), Math.Max(0, Array.IndexOf(ImportModes, h.ImportMode)));
            ImportModeDetail.Text = ImportModeText(h.ImportMode);
            if (!VoiceType.Uno.Services.Jobs.GemmaAvailability.IsInstalled)
                TitlesDetail.Text = Loc.T("History.Settings.TitlesNeedsGemma");
            InjectSwitch.IsEnabled = h.Enabled;
            if (OperatingSystem.IsAndroid())
                JobsDetail.Text = Loc.T("History.Settings.JobsDetailAndroid");

            var retentionIndex = HistoryUiStorage.IndexOf(ref _retention, h.AudioRetentionDays, HistoryUiStorage.RetentionLabel);
            Fill(RetentionCombo, _retention.Select(c => c.Label), retentionIndex);
            var capIndex = HistoryUiStorage.IndexOf(ref _caps, h.MaxAudioStorageMb, HistoryUiStorage.StorageCapLabel);
            Fill(CapCombo, _caps.Select(c => c.Label), capIndex);
            var qualityIndex = Math.Max(0, _qualities.ToList().FindIndex(q => q.Value == h.AudioQuality));
            Fill(QualityCombo, _qualities.Select(c => c.Label), qualityIndex);
            QualityDetail.Text = _qualities[qualityIndex].Detail ?? "";

            // Speakers group (settings keys: History.Speakers.AutoAfterStop / ThreadsHint).
            SpeakersGroup.Visibility = SpeakerServices.Current is null ? Visibility.Collapsed : Visibility.Visible;
            Fill(AutoSpeakersCombo, AutoChoices.Select(SpeakersModelsUi.AfterStopLabel), Math.Max(0, AutoChoices.ToList().IndexOf(h.Speakers.Effective(OperatingSystem.IsAndroid(), SpeakerServices.Current?.IsModelAvailable ?? false))));
            AutoSpeakersDetail.Text = SpeakersModelsUi.AfterStopHint;
            Fill(ThreadsCombo, SpeakersModelsUi.ThreadChoices.Select(SpeakersModelsUi.ThreadsLabel),
                Math.Max(0, SpeakersModelsUi.ThreadChoices.ToList().IndexOf(h.Speakers.Threads)));
            ThreadsDetail.Text = SpeakersModelsUi.ThreadsHintText;

            // Live speaker labels (design §10.7): not on phones until a device test exists; needs the model.
            var phone = OperatingSystem.IsAndroid();
            var modelInstalled = SpeakerServices.Current?.IsModelAvailable ?? false;
            LiveLabelsSwitch.IsOn = h.Speakers.LiveLabels && SpeakerSettings.LiveLabelsAvailable(phone);
            LiveLabelsSwitch.IsEnabled = SpeakerSettings.LiveLabelsAvailable(phone);
            LiveLabelsDetail.Text = !SpeakerSettings.LiveLabelsAvailable(phone)
                ? Loc.T("History.Settings.LiveLabelsPhone")
                : modelInstalled ? Loc.T("History.Settings.LiveLabelsDetail") : Loc.T("History.Settings.LiveLabelsNeedsModel");
            RediarizeSwitch.IsOn = h.Speakers.RediarizeAfterLive;
            LoadVoices(h);
            _ = LoadSpeakerComputeAsync();
        }
        finally
        {
            _loading = false;
        }
    }

    // ── Compute of speaker detection and voices (cpu / auto / webgpu) ─────────────

    private static readonly IReadOnlyList<SettingsOption> SpeakerComputeChoices = SettingsText.SpeakerComputeOptions;

    private async Task LoadSpeakerComputeAsync()
    {
        // Offered only where the graphics card can work: a desktop with a discrete adapter (never Android / iOS).
        var available = SettingsText.SpeakerComputeAvailable(OperatingSystem.IsAndroid() || OperatingSystem.IsIOS(), await SpeakerComputeSupport.AvailableAsync());
        SpeakerComputeRow.Visibility = SpeakerComputeDivider.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available)
            return;
        var applier = SettingsApplier.Instance;
        var current = applier.PendingSpeakerCompute ?? SettingsText.NormalizeSpeakerCompute(HistoryServices.HistorySettings.Speakers.Compute);
        var wasLoading = _loading;
        _loading = true;
        try
        {
            Fill(SpeakerComputeCombo, SpeakerComputeChoices.Select(o => o.Title), Math.Max(0, SpeakerComputeChoices.ToList().FindIndex(o => o.Value == current)));
        }
        finally
        {
            _loading = wasLoading;
        }
        SpeakerComputeWaiting.Text = SettingsText.WaitingForStopCaption;
        SpeakerComputeWaiting.Visibility = applier.HasPending ? Visibility.Visible : Visibility.Collapsed;
        ShowSpeakerComputeStatus();
        SpeakerComputeReport.Changed -= OnSpeakerComputeReport;
        SpeakerComputeReport.Changed += OnSpeakerComputeReport;
        Unloaded -= OnSpeakerComputeUnloaded;
        Unloaded += OnSpeakerComputeUnloaded;
    }

    private void OnSpeakerComputeReport() => DispatcherQueue?.TryEnqueue(ShowSpeakerComputeStatus);

    private void OnSpeakerComputeUnloaded(object sender, RoutedEventArgs e) => SpeakerComputeReport.Changed -= OnSpeakerComputeReport;

    private void ShowSpeakerComputeStatus()
    {
        SpeakerComputeStatus.Text = SpeakerComputeReport.Line();
        SpeakerComputeStatus.Visibility = SpeakerComputeStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SpeakerCompute_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SpeakerComputeCombo.SelectedIndex < 0)
            return;
        var value = SpeakerComputeChoices[SpeakerComputeCombo.SelectedIndex].Value;
        // Same path as the speech compute: applied at once, or held until Stop while a recording runs.
        await SettingsApplier.Instance.ChangeAsync(s => s.History.Speakers.Compute = value);
        SpeakerComputeWaiting.Visibility = SettingsApplier.Instance.HasPending ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Voices (opt-in voice library) ───────────────────────────────────────

    /// <summary>One entry of the voice-model choice: a catalog model (installed or not) or an installed model the catalog does not know (TitaNet folders).</summary>
    private sealed class VoiceChoice(string id, string title, VoiceCatalogModel? catalog, bool installed)
    {
        public string Id { get; } = id;
        public string Title { get; } = title;
        public VoiceCatalogModel? Catalog { get; } = catalog;
        public bool Installed { get; } = installed;
    }

    private List<VoiceChoice> _voiceChoices = [];
    private IVoiceModelService? _voiceModelService;
    private string _voiceInstalledKey = "";

    private static List<VoiceChoice> BuildVoiceChoices(IReadOnlyList<SpeechLib.Diarization.SpeakerModelProfile> installed, IVoiceModelService? models)
    {
        var choices = new List<VoiceChoice>();
        foreach (var model in models?.Models ?? [])
            choices.Add(new VoiceChoice(model.Id, model.Title, model, installed.Any(p => p.Id == model.Id)));
        foreach (var profile in installed.Where(p => choices.All(c => c.Id != p.Id)))
            choices.Add(new VoiceChoice(profile.Id, profile.Title, null, true));
        return choices;
    }

    private void LoadVoices(HistorySettings h)
    {
        var service = VoiceServices.Current;
        VoicesGroup.Visibility = service is null || SpeakerServices.Current is null ? Visibility.Collapsed : Visibility.Visible;
        if (service is null)
            return;
        var voices = h.Speakers.Voices;
        VoicesSwitch.IsOn = voices.Enabled;
        VoicesUnknownSwitch.IsOn = voices.RememberUnknown;
        VoicesUnknownSwitch.IsEnabled = voices.Enabled;
        VoicesLiveSwitch.IsOn = voices.LiveNames;
        VoicesLiveSwitch.IsEnabled = voices.Enabled && SpeakerSettings.LiveLabelsAvailable(OperatingSystem.IsAndroid());

        var factory = App.Services.GetService<IVoiceEmbedderFactory>();
        var installed = factory?.Installed ?? [];
        _voiceInstalledKey = string.Join(',', installed.Select(p => p.Id));
        _voiceModelService = App.Services.GetService<IVoiceModelService>();
        // The models arrive on their own in the background; the choice lists the catalog models too, with a note while one is not on this device.
        _voiceChoices = BuildVoiceChoices(installed, _voiceModelService);
        var wanted = SpeechLib.Diarization.SpeakerModelProfiles.ById(voices.ModelId)?.Id ?? SpeechLib.Diarization.SpeakerModelProfiles.Default.Id;
        var selected = Math.Max(0, _voiceChoices.FindIndex(c => c.Id == wanted));
        VoicesModelRow.Visibility = VoicesModelDivider.Visibility = _voiceChoices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Fill(VoicesModelCombo, _voiceChoices.Select(c => c.Installed || c.Catalog is null ? c.Title : VoiceModelCatalog.NotDownloadedLabel(c.Title)), selected);
        VoicesModelCombo.IsEnabled = voices.Enabled && _voiceChoices.Count > 1;
        var profile = _voiceChoices.Count > 0 ? SpeechLib.Diarization.SpeakerModelProfiles.ById(_voiceChoices[selected].Id) : null;
        VoicesModelDetail.Text = VoiceUi.ModelDetail(profile);
        VoicesModelDetail.Visibility = VoicesModelDetail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateVoiceDownloadRow();

        VoicesManageButton.IsEnabled = voices.Enabled && installed.Count > 0;
        _ = LoadVoiceStatusAsync(service);
    }

    private int _voiceStatusLoads;
    private VoiceStatus? _voiceStatus;
    private bool _voicesWaiting;

    /// <summary>How many people the library knows, and the note under it. The library may be large or busy with a write: counted off the UI thread.</summary>
    private async Task LoadVoiceStatusAsync(VoiceService service)
    {
        var load = ++_voiceStatusLoads;
        try
        {
            var (status, waiting) = await Task.Run(() => (service.Status, service.NeedsRecompute));
            if (load != _voiceStatusLoads)
                return;
            (_voiceStatus, _voicesWaiting) = (status, waiting);
            VoicesStatus.Text = VoiceUi.StatusLine(status);
            ShowVoiceNote(service);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] The voices could not be counted: {ex.Message}");
        }
    }

    private void ShowVoiceNote(VoiceService service)
    {
        if (_voiceStatus is not { } status)
            return;
        VoicesNote.Text = VoiceUi.StatusNote(status, service.Recompute, _voicesWaiting);
        VoicesNote.Visibility = VoicesNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The voices are computed for a new model in the background: the note counts, and at the end the status line is read again.</summary>
    private void OnVoiceRecomputeChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (VoiceServices.Current is not { } service)
            return;
        if (service.Recompute is null)
            _ = LoadVoiceStatusAsync(service);
        else
            ShowVoiceNote(service);
    });

    private VoiceChoice? SelectedVoiceChoice =>
        VoicesModelCombo.SelectedIndex >= 0 && VoicesModelCombo.SelectedIndex < _voiceChoices.Count ? _voiceChoices[VoicesModelCombo.SelectedIndex] : null;

    /// <summary>The download row under the model choice: status and progress while the model arrives, Download / Cancel / Delete otherwise.</summary>
    private void UpdateVoiceDownloadRow()
    {
        var model = SelectedVoiceChoice?.Catalog;
        var visible = model is not null && _voiceModelService is not null;
        VoicesDownloadRow.Visibility = VoicesDownloadDivider.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible || model is null || _voiceModelService is not { } models)
            return;

        var size = VoiceModelCatalog.SizeText(model);
        var state = models.StateOf(model);
        VoicesDownloadBar.Visibility = state == VoiceModelState.Downloading ? Visibility.Visible : Visibility.Collapsed;
        VoicesDownloadBar.Value = models.DownloadPercent(model) ?? 0;
        VoicesDeleteButton.Visibility = state is VoiceModelState.Installed or VoiceModelState.Active ? Visibility.Visible : Visibility.Collapsed;
        VoicesDownloadButton.Visibility = state is VoiceModelState.Installed or VoiceModelState.Active ? Visibility.Collapsed : Visibility.Visible;
        var action = Loc.T(state == VoiceModelState.Downloading ? "Voices.Model.Download.Cancel" : "Voices.Model.Download.Download");
        VoicesDownloadButton.Content = action;
        AutomationProperties.SetName(VoicesDownloadButton, action + " " + model.Title);
        VoicesDownloadStatus.Text = state switch
        {
            VoiceModelState.Downloading => models.DownloadProgressText(model) ?? "",
            VoiceModelState.NotInstalled => models.LastError is { Length: > 0 } error
                ? Loc.F("Voices.Model.Download.NotInstalled", size) + " · " + error
                : Loc.F("Voices.Model.Download.NotInstalled", size),
            _ => Loc.F("Voices.Model.Download.Installed", size),
        };
    }

    private void SubscribeVoiceModels()
    {
        if (App.Services.GetService<IVoiceModelService>() is { } models)
            models.Changed += OnVoiceModelsChanged;
        if (VoiceServices.Current is { } service)
            service.RecomputeChanged += OnVoiceRecomputeChanged;
    }

    private void UnsubscribeVoiceModels()
    {
        if (App.Services.GetService<IVoiceModelService>() is { } models)
            models.Changed -= OnVoiceModelsChanged;
        if (VoiceServices.Current is { } service)
            service.RecomputeChanged -= OnVoiceRecomputeChanged;
    }

    private void OnVoiceModelsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        var installed = string.Join(',', (App.Services.GetService<IVoiceEmbedderFactory>()?.Installed ?? []).Select(p => p.Id));
        if (installed != _voiceInstalledKey)
            LoadVoicesLater(); // a model arrived or went: the choice, the status line and the buttons change
        else
            UpdateVoiceDownloadRow();
    });

    private void Voices_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var on = VoicesSwitch.IsOn;
        HistoryServices.UpdateHistorySettings(h => h.Speakers.Voices.Enabled = on);
        LoadVoicesLater();
    }

    private void VoicesUnknown_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var on = VoicesUnknownSwitch.IsOn;
        HistoryServices.UpdateHistorySettings(h => h.Speakers.Voices.RememberUnknown = on);
    }

    private void VoicesLive_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var on = VoicesLiveSwitch.IsOn;
        HistoryServices.UpdateHistorySettings(h => h.Speakers.Voices.LiveNames = on);
    }

    private void VoicesModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SelectedVoiceChoice is not { } choice)
            return;
        HistoryServices.UpdateHistorySettings(h => h.Speakers.Voices.ModelId = choice.Id);
        LoadVoicesLater(); // switching the model makes the stored vectors of the other model unusable: the status line says so
    }

    private void VoicesDownload_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedVoiceChoice?.Catalog is not { } model || _voiceModelService is not { } models)
            return;
        if (models.StateOf(model) == VoiceModelState.Downloading)
            models.CancelDownload(model);
        else
            models.StartDownload(model);
        UpdateVoiceDownloadRow();
    }

    private async void VoicesDelete_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedVoiceChoice?.Catalog is not { } model || _voiceModelService is not { } models)
            return;
        var confirmed = await HistoryDialogs.AskAsync(XamlRoot, Loc.F("Voices.Model.Delete.Title", model.Title),
            Loc.F("Voices.Model.Delete.Body", VoiceModelCatalog.SizeText(model)), Loc.T("Voices.Model.Download.Delete"));
        if (!confirmed)
            return;
        models.Delete(model);
        LoadVoicesLater();
    }
    private async void VoicesManage_Click(object sender, RoutedEventArgs e)
    {
        await VoiceDialogs.ShowVoicesAsync(XamlRoot);
        LoadVoicesLater();
    }

    private void LoadVoicesLater()
    {
        _loading = true;
        try
        {
            LoadVoices(HistoryServices.HistorySettings);
        }
        finally
        {
            _loading = false;
        }
    }

    private static void Fill(ComboBox combo, IEnumerable<string> labels, int selected)
    {
        combo.Items.Clear();
        foreach (var label in labels)
            combo.Items.Add(label);
        combo.SelectedIndex = selected;
    }

    private async Task RefreshUsageAsync()
    {
        var store = HistoryServices.Recordings;
        var chatsDir = HistoryServices.Chats.ChatsDir;
        var (usage, free) = await Task.Run(() =>
        {
            var measured = HistoryUiStorage.Measure(store.SessionsDir, chatsDir);
            long? freeBytes = null;
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(store.SessionsDir));
                if (!string.IsNullOrEmpty(root))
                    freeBytes = new DriveInfo(root).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // Free space is optional information.
            }
            return (measured, freeBytes);
        });
        var settings = HistoryServices.HistorySettings;
        UsageBar.Value = HistoryUiStorage.UsageFraction(usage, settings, free);
        UsageText.Text = HistoryUiStorage.UsageText(usage, settings, free);
        DeleteAllDetail.Text = Loc.Plural("History.Settings.DeleteAllDetail", usage.Recordings, HistoryUiFormat.Bytes(usage.TotalBytes));
        _usage = usage;
    }

    private HistoryStorageUsage _usage;

    private void Setting_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        bool enabled = EnabledSwitch.IsOn, inject = InjectSwitch.IsOn, confirm = ConfirmSwitch.IsOn, jobs = JobsSwitch.IsOn, titles = TitlesSwitch.IsOn;
        InjectSwitch.IsEnabled = enabled;
        HistoryServices.UpdateHistorySettings(h =>
        {
            h.AutoTitles = titles;
            h.Enabled = enabled;
            h.SaveInjectDictations = inject;
            h.ConfirmDelete = confirm;
            h.AllowJobsDuringRecording = jobs;
        });
    }

    private async void Retention_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || RetentionCombo.SelectedIndex < 0)
            return;
        var days = _retention[RetentionCombo.SelectedIndex].Value;
        HistoryServices.UpdateHistorySettings(h => h.AudioRetentionDays = days);
        await RefreshUsageAsync();
    }

    private async void Cap_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CapCombo.SelectedIndex < 0)
            return;
        var mb = _caps[CapCombo.SelectedIndex].Value;
        HistoryServices.UpdateHistorySettings(h => h.MaxAudioStorageMb = mb);
        await RefreshUsageAsync();
    }

    private void Quality_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QualityCombo.SelectedIndex < 0)
            return;
        var choice = _qualities[QualityCombo.SelectedIndex];
        QualityDetail.Text = choice.Detail ?? "";
        if (!_loading)
            HistoryServices.UpdateHistorySettings(h => h.AudioQuality = choice.Value);
    }

    private static readonly AudioImportMode[] ImportModes = [AudioImportMode.Sequential, AudioImportMode.Batch];

    private static string ImportModeLabel(AudioImportMode mode) =>
        Loc.T(mode == AudioImportMode.Batch ? "History.Settings.Import.Batch" : "History.Settings.Import.Sequential");

    private static string ImportModeText(AudioImportMode mode) =>
        Loc.T(mode == AudioImportMode.Batch ? "History.Settings.Import.BatchDetail" : "History.Settings.Import.SequentialDetail");

    private void ImportMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ImportModeCombo.SelectedIndex < 0)
            return;
        var mode = ImportModes[ImportModeCombo.SelectedIndex];
        ImportModeDetail.Text = ImportModeText(mode);
        if (!_loading)
            HistoryServices.UpdateHistorySettings(h => h.ImportMode = mode);
    }

    private static readonly SpeakerAutoMode[] AutoChoices = [SpeakerAutoMode.Off, SpeakerAutoMode.Best];

    private void AutoSpeakers_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AutoSpeakersCombo.SelectedIndex < 0)
            return;
        var value = AutoChoices[AutoSpeakersCombo.SelectedIndex];
        HistoryServices.UpdateHistorySettings(h => h.Speakers.AutoAfterStop = value);
    }

    private void LiveLabels_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var on = LiveLabelsSwitch.IsOn;
        HistoryServices.UpdateHistorySettings(h => h.Speakers.LiveLabels = on);
    }

    private void Rediarize_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var on = RediarizeSwitch.IsOn;
        HistoryServices.UpdateHistorySettings(h => h.Speakers.RediarizeAfterLive = on);
    }

    private void Threads_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThreadsCombo.SelectedIndex < 0)
            return;
        var threads = SpeakersModelsUi.ThreadChoices[ThreadsCombo.SelectedIndex];
        HistoryServices.UpdateHistorySettings(h => h.Speakers.Threads = threads);
    }

    private async void DeleteAll_Click(object sender, RoutedEventArgs e)
    {
        var store = HistoryServices.Recordings;
        var ids = await Task.Run(() => store.LoadAll().Recordings.Select(r => r.Id).ToList());
        if (ids.Count == 0)
        {
            await HistoryDialogs.ShowMessageAsync(XamlRoot, Loc.T("History.Settings.EmptyTitle"), Loc.T("History.Settings.EmptyText"));
            return;
        }
        // Always asks, without "Don't ask again" (design §4.6).
        var text = HistoryUiDeleteText.AllHistory(ids.Count, _usage.TotalBytes);
        if (!await HistoryDialogs.ConfirmDeleteAsync(XamlRoot, text, allowDontAsk: false))
            return;
        await Task.Run(() => HistoryServices.DeleteRecordingsNow(ids));
        await RefreshUsageAsync();
    }

    private void GoBack()
    {
        if (Frame?.CanGoBack == true)
            Frame.GoBack();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape || e.Key == VirtualKey.GoBack)
        {
            e.Handled = true;
            GoBack();
        }
    }

#if !VOICE_TYPE_WINDOWS
    private void OnSystemBackRequested(object? sender, Windows.UI.Core.BackRequestedEventArgs e)
    {
        if (e.Handled || Frame?.CanGoBack != true)
            return;
        e.Handled = true;
        Frame.GoBack();
    }
#endif
}
