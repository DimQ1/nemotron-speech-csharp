using VoiceType.Uno.History;
using VoiceType.Uno.Mcp;

namespace VoiceType.Uno.Services;

/// <summary>
/// Application settings persisted to settings.json.
/// Mirrors the WinUI model where the fields are platform-independent.
/// </summary>
public sealed class AppSettings
{
    public string Language { get; set; } = "auto";
    public string AudioSource { get; set; } = "Mic";
    /// <summary>
    /// "Model storage folder": the ONE root of all models (<c>asr/</c>, <c>llm/</c>, <c>diarization/</c> inside it, see
    /// <see cref="ModelStorageLayout"/>). Empty means the app's default (<see cref="AppPaths.ModelsDir"/>).
    /// </summary>
    public string ModelsRootPath { get; set; } = "";
    /// <summary>
    /// A new model storage folder the user chose with "Move models": at the next start, before anything loads, the
    /// existing models move there (<see cref="ModelStorageMigrator.MoveRoot"/>) and this becomes <see cref="ModelsRootPath"/>.
    /// </summary>
    public string PendingModelsRoot { get; set; } = "";
    /// <summary>One line the Model storage block shows after a start-up move or migration that could not finish; cleared when shown once resolved.</summary>
    public string ModelStorageNote { get; set; } = "";
    public string SelectedModel { get; set; } = "";
    public string ModelPath { get; set; } = "";
    /// <summary>The recordings folder (<c>sessions/</c> of the data root when empty). Changed from Settings › Storage.</summary>
    public string SessionsPath { get; set; } = "";
    /// <summary>
    /// A new recordings folder the user chose with "Move on restart": at the next start, before the history store opens, the
    /// recording folders move there (<see cref="RecordingStorageMigrator"/>) and this becomes <see cref="SessionsPath"/>.
    /// </summary>
    public string PendingSessionsPath { get; set; } = "";
    /// <summary>One line the Recordings card shows after a start-up move that could not finish.</summary>
    public string SessionsStorageNote { get; set; } = "";
    public string ExecutionProvider { get; set; } = "cpu";

    public bool UseVad { get; set; } = true;
    public double RepetitionPenalty { get; set; } = 1.1;

    /// <summary>Offer to record when a meeting starts (desktop only, see <see cref="Meetings.MeetingSettings"/>).</summary>
    public VoiceType.Uno.Meetings.MeetingSettings Meetings
    {
        get => _meetings;
        set => _meetings = value ?? new();
    }

    private VoiceType.Uno.Meetings.MeetingSettings _meetings = new();

    public bool IsTextInjectionEnabled { get; set; } = true;
    public bool IsAutoScrollEnabled { get; set; } = true;
    public bool DisableInjectionOnFocusChange { get; set; } = true;
    public bool AlwaysOnTop { get; set; } = true;
    public bool AutoStartRecognition { get; set; }
    public bool ClearTextOnModelOrSessionChange { get; set; } = true;
    public bool SaveAudioMp3 { get; set; }
    public bool FirstRunCompleted { get; set; }
    /// <summary>
    /// Interface language (<c>VoiceType.Uno.Localization.Loc.Languages</c> code: <c>en</c>, <c>ru</c>, <c>zh-CN</c>, ...).
    /// Empty until the user answered the first-run question; changed from the main menu, applied at once.
    /// </summary>
    public string UiLanguage { get; set; } = "";
    /// <summary>
    /// The languages the user dictates in (primary codes, <see cref="Services.SpokenLanguages"/>): the best speech model depends on them. Empty until
    /// the user was asked, at the first start or with the first offer of a better model.
    /// </summary>
    public List<string> SpokenLanguages
    {
        get => _spokenLanguages;
        set => _spokenLanguages = value ?? [];
    }

    private List<string> _spokenLanguages = [];

    // ── Updates from GitHub Releases (Services/Updates/AppUpdates.cs; not in the Store package) ──
    /// <summary>Look for a newer release at start (at most every <c>AppUpdates.CheckInterval</c>).</summary>
    public bool CheckUpdatesOnStart { get; set; } = true;
    /// <summary>When the last check ran (null = never).</summary>
    public DateTimeOffset? LastUpdateCheck { get; set; }
    /// <summary>A version the user chose "Skip" for: its banner is not shown again (a newer one is).</summary>
    public string SkippedUpdateVersion { get; set; } = "";

