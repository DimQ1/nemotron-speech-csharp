using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Services;

/// <summary>
/// What the user decided by hand about the speaker models: a model deleted on purpose (<see cref="SetDeclined"/> true) is never downloaded
/// automatically again; starting its download by hand lifts the choice. Kept in <c>History.Speakers.DeclinedModels</c>.
/// </summary>
public interface ISpeakerModelChoices
{
    bool IsDeclined(string id);

    void SetDeclined(string id, bool declined);
}

/// <summary>No choices kept (tests, a host without settings): nothing is ever declined.</summary>
public sealed class NoSpeakerModelChoices : ISpeakerModelChoices
{
    public static NoSpeakerModelChoices Instance { get; } = new();

    public bool IsDeclined(string id) => false;

    public void SetDeclined(string id, bool declined)
    {
    }
}

/// <summary><see cref="ISpeakerModelChoices"/> over <see cref="SettingsStore"/> (<c>History.Speakers.DeclinedModels</c>; the write is queued).</summary>
public sealed class SettingsSpeakerModelChoices(SettingsStore settings) : ISpeakerModelChoices
{
    public bool IsDeclined(string id) =>
        settings.Current.History.Speakers.DeclinedModels.Contains(id, StringComparer.OrdinalIgnoreCase);

    public void SetDeclined(string id, bool declined)
    {
        if (IsDeclined(id) == declined)
            return;
        settings.Post(s =>
        {
            var list = s.History.Speakers.DeclinedModels;
            list.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            if (declined)
                list.Add(id);
        }, ex => Console.WriteLine($"[VoiceType.Uno] Model choice could not be saved: {ex.Message}"));
    }
}

/// <summary>One model the app fetches on its own.</summary>
/// <param name="Id">The key of <see cref="ISpeakerModelChoices"/> (<c>diarization</c> or a voice model id).</param>
/// <param name="IsWanted">False while the app has no use for the model (a voice model that is neither the default nor chosen); null = always wanted.</param>
public sealed record AutoModelItem(string Id, Func<bool> IsAvailable, Func<bool> IsDownloading, Action StartAutomatic, Func<bool>? IsWanted = null)
{
    /// <summary>One round would start it, unless the user declined it.</summary>
    public bool IsMissing => IsWanted?.Invoke() != false && !IsAvailable() && !IsDownloading();
}

/// <summary>
/// Downloads the small speaker models in the background, without a question: the diarizer (INT8) and the voice model the app uses (the default of the
/// device: ReDimNet2+, on a phone ReDimNet2 b3; or the one chosen in Settings). A short while after start, and again later after a failure, whatever is missing, not downloading and not declined by the user
/// goes into the shared downloader (resume, size and SHA-256 check, atomic install). It never shows a dialog; progress is the quiet status of the
/// model lists. The app works without any of them, so a failure is only retried.
/// </summary>
public sealed class SpeakerModelAutoDownloader : IDisposable
{
    /// <summary>Wait after start, so the window and the recognizer come first.</summary>
    public static readonly TimeSpan DefaultStartDelay = TimeSpan.FromSeconds(20);

    /// <summary>Waits between the later rounds: a failed or interrupted download is tried again after these, the last one repeats.</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays =
        [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6)];

    private readonly IReadOnlyList<AutoModelItem> _items;
    private readonly ISpeakerModelChoices _choices;
    private readonly TimeSpan _startDelay;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public SpeakerModelAutoDownloader(
        IReadOnlyList<AutoModelItem> items, ISpeakerModelChoices choices, TimeSpan? startDelay = null, IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        _items = items ?? throw new ArgumentNullException(nameof(items));
        _choices = choices ?? throw new ArgumentNullException(nameof(choices));
        _startDelay = startDelay ?? DefaultStartDelay;
        _retryDelays = retryDelays is { Count: > 0 } ? retryDelays : DefaultRetryDelays;
    }

    /// <summary>
    /// The models of this platform. A phone gets the diarizer and ReDimNet2 b3 (the History speaker detection and "Remember voices" run on a phone offline,
    /// with these two); the larger voice models are not offered there. Of the voice models only the one in use is fetched: a model that is on the disk
    /// already stays, one that nobody chose is not downloaded.
    /// </summary>
    public static SpeakerModelAutoDownloader ForServices(
        IDiarizationModelService diarization, IVoiceModelService voices, ISpeakerModelChoices choices, bool isPhone,
        TimeSpan? startDelay = null, IReadOnlyList<TimeSpan>? retryDelays = null) =>
        new(Items(diarization, voices, isPhone), choices, startDelay, retryDelays);

    public static IReadOnlyList<AutoModelItem> Items(IDiarizationModelService diarization, IVoiceModelService voices, bool isPhone)
    {
        var items = new List<AutoModelItem>();
        var diarizer = DiarizationModelCatalog.ForDevice(isPhone).FirstOrDefault(m => m.IsRecommended);
        if (diarizer is not null)
        {
            items.Add(new AutoModelItem(DiarizationModelService.DeclinedKey,
                () => diarization.IsModelAvailable,
                () => diarization.StateOf(diarizer) == DiarizationModelState.Downloading,
                () => diarization.StartAutomaticDownload(diarizer)));
        }
        foreach (var model in voices.Models.Where(m => !isPhone || m.PhoneSupported))
        {
            var captured = model;
            items.Add(new AutoModelItem(captured.Id,
                () => voices.StateOf(captured) is VoiceModelState.Installed or VoiceModelState.Active,
                () => voices.StateOf(captured) == VoiceModelState.Downloading,
                () => voices.StartAutomaticDownload(captured),
                () => voices.Selected.Id == captured.Id));
        }
        return items;
    }

    /// <summary>The models that one round would start now.</summary>
    public IReadOnlyList<string> Missing() =>
        _items.Where(i => i.IsMissing && !_choices.IsDeclined(i.Id)).Select(i => i.Id).ToList();

    /// <summary>One round: starts every missing model that the user did not decline. Returns the ids started.</summary>
    public IReadOnlyList<string> RunOnce()
    {
        var started = new List<string>();
        foreach (var item in _items)
        {
            if (!item.IsMissing || _choices.IsDeclined(item.Id))
                continue;
            try
            {
                item.StartAutomatic();
                started.Add(item.Id);
            }
            catch (Exception ex)
            {
                // Never a dialog and never a crash: the next round tries again.
                Console.WriteLine($"[VoiceType.Uno] Automatic model download '{item.Id}' did not start: {ex.Message}");
            }
        }
        return started;
    }

    /// <summary>Starts the background loop (once): the first round after the start delay, then while something is still missing.</summary>
    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    private async Task LoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_startDelay, token).ConfigureAwait(false);
            for (var round = 0; ; round++)
            {
                RunOnce();
                // After a round wait; a download that failed leaves its model missing, and a later round starts it again.
                await Task.Delay(_retryDelays[Math.Min(round, _retryDelays.Count - 1)], token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
    }
}
