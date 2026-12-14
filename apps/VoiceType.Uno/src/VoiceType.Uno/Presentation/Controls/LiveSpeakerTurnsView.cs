using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Shapes;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Presentation.History;

namespace VoiceType.Uno.Presentation.Controls;

/// <summary>
/// The live transcript with speaker labels (design §10.8, mockup <c>*-live-speakers</c>): over each turn a line
/// "● Speaker 2 · 03:20" (a colour dot of the speaker's palette colour, the name, the time of the turn), below it the text;
/// the text still being recognized at the end, in the secondary colour under "Speaker in ~1 s" with a dotted circle. A turn without a
/// label (the diarizer is behind or the labels are paused) shows a dotted circle and its time only.
/// Updated in place: a snapshot arrives every ~0.1 s, so only the elements that changed are touched.
/// </summary>
public sealed partial class LiveSpeakerTurnsView : UserControl
{
    private readonly StackPanel _panel = new() { Spacing = 10, Padding = new Thickness(12, 8, 12, 12) };
    private readonly List<TurnElement> _turns = [];
    private readonly TurnElement _preview;
    private LiveSpeakerSnapshot? _last;
    private long _namesVersion;

    public LiveSpeakerTurnsView()
    {
        IsTabStop = false;
        Content = _panel;
        _preview = new TurnElement(this, preview: true);
        ActualThemeChanged += (_, _) => _turns.ForEach(t => t.Recolor());
        // Voice library names (opt-in) arrive while a recording runs: Show() follows the namer and redraws the headers when they change.
        Unloaded += (_, _) =>
        {
            if (_subscribed is not null)
                _subscribed.Changed -= OnNamesChanged;
            _subscribed = null;
        };
    }

    private void OnNamesChanged() => DispatcherQueue?.TryEnqueue(() =>
    {
        if (_last is { } snapshot)
            Show(snapshot);
    });

    /// <summary>Draws <paramref name="snapshot"/>: reuses the elements of turns that are still there.</summary>
    public void Show(LiveSpeakerSnapshot snapshot)
    {
        _last = snapshot;
        // A new recording has a new namer: follow it, and force a redraw when the names moved.
        var names = VoiceType.Uno.Voices.LiveSpeakerNames.Current;
        if (!ReferenceEquals(_subscribed, names))
        {
            if (_subscribed is not null)
                _subscribed.Changed -= OnNamesChanged;
            _subscribed = names;
            if (names is not null)
                names.Changed += OnNamesChanged;
        }
        var version = names?.Version ?? 0;
        var force = version != _namesVersion;
        _namesVersion = version;
        var turns = snapshot.Turns;
        for (var i = 0; i < turns.Count; i++)
        {
            if (i >= _turns.Count)
            {
                var element = new TurnElement(this, preview: false);
                _turns.Add(element);
                _panel.Children.Insert(i, element.Root);
            }
            _turns[i].Update(turns[i], force);
        }
        while (_turns.Count > turns.Count)
        {
            _panel.Children.Remove(_turns[^1].Root);
            _turns.RemoveAt(_turns.Count - 1);
        }

        var hasPreview = snapshot.Preview.Length > 0;
        if (hasPreview)
            _preview.UpdatePreview(snapshot.Preview);
        var attached = _panel.Children.Contains(_preview.Root);
        if (hasPreview && !attached)
            _panel.Children.Add(_preview.Root);
        else if (!hasPreview && attached)
            _panel.Children.Remove(_preview.Root);
    }

    /// <summary>One turn: the header line and the text.</summary>
    private VoiceType.Uno.Voices.ILiveSpeakerNames? _subscribed;

    private sealed class TurnElement
    {
        private readonly SpeakerSwatch _dot = new() { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center };
        private readonly SpeakerSwatch _dot2 = new() { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        private readonly Ellipse _dotted = new()
        {
            Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center,
            StrokeThickness = 1.2, StrokeDashArray = [2, 2],
            Stroke = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };
        private readonly TextBlock _title = new()
        {
            FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };
        private readonly TextBlock _body = new() { FontSize = 15, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        private LiveSpeakerTurn? _shown;

        public TurnElement(LiveSpeakerTurnsView owner, bool preview)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            header.Children.Add(_dot);
            header.Children.Add(_dot2);
            header.Children.Add(_dotted);
            header.Children.Add(_title);
            Root = new StackPanel { Spacing = 2, Children = { header, _body } };
            if (preview)
            {
                _body.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
                _dot.Visibility = Visibility.Collapsed;
            }
        }

        public StackPanel Root { get; }

        public void Update(LiveSpeakerTurn turn, bool force = false)
        {
            if (_shown == turn && !force)
                return;
            _shown = turn;
            var labelled = turn.IsLabelled;
            _dot.Visibility = labelled ? Visibility.Visible : Visibility.Collapsed;
            _dotted.Visibility = labelled ? Visibility.Collapsed : Visibility.Visible;
            if (labelled)
                _dot.ColorIndex = turn.Color;
            // Two speakers at once: two dots AND both names with a word for it, so the state does not rest on colour alone.
            _dot2.Visibility = turn.HasOverlap ? Visibility.Visible : Visibility.Collapsed;
            if (turn.HasOverlap)
                _dot2.ColorIndex = turn.OtherColor;
            static string DefaultName(int number) => Loc.F("Speakers.Directory.DefaultName", number.ToString(Loc.Culture));
            // The voice library's name when the channel is recognised ("Anna", or "Speaker 2 · Anna?" while it is only a suggestion).
            static string SpeakerName(int channel, int number) => VoiceType.Uno.Voices.LiveSpeakerNames.Label(channel) switch
            {
                { IsSuggestion: false } label => label.Name,
                { } label => Loc.F("Main.Speakers.MaybeName", DefaultName(number), label.Name),
                _ => DefaultName(number),
            };
            var name = labelled
                ? (turn.HasOverlap
                    ? Loc.F("Main.Speakers.Overlap", SpeakerName(turn.Channel, turn.Number), SpeakerName(turn.OtherChannel, turn.OtherNumber))
                    : SpeakerName(turn.Channel, turn.Number))
                : turn.IsPending ? Loc.T("Main.Speakers.Pending") : "";
            _title.Text = name.Length == 0 ? turn.Stamp : $"{name} · {turn.Stamp}";
            _body.Text = turn.Text;
            AutomationProperties.SetName(Root, $"{_title.Text}: {turn.Text}");
        }

        public void UpdatePreview(string text)
        {
            _dotted.Visibility = Visibility.Visible;
            _title.Text = Loc.T("Main.Speakers.Pending");
            _body.Text = text;
            AutomationProperties.SetName(Root, $"{_title.Text}: {text}");
        }

        public void Recolor()
        {
            if (_shown is { IsLabelled: true } turn)
            {
                _dot.ColorIndex = turn.Color;
                if (turn.HasOverlap)
                    _dot2.ColorIndex = turn.OtherColor;
            }
        }
    }
}
