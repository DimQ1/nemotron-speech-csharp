using Microsoft.UI.Xaml.Automation;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Presentation.History;

/// <summary>Access to the voice library service (null in a host without it).</summary>
internal static class VoiceServices
{
    public static VoiceService? Current
    {
        get
        {
            try
            {
                return App.Services.GetService<VoiceService>();
            }
            catch (InvalidOperationException)
            {
                return null; // host not built (designer / tests)
            }
        }
    }
}

/// <summary>
/// The voice library flows of History and Settings (spike section 8.2): "Remember this voice" with the duplicate questions, suggestions,
/// the rename rule (no two speakers of one recording with the same name), and the voices sheet (Forget, Delete all, re-enrol).
/// All text goes through <c>Loc</c> (keys <c>Voices.*</c>); the decisions are made by <see cref="VoiceService"/>.
/// </summary>
internal static class VoiceDialogs
{
    private static Task<ContentDialogResult> Choice(XamlRoot? root, string title, string body, string primary, string? secondary, string close) =>
        HistoryDialogs.ShowSafeAsync(new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
            PrimaryButtonText = primary,
            SecondaryButtonText = secondary ?? "",
            CloseButtonText = close,
            DefaultButton = ContentDialogButton.Primary,
        });

    /// <summary>"Remember this voice" for a speaker who has a name. Returns true when the voice was stored.</summary>
    public static async Task<bool> RememberAsync(XamlRoot? root, string recordingId, string versionId, string personId)
    {
        if (VoiceServices.Current is not { } service)
            return false;
        var prep = await Task.Run(() => service.PrepareEnrol(recordingId, personId));
        if (VoiceUi.NotReadyText(prep) is { } problem)
        {
            await HistoryDialogs.ShowMessageAsync(root, Loc.T("Voices.Remember.Title"), problem);
            return false;
        }

        var decision = VoiceEnrolDecision.Proceed;
        if (prep.DuplicateVoice is { } duplicate)
        {
            // (a) the same voice already in the library under another name
            var answer = await Choice(root, Loc.F("Voices.DupVoice.Title", duplicate.Other.Name),
                Loc.F("Voices.DupVoice.Body", duplicate.Other.Name, prep.Name),
                Loc.F("Voices.DupVoice.Same", duplicate.Other.Name), Loc.T("Voices.DupVoice.Different"), Loc.T("Voices.Cancel"));
            if (answer == ContentDialogResult.Primary)
                decision = VoiceEnrolDecision.MergeIntoOther;
            else if (answer != ContentDialogResult.Secondary)
                return false;
        }

        if (decision == VoiceEnrolDecision.Proceed && prep.DifferentVoice is { } different)
        {
            // (b) the same name for a clearly different voice
            var answer = await Choice(root, Loc.F("Voices.DupName.Title", different.Other.Name),
                Loc.F("Voices.DupName.Body", different.Other.Name),
                Loc.T("Voices.DupName.Same"), Loc.T("Voices.DupName.Different"), Loc.T("Voices.Cancel"));
            if (answer == ContentDialogResult.Secondary)
            {
                await SpeakersSheet.RenameAsync(root, recordingId, versionId, personId); // "different person, rename"
                return false;
            }
            if (answer != ContentDialogResult.Primary)
                return false;
        }

        var result = await Task.Run(() => service.CommitEnrol(prep, decision));
        switch (result.Outcome)
        {
            case VoiceEnrolOutcome.NameTakenInRecording:
                await HistoryDialogs.ShowMessageAsync(root, Loc.F("Voices.NameTaken.Title", result.Person?.Name ?? prep.Name), Loc.T("Voices.NameTaken.Body"));
                return false;
            case VoiceEnrolOutcome.Failed:
                await HistoryDialogs.ShowMessageAsync(root, Loc.T("Voices.Remember.Title"), Loc.F("Voices.Remember.Failed", result.Message ?? ""));
                return false;
            default:
                return true;
        }
    }

    /// <summary>
    /// Rule (c): a name that another speaker of the recording already has. The user merges the two speakers or chooses another name.
    /// Returns true when the rename may go ahead (it never may while the conflict stands), false after a merge or a cancel.
    /// </summary>
    public static async Task<bool> ResolveNameConflictAsync(
        XamlRoot? root, ISpeakerService service, string recordingId, SpeakerLayerView? layer, string personId, string name)
    {
        if (SpeakerNaming.FindConflict(layer, personId, name) is not { } other)
            return true;
        var answer = await Choice(root, Loc.F("Voices.NameTaken.Title", other.Name), Loc.T("Voices.NameTaken.Body"),
            Loc.F("Voices.NameTaken.Merge", other.Name), null, Loc.T("Voices.NameTaken.Another"));
        if (answer == ContentDialogResult.Primary)
            service.MergePeople(recordingId, other.Id, personId);
        return false;
    }

    /// <summary>The voices sheet: the people of the library with Forget, "Delete all voices", re-enrolment and duplicate search.</summary>
    public static async Task ShowVoicesAsync(XamlRoot? root)
    {
        if (VoiceServices.Current is not { } service)
            return;
        var list = new StackPanel { Spacing = 6 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var panel = new StackPanel { Spacing = 10, MinWidth = 380, Children = { status, actions, list } };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = Loc.T("Voices.Sheet.Title"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 480, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = Loc.T("Voices.Sheet.Done"),
        };

        // A confirmation is a dialog of its own and WinUI allows one open ContentDialog per window (a nested ShowAsync throws and
        // ShowSafeAsync swallows it, so Forget / Delete all did nothing in the Store app): the sheet closes, the action runs, the sheet
        // opens again.
        Func<Task>? outside = null;
        void RunOutside(Func<Task> action)
        {
            outside = action;
            dialog.Hide();
        }

        void Rebuild()
        {
            list.Children.Clear();
            actions.Children.Clear();
            var model = service.ActiveModel;
            var info = service.Status;
            status.Text = VoiceUi.StatusLine(info);
            if (model is null)
                return;

            var people = service.Library.People.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (people.Count == 0)
                list.Children.Add(new TextBlock { Text = Loc.T("Voices.Sheet.Empty"), TextWrapping = TextWrapping.Wrap });
            foreach (var person in people)
                list.Children.Add(Row(person, model.Space));

            if (info.NeedReenrol > 0)
                actions.Children.Add(ActionButton(Loc.T("Voices.Sheet.Reenrol"), async () =>
                {
                    status.Text = Loc.T("Voices.Sheet.Working");
                    var report = await Task.Run(() => service.Reenrol());
                    Rebuild();
                    status.Text = VoiceUi.ReenrolText(report) + " " + VoiceUi.StatusLine(service.Status);
                }));
            if (people.Count > 1)
                actions.Children.Add(ActionButton(Loc.T("Voices.Sheet.FindDuplicates"), () => FindDuplicatesAsync(model)));
            if (people.Count > 0)
                actions.Children.Add(ActionButton(Loc.T("Voices.Sheet.DeleteAll"), () =>
                {
                    RunOutside(async () =>
                    {
                        if (await HistoryDialogs.AskAsync(root, Loc.T("Voices.DeleteAll.Title"), Loc.F("Voices.DeleteAll.Body", people.Count), Loc.T("Voices.Sheet.DeleteAll")))
                            await Task.Run(() => service.DeleteAll());
                    });
                    return Task.CompletedTask;
                }));
        }

        Task FindDuplicatesAsync(SpeechLib.Diarization.SpeakerModelProfile model)
        {
            var pairs = VoiceDuplicates.FindPairs(service.Library, model);
            if (pairs.Count == 0)
            {
                status.Text = Loc.T("Voices.Duplicates.None");
                return Task.CompletedTask;
            }
            var (a, b, _) = pairs[0];
            RunOutside(async () =>
            {
                var merge = await HistoryDialogs.AskAsync(root, Loc.F("Voices.Duplicates.Pair", a.Name, b.Name), Loc.F("Voices.Duplicates.Body", a.Name, b.Name),
                    Loc.F("Voices.Duplicates.Merge", a.Name), Loc.T("Voices.Duplicates.Keep"));
                if (merge)
                    service.Library.Merge(a.Id, b.Id);
                else
                    service.Library.MarkNotSame(a.Id, b.Id);
            });
            return Task.CompletedTask;
        }

        UIElement Row(VoicePerson person, string space)
        {
            var grid = new Grid { ColumnSpacing = 8, MinHeight = 52 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = person.Name, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock { Text = VoiceUi.PersonLine(person, space), FontSize = 12, Opacity = 0.75 });
            grid.Children.Add(text);
            var forget = new Button { Content = Loc.T("Voices.Sheet.Forget"), MinHeight = 44, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(forget, Loc.F("Voices.Sheet.ForgetName", person.Name));
            forget.Click += (_, _) => RunOutside(async () =>
            {
                if (await HistoryDialogs.AskAsync(root, Loc.F("Voices.Forget.Title", person.Name), Loc.T("Voices.Forget.Body"), Loc.T("Voices.Sheet.Forget")))
                    await Task.Run(() => service.Forget(person.Id));
            });
            Grid.SetColumn(forget, 1);
            grid.Children.Add(forget);
            return new Border
            {
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Child = grid,
            };
        }

        static Button ActionButton(string text, Func<Task> click)
        {
            var button = new Button { Content = text, MinHeight = 44 };
            button.Click += async (_, _) => await click();
            return button;
        }

        while (true)
        {
            outside = null;
            Rebuild();
            await HistoryDialogs.ShowSafeAsync(dialog);
            if (outside is not { } action)
                break;
            await action();
        }
    }
}
