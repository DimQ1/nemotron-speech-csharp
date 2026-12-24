using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>What the live screen shows for a speaker channel instead of "Speaker N".</summary>
/// <param name="Name">The library name, or "Voice 12" for an unfamiliar person who is remembered under a number.</param>
/// <param name="IsSuggestion">Shown as a question ("Anna?"): the match is not firm yet.</param>
public sealed record LiveSpeakerLabel(string Name, bool IsSuggestion);

/// <summary>
/// The small interface the live view calls: a speaker CHANNEL (the diarizer's stable channel, <c>LiveSpeakerTurn.Channel</c>) to a name, or
/// null to keep "Speaker N". Everything else about voices stays out of the live code.
/// </summary>
public interface ILiveSpeakerNames
{
    LiveSpeakerLabel? NameOf(int channel);

    /// <summary>Changes whenever any label changes; the view redraws when it moves.</summary>
    long Version { get; }

    /// <summary>A label changed (any thread).</summary>
    event Action? Changed;
}

/// <summary>The names the running recording shows; set by the app when a recording starts, null otherwise.</summary>
public static class LiveSpeakerNames
{
    private static volatile ILiveSpeakerNames? s_current;

    public static ILiveSpeakerNames? Current
    {
        get => s_current;
        set => s_current = value;
    }

    /// <summary>The name for a channel, else the default "Speaker N" text built by <paramref name="fallback"/>.</summary>
    public static string Display(int channel, int number, Func<int, string> fallback) =>
        s_current?.NameOf(channel) is { IsSuggestion: false } label ? label.Name : fallback(number);

    /// <summary>The label of a channel, or null.</summary>
    public static LiveSpeakerLabel? Label(int channel) => s_current?.NameOf(channel);
}

/// <summary>One channel's outcome at the end of a recording, for storing in the saved run.</summary>
public sealed record LiveVoiceResult(int Channel, string VoiceId, VoiceMatchState State, double Score, double Seconds);

/// <summary>
/// Phase 3 of the spike (8.3): names the speaker channels of a running recording from the voice library. Fed by the live embedding
/// probe (one window of a channel's exclusive speech per second); keeps the last few window vectors of every channel, scores them with
/// the model's rule and gives names UNIQUELY (Hungarian). Hysteresis: a name needs two consecutive agreeing evaluations and at least
/// <see cref="SpeakerThresholdRule.MinAcceptSeconds"/> of speech; it is sticky and is dropped only after three consecutive evaluations
/// below the same-name threshold; another person must win two evaluations to replace it. Audio never reaches this class: vectors only.
/// Thread-safe.
/// </summary>
public sealed class LiveVoiceNamer : ILiveSpeakerNames
{
    /// <summary>Window vectors kept per channel (about 8 s of distinct speech at one window per second of speech).</summary>
    public const int MaxWindows = 6;

    /// <summary>Speech the probe length is capped at (longer speech is not measured: spike 11.6).</summary>
    public const double MaxProbeSeconds = 8;

    /// <summary>A channel whose name is settled is checked again after so much new speech; the one of somebody unknown after <see cref="UnknownCheckSeconds"/>.</summary>
    public const double SettledCheckSeconds = 8;
    public const double UnknownCheckSeconds = 5;

    // Close rounds: at the start of a channel, when a new name has to be confirmed, and when the voice stops fitting the name.
    private const int StartRounds = 7;
    private const int ConfirmingRounds = 2;
    private const int DoubtRounds = 4;

    private const int ConfirmRounds = 2;
    private const int DropRounds = 3;

    private readonly IReadOnlyList<VoicePerson> _library;
    private readonly SpeakerModelProfile _profile;
    private readonly string? _language;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, ChannelState> _channels = [];
    private long _version;

