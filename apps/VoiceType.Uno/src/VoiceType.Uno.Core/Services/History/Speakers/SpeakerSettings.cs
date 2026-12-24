using System.Text.Json.Serialization;

namespace VoiceType.Uno.History;

/// <summary><c>Speakers.AutoAfterStop</c>: background speaker detection after a recording stops.</summary>
[JsonConverter(typeof(LenientEnumConverter<SpeakerAutoMode>))]
public enum SpeakerAutoMode
{
    /// <summary>Only on request (the Speakers sheet, Reprocess).</summary>
    Off = 0,
    /// <summary>Best quality: the offline 30 s buffer, as a background job when idle.</summary>
    Best,
}

/// <summary>The <c>Speakers</c> block of the History settings.</summary>
public sealed class SpeakerSettings
{
    /// <summary>Intra-op threads of the diarization model on a desktop.</summary>
    public const int DesktopThreads = 4;

    /// <summary>Intra-op threads on a phone (next to streaming ASR; more are slower there).</summary>
    public const int PhoneThreads = 2;

    /// <summary>
    /// Detect speakers after a recording was saved. Null = the platform default: <see cref="SpeakerAutoMode.Best"/> on a
    /// desktop when the model is installed, <see cref="SpeakerAutoMode.Off"/> on a phone (see <see cref="Effective"/>).
    /// </summary>
    public SpeakerAutoMode? AutoAfterStop { get; set; }

    /// <summary>
    /// Live speaker labels while recording (design §10.7): the transcript shows "Speaker N" above the turns, the live run is saved as
    /// <c>r1</c>. Off by default; needs the diarization model and a desktop (phones wait for a device test). Not shown while typing into
    /// another app.
    /// </summary>
    public bool LiveLabels { get; set; }

    /// <summary>After live labels, queue the offline run too (more exact by 0.5 to 2 points DER); the names carry over (<c>SpeakerMatcher</c>).</summary>
    public bool RediarizeAfterLive { get; set; } = true;

    /// <summary>Whether the platform offers live labels: not on phones until a device test exists (design §10.7).</summary>
    public static bool LiveLabelsAvailable(bool isPhone) => !isPhone;

    /// <summary>Live labels are in effect: on, available on this platform, and the model is installed.</summary>
    public bool LiveLabelsActive(bool isPhone, bool modelInstalled) => LiveLabels && LiveLabelsAvailable(isPhone) && modelInstalled;

    /// <summary>The voice library (spike phase 2): remembering voices across recordings. Off by default, local only.</summary>
    public VoiceLibrarySettings Voices
    {
        get => _voices;
        set => _voices = value ?? new VoiceLibrarySettings();
    }

    private VoiceLibrarySettings _voices = new();

    /// <summary>The compute used when none is stored: the processor (the graphics card is opt-in, see <see cref="Compute"/>).</summary>
    public const string DefaultCompute = "cpu";

    /// <summary>
    /// Where the diarizer and the voice model run: <c>cpu</c>, <c>auto</c> (the graphics card where the measurements say it pays off) or
    /// <c>webgpu</c> (always try it). Null = <see cref="DefaultCompute"/>. Only a desktop with a discrete adapter honours the graphics card;
    /// everything else runs on the processor and says why. A change while recording waits for Stop (DeferredSettingsApplier).
    /// </summary>
    public string? Compute { get; set; }

    /// <summary>The stored compute as one of <c>cpu</c> / <c>auto</c> / <c>webgpu</c>; phones always get <c>cpu</c>.</summary>
    public string EffectiveCompute(bool isPhone)
    {
        if (isPhone)
            return "cpu";
        var value = Compute?.Trim().ToLowerInvariant();
        return value is "cpu" or "auto" or "webgpu" ? value : DefaultCompute;
    }

    /// <summary>Model threads; 0 = the platform default (<see cref="DesktopThreads"/> / <see cref="PhoneThreads"/>).</summary>
    public int Threads { get; set; }

    /// <summary>Installed model folder to use; null = the first installed one (int8 before fp32).</summary>
    public string? ModelFolder { get; set; }

