using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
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
