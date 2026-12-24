using Microsoft.UI.Dispatching;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Presentation.History;

/// <summary>
/// The people of the voice library (see VoicesPanel.xaml). The library may be large, so everything here that touches it runs
/// off the UI thread. What needs a question of its own (a name, forgetting, merging) is only asked for through the events: see <see cref="VoiceDialogs.ShowVoicesAsync"/>.
/// </summary>
public sealed partial class VoicesPanel : UserControl
{
    private const double RowHeight = 66;

    private readonly VoiceService _service;
    private readonly DispatcherQueueTimer _searchTimer;
    private IReadOnlyList<VoiceListItem> _people = [];
    private VoiceStatus? _status;
    private string? _message;
    private string? _touchedId;
    private int _loads;
    private int _searches;
    private int _busy;

    public VoicesPanel(VoiceService service)
    {
        _service = service;
        InitializeComponent();
        _searchTimer = DispatcherQueue.CreateTimer();
        _searchTimer.Interval = TimeSpan.FromMilliseconds(150);
        _searchTimer.IsRepeating = false;
        _searchTimer.Tick += async (_, _) => await ShowMatchesAsync();
        Loaded += (_, _) => _service.RecomputeChanged += OnRecomputeChanged;
        Unloaded += (_, _) => _service.RecomputeChanged -= OnRecomputeChanged;
    }

    /// <summary>"Give a name" / "Rename" of a person.</summary>
    public event Action<VoiceListItem>? RenameRequested;

    /// <summary>"Forget voice" of a person.</summary>
    public event Action<VoiceListItem>? ForgetRequested;

    /// <summary>Two people with alike voices were found: merge the second into the first?</summary>
    public event Action<VoicePerson, VoicePerson>? DuplicateFound;

    /// <summary>"Delete all voices" (how many there are).</summary>
    public event Action<int>? DeleteAllRequested;

    /// <summary>Height the list may take in the dialog.</summary>
    public double ListMaxHeight
    {
        get => PeopleList.MaxHeight;
        set => PeopleList.MaxHeight = value;
    }

    /// <summary>Reads the library again; the rows on the screen stay until the new ones are there.</summary>
    public async Task ReloadAsync()
    {
        var load = ++_loads;
        SetBusy(+1);
        try
        {
            var data = await Task.Run(() => VoiceList.Load(_service));
            if (load != _loads)
                return;
            (_status, _people) = (data.Status, data.Items);
            await ShowMatchesAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] The voices could not be listed: {ex.Message}");
        }
        finally
        {
            SetBusy(-1);
        }
    }

    private async Task ShowMatchesAsync()
    {
        var search = ++_searches;
        var (people, query) = (_people, SearchBox.Text);
        var found = string.IsNullOrWhiteSpace(query) ? people : await Task.Run(() => VoiceList.Search(people, query));
        if (search != _searches)
            return;
        PeopleList.ItemsSource = found;
        // The dialog keeps its height while a search makes the list shorter.
        PeopleList.MinHeight = Math.Min(people.Count * RowHeight, double.IsInfinity(PeopleList.MaxHeight) ? 0 : PeopleList.MaxHeight);
        var hasModel = _status is { ModelMissing: false };
        EmptyText.Text = Loc.T(people.Count == 0 ? "Voices.Sheet.Empty" : "Voices.Sheet.NoMatch");
        EmptyText.Visibility = hasModel && found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Refresh();

        // After a name was given the list is sorted anew: stay with the person.
        if (_touchedId is { } id && found.FirstOrDefault(p => p.Id == id) is { } touched)
            DispatcherQueue.TryEnqueue(() => PeopleList.ScrollIntoView(touched));
        _touchedId = null;
    }

    private void Refresh()
    {
        BusyBar.IsIndeterminate = _busy > 0;
        BusyBar.Visibility = _busy > 0 ? Visibility.Visible : Visibility.Collapsed;
        var running = _service.Recompute;
        var line = _status is null ? Loc.T("Voices.Sheet.Working") : VoiceUi.StatusLine(_status);
        StatusText.Text = string.Join(" ", new[] { _message, line, running is null ? null : VoiceUi.RecomputeText(running) }.Where(t => !string.IsNullOrEmpty(t)));

        var any = _people.Count > 0;
        SearchBox.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        DuplicatesButton.Visibility = _people.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        DeleteAllButton.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        ReenrolButton.Visibility = _status is { ModelMissing: false, NeedReenrol: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        ReenrolButton.IsEnabled = DuplicatesButton.IsEnabled = _busy == 0 && running is null;
    }

    private void SetBusy(int change)
    {
        _busy += change;
        Refresh();
    }

    private void OnRecomputeChanged() => DispatcherQueue.TryEnqueue(async () =>
    {
        if (_service.Recompute is null)
            await ReloadAsync();
        else
            Refresh();
    });

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void Rename_Click(object sender, RoutedEventArgs e) => Raise(sender, RenameRequested);

    private void Forget_Click(object sender, RoutedEventArgs e) => Raise(sender, ForgetRequested);

    private void Raise(object sender, Action<VoiceListItem>? requested)
    {
        if ((sender as FrameworkElement)?.DataContext is not VoiceListItem person)
            return;
        _message = null;
        _touchedId = person.Id;
        requested?.Invoke(person);
    }

    private void DeleteAll_Click(object sender, RoutedEventArgs e)
    {
        _message = null;
        DeleteAllRequested?.Invoke(_people.Count);
    }

    private async void Duplicates_Click(object sender, RoutedEventArgs e)
    {
        _message = null;
        SetBusy(+1);
        try
        {
            var pair = await Task.Run(() => VoiceList.FindDuplicate(_service));
            if (pair is { } found)
                DuplicateFound?.Invoke(found.Keep, found.Drop);
            else
                _message = Loc.T("Voices.Duplicates.None");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] The voices could not be compared: {ex.Message}");
        }
        finally
        {
            SetBusy(-1);
        }
    }

    private async void Reenrol_Click(object sender, RoutedEventArgs e)
    {
        _message = null;
        SetBusy(+1);
        try
        {
            var report = await Task.Run(() => _service.Reenrol());
            _message = VoiceUi.ReenrolText(report);
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] The voices could not be computed again: {ex.Message}");
        }
        finally
        {
            SetBusy(-1);
        }
    }
}