    /// <summary>
    /// Speaker models the user deleted by hand (<c>diarization</c>, or a voice model id): the app never downloads them on its own again, until the
    /// user starts the download by hand (<see cref="VoiceType.Uno.Services.SpeakerModelAutoDownloader"/>).
    /// </summary>
    public List<string> DeclinedModels { get; set; } = [];

    /// <summary>The mode that applies on this platform.</summary>
    public SpeakerAutoMode Effective(bool isPhone, bool modelInstalled) =>
        AutoAfterStop ?? (!isPhone && modelInstalled ? SpeakerAutoMode.Best : SpeakerAutoMode.Off);

    public int EffectiveThreads(bool isPhone) =>
        Threads > 0 ? Threads : isPhone ? PhoneThreads : DesktopThreads;

    public SpeakerSettings Clone()
    {
        var copy = (SpeakerSettings)MemberwiseClone();
        copy._voices = _voices.Clone();
        copy.DeclinedModels = [.. DeclinedModels ?? []];
        return copy;
    }
}

/// <summary>
/// <c>History.Speakers.Voices</c>: the opt-in voice library. Nothing is computed, stored or matched while <see cref="Enabled"/> is false;
/// the vectors live only in <c>voices/library.json</c> in the app data folder and never leave the machine.
/// </summary>
public sealed class VoiceLibrarySettings
{
    /// <summary>The user agreed to remember voices (Settings > History > Speakers > Voices). Off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Show recognised names on the live screen (needs live speaker labels). On once the library is enabled.</summary>
    public bool LiveNames { get; set; } = true;

    /// <summary>
    /// The unfamiliar people of a recording are remembered too, under a number ("Voice 12") that stays the same in later recordings until the user gives a
    /// name. Only while <see cref="Enabled"/>.
    /// </summary>
    public bool RememberUnknown { get; set; } = true;

    /// <summary>Speaker-embedding model: a <c>SpeakerModelProfile.Id</c>; null = the default of the app (<c>SpeakerModelProfiles.All</c>, the first installed one).</summary>
    public string? ModelId { get; set; }

    public VoiceLibrarySettings Clone() => (VoiceLibrarySettings)MemberwiseClone();
}

/// <summary>What automatic reprocessing does (<c>Reprocess.Profile</c>).</summary>
public sealed class ReprocessProfile
{
    /// <summary>ASR model folder; null = keep the current version's model (the re-recognition step is skipped).</summary>
    public string? AsrModelFolder { get; set; }
    public bool Rerecognize { get; set; } = true;
    public bool Diarize { get; set; } = true;
    public bool Analyze { get; set; } = true;
    public bool MakeCurrent { get; set; } = true;

    public ReprocessProfile Clone() => (ReprocessProfile)MemberwiseClone();
}

/// <summary>The <c>Reprocess</c> block of the History settings.</summary>
public sealed class ReprocessSettings
{
    /// <summary>Queue a Reprocess chain for every new recording.</summary>
    public bool AutoNew { get; set; }

    public ReprocessProfile Profile { get; set; } = new();

    /// <summary>When the chain runs: tonight, on the charger.</summary>
    public JobCondition AutoCondition { get; set; } = new()
    {
        Kind = JobConditionKind.AtTime,
        WindowStart = new TimeOnly(1, 0),
        WindowEnd = new TimeOnly(6, 0),
        RequireCharging = true,
    };

    /// <summary>Recordings shorter than this are not diarized or analysed automatically.</summary>
    public int MinDurationSec { get; set; } = 20;

    public ReprocessSettings Clone()
    {
        var copy = (ReprocessSettings)MemberwiseClone();
        copy.Profile = Profile.Clone();
        copy.AutoCondition = new JobCondition
        {
            Kind = AutoCondition.Kind,
            NotBefore = AutoCondition.NotBefore,
            WindowStart = AutoCondition.WindowStart,
            WindowEnd = AutoCondition.WindowEnd,
            RequireCharging = AutoCondition.RequireCharging,
            RequireIdle = AutoCondition.RequireIdle,
        };
        return copy;
    }
}
