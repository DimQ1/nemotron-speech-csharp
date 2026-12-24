using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SpeechLib.ModelDownload;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;
using Windows.System;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// Full-screen "Models" page with four tabs: speech models of the catalog,
/// the Gemma language models, the speaker-detection model and the shared download queue. Opened with
/// <c>Frame.Navigate(typeof(ModelsPage), ModelsTab.X)</c>; the back button, Escape
/// and the system back gesture return to the main page. Downloads keep running
/// after the page closes — they live in the app-wide <see cref="ModelDownloadManager"/>.
/// </summary>
public sealed partial class ModelsPage : Page
{
#if !VOICE_TYPE_WINDOWS
    private Windows.UI.Core.SystemNavigationManager? _systemNavigation;
#endif

    public ModelsPage()
    {
        var main = App.Services.GetRequiredService<MainViewModel>();
        var downloads = App.Services.GetRequiredService<ModelDownloadManager>();
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        Models = new ModelManagerViewModel(downloads, dispatcher, main.CreateSettingsSnapshot, main.ApplySettingsAsync, main.SuggestedAsrModel);
        TranslationModel = new TranslationModelCardViewModel(downloads, dispatcher, main.EnqueueTranslationModelDownload);
        if (App.Services.GetService<ILlmModelService>() is { } llm)
        {
            LlmModels = new LlmModelsViewModel(llm, dispatcher, OperatingSystem.IsAndroid());
            LlmModels.PropertyChanged += OnLlmPropertyChanged;
        }
        if (App.Services.GetService<IDiarizationModelService>() is { } diarization)
            SpeakerModels = new SpeakerModelsViewModel(diarization, dispatcher);
        if (App.Services.GetService<VoiceType.Uno.Voices.IVoiceModelService>() is { } voices)
            VoiceModels = new VoiceModelsViewModel(voices, dispatcher);
        Downloads = new DownloadsViewModel(downloads, dispatcher);
        TranslationModel.PropertyChanged += OnTranslationPropertyChanged;

        InitializeComponent();
        SpeakerCards.ItemsSource = SpeakerModels?.Cards;
        VoiceCards.ItemsSource = VoiceModels?.Cards;
        VoicesSection.Visibility = VoiceModels is null ? Visibility.Collapsed : Visibility.Visible;
        if (VoiceModels is not null)
            VoiceModels.PropertyChanged += OnVoiceModelsPropertyChanged;
        if (SpeakerModels is not null)
            SpeakerModels.PropertyChanged += OnSpeakerModelsPropertyChanged;

        // A finished download changes the sizes of the Model storage block.
        _downloadManager = downloads;
        downloads.JobFinished += OnJobFinished;
        StorageBlock.StorageChanged += OnStorageChanged;

        // Without the model service the page keeps the single Gemma 4 E2B card.
        LlmPanel.Visibility = LlmModels is null ? Visibility.Collapsed : Visibility.Visible;
        LegacyTranslationPanel.Visibility = LlmModels is null ? Visibility.Visible : Visibility.Collapsed;
        SyncCompute();
    }

    private readonly ModelDownloadManager _downloadManager;

    /// <summary>Gemma tab: one card per language model of this device, or null when the service is not registered.</summary>
    public LlmModelsViewModel? LlmModels { get; }

    /// <summary>Speakers tab: the speaker-detection model cards, or null when the service is not registered.</summary>
    public SpeakerModelsViewModel? SpeakerModels { get; }

    /// <summary>Speakers tab: the voice-model cards, or null when the service is not registered.</summary>
    public VoiceModelsViewModel? VoiceModels { get; }

