using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>A running recomputation of the voices: how many people are done, of how many.</summary>
public sealed record VoiceRecomputeState(int Done, int Total);

/// <summary>
/// Vectors of different models cannot be compared. When the voice model changes, the voices of everybody are computed again from the recordings History still keeps
/// the audio of (<see cref="VoiceUpkeep"/> starts it). Somebody without such a recording stays with the old vectors: they are recognised with the old model while it is
/// installed (<see cref="IdentifyRun"/>), and then get a vector of the new one.
/// </summary>
public sealed partial class VoiceService
{
    /// <summary>Recordings one person is computed from at most: the ones the library learned from first, then the newest.</summary>
    public const int MaxRecomputeRecordings = 4;

    private readonly HashSet<string> _notRecomputable = new(StringComparer.Ordinal);
    private volatile VoiceRecomputeState? _recompute;

    /// <summary>The running recomputation, or null.</summary>
    public VoiceRecomputeState? Recompute => _recompute;

    /// <summary><see cref="Recompute"/> moved (any thread).</summary>
    public event Action? RecomputeChanged;

    /// <summary>People whose vectors are of another model and were not tried in vain since the app started.</summary>
    public bool NeedsRecompute =>
        IsEnabled && !Library.IsReadOnly && _embedders.ActiveProfile is { } model && Library.NeedingReenrol(model.Space).Any(p => !Failed(p.Id, model.Space));

    private bool Failed(string personId, string space)
    {
        lock (_notRecomputable)
            return _notRecomputable.Contains(personId + "|" + space);
    }

    /// <summary>
    /// Makes the people whose vectors are of another model usable again: their vectors are computed with the model now in use from the recordings that have the audio and
    /// a speaker linked to them (<see cref="SpeakerPersonInfo.VoiceId"/>). Other work on the library goes on in between.
    /// </summary>
    /// <param name="retryFailed">Also those for whom it did not work since the app started (the user asked for it).</param>
    public VoiceReenrolReport Reenrol(
        string? libraryPersonId = null, IProgress<double>? progress = null, CancellationToken cancellationToken = default, bool retryFailed = true)
    {
        var nothing = new VoiceReenrolReport(0, 0, 0, 0);
        if (_embedders.ActiveProfile is not { } model || !IsEnabled || Library.IsReadOnly)
            return nothing;
        var targets = Library.NeedingReenrol(model.Space)
            .Where(p => (libraryPersonId is null || p.Id == libraryPersonId) && (retryFailed || !Failed(p.Id, model.Space)))
            .OrderByDescending(p => p.IsNamed).ThenByDescending(p => p.HeardAt ?? p.UpdatedAt).Select(p => p.Id).ToList();
        if (targets.Count == 0)
            return nothing;

        int people = 0, recordings = 0, noAudio = 0, failed = 0, done = 0;
        Report(new VoiceRecomputeState(0, targets.Count));
        try
        {
            using var embedder = _embedders.Create();
            if (embedder is null || embedder.Profile.Space != model.Space)
                return nothing;
            var entries = _store.LoadAll().Recordings;
            foreach (var id in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsEnabled || _embedders.ActiveProfile?.Space != model.Space)
                    break; // switched again: the next round starts over
                lock (_work)
                {
                    var gained = Library.Find(id) is { } person ? RecomputePerson(person, entries, embedder, ref noAudio, ref failed, cancellationToken) : 0;
                    recordings += gained;
                    if (gained > 0)
                        people++;
                    lock (_notRecomputable)
                    {
                        if (gained > 0)
                            _notRecomputable.Remove(id + "|" + model.Space);
                        else
                            _notRecomputable.Add(id + "|" + model.Space);
                    }
                }
                done++;
                progress?.Report(done / (double)targets.Count);
                Report(new VoiceRecomputeState(done, targets.Count));
            }
            if (recordings > 0)
            {
                lock (_work)
                    Quietly("Alike voices were not joined", () => MergeAlikeVoices(model, everybody: true));
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Console.WriteLine($"[VoiceType.Uno] The voices were not computed again: {ex.Message}");
            failed++;
        }
        finally
        {
            Report(null);
        }
        return new VoiceReenrolReport(people, recordings, noAudio, failed);
    }

    /// <summary>Returns the number of recordings that gave a vector.</summary>
    private int RecomputePerson(
        VoicePerson target, IReadOnlyList<RecordingEntry> entries, IVoiceEmbedder embedder, ref int noAudio, ref int failed, CancellationToken cancellationToken)
    {
        var sources = target.Vectors.Select(v => v.Source).Where(s => s is not null).ToHashSet(StringComparer.Ordinal);
        var name = VoiceMath.NormalizeName(target.Name);
        // First what the library learned from, then where the user said who it is, last where only the voice was recognised (and only without the others).
        var places =
            (from e in entries
             from p in e.Manifest.Speakers?.People ?? []
             where VoiceMath.NormalizeName(p.Name) == name && (p.VoiceId == target.Id || (name.Length > 0 && sources.Contains(e.Id)))
             let rank = sources.Contains(e.Id) ? 0 : p.VoiceAuto == true ? 2 : 1
             orderby rank, e.Manifest.StartedAt descending
             select (Entry: e, PersonId: p.Id, Rank: rank)).ToList();

        var gained = 0;
        foreach (var (entry, personId, rank) in places)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (gained >= MaxRecomputeRecordings || (rank == 2 && gained > 0))
                break;
            if (!entry.Manifest.HasAudio || _store.GetAudioPath(entry.Id) is null)
            {
                noAudio++;
                continue;
            }
            try
            {
                var run = PickRun(entry.Manifest);
                var channels = run is null ? [] : ChannelsOf(entry.Manifest, run.Id, personId);
                if (channels.Count == 0)
                {
                    failed++;
                    continue;
                }
                var (status, probe, _) = EnrolProbe(entry.Id, run!.Id, personId, channels, embedder, cancellationToken);
                if (probe is not null && Library.AddVectors(target.Id, [VectorOf(probe, embedder.Profile.Space, entry.Id)]))
                    gained++;
                else if (status == VoiceEnrolStatus.NoAudio)
                    noAudio++;
                else
                    failed++;
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                Console.WriteLine($"[VoiceType.Uno] Voice of {entry.Id} was not computed again: {ex.Message}");
                failed++;
            }
        }
        return gained;
    }

    private void Report(VoiceRecomputeState? state)
    {
        _recompute = state;
        RecomputeChanged?.Invoke();
    }
}