    // ── "A better speech model is available" (ModelUpgrades) ──
    /// <summary>Folder names of models the user does not want to be offered again.</summary>
    public List<string> DeclinedModelUpgrades { get; set; } = [];
    /// <summary>"Later" was chosen: no offer before this time (null = never put off).</summary>
    public DateTimeOffset? ModelUpgradeSnoozedUntil { get; set; }

    // ── Live translation (LiteRT-LM server, OpenAI-compatible endpoint) ─────
    /// <summary>Translate recognized text on the fly via a local LiteRT-LM server.</summary>
    public bool TranslationEnabled { get; set; }
    /// <summary>BCP-47 target language for live translation (e.g. "ru", "en").</summary>
    public string TranslationTargetLanguage { get; set; } = "ru";
    /// <summary>
    /// Translation engine: "native" loads the .litertlm model in-process (offline,
    /// no sidecar — works on Linux via LiteRtLmSharp linux-x64 natives); "http"
    /// talks to an external LiteRT-LM server. Default "native" with HTTP fallback
    /// when the model is not downloaded.
    /// </summary>
    public string TranslationBackend { get; set; } = "native";
    /// <summary>
    /// Compute backend for the native translation engine: "cpu" (XNNPACK, stable,
    /// default) or "gpu" (WebGPU delegate). Applies only to the "native" engine.
    /// </summary>
    public string TranslationComputeBackend { get; set; } = "cpu";
    /// <summary>
    /// Id of the language model (<see cref="LlmModelCatalog"/>) the shared engine runs for translation, chat,
    /// titles and summaries. Falls back to the default model while the selected one is not installed.
    /// </summary>
    public string LlmModelId { get; set; } = LlmModelCatalog.DefaultId;
    /// <summary>Base URL of the LiteRT-LM server (gemma-translator topology), used by the "http" backend.</summary>
    public string TranslationServerUrl { get; set; } = "http://localhost:9379";
    /// <summary>
    /// Optional extra system-prompt text appended to the built-in translation
    /// instruction (terminology, style, casing rules for Gemma 4). Empty by default.
    /// </summary>
    public string TranslationSystemPrompt { get; set; } = "";

    /// <summary>
    /// How a finished phrase reaches the focused window: "type" sends it as key presses (the
    /// clipboard is not touched), "paste" puts it on the clipboard and sends <see cref="PasteChord"/>.
    /// Anything else reads as "type".
    /// </summary>
    public string TextInjectionMethod { get; set; } = "type";

    /// <summary>
    /// Key chord synthesized after setting the clipboard when <see cref="TextInjectionMethod"/> is
    /// "paste" (also the fallback where typing is impossible, e.g. non-ASCII text under ydotool).
    /// "Ctrl+V" works for most apps; terminals often need "Ctrl+Shift+V" or
    /// "Shift+Insert".
    /// </summary>
    public string PasteChord { get; set; } = "Ctrl+V";

    public string ToggleHotkey { get; set; } = "Ctrl+Shift+V";
    public string MuteHotkey { get; set; } = "Ctrl+Shift+M";
    public string InjectTextHotkey { get; set; } = "Ctrl+Shift+I";

    // ── Recordings history ──────────────────────────────────────────────────
    private HistorySettings _history = new();

    /// <summary>
    /// History section (retention, storage cap, delete confirmation, inject dictations).
    /// Absent in older settings files, which then load with the defaults.
    /// </summary>
    public HistorySettings History
    {
        get => _history;
        set => _history = value ?? new HistorySettings();
    }

    // ── MCP server (desktop heads; Services/Mcp) ────────────────────────────
    private McpSettings _mcp = new();

    /// <summary>
    /// The MCP server inside the app (on/off, port). Off by default; the Android and iOS heads never read it. The access token is
    /// in its own file, not here.
    /// </summary>
    public McpSettings Mcp
    {
        get => _mcp;
        set => _mcp = value ?? new McpSettings();
    }

    public AppSettings Clone()
    {
        var clone = (AppSettings)MemberwiseClone();
        clone._history = _history.Clone();
        clone._mcp = _mcp.Clone();
        clone.DeclinedModelUpgrades = [.. DeclinedModelUpgrades ?? []];
        clone.SpokenLanguages = [.. SpokenLanguages];
        return clone;
    }
}
