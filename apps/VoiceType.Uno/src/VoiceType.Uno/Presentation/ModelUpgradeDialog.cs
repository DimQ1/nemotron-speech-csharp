using Microsoft.UI.Xaml.Automation;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Presentation.Localization;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// "A better speech model is available": what the model is, the measured differences to the one in use and what happens after the button.
/// Download (or Use when it is on disk), Don't offer again, Later. A user who was never asked for the languages they dictate in is asked first:
/// the offer was only a guess until then.
/// </summary>
public static class ModelUpgradeDialog
{
    public static async Task ShowAsync(XamlRoot root, MainViewModel main, ModelUpgradeOffer offer)
    {
        if (main.AreDictationLanguagesUnknown)
        {
            if (await SpokenLanguagesDialog.AskAsync(root, main.DictationLanguages) is not { } codes)
                return; // the banner stays
            await main.SetDictationLanguagesAsync(codes);
            if (main.ModelUpgrade is not { } better)
            {
                main.ReportBestModelInUse();
                return;
            }
            offer = better;
        }

        var content = new StackPanel { MinWidth = 320, Spacing = 12 };
        content.Children.Add(Paragraph(ModelUpgradeText.Intro(offer)));
        content.Children.Add(Paragraph(ModelCatalogText.Description(offer.To)));
        var facts = new StackPanel { Spacing = 4 };
        foreach (var line in ModelUpgradeText.Facts(offer))
            facts.Children.Add(Paragraph("• " + line));
        content.Children.Add(facts);
        content.Children.Add(Paragraph(ModelUpgradeText.After(offer), secondary: true));

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = Loc.T("Models.Upgrade.Title"),
            Content = new ScrollViewer { MaxHeight = 420, Content = content },
            PrimaryButtonText = Loc.T(offer.IsInstalled ? "Models.Card.Action.Use" : "Main.Banner.Download"),
            SecondaryButtonText = Loc.T("Models.Upgrade.Never"),
            CloseButtonText = Loc.T("Updates.Dialog.Later"),
            DefaultButton = ContentDialogButton.Primary,
        };
        AutomationProperties.SetAutomationId(dialog, "ModelUpgradeDialog");

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            // One dialog per XamlRoot: another one was open. The banner stays.
            Console.WriteLine($"[VoiceType.Uno] Model dialog not shown: {ex.Message}");
            return;
        }

        switch (result)
        {
            case ContentDialogResult.Primary:
                main.AcceptModelUpgrade(offer);
                break;
            case ContentDialogResult.Secondary:
                main.DeclineModelUpgrade(offer);
                break;
            default:
                main.SnoozeModelUpgrade();
                break;
        }
    }

    private static TextBlock Paragraph(string text, bool secondary = false) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = secondary ? 12 : 14,
        Opacity = secondary ? 0.8 : 1,
    };
}