    /// <param name="library">A snapshot of the library at the start of the recording.</param>
    /// <param name="profile">The model that makes the vectors (its space and rule).</param>
    /// <param name="language">The recognition language of the recording (ru, en, auto, null): picks the rule's accept line of that language.</param>
    public LiveVoiceNamer(IReadOnlyList<VoicePerson> library, SpeakerModelProfile profile, string? language = null)
    {
        _library = library.Where(p => p.Vectors.Exists(v => v.Space == profile.Space)).ToList();
        _profile = profile;
        _language = language;
    }

    public long Version
    {
        get { lock (_gate) return _version; }
    }

    public event Action? Changed;

    private sealed class ChannelState
    {
        public readonly List<float[]> Windows = [];
        public double Seconds;
        public int CloseRounds = StartRounds;
        public string? Named;          // sticky named library person
        public double NamedScore;
        public string? Candidate;      // what the last evaluations pointed at
        public int CandidateRounds;
        public int BelowRounds;
        public string? Suggested;
        public double SuggestedScore;
    }

    /// <summary>
    /// A new window vector of <paramref name="channel"/> (unit vector from the live probe) and the seconds of NEW exclusive speech since the
    /// last one. Never throws.
    /// </summary>
    public void OnWindow(int channel, float[] vector, double freshSeconds)
    {
        bool changed;
        lock (_gate)
        {
            if (!_channels.TryGetValue(channel, out var state))
                _channels[channel] = state = new ChannelState();
            state.Windows.Add(vector);
            if (state.Windows.Count > MaxWindows)
                state.Windows.RemoveAt(0);
            // Of speech that passed between two checks only one window was looked at.
            state.Seconds = Math.Min(MaxProbeSeconds, state.Seconds + Math.Clamp(freshSeconds, 0, LiveChannelEmbeddingProbe.WindowSeconds));
            if (state.CloseRounds > 0)
                state.CloseRounds--;
            changed = Evaluate();
            if (changed)
                _version++;
        }
        if (changed)
            Changed?.Invoke();
    }

