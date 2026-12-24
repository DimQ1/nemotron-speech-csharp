namespace VoiceType.Uno.Meetings;

/// <summary>How sure "the microphone is on" is that a call is going on.</summary>
public enum MeetingProgramClass
{
    /// <summary>A meeting program: the microphone alone is enough.</summary>
    Meeting,

    /// <summary>A messenger or voice chat: voice messages also use the microphone, so it must play sound too.</summary>
    Messenger,

    /// <summary>A browser: any page may use the microphone, so it must play sound too.</summary>
    Browser,
}

/// <param name="Key">Stable id, used in settings.</param>
/// <param name="Name">What the user reads (product names are not translated).</param>
/// <param name="Exact">Process names, bundle ids or application ids, compared without case.</param>
/// <param name="Prefixes">Prefixes of the same (bundle ids of helper processes).</param>
/// <param name="DefaultOff">Not offered until the user switches it on.</param>
public sealed record MeetingProgram(
    string Key, string Name, MeetingProgramClass Class, IReadOnlyList<string> Exact, IReadOnlyList<string> Prefixes, bool DefaultOff = false)
{
    public bool Matches(string name) =>
        Exact.Contains(name, StringComparer.OrdinalIgnoreCase)
        || Prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The programs a meeting can be recognised from. The names are assumptions until seen on a real call (the debug log of the
/// watcher lists what the systems report), except Teams on Windows.
/// </summary>
public static class MeetingCatalog
{
    private static MeetingProgram P(
        string key, string name, MeetingProgramClass kind, string[] exact, string[]? prefixes = null, bool off = false) =>
        new(key, name, kind, exact, prefixes ?? [], off);

    public static IReadOnlyList<MeetingProgram> All { get; } =
    [
        P("teams", "Microsoft Teams", MeetingProgramClass.Meeting, ["ms-teams", "Teams", "com.microsoft.teams2", "teams-for-linux"],
            ["com.microsoft.teams"]),
        P("zoom", "Zoom", MeetingProgramClass.Meeting, ["Zoom", "CptHost", "zoom", "us.zoom.xos", "us.zoom.Zoom"], ["us.zoom."]),
        P("webex", "Webex", MeetingProgramClass.Meeting,
            ["Webex", "CiscoCollabHost", "atmgr", "Cisco-Systems.Spark", "com.cisco.webexmeetingsapp"], ["Cisco-Systems."]),
        P("facetime", "FaceTime", MeetingProgramClass.Meeting, ["com.apple.FaceTime", "com.apple.avconferenced", "avconferenced"]),
        P("telemost", "Yandex Telemost", MeetingProgramClass.Meeting, ["Telemost", "Yandex Telemost", "YandexTelemost"],
            ["ru.yandex.desktop.telemost", "ru.yandex.telemost"]),
        P("slack", "Slack", MeetingProgramClass.Messenger, ["slack", "com.tinyspeck.slackmacgap", "com.slack.Slack"],
            ["com.tinyspeck.slackmacgap."]),
        P("discord", "Discord", MeetingProgramClass.Messenger, ["Discord", "com.hnc.Discord", "com.discordapp.Discord"],
            ["com.hnc.Discord."], off: true),
        P("telegram", "Telegram", MeetingProgramClass.Messenger,
            ["Telegram", "telegram-desktop", "ru.keepcoder.Telegram", "com.tdesktop.Telegram", "org.telegram.desktop"]),
        P("whatsapp", "WhatsApp", MeetingProgramClass.Messenger, ["WhatsApp", "WhatsApp.Root", "net.whatsapp.WhatsApp"],
            ["net.whatsapp."]),
        P("chrome", "Google Chrome", MeetingProgramClass.Browser, ["chrome", "google-chrome", "com.google.Chrome", "com.google.Chrome.helper"],
            ["com.google.Chrome"]),
        P("edge", "Microsoft Edge", MeetingProgramClass.Browser, ["msedge", "microsoft-edge", "com.microsoft.edgemac"],
            ["com.microsoft.edgemac"]),
        P("firefox", "Firefox", MeetingProgramClass.Browser, ["firefox", "org.mozilla.firefox", "org.mozilla.plugincontainer"],
            ["org.mozilla."]),
        P("brave", "Brave", MeetingProgramClass.Browser, ["brave", "com.brave.Browser"], ["com.brave.Browser"]),
        P("opera", "Opera", MeetingProgramClass.Browser, ["opera", "com.operasoftware.Opera"], ["com.operasoftware."]),
        P("yandex", "Yandex Browser", MeetingProgramClass.Browser, ["browser", "yandex-browser", "ru.yandex.desktop.yandex-browser"],
            ["ru.yandex.desktop.yandex-browser"]),
        P("chromium", "Chromium", MeetingProgramClass.Browser, ["chromium", "chromium-browser", "org.chromium.Chromium"]),
        P("safari", "Safari", MeetingProgramClass.Browser, ["com.apple.Safari", "com.apple.WebKit.GPU"]),
    ];

    public static MeetingProgram? Find(string name) =>
        string.IsNullOrEmpty(name) ? null : All.FirstOrDefault(p => p.Matches(name));

    public static MeetingProgram? ByKey(string key) => All.FirstOrDefault(p => p.Key == key);
}