    private void OnJobFinished(DownloadJob job) =>
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await StorageBlock.RefreshAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[VoiceType.Uno] Model storage refresh failed: {ex.Message}");
            }
        });

    private void OnStorageChanged()
    {
        Models.Refresh();
        TranslationModel.Refresh();
        LlmModels?.Refresh();
        SpeakerModels?.Refresh();
        VoiceModels?.Refresh();
    }

    public string LlmSharedNote => LlmUiText.SharedModelNote;

    /// <summary>Speech tab: catalog cards.</summary>
    public ModelManagerViewModel Models { get; }

    /// <summary>Translation tab: the LiteRT-LM model.</summary>
    public TranslationModelCardViewModel TranslationModel { get; }

    /// <summary>Downloads tab: the shared queue.</summary>
    public DownloadsViewModel Downloads { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        SelectTab(e.Parameter is ModelsTab tab ? tab : ModelsTab.Speech);
        SubscribeSystemBack();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        UnsubscribeSystemBack();

        // The page is not cached: drop every subscription to the app-wide download manager.
        TranslationModel.PropertyChanged -= OnTranslationPropertyChanged;
        _downloadManager.JobFinished -= OnJobFinished;
        StorageBlock.StorageChanged -= OnStorageChanged;
        if (SpeakerModels is not null)
            SpeakerModels.PropertyChanged -= OnSpeakerModelsPropertyChanged;
        SpeakerModels?.Detach();
        if (VoiceModels is not null)
            VoiceModels.PropertyChanged -= OnVoiceModelsPropertyChanged;
        VoiceModels?.Detach();
        Models.Detach();
        TranslationModel.Detach();
        Downloads.Detach();
        if (LlmModels is not null)
        {
            LlmModels.PropertyChanged -= OnLlmPropertyChanged;
            LlmModels.Detach();
        }
    }

    // ── Navigation ────────────────────────────────────────────────────────

    private void GoBack()
    {
        if (Frame?.CanGoBack == true)
            Frame.GoBack();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    // Escape is a keyboard accelerator of the back button; this covers the
    // hardware GoBack key when focus is inside the page.
    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape || e.Key == VirtualKey.GoBack)
        {
            e.Handled = true;
            GoBack();
        }
    }

    /// <summary>
    /// Android back button / gesture (and the Skia desktop equivalent). The WinUI 3
    /// head has no CoreWindow, so SystemNavigationManager is not available there.
    /// </summary>
    private void SubscribeSystemBack()
    {
#if !VOICE_TYPE_WINDOWS
        try
        {
            _systemNavigation = Windows.UI.Core.SystemNavigationManager.GetForCurrentView();
            _systemNavigation.BackRequested += OnSystemBackRequested;
        }
        catch (Exception ex)
        {
            _systemNavigation = null;
            Console.WriteLine($"[VoiceType.Uno] System back is not available: {ex.Message}");
        }
#endif
    }

    private void UnsubscribeSystemBack()
    {
#if !VOICE_TYPE_WINDOWS
        if (_systemNavigation is not null)
            _systemNavigation.BackRequested -= OnSystemBackRequested;
        _systemNavigation = null;
#endif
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

    // Focus inside the page so Escape (the back button's accelerator) works at once.
    private void Page_Loaded(object sender, RoutedEventArgs e)
        => BackButton.Focus(FocusState.Programmatic);

    // ── Layout ────────────────────────────────────────────────────────────

    /// <summary>Page width from which speech cards sit in two columns (design doc §5.8).</summary>
    private const double TwoColumnWidth = 840;

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyCardColumns();

    private void SpeechCards_Loaded(object sender, RoutedEventArgs e) => ApplyCardColumns();

    // The Gemma cards stay in one column: their descriptions read better full width.
    private void ApplyCardColumns()
    {
        if (SpeechCards?.ItemsPanelRoot is Controls.CardColumnsPanel panel)
            panel.MaxColumns = ActualWidth >= TwoColumnWidth ? 2 : 1;
    }

    // ── Tabs ──────────────────────────────────────────────────────────────

    private void SelectTab(ModelsTab tab)
    {
        var button = tab switch
        {
            ModelsTab.Translation => TranslationTab,
            ModelsTab.Downloads => DownloadsTab,
            ModelsTab.Speakers => SpeakersTab,
            _ => SpeechTab
        };

        if (button.IsChecked == true)
            ShowPane(tab);
        else
            button.IsChecked = true; // raises Tab_Checked
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        var tab = ReferenceEquals(sender, TranslationTab) ? ModelsTab.Translation
            : ReferenceEquals(sender, DownloadsTab) ? ModelsTab.Downloads
            : ReferenceEquals(sender, SpeakersTab) ? ModelsTab.Speakers
            : ModelsTab.Speech;
        ShowPane(tab);
    }

    private void ShowPane(ModelsTab tab)
    {
        // Checked can fire while the template is applied, before named parts exist.
        if (SpeechPane is null)
            return;

        SpeechPane.Visibility = tab == ModelsTab.Speech ? Visibility.Visible : Visibility.Collapsed;
        TranslationPane.Visibility = tab == ModelsTab.Translation ? Visibility.Visible : Visibility.Collapsed;
        DownloadsPane.Visibility = tab == ModelsTab.Downloads ? Visibility.Visible : Visibility.Collapsed;
        SpeakersPane.Visibility = tab == ModelsTab.Speakers ? Visibility.Visible : Visibility.Collapsed;
        ContentScroll.ChangeView(null, 0, null, disableAnimation: true);

        if (tab == ModelsTab.Speakers)
            UpdateSpeakersPane();

        if (tab == ModelsTab.Translation)
        {
            TranslationModel.Refresh();
            LlmModels?.Refresh();
        }
    }

    /// <summary>Speakers tab: install status, the INT8 / FP32 cards (download, cancel, use, delete), licence, where the files live.</summary>
    private void UpdateSpeakersPane()
    {
        VoiceModels?.Refresh();
        SpeakersIntro.Text = SpeakersModelsUi.Intro;
        SpeakersFacts.Text = SpeakersModelsUi.Facts;
        SpeakersLicence.Text = Loc.F("Models.Speakers.LicenceLine", SpeakersModelsUi.Licence);
        SpeakersSource.Text = SpeakersModelsUi.SourceText;

        if (SpeakerModels is null)
        {
            // No model service in this build: only the status line of the speaker service remains.
            var service = VoiceType.Uno.Presentation.History.SpeakerServices.Current;
            SpeakersStatus.Text = SpeakersModelsUi.Status(service is not null, service?.IsModelAvailable == true, service?.ModelStatus);
            SpeakersPlaceFiles.Text = SpeakersModelsUi.PlaceFilesText(ModelStorageLayout.Current);
            return;
        }

        SpeakerModels.Refresh();
        SpeakersStatus.Text = SpeakerModels.StatusText;
        SpeakersPlaceFiles.Text = SpeakerModels.PlaceFilesText;
        SpeakersErrorText.Text = SpeakerModels.ErrorText;
        SpeakersErrorBanner.Visibility = SpeakerModels.HasError ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSpeakerModelsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (SpeakerModels is null)
            return;
        switch (e.PropertyName)
        {
            case nameof(SpeakerModelsViewModel.StatusText): SpeakersStatus.Text = SpeakerModels.StatusText; break;
            case nameof(SpeakerModelsViewModel.PlaceFilesText): SpeakersPlaceFiles.Text = SpeakerModels.PlaceFilesText; break;
            case nameof(SpeakerModelsViewModel.ErrorText): SpeakersErrorText.Text = SpeakerModels.ErrorText; break;
            case nameof(SpeakerModelsViewModel.HasError):
                SpeakersErrorBanner.Visibility = SpeakerModels.HasError ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        UpdateSpeakersPane();
        Models.Refresh();
        TranslationModel.Refresh();
        LlmModels?.Refresh();
        _ = StorageBlock.RefreshAsync();
    }

    // ── Speaker model cards ───────────────────────────────────────────────

    private async void SpeakerPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (SpeakerModels is not null && SpeakerCardOf(sender) is { } card)
            await SpeakerModels.RunPrimaryAsync(card);
    }

    /// <summary>"⋯": Delete (confirmed), only for an installed model.</summary>
    private void SpeakerMore_Click(object sender, RoutedEventArgs e)
    {
        if (SpeakerModels is null || SpeakerCardOf(sender) is not { } card || sender is not FrameworkElement anchor)
            return;

        var menu = new MenuFlyout();
        var delete = new MenuFlyoutItem { Text = Loc.T("Models.Menu.Delete"), Icon = new SymbolIcon(Symbol.Delete) };
        delete.Click += async (_, _) =>
        {
            if (await ConfirmDeleteAsync(card.Title, Loc.F("Models.Speakers.DeleteConsequence", DownloadProgressFormatter.FormatBytes(card.Model.SizeBytes))))
            {
                SpeakerModels.Delete(card);
                Models.Refresh();
                _ = StorageBlock.RefreshAsync();
            }
        };
        menu.Items.Add(delete);
        menu.ShowAt(anchor);
    }

    private void SpeakersDismissError_Click(object sender, RoutedEventArgs e) => SpeakerModels?.ClearError();

    // ── Voice model cards ─────────────────────────────────────────────────

    private async void VoicePrimary_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceModels is not null && (sender as FrameworkElement)?.DataContext is VoiceModelCardViewModel card)
            await VoiceModels.RunPrimaryAsync(card);
    }

    /// <summary>"⋯": Delete (confirmed), only for an installed model.</summary>
    private void VoiceMore_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceModels is null || (sender as FrameworkElement)?.DataContext is not VoiceModelCardViewModel card || sender is not FrameworkElement anchor)
            return;

        var menu = new MenuFlyout();
        var delete = new MenuFlyoutItem { Text = Loc.T("Models.Menu.Delete"), Icon = new SymbolIcon(Symbol.Delete) };
        delete.Click += async (_, _) =>
        {
            if (await ConfirmDeleteAsync(card.Title, Loc.F("Voices.Model.Delete.Body", DownloadProgressFormatter.FormatBytes(card.Model.SizeBytes))))
            {
                VoiceModels.Delete(card);
                Models.Refresh();
                _ = StorageBlock.RefreshAsync();
            }
        };
        menu.Items.Add(delete);
        menu.ShowAt(anchor);
    }

    private void VoicesDismissError_Click(object sender, RoutedEventArgs e) => VoiceModels?.ClearError();

    private async void VoiceLicences_Click(object sender, RoutedEventArgs e) => await NoticesDialog.ShowAsync(XamlRoot);

    private void OnVoiceModelsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (VoiceModels is null)
            return;
        switch (e.PropertyName)
        {
            case nameof(VoiceModelsViewModel.ErrorText): VoicesErrorText.Text = VoiceModels.ErrorText; break;
            case nameof(VoiceModelsViewModel.HasError):
                VoicesErrorBanner.Visibility = VoiceModels.HasError ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
    }

    private static SpeakerModelCardViewModel? SpeakerCardOf(object sender)
        => (sender as FrameworkElement)?.DataContext as SpeakerModelCardViewModel;

    // The subtitle counts the translation model too.
    private void OnTranslationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TranslationModelCardViewModel.IsInstalled))
            Models.Refresh();
    }

    // ── Speech cards ──────────────────────────────────────────────────────

    private async void DownloadCard_Click(object sender, RoutedEventArgs e)
    {
        // Not installed: a partial folder is resumed rather than wiped.
        if (CardOf(sender) is { } card)
            await card.DownloadAsync(force: false);
    }

    /// <summary>The plain primary action: Cancel while downloading, otherwise Use.</summary>
    private async void PrimaryCard_Click(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is not { } card)
            return;

        if (card.IsDownloading)
            card.CancelDownload();
        else if (card.CanUse)
            await card.UseAsync();
    }

    /// <summary>"⋯": rare actions, built per click so the items match the card's current state.</summary>
    private void MoreCard_Click(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is not { } card || sender is not FrameworkElement anchor)
            return;

        var menu = new MenuFlyout();

        if (card.CanRedownload)
        {
            // Starts from an empty folder, which also repairs a broken install.
            var redownload = new MenuFlyoutItem { Text = Loc.T("Models.Menu.Redownload"), Icon = new SymbolIcon(Symbol.Download) };
            redownload.Click += async (_, _) => await card.DownloadAsync(force: true);
            menu.Items.Add(redownload);
        }

        if (card.CanDelete)
        {
            var delete = new MenuFlyoutItem { Text = Loc.T("Models.Menu.Delete"), Icon = new SymbolIcon(Symbol.Delete) };
            delete.Click += async (_, _) =>
            {
                if (await ConfirmDeleteAsync(card.Title, Loc.T("Models.Speech.DeleteConsequence")))
                    card.Delete();
            };
            menu.Items.Add(delete);
        }

        var details = new MenuFlyoutItem
        {
            Text = card.IsDetailsExpanded ? Loc.T("Models.Menu.HideDetails") : Loc.T("Models.Menu.ShowDetails"),
            Icon = new SymbolIcon(Symbol.View)
        };
        details.Click += (_, _) => card.IsDetailsExpanded = !card.IsDetailsExpanded;
        menu.Items.Add(details);

        menu.ShowAt(anchor);
    }

    /// <summary>The card a button inside the item template belongs to.</summary>
    private static ModelCardViewModel? CardOf(object sender)
        => (sender as FrameworkElement)?.DataContext as ModelCardViewModel;

    // ── Gemma (language model) cards ──────────────────────────────────────

    private async void LlmPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (LlmModels is not null && LlmCardOf(sender) is { } card)
            await LlmModels.RunPrimaryAsync(card);
    }

    /// <summary>"⋯": Delete (confirmed). Only offered for an installed model that is not in use.</summary>
    private void LlmMore_Click(object sender, RoutedEventArgs e)
    {
        if (LlmModels is null || LlmCardOf(sender) is not { } card || sender is not FrameworkElement anchor)
            return;

        var menu = new MenuFlyout();
        var delete = new MenuFlyoutItem { Text = Loc.T("Models.Menu.Delete"), Icon = new SymbolIcon(Symbol.Delete) };
        delete.Click += async (_, _) =>
        {
            if (await ConfirmDeleteAsync(card.Title, LlmUiText.DeleteConsequence(card.Model)))
            {
                LlmModels.Delete(card);
                Models.Refresh();
            }
        };
        menu.Items.Add(delete);
        menu.ShowAt(anchor);
    }

    private void LlmDismissError_Click(object sender, RoutedEventArgs e) => LlmModels?.ClearError();

    private static LlmModelCardViewModel? LlmCardOf(object sender)
        => (sender as FrameworkElement)?.DataContext as LlmModelCardViewModel;

    private bool _syncingCompute;

    private async void Compute_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingCompute || LlmModels is null)
            return;

        var gpu = ReferenceEquals(sender, GpuRadio);
        await LlmModels.SetComputeAsync(gpu ? "gpu" : "cpu");
        SyncCompute(); // a failed switch puts the segment back
    }

    private void OnLlmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LlmModelsViewModel.IsGpu) or nameof(LlmModelsViewModel.IsComputeEnabled))
            SyncCompute();
    }

    /// <summary>Mirrors the service's backend into the segment without raising a switch.</summary>
    private void SyncCompute()
    {
        if (LlmModels is null || CpuRadio is null || GpuRadio is null)
            return;

        _syncingCompute = true;
        try
        {
            CpuRadio.IsChecked = !LlmModels.IsGpu;
            GpuRadio.IsChecked = LlmModels.IsGpu;
            CpuRadio.IsEnabled = GpuRadio.IsEnabled = LlmModels.IsComputeEnabled;
        }
        finally
        {
            _syncingCompute = false;
        }
    }

    // ── Translation card (fallback without the model service) ─────────────

    private void DownloadTranslation_Click(object sender, RoutedEventArgs e) => TranslationModel.Download();

    private void CancelTranslation_Click(object sender, RoutedEventArgs e) => TranslationModel.Cancel();

    private async void DeleteTranslation_Click(object sender, RoutedEventArgs e)
    {
        if (await ConfirmDeleteAsync(TranslationModel.Title, Loc.T("Models.Translation.DeleteConsequence")))
        {
            TranslationModel.Delete();
            Models.Refresh();
        }
    }

    private async Task<bool> ConfirmDeleteAsync(string title, string consequence)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Loc.F("Models.DeleteDialog.Title", title),
                Content = new TextBlock { Text = consequence, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = Loc.T("Models.DeleteDialog.Delete"),
                CloseButtonText = Loc.T("Models.DeleteDialog.Cancel"),
                DefaultButton = ContentDialogButton.Close
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            // ContentDialog throws when another dialog is already open on the same XamlRoot.
            Console.WriteLine($"[VoiceType.Uno] Delete confirmation could not be shown: {ex.Message}");
            return false;
        }
    }
}
