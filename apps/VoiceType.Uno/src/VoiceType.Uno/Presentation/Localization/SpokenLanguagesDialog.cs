using Microsoft.UI.Xaml.Automation;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Presentation.Localization;

/// <summary>
/// "Which languages will you dictate in?": every language a speech model of the catalog knows, each in its own name, the likely ones first. Asked
/// at the first start (after the interface language), with the first offer of a better model when it was never answered, and from Settings.
/// </summary>
public static class SpokenLanguagesDialog
{
    /// <summary>The chosen codes (at least one), or null when the dialog was closed or could not be shown.</summary>
    public static async Task<IReadOnlyList<string>?> AskAsync(XamlRoot root, IReadOnlyList<string> chosen)
    {
        var list = new StackPanel();
        var content = new StackPanel
        {
            MinWidth = 320,
            Children =
            {
                new TextBlock
                {
                    Text = Loc.T("Language.Spoken.Hint"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8),
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                },
                new ScrollViewer { MaxHeight = 340, Content = list },
            },
        };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = Loc.T("Language.Spoken.Title"),
            Content = content,
            PrimaryButtonText = Loc.T("Language.Prompt.Continue"),
            DefaultButton = ContentDialogButton.Primary,
            FlowDirection = Loc.Current.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
        };
        AutomationProperties.SetAutomationId(dialog, "SpokenLanguagesDialog");

        var boxes = SpokenLanguages.Options(chosen, Loc.Current.Code, Loc.SystemLanguage)
            .Select(l => new CheckBox { Content = l.Name, Tag = l.Code, IsChecked = chosen.Contains(l.Code) }).ToList();
        IReadOnlyList<string> Checked() => boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
        void Update(object sender, RoutedEventArgs e) => dialog.IsPrimaryButtonEnabled = Checked().Count > 0;
        foreach (var box in boxes)
        {
            AutomationProperties.SetAutomationId(box, "SpokenLanguage_" + box.Tag);
            box.Checked += Update;
            box.Unchecked += Update;
            list.Children.Add(box);
        }
        dialog.IsPrimaryButtonEnabled = Checked().Count > 0;

        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? Checked() : null;
        }
        catch (Exception ex)
        {
            // One dialog per XamlRoot: another one was open.
            Console.WriteLine($"[VoiceType.Uno] Dictation language question not shown: {ex.Message}");
            return null;
        }
    }
}
