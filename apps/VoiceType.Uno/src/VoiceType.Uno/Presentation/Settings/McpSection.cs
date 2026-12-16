using System.Globalization;
using Microsoft.UI.Xaml.Automation;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Mcp;
using VoiceType.Uno.Presentation.History;
using VoiceType.Uno.Services;
using Clipboard = Windows.ApplicationModel.DataTransfer.Clipboard;
using DataPackage = Windows.ApplicationModel.DataTransfer.DataPackage;

namespace VoiceType.Uno.Presentation.SettingsUi;

/// <summary>
/// Integrations (MCP): the on/off switch of the MCP server inside the app, its port, a status line, the access token (hidden by default:
/// Show, Copy, Regenerate) and the buttons that put a ready client configuration on the clipboard. Desktop heads only (this file is not
/// compiled for Android and iOS). The switch and the port apply at once through the settings path, which starts, stops or moves the server.
/// </summary>
internal sealed class McpSection : SettingsSectionView
{
    private readonly IMcpServerController _server;
    private readonly McpTokenStore _tokens;
    private TextBlock? _statusDetail;
    private TextBlock? _tokenText;
    private TextBlock? _feedback;
    private Button? _showButton;
    private bool _revealed;

    public McpSection(SettingsContext context) : base(context)
    {
        _server = App.Services.GetRequiredService<IMcpServerController>();
        _tokens = App.Services.GetRequiredService<McpTokenStore>();
    }