    /// <summary>
    /// New speech of a channel after which another window is worth its cost: every second at the start (a name appears after about 4 s of speech), then only a check
    /// from time to time; back to close rounds as soon as something does not fit. Measured: 3 windows without overlap name as well as 6 overlapping ones
    /// (docs/research/asr/redimnet2-voices.md).
    /// </summary>
    public double FreshSecondsNeeded(int channel)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(channel, out var state))
                return _profile.Thresholds.MinSuggestSeconds; // less speech cannot even be suggested
            if (state.CloseRounds > 0)
                return state.Seconds < _profile.Thresholds.MinAcceptSeconds + 1 ? 1 : 1.5;
            return state.Named is null ? UnknownCheckSeconds : SettledCheckSeconds;
        }
    }

    private bool Evaluate()
    {
        var rule = _profile.Thresholds;
        var before = Snapshot();

        // Held names first: sticky unless three rounds below the same-name threshold.
        foreach (var (_, state) in _channels)
        {
            if (state.Named is null || Probe(state) is not { } probe)
                continue;
            var held = _library.FirstOrDefault(p => p.Id == state.Named);
            var own = held is null ? null : VoiceMatcher.Score(probe, held, _profile);
            // The mean of the last windows follows a change of the person slowly; the newest window alone is enough to look closer.
            if (state.BelowRounds == 0 && state.CloseRounds == 0 && held is not null
                && VoiceMatcher.Score(probe with { Centroid = state.Windows[^1] }, held, _profile) < rule.SameName(0))
                state.CloseRounds = DoubtRounds;
            if (own is null || own < rule.SameName(SpeakerThresholdRule.LongEnrolmentSeconds))
            {
                state.CloseRounds = Math.Max(state.CloseRounds, DoubtRounds);
                if (++state.BelowRounds >= DropRounds)
                {
                    state.Named = null;
                    state.BelowRounds = 0;
                }
            }
            else
            {
                state.BelowRounds = 0;
                state.NamedScore = own.Value;
            }
        }

        var takenIds = _channels.Values.Where(s => s.Named is not null).Select(s => s.Named!).ToHashSet();

        // Everything else is matched together so two channels never get the same person.
        var open = _channels.Where(kv => kv.Value.Named is null || ReplaceCandidate(kv.Value)).ToList();
        var probes = open.Select(kv => (kv, Probe: Probe(kv.Value))).Where(x => x.Probe is not null).ToList();
        if (probes.Count > 0 && _library.Count > 0)
        {
            var matches = VoiceMatcher.Identify(probes.Select(x => x.Probe!).ToList(), _library, _profile, null, _language, takenIds);
            for (var i = 0; i < probes.Count; i++)
                Apply(probes[i].kv.Value, matches[i]);
        }
        return !before.SequenceEqual(Snapshot());
    }

    // A named channel looks at a challenger only while it is shown below its own best.
    private static bool ReplaceCandidate(ChannelState s) => s.Named is not null && s.BelowRounds > 0;

    private static void Apply(ChannelState s, VoiceMatch m)
    {
        if (m is { State: VoiceMatchState.Named, PersonId: { } id } && id != s.Named)
        {
            // A firm match for somebody new: two agreeing rounds make it the name (a held name is replaced the same way).
            s.CandidateRounds = s.Candidate == id ? s.CandidateRounds + 1 : 1;
            s.Candidate = id;
            if (s.CandidateRounds >= ConfirmRounds)
            {
                s.Named = id;
                s.NamedScore = m.Score;
                s.BelowRounds = 0;
                s.Suggested = null;
                s.Candidate = null;
                s.CandidateRounds = 0;
            }
            else if (s.Named is null)
            {
                s.CloseRounds = Math.Max(s.CloseRounds, ConfirmingRounds);
                s.Suggested = id;   // shown as a question until the second round agrees
                s.SuggestedScore = m.Score;
            }
            return;
        }
        s.Candidate = null;
        s.CandidateRounds = 0;
        if (s.Named is not null)
            return;
        if (m is { State: VoiceMatchState.Suggested, PersonId: { } suggested })
        {
            s.Suggested = suggested;
            s.SuggestedScore = m.Score;
        }
        else
        {
            s.Suggested = null;
        }
    }

    private VoiceProbe? Probe(ChannelState state)
    {
        var centroid = VoiceMath.Centroid(state.Windows.Select(w => (w, 1.0)));
        return centroid is null ? null : new VoiceProbe("", centroid, state.Seconds, state.Windows.Count);
    }

    private List<(int, string?, bool)> Snapshot() =>
        _channels.OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value.Named ?? kv.Value.Suggested, kv.Value.Named is null)).ToList();

    public LiveSpeakerLabel? NameOf(int channel)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(channel, out var state))
                return null;
            var id = state.Named ?? state.Suggested;
            var person = id is null ? null : _library.FirstOrDefault(p => p.Id == id);
            if (person is null)
                return null;
            // "Voice 12?" says nothing to anybody: a number is shown when it is sure.
            return person.IsNamed ? new LiveSpeakerLabel(person.Name, state.Named is null)
                : state.Named is not null && person.Number is { } number ? new LiveSpeakerLabel(VoiceType.Uno.History.SpeakerDirectory.VoiceName(number), false)
                : null;
        }
    }

    /// <summary>The outcome per channel for the saved run (named, numbered and suggested ones only).</summary>
    public IReadOnlyList<LiveVoiceResult> Results()
    {
        lock (_gate)
        {
            var results = new List<LiveVoiceResult>();
            foreach (var (channel, state) in _channels.OrderBy(kv => kv.Key))
            {
                if (state.Named is { } named)
                    results.Add(new LiveVoiceResult(channel, named, VoiceMatchState.Named, state.NamedScore, state.Seconds));
                else if (state.Suggested is { } suggested)
                    results.Add(new LiveVoiceResult(channel, suggested, VoiceMatchState.Suggested, state.SuggestedScore, state.Seconds));
            }
            return results;
        }
    }
}
