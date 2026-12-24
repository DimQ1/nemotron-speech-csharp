namespace VoiceType.Uno.Meetings;

/// <summary>A catalog program and what its audio streams do now.</summary>
public sealed record ProgramActivity(MeetingProgram Program, bool Capturing, bool Playing);

public sealed record MeetingTimings
{
    /// <summary>A meeting program holds the microphone this long before it counts.</summary>
    public TimeSpan MeetingOn { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>A messenger or browser records AND plays this long before it counts.</summary>
    public TimeSpan TwoWayOn { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>A pause inside the two above that does not start them again.</summary>
    public TimeSpan Gap { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>A candidate that never qualified (web dictation) is given up after this.</summary>
    public TimeSpan CandidateLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Neither capture nor playback for this long: the call is over.</summary>
    public TimeSpan Ended { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Capture gone while playback goes on, or silence, for this long: ask.</summary>
    public TimeSpan StillThere { get; init; } = TimeSpan.FromMinutes(10);
}

public enum MeetingStage
{
    Idle,
    /// <summary>A program turned the microphone on; not yet sure it is a call.</summary>
    Candidate,
    /// <summary>The user was asked.</summary>
    Offered,
    /// <summary>A recording was asked for.</summary>
    Recording,
}

public enum MeetingActionKind
{
    /// <summary>Keep the sound in memory from now on.</summary>
    StartCapture,
    /// <summary>Erase the kept sound.</summary>
    Discard,
    Offer,
    WithdrawOffer,
    StartRecording,
    AskStillThere,
    StopRecording,
    /// <summary>Erase the kept sound that is older than <see cref="MeetingAction.Keep"/>.</summary>
    Trim,
}

public sealed record MeetingAction(MeetingActionKind Kind, MeetingProgram? Program = null, TimeSpan Keep = default);

/// <summary>
/// Decides when a call starts and ends (design voicetype-uno-meetings §5). Pure: it is fed snapshots of program activity and
/// user answers, reads the time from a <see cref="TimeProvider"/> and returns what to do. Not thread safe: one owner calls it.
/// </summary>
public sealed class MeetingDetector
{
    private readonly TimeProvider _time;
    private readonly MeetingTimings _timings;
    private readonly Func<MeetingSettings> _settings;

    private Dictionary<string, ProgramActivity> _now = [];
    private readonly Dictionary<string, DateTimeOffset?> _suppressed = []; // key -> when it fell silent
    private readonly HashSet<string> _meeting = [];                        // programs of the running recording
    private readonly Dictionary<string, Held> _held = [];                  // who holds the microphone, since when
    private MeetingProgram? _program;
    private DateTimeOffset _since, _qualifiedSince, _lastQualified, _lastAudio, _lastCapture, _lastSound;
    private bool _qualifying, _owned, _asked, _busy;

    public MeetingDetector(Func<MeetingSettings> settings, TimeProvider? time = null, MeetingTimings? timings = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _time = time ?? TimeProvider.System;
        _timings = timings ?? new MeetingTimings();
    }

    public MeetingStage Stage { get; private set; }

    /// <summary>The program of the candidate, offer or recording.</summary>
    public MeetingProgram? Program => _program;

    /// <summary>The current snapshot; time-only changes come in through <see cref="Tick"/>.</summary>
    public IReadOnlyList<MeetingAction> Update(IReadOnlyList<ProgramActivity> programs)
    {
        _now = programs.ToDictionary(p => p.Program.Key);
        return Tick();
    }

    public IReadOnlyList<MeetingAction> Tick()
    {
        var actions = new List<MeetingAction>();
        var now = _time.GetUtcNow();
        ReleaseSuppressed(now);
        TrackHeld(now);
        var settings = _settings();

        switch (Stage)
        {
            case MeetingStage.Idle:
                if (_busy)
                    break;
                var found = _now.Values.FirstOrDefault(a => a.Capturing && !_suppressed.ContainsKey(a.Program.Key)
                    && settings.ModeFor(a.Program) != MeetingMode.Off);
                if (found is null)
                    break;
                Stage = MeetingStage.Candidate;
                _program = found.Program;
                _since = _lastAudio = now;
                _qualifying = false;
                actions.Add(new(MeetingActionKind.StartCapture, _program));
                Advance(actions, settings, now);
                break;

            case MeetingStage.Candidate:
                Advance(actions, settings, now);
                break;

            case MeetingStage.Offered:
                if (Successor(settings, now, offered: true) is { } next)
                    PassOffer(actions, settings, next, now);
                else if (settings.ModeFor(_program!) == MeetingMode.Off || IsOver(now))
                    Drop(actions, withdraw: true);
                break;

            case MeetingStage.Recording:
                Follow(actions, settings, now);
                break;
        }

        return actions;
    }

    /// <summary>The user chose Record.</summary>
    public IReadOnlyList<MeetingAction> Accept()
    {
        if (Stage != MeetingStage.Offered)
            return [];
        var actions = new List<MeetingAction> { new(MeetingActionKind.WithdrawOffer, _program) };
        Begin(actions, _time.GetUtcNow());
        return actions;
    }

    /// <summary>"Not now" (and "Never": the caller saves the setting): nothing more is asked for this call.</summary>
    public IReadOnlyList<MeetingAction> Decline()
    {
        var actions = new List<MeetingAction>();
        if (Stage is MeetingStage.Offered or MeetingStage.Candidate)
        {
            _suppressed[_program!.Key] = null;
            Drop(actions, withdraw: Stage == MeetingStage.Offered);
        }
        return actions;
    }

    /// <summary>A recording the feature did not start is running (true) or has ended (false). Nothing is offered meanwhile.</summary>
    public IReadOnlyList<MeetingAction> SetBusy(bool busy)
    {
        _busy = busy;
        var actions = new List<MeetingAction>();
        if (busy && Stage is MeetingStage.Candidate or MeetingStage.Offered)
        {
            _suppressed[_program!.Key] = null;
            Drop(actions, withdraw: Stage == MeetingStage.Offered);
        }
        return actions;
    }

    /// <summary>The user paused, typed or changed the source: the recording is theirs now and is never stopped from here.</summary>
    public void UserTookOver() => _owned = false;

    /// <summary>The recording ended for any reason (stopped by the user, by us, or it failed). The same call is not offered again.</summary>
    public void RecordingEnded()
    {
        if (Stage != MeetingStage.Recording)
            return;
        foreach (var key in _meeting)
            _suppressed[key] = null;
        Reset();
    }

    /// <summary>The recording's own inputs carry sound now.</summary>
    public void SoundHeard() => _lastSound = _time.GetUtcNow();

    /// <summary>The feature was switched off, or the computer goes to sleep.</summary>
    public IReadOnlyList<MeetingAction> Shutdown()
    {
        var actions = new List<MeetingAction>();
        if (Stage == MeetingStage.Recording && _owned)
            actions.Add(new(MeetingActionKind.StopRecording, _program));
        else if (Stage is MeetingStage.Candidate or MeetingStage.Offered)
            Drop(actions, withdraw: Stage == MeetingStage.Offered);
        Reset();
        return actions;
    }

    private void Advance(List<MeetingAction> actions, MeetingSettings settings, DateTimeOffset now)
    {
        var mode = settings.ModeFor(_program!);
        var activity = _now.GetValueOrDefault(_program!.Key);
        var twoWay = _program.Class != MeetingProgramClass.Meeting;
        var qualifies = activity is not null && Qualifies(activity);
        if (activity is { Capturing: true })
            _lastAudio = now;

        if (qualifies)
        {
            if (!_qualifying)
            {
                _qualifying = true;
                _qualifiedSince = now;
            }
            _lastQualified = now;
        }
        else if (_qualifying && now - _lastQualified > _timings.Gap)
        {
            _qualifying = false;
        }

        // A candidate that is not becoming a call (web dictation) does not stand in the way of a program that is.
        if ((!_qualifying || mode == MeetingMode.Off) && Successor(settings, now, offered: false) is { } next)
        {
            PassTo(actions, next, now);
            Advance(actions, settings, now);
            return;
        }

        if (mode == MeetingMode.Off)
        {
            Drop(actions, withdraw: false);
        }
        else if (qualifies && now - _qualifiedSince >= (twoWay ? _timings.TwoWayOn : _timings.MeetingOn))
        {
            if (mode == MeetingMode.Auto)
            {
                Begin(actions, now);
            }
            else
            {
                Stage = MeetingStage.Offered;
                actions.Add(new(MeetingActionKind.Offer, _program));
            }
        }
        else if (now - _lastAudio > _timings.Gap)
        {
            Drop(actions, withdraw: false); // a false start: the microphone was released early
        }
        else if (now - _since > _timings.CandidateLimit)
        {
            _suppressed[_program.Key] = null;
            Drop(actions, withdraw: false);
        }
    }

    private static bool Qualifies(ProgramActivity a) =>
        a.Capturing && (a.Program.Class == MeetingProgramClass.Meeting || a.Playing);

    private static TimeSpan OnTime(MeetingTimings timings, MeetingProgram program) =>
        program.Class == MeetingProgramClass.Meeting ? timings.MeetingOn : timings.TwoWayOn;

    private void TrackHeld(DateTimeOffset now)
    {
        foreach (var (key, a) in _now)
        {
            if (!a.Capturing)
                continue;
            var held = _held.TryGetValue(key, out var known) ? known : new Held(now, now, null, now);
            held = held with { Seen = now };
            if (Qualifies(a))
                held = held with { Qualified = held.Qualified ?? now, LastQualified = now };
            _held[key] = held;
        }

        foreach (var (key, held) in _held.ToList())
        {
            if (now - held.Seen > _timings.Gap)
                _held.Remove(key);
            else if (now - held.LastQualified > _timings.Gap)
                _held[key] = held with { Qualified = null };
        }
    }

    /// <summary>
    /// Another allowed program that takes over the current one: it qualifies now; for an offer it has also done so long
    /// enough, and is a meeting program while the offered one is not, or the offered one gave up the microphone.
    /// Meeting programs first.
    /// </summary>
    private MeetingProgram? Successor(MeetingSettings settings, DateTimeOffset now, bool offered)
    {
        var released = _now.GetValueOrDefault(_program!.Key) is not { Capturing: true };
        return _now.Values
            .Where(a => a.Program.Key != _program.Key && Qualifies(a) && !_suppressed.ContainsKey(a.Program.Key)
                && settings.ModeFor(a.Program) != MeetingMode.Off)
            .Where(a => !offered
                || (_held.TryGetValue(a.Program.Key, out var held) && held.Qualified is { } since
                    && now - since >= OnTime(_timings, a.Program)
                    && (released || (a.Program.Class == MeetingProgramClass.Meeting && _program.Class != MeetingProgramClass.Meeting))))
            .OrderBy(a => a.Program.Class == MeetingProgramClass.Meeting ? 0 : 1)
            .Select(a => a.Program)
            .FirstOrDefault();
    }

    /// <summary>
    /// The early buffer goes on to <paramref name="next"/>. When the program it was kept for has released all audio, only
    /// what was recorded since <paramref name="next"/> took the microphone stays: a call that ended unanswered is erased.
    /// </summary>
    private void PassTo(List<MeetingAction> actions, MeetingProgram next, DateTimeOffset now)
    {
        var old = _now.GetValueOrDefault(_program!.Key);
        if (old is not { Capturing: true } && old is not { Playing: true } && _held.TryGetValue(next.Key, out var held))
            actions.Add(new(MeetingActionKind.Trim, next, now - held.Since));
        _program = next;
        _since = _lastAudio = now;
        _qualifying = false;
    }

    private void PassOffer(List<MeetingAction> actions, MeetingSettings settings, MeetingProgram next, DateTimeOffset now)
    {
        actions.Add(new(MeetingActionKind.WithdrawOffer, _program));
        _suppressed[_program!.Key] = null; // not asked about again while it goes on
        PassTo(actions, next, now);
        if (settings.ModeFor(next) == MeetingMode.Auto)
        {
            Begin(actions, now);
        }
        else
        {
            actions.Add(new(MeetingActionKind.Offer, next));
        }
    }

    private void Begin(List<MeetingAction> actions, DateTimeOffset now)
    {
        Stage = MeetingStage.Recording;
        _meeting.Clear();
        _meeting.Add(_program!.Key);
        _owned = true;
        _asked = false;
        _lastAudio = _lastCapture = _lastSound = now;
        actions.Add(new(MeetingActionKind.StartRecording, _program));
    }

    private void Follow(List<MeetingAction> actions, MeetingSettings settings, DateTimeOffset now)
    {
        // A second call that starts meanwhile is part of the same recording (the system audio is mixed anyway).
        foreach (var a in _now.Values)
        {
            if (a.Capturing && (a.Program.Class == MeetingProgramClass.Meeting || a.Playing) && settings.ModeFor(a.Program) != MeetingMode.Off)
                _meeting.Add(a.Program.Key);
        }

        var capturing = false;
        var audio = false;
        foreach (var key in _meeting)
        {
            if (_now.GetValueOrDefault(key) is not { } a)
                continue;
            capturing |= a.Capturing;
            audio |= a.Capturing || a.Playing;
        }
        if (capturing)
            _lastCapture = now;
        if (audio)
            _lastAudio = now;
        if (!_owned)
            return;

        if (now - _lastAudio >= _timings.Ended)
        {
            if (settings.StopWhenEnded)
                actions.Add(new(MeetingActionKind.StopRecording, _program));
            _owned = false;
        }
        else if (now - _lastCapture >= _timings.StillThere || now - _lastSound >= _timings.StillThere)
        {
            if (!_asked)
                actions.Add(new(MeetingActionKind.AskStillThere, _program));
            _asked = true;
        }
        else
        {
            _asked = false;
        }
    }

    private bool IsOver(DateTimeOffset now)
    {
        if (_now.GetValueOrDefault(_program!.Key) is { } a && (a.Capturing || a.Playing))
            _lastAudio = now;
        return now - _lastAudio >= _timings.Ended;
    }

    private void Drop(List<MeetingAction> actions, bool withdraw)
    {
        if (withdraw)
            actions.Add(new(MeetingActionKind.WithdrawOffer, _program));
        actions.Add(new(MeetingActionKind.Discard, _program));
        Reset();
    }

    private void Reset()
    {
        Stage = MeetingStage.Idle;
        _program = null;
        _meeting.Clear();
        _owned = false;
    }

    private readonly record struct Held(DateTimeOffset Since, DateTimeOffset Seen, DateTimeOffset? Qualified, DateTimeOffset LastQualified);

    private void ReleaseSuppressed(DateTimeOffset now)
    {
        foreach (var key in _suppressed.Keys.ToList())
        {
            if (_now.GetValueOrDefault(key) is { } a && (a.Capturing || a.Playing))
                _suppressed[key] = null;
            else if (_suppressed[key] is not { } silentSince)
                _suppressed[key] = now;
            else if (now - silentSince >= _timings.Ended)
                _suppressed.Remove(key);
        }
    }
}