    protected override UIElement Build()
    {
        var live = Ctx.Live.Mcp;
        var stack = new StackPanel();

        // On / off
        var toggle = SettingsRows.Switch(live.Enabled, Loc.T("Settings.Mcp.Toggle.Title"), on => Ctx.Change(s => s.Mcp.Enabled = on));
        stack.Children.Add(SettingsRows.Card(
            SettingsRows.Row(SettingsRows.Icon(Symbol.Link), Loc.T("Settings.Mcp.Toggle.Title"), Loc.T("Settings.Mcp.Toggle.Detail"), toggle)));

        // Port + status
        var portBox = SettingsRows.MonoBox(live.EffectivePort.ToString(CultureInfo.InvariantCulture), Loc.T("Settings.Mcp.Port.Title"));
        var portError = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed, Text = Loc.T("Settings.Mcp.Port.Invalid") };
        portError.Foreground = SettingsRows.ThemeBrush(this, "HistoryDangerBrush");
        void CommitPort()
        {
            var text = portBox.Text.Trim();
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || !McpSettings.IsValidPort(port))
            {
                portError.Visibility = Visibility.Visible;
                return;
            }
            portError.Visibility = Visibility.Collapsed;
            if (port != Ctx.Live.Mcp.EffectivePort)
                Ctx.Change(s => s.Mcp.Port = port);
        }
        portBox.LostFocus += (_, _) => CommitPort();
        portBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
                CommitPort();
        };
        var statusRow = SettingsRows.Row(SettingsRows.Icon(Symbol.Sync), Loc.T("Settings.Mcp.Status.Title"), McpUiText.StatusLine(CurrentStatus()), null, out var statusDetail);
        _statusDetail = statusDetail;
        statusDetail.IsTextSelectionEnabled = true;
        stack.Children.Add(SettingsRows.Card(
            SettingsRows.StackRow(SettingsRows.Icon(Symbol.Setting), Loc.T("Settings.Mcp.Port.Title"), Loc.T("Settings.Mcp.Port.Detail"),
                SettingsRows.Column(portBox, portError), out _),
            statusRow));

        // Token
        _tokenText = new TextBlock
        {
            FontFamily = SettingsRows.MonoFont,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = false,
        };
        var tokenBox = new Border
        {
            Background = SettingsRows.SystemBrush("ControlFillColorSecondaryBrush"),
            BorderBrush = SettingsRows.SystemBrush("ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Child = _tokenText,
        };
        _showButton = ActionButton(Loc.T("Settings.Mcp.Token.Show"), ToggleReveal);
        var tokenButtons = ButtonRow(
            _showButton,
            ActionButton(Loc.T("Settings.Mcp.Token.Copy"), CopyToken),
            ActionButton(Loc.T("Settings.Mcp.Token.Regenerate"), () => _ = RegenerateAsync()));
        stack.Children.Add(SettingsRows.SectionHeader(Loc.T("Settings.Mcp.Token.Title")));
        stack.Children.Add(SettingsRows.Card(
            SettingsRows.StackRow(SettingsRows.Icon(Symbol.Permissions), Loc.T("Settings.Mcp.Token.Title"), Loc.T("Settings.Mcp.Token.Detail"),
                SettingsRows.Column(tokenBox, Spaced(tokenButtons)), out _)));
        RefreshToken();

        // Client configuration
        var configButtons = ButtonRow(
            ActionButton(Loc.T("Settings.Mcp.Config.Copy"), () => CopyConfig(vsCode: false)),
            ActionButton(Loc.T("Settings.Mcp.Config.CopyVsCode"), () => CopyConfig(vsCode: true)));
        _feedback = SettingsRows.Secondary("");
        _feedback.Visibility = Visibility.Collapsed;
        _feedback.Margin = new Thickness(0, 8, 0, 0);
        stack.Children.Add(SettingsRows.Card(
            SettingsRows.StackRow(SettingsRows.Icon(Symbol.Copy), Loc.T("Settings.Mcp.Config.Title"), Loc.T("Settings.Mcp.Config.Detail"),
                SettingsRows.Column(configButtons, _feedback), out _)));

        stack.Children.Add(SettingsRows.Note(Loc.T("Settings.Mcp.Note")));
        return stack;
    }

    public override void OnShown()
    {
        _server.StatusChanged += OnStatusChanged;
        _tokens.Changed += OnTokenChanged;
        UpdateStatus();
    }

    public override void OnHidden()
    {
        _server.StatusChanged -= OnStatusChanged;
        _tokens.Changed -= OnTokenChanged;
    }

    private McpServerStatus CurrentStatus() => Ctx.Live.Mcp.Enabled ? _server.Status : McpServerStatus.Off;

    private void OnStatusChanged() => DispatcherQueue.TryEnqueue(UpdateStatus);

    private void OnTokenChanged() => DispatcherQueue.TryEnqueue(RefreshToken);

    private void UpdateStatus()
    {
        if (_statusDetail is not null)
            _statusDetail.Text = McpUiText.StatusLine(CurrentStatus());
    }

    private void RefreshToken()
    {
        if (_tokenText is null)
            return;
        _tokenText.Text = _revealed ? _tokens.Current : new string('•', 24);
        _tokenText.IsTextSelectionEnabled = _revealed;
        // A screen reader reads the token only after the user chose Show; hidden, it hears the label.
        AutomationProperties.SetName(_tokenText, _revealed ? _tokens.Current : Loc.T("Settings.Mcp.Token.Title"));
        if (_showButton?.Content is TextBlock label)
        {
            label.Text = _revealed ? Loc.T("Settings.Mcp.Token.Hide") : Loc.T("Settings.Mcp.Token.Show");
            AutomationProperties.SetName(_showButton, label.Text);
        }
    }

    private void ToggleReveal()
    {
        _revealed = !_revealed;
        RefreshToken();
    }

    private void CopyToken()
    {
        Copy(_tokens.Current);
        Say(Loc.T("Settings.Mcp.Token.Copied"));
    }

    private void CopyConfig(bool vsCode)
    {
        var port = Ctx.Live.Mcp.EffectivePort;
        Copy(vsCode ? McpUiText.VsCodeConfig(port, _tokens.Current) : McpUiText.ClientConfig(port, _tokens.Current));
        Say(Loc.T("Settings.Mcp.Config.Copied"));
    }

    private async Task RegenerateAsync()
    {
        var confirmed = await HistoryDialogs.AskAsync(Ctx.XamlRoot, Loc.T("Settings.Mcp.Token.RegenerateDialog.Title"),
            Loc.T("Settings.Mcp.Token.RegenerateDialog.Body"), Loc.T("Settings.Mcp.Token.Regenerate"));
        if (!confirmed)
            return;
        _tokens.Regenerate();
        RefreshToken();
        Say(Loc.T("Settings.Mcp.Token.Regenerated"));
    }

    private static void Copy(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    private void Say(string text)
    {
        if (_feedback is null)
            return;
        _feedback.Text = text;
        _feedback.Visibility = Visibility.Visible;
    }

    private static Button ActionButton(string label, Action click)
    {
        var button = new Button
        {
            Style = SettingsRows.StyleOf("HistoryActionButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    private static Grid ButtonRow(params Button[] buttons)
    {
        var row = new Grid { ColumnSpacing = 8 };
        for (var i = 0; i < buttons.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(buttons[i], i);
            row.Children.Add(buttons[i]);
        }
        return row;
    }

    private static FrameworkElement Spaced(FrameworkElement element)
    {
        element.Margin = new Thickness(0, 8, 0, 0);
        return element;
    }
}
