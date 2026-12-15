using Microsoft.UI.Xaml.Automation;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Notices;
using VoiceType.Uno.Presentation.History;
using VoiceType.Uno.Presentation.SettingsUi;
using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// "Licences and third-party notices": the models the app can download and run, each with author, licence, source, changes and the credit line.
/// The texts are in <see cref="ThirdPartyNotices"/>; for an installed voice model the notice that came with the download can be shown too.
/// </summary>
public static class NoticesDialog
{
    public static async Task ShowAsync(XamlRoot? root)
    {
        var body = new StackPanel { Spacing = 6, MaxWidth = 560 };
        body.Children.Add(new TextBlock { Text = Loc.T("Notices.Intro"), TextWrapping = TextWrapping.Wrap, FontSize = 13 });

        foreach (var kind in new[] { NoticeKind.VoiceModel, NoticeKind.Export, NoticeKind.OtherModel })
        {
            var notices = NoticeText.Section(kind);
            if (notices.Count == 0)
                continue;
            body.Children.Add(new TextBlock
            {
                Text = NoticeText.SectionTitle(kind),
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 14, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
            foreach (var notice in notices)
                body.Children.Add(Card(notice));
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = Loc.T("Notices.Title"),
            Content = new ScrollViewer { MaxHeight = 460, Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = Loc.T("Notices.Close"),
            DefaultButton = ContentDialogButton.Close,
        };
        AutomationProperties.SetAutomationId(dialog, "NoticesDialog");
        await HistoryDialogs.ShowSafeAsync(dialog);
    }

    private static Border Card(ThirdPartyNotice notice)
    {
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(new TextBlock { Text = notice.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = notice.Attribution, TextWrapping = TextWrapping.Wrap, FontSize = 13, IsTextSelectionEnabled = true });
        foreach (var line in NoticeText.Lines(notice))
            stack.Children.Add(SettingsRows.Secondary(line));
        ((TextBlock)stack.Children[^1]).IsTextSelectionEnabled = true;

        if (notice.VoiceModelId is not null && VoiceModelCatalog.Find(notice.VoiceModelId) is { } model)
            AddInstalledPart(stack, model);

        return new Border
        {
            Child = stack,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = SettingsRows.SystemBrush("CardStrokeColorDefaultBrush"),
        };
    }

    /// <summary>For a downloadable voice model: whether it is on this device and, when it is, the notice that came with it.</summary>
    private static void AddInstalledPart(StackPanel stack, VoiceCatalogModel model)
    {
        var service = App.Services.GetService<IVoiceModelService>();
        var installed = service is not null && service.StateOf(model) is VoiceModelState.Installed or VoiceModelState.Active;
        stack.Children.Add(SettingsRows.Secondary(installed ? Loc.T("Notices.Status.Installed") : Loc.T("Notices.Status.NotInstalled")));
        if (!installed || ThirdPartyNotices.InstalledNoticeText(model, ModelStorageLayout.Current) is not { } text)
            return;

        var box = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = SettingsRows.MonoFont,
            FontSize = 11,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed,
        };
        var toggle = new HyperlinkButton { Content = Loc.T("Notices.ModelNotice.Show"), Padding = new Thickness(0, 4, 0, 4) };
        toggle.Click += (_, _) =>
        {
            var show = box.Visibility == Visibility.Collapsed;
            box.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = Loc.T(show ? "Notices.ModelNotice.Hide" : "Notices.ModelNotice.Show");
        };
        stack.Children.Add(toggle);
        stack.Children.Add(box);
    }
}
