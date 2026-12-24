using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// The line in the window that offers to record a meeting, and what the app's meeting host listens to. In every head,
/// because the page binds it; only the desktop heads ever fill it.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Set by the app's startup: no window was shown, so no model is loaded until it is needed.</summary>
    public static bool StartInBackground { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMeetingOfferVisible))]
    private string _meetingOfferText = "";

    public bool IsMeetingOfferVisible => MeetingOfferText.Length > 0;

    public event Action<MeetingAnswer>? MeetingOfferAnswered;

    /// <summary>A settings snapshot was applied (any thread).</summary>
    public event Action<AppSettings>? MeetingSettingsApplied;

    [RelayCommand]
    private void RecordMeeting() => MeetingOfferAnswered?.Invoke(MeetingAnswer.Record);

    [RelayCommand]
    private void DismissMeeting() => MeetingOfferAnswered?.Invoke(MeetingAnswer.NotNow);

    /// <summary>The window of a background start was opened: load the model as an ordinary start would have.</summary>
    public void LoadModelForWindow()
    {
        if (_modelInitializationTask is not null || IsRecording || MeetingStarting)
            return;
        IsModelLoading = true;
        _modelInitializationTask = InitializeModelAsync();
    }
}
