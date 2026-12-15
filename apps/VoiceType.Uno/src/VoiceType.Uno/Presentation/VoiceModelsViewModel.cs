using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Presentation;

/// <summary>One voice-model card on the Models page (Speakers tab); a binding shell over <see cref="VoiceModelUiCard"/>.</summary>
public sealed partial class VoiceModelCardViewModel : ObservableObject
{
    public VoiceModelCardViewModel(VoiceCatalogModel model) => Model = model;

    public VoiceCatalogModel Model { get; }

    public string Title => Model.Title;
    public string Description => VoiceModelCatalog.NoteOf(Model);
    public string SizeChip => VoiceModelCatalog.SizeText(Model);
    public bool ShowRecommendedChip => Model.IsRecommended;

    [ObservableProperty] private bool _showInUseChip;
    [ObservableProperty] private bool _showInstalledChip;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _actionText = Loc.T("Models.Card.Action.Download");
    [ObservableProperty] private bool _actionVisible = true;
    [ObservableProperty] private bool _isAccentAction = true;
    [ObservableProperty] private bool _showProgress;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private bool _canDelete;
    [ObservableProperty] private LlmUiAction _action = LlmUiAction.Download;

    public bool ShowAccentAction => ActionVisible && IsAccentAction;
    public bool ShowPlainAction => ActionVisible && !IsAccentAction;
    public string PrimaryAutomationName => LlmUiText.ActionFor(ActionText, Model.Title);
    public string MoreAutomationName => LlmUiText.MoreActionsFor(Model.Title);

    public void Apply(VoiceModelUiCard card)
    {
        ShowInUseChip = card.Chips.Any(c => c.Kind == LlmUiChipKind.InUse);
        ShowInstalledChip = card.Chips.Any(c => c.Text == Loc.T("Models.Chip.Installed"));
        StatusText = card.StatusText;
        ActionText = card.ActionText;
        ActionVisible = card.ActionVisible;
        Action = card.Action;
        IsAccentAction = card.Action != LlmUiAction.Cancel;
        ShowProgress = card.ShowProgress;
        Percent = card.Percent;
        ProgressText = card.ProgressText;
        CanDelete = card.CanDelete;
        OnPropertyChanged(nameof(ShowAccentAction));
        OnPropertyChanged(nameof(ShowPlainAction));
        OnPropertyChanged(nameof(PrimaryAutomationName));
    }
}

/// <summary>
/// The voice-model cards of the Models page (Speakers tab, under the speaker-detection cards): download, cancel, use, delete. Driven by
/// <see cref="IVoiceModelService"/>, whose <see cref="IVoiceModelService.Changed"/> may fire on any thread.
/// </summary>
public sealed partial class VoiceModelsViewModel : ObservableObject
{
    private readonly IVoiceModelService _service;
    private readonly DispatcherQueue _dispatcher;
    private bool _detached;

    public VoiceModelsViewModel(IVoiceModelService service, DispatcherQueue dispatcher)
    {
        _service = service;
        _dispatcher = dispatcher;
        foreach (var model in service.Models)
            Cards.Add(new VoiceModelCardViewModel(model));
        _service.Changed += OnServiceChanged;
        Refresh();
    }

    public ObservableCollection<VoiceModelCardViewModel> Cards { get; } = [];

    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorText = "";

    public void Refresh()
    {
        foreach (var card in Cards)
        {
            var state = _service.StateOf(card.Model);
            card.Apply(VoiceModelUiCardBuilder.Build(card.Model, state, _service.DownloadPercent(card.Model), _service.DownloadProgressText(card.Model)));
        }
        ErrorText = _service.LastError ?? "";
        HasError = !string.IsNullOrEmpty(ErrorText);
    }

    /// <summary>The card's primary action: Download, Cancel or Use.</summary>
    public async Task RunPrimaryAsync(VoiceModelCardViewModel card)
    {
        try
        {
            switch (card.Action)
            {
                case LlmUiAction.Download:
                    _service.StartDownload(card.Model);
                    break;
                case LlmUiAction.Cancel:
                    _service.CancelDownload(card.Model);
                    break;
                case LlmUiAction.Use:
                    await _service.SelectAsync(card.Model);
                    break;
            }
        }
        catch (Exception ex)
        {
            ErrorText = Loc.F("Models.Error.ModelError", card.Title, ex.Message);
            HasError = true;
            return;
        }
        Refresh();
    }

    public void Delete(VoiceModelCardViewModel card)
    {
        try
        {
            _service.Delete(card.Model);
        }
        catch (Exception ex)
        {
            ErrorText = Loc.F("Models.Error.ModelError", card.Title, ex.Message);
            HasError = true;
            return;
        }
        Refresh();
    }

    public void ClearError()
    {
        HasError = false;
        ErrorText = "";
    }

    public void Detach()
    {
        _detached = true;
        _service.Changed -= OnServiceChanged;
    }

    private void OnServiceChanged()
    {
        if (!_detached)
            _dispatcher.TryEnqueue(Refresh);
    }
}
