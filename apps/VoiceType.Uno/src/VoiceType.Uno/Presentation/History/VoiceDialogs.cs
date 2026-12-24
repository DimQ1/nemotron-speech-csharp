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
/// the rename rule (no two speakers of one recording with the same name), and the voices sheet (names, Forget, Delete all, duplicates, re-enrol).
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

    /// <summary>The voices sheet: the people of the library with their names and numbers, search, Forget, "Delete all voices", re-enrolment and duplicate search.</summary>
    public static async Task ShowVoicesAsync(XamlRoot? root)
    {
        if (VoiceServices.Current is not { } service)
            return;
        var panel = new VoicesPanel(service) { ListMaxHeight = Chat.ChatDialogs.ListMaxHeight(root, reserved: 360) };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = Loc.T("Voices.Sheet.Title"),
            Content = panel,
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

        panel.RenameRequested += person => RunOutside(() => RenameVoiceAsync(root, service, person));
        panel.ForgetRequested += person => RunOutside(async () =>
        {
            if (await HistoryDialogs.AskAsync(root, Loc.F("Voices.Forget.Title", person.Title), Loc.T("Voices.Forget.Body"), Loc.T("Voices.Sheet.Forget")))
                await ChangeAsync(() => service.Forget(person.Id));
        });
        panel.DeleteAllRequested += count => RunOutside(async () =>
        {
            if (await HistoryDialogs.AskAsync(root, Loc.T("Voices.DeleteAll.Title"), Loc.F("Voices.DeleteAll.Body", count), Loc.T("Voices.Sheet.DeleteAll")))
                await ChangeAsync(() => service.DeleteAll());
        });
        panel.DuplicateFound += (keep, drop) => RunOutside(async () =>
        {
            var (a, b) = (VoiceUi.DisplayName(keep), VoiceUi.DisplayName(drop));
            var merge = await HistoryDialogs.AskAsync(root, Loc.F("Voices.Duplicates.Pair", a, b), Loc.F("Voices.Duplicates.Body", a, b),
                Loc.F("Voices.Duplicates.Merge", a), Loc.T("Voices.Duplicates.Keep"));
            if (merge)
                await ChangeAsync(() => service.MergeVoices(keep.Id, drop.Id)); // the recordings of the second one show the first
            else
                await ChangeAsync(() => service.Library.MarkNotSame(keep.Id, drop.Id));
        });

        while (true)
        {
            outside = null;
            _ = panel.ReloadAsync();
            await HistoryDialogs.ShowSafeAsync(dialog);
            if (outside is not { } action)
                break;
            await action();
        }
    }

    /// <summary>A change of the library, off the UI thread: it writes the whole library file, and the recordings of the voice.</summary>
    private static async Task ChangeAsync(Action change)
    {
        try
        {
            await Task.Run(change);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.WriteLine($"[VoiceType.Uno] The voices were not changed: {ex.Message}");
        }
    }

    /// <summary>"Give a name" to a number, or another name to a person: every recording of the voice shows it. A name that is somebody else's is asked for again.</summary>
    private static async Task RenameVoiceAsync(XamlRoot? root, VoiceService service, VoiceListItem person)
    {
        var old = person.IsNamed ? person.Title : "";
        var box = new TextBox { Text = old, MinHeight = 44, MaxLength = 60 };
        AutomationProperties.SetName(box, person.RenameName);
        var problem = new TextBlock
        {
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"],
        };
        AutomationProperties.SetLiveSetting(problem, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = person.RenameName,
            Content = new StackPanel
            {
                Spacing = 8,
                MaxWidth = 440,
                Children =
                {
                    box,
                    problem,
                    new TextBlock { Text = Loc.T("Voices.Rename.Body"), FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap },
                },
            },
            PrimaryButtonText = Loc.T("Speakers.Rename.Save"),
            CloseButtonText = Loc.T("Voices.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Text.Trim() is { Length: > 0 } typed && typed != old;
        dialog.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };

        while (await HistoryDialogs.ShowSafeAsync(dialog) == ContentDialogResult.Primary)
        {
            var name = box.Text.Trim();
            var outcome = await Task.Run(() => service.RenameVoice(person.Id, name));
            if (outcome is VoiceNameOutcome.Named or VoiceNameOutcome.Merged)
                return;
            problem.Text = outcome == VoiceNameOutcome.Taken ? Loc.F("Voices.Rename.Taken", name) : Loc.T("Voices.Rename.Failed");
            problem.Visibility = Visibility.Visible;
        }
    }
}
