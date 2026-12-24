namespace VoiceType.Uno.Meetings;

/// <summary>What happens when a program starts a call.</summary>
public enum MeetingMode
{
    Off,

    /// <summary>Ask first (the default).</summary>
    Offer,

    /// <summary>Record without asking.</summary>
    Auto,
}

/// <summary><c>AppSettings.Meetings</c>: offer to record when a meeting starts (desktop only, off until switched on).</summary>
public sealed class MeetingSettings
{
    public bool Enabled { get; set; }

    /// <summary>"Offer" or "Auto" for every program without its own choice.</summary>
    public string Mode { get; set; } = nameof(MeetingMode.Offer);

    /// <summary>Per program key: "Off", "Offer" or "Auto".</summary>
    public Dictionary<string, string> Programs
    {
        get => _programs;
        set => _programs = value ?? [];
    }

    private Dictionary<string, string> _programs = [];

    /// <summary>Keep the sound in memory from the moment the microphone is on, so the beginning is not lost.</summary>
    public bool KeepBeginning { get; set; } = true;

    /// <summary>Stop a recording this feature started when the call ends.</summary>
    public bool StopWhenEnded { get; set; } = true;

    /// <summary>Closing the window keeps VoiceType in the tray.</summary>
    public bool StayInTray { get; set; }

    public bool StartWithSystem { get; set; }

    /// <summary>The program's own choice, or null when it follows <see cref="Mode"/>.</summary>
    public MeetingMode? Override(string programKey) =>
        Programs.TryGetValue(programKey, out var value) && Enum.TryParse<MeetingMode>(value, ignoreCase: true, out var mode) ? mode : null;

    /// <summary>What applies to <paramref name="program"/> now (Off when the feature is off).</summary>
    public MeetingMode ModeFor(MeetingProgram program)
    {
        if (!Enabled)
            return MeetingMode.Off;
        if (Override(program.Key) is { } own)
            return own;
        if (program.DefaultOff)
            return MeetingMode.Off;
        return Enum.TryParse<MeetingMode>(Mode, ignoreCase: true, out var mode) && mode == MeetingMode.Auto ? MeetingMode.Auto : MeetingMode.Offer;
    }

    public MeetingSettings Clone() => new()
    {
        Enabled = Enabled,
        Mode = Mode,
        Programs = new Dictionary<string, string>(Programs),
        KeepBeginning = KeepBeginning,
        StopWhenEnded = StopWhenEnded,
        StayInTray = StayInTray,
        StartWithSystem = StartWithSystem,
    };
}
