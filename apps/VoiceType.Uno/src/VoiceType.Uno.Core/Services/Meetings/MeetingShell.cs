using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Meetings;

/// <summary>One line of the tray menu; a null text is a separator.</summary>
public sealed record TrayItem(string? Text, Action? Invoke = null, bool Checked = false)
{
    public static readonly TrayItem Separator = new((string?)null);
}

/// <summary>The tray icon and its notifications, per system.</summary>
public interface IMeetingTray
{
    /// <summary>False where there is no notification area: the offer is then only the line in the window.</summary>
    bool IsAvailable { get; }

    /// <summary>Shows or removes the icon.</summary>
    void SetVisible(bool visible);

    /// <summary>Asked each time the menu opens.</summary>
    Func<IReadOnlyList<TrayItem>>? Menu { get; set; }

    /// <summary>The icon was clicked.</summary>
    event Action? Open;

    /// <summary>Shows a notification; <paramref name="clicked"/> runs when the user clicks it.</summary>
    void Notify(string title, string body, Action? clicked);

    void ClearNotification();
}

/// <summary>Asks with a notification: a click on the offer means Record; Not now and Never are in the tray menu and the window.</summary>
public sealed class MeetingPrompter(IMeetingTray tray) : IMeetingPrompter
{
    public event Action<MeetingAnswer>? Answered;

    public void Offer(MeetingProgram program) => tray.Notify(
        Loc.F("Meetings.Offer.Title", program.Name), Loc.T("Meetings.Offer.Body"), () => Answered?.Invoke(MeetingAnswer.Record));

    public void Withdraw() => tray.ClearNotification();

    public void AskStillThere(MeetingProgram program) => tray.Notify(
        Loc.T("Meetings.StillThere.Title"), Loc.F("Meetings.StillThere.Body", program.Name), null);
}

/// <summary>What the tray menu offers now.</summary>
public static class MeetingTrayMenu
{
    public static IReadOnlyList<TrayItem> Build(
        MeetingProgram? offer, bool recording, bool watching, Action open, Action<MeetingAnswer> answer, Action toggleRecording,
        Action toggleWatching, Action quit)
    {
        var items = new List<TrayItem> { new(Loc.T("Meetings.Tray.Open"), open) };
        if (offer is not null)
        {
            items.Add(TrayItem.Separator);
            items.Add(new(Loc.F("Meetings.Tray.Record", offer.Name), () => answer(MeetingAnswer.Record)));
            items.Add(new(Loc.T("Meetings.Tray.NotNow"), () => answer(MeetingAnswer.NotNow)));
            items.Add(new(Loc.F("Meetings.Tray.Never", offer.Name), () => answer(MeetingAnswer.Never)));
        }

        items.Add(TrayItem.Separator);
        items.Add(new(Loc.T(recording ? "Meetings.Tray.Stop" : "Meetings.Tray.Start"), toggleRecording));
        items.Add(new(Loc.T("Meetings.Tray.Watch"), toggleWatching, watching));
        items.Add(TrayItem.Separator);
        items.Add(new(Loc.T("Meetings.Tray.Quit"), quit));
        return items;
    }
}

/// <summary>Starting with the system, per system.</summary>
public interface IAutostart
{
    bool IsSupported { get; }

    Task SetAsync(bool enabled);
}

/// <summary>Where autostart is not offered (and in the DEBUG sandbox).</summary>
public sealed class NoAutostart : IAutostart
{
    public bool IsSupported => false;

    public Task SetAsync(bool enabled) => Task.CompletedTask;
}

/// <summary>The per-user Run key of Windows.</summary>
public interface IRunKey
{
    void Set(string name, string command);

    void Remove(string name);
}

/// <summary>Windows, unpackaged: <c>HKCU\...\Run</c>, starting without a window.</summary>
public sealed class RunKeyAutostart(IRunKey key, string executable) : IAutostart
{
    public const string Name = "VoiceType";

    public bool IsSupported => true;

    public Task SetAsync(bool enabled)
    {
        if (enabled)
            key.Set(Name, $"\"{executable}\" {LaunchOptions.BackgroundSwitch}");
        else
            key.Remove(Name);
        return Task.CompletedTask;
    }
}

/// <summary>Linux: an XDG autostart entry, <c>~/.config/autostart/voicetype.desktop</c>.</summary>
public sealed class XdgAutostart(string autostartFolder, string executable) : IAutostart
{
    public bool IsSupported => true;

    public string FilePath => Path.Combine(autostartFolder, "voicetype.desktop");

    public Task SetAsync(bool enabled)
    {
        if (!enabled)
        {
            File.Delete(FilePath);
            return Task.CompletedTask;
        }

        Directory.CreateDirectory(autostartFolder);
        // Quoted as the Desktop Entry Specification asks: backslash before " ` $ \ inside quotes, and backslashes doubled again.
        var quoted = executable.Replace("\\", "\\\\\\\\").Replace("\"", "\\\\\"").Replace("`", "\\\\`").Replace("$", "\\\\$").Replace("%", "%%");
        File.WriteAllText(FilePath,
            $"[Desktop Entry]\nType=Application\nName=VoiceType\nExec=\"{quoted}\" {LaunchOptions.BackgroundSwitch}\nTerminal=false\nX-GNOME-Autostart-enabled=true\n");
        return Task.CompletedTask;
    }
}

public static class LaunchOptions
{
    /// <summary>Start without a window and without loading the speech model.</summary>
    public const string BackgroundSwitch = "--background";

    public static bool IsBackground(IEnumerable<string> arguments) => arguments.Contains(BackgroundSwitch, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Where there is no notification area (macOS): the offer is the line in the window.</summary>
public sealed class NoMeetingTray : IMeetingTray
{
    public bool IsAvailable => false;

    public Func<IReadOnlyList<TrayItem>>? Menu { get; set; }

    public event Action? Open { add { } remove { } }

    public void SetVisible(bool visible)
    {
    }

    public void Notify(string title, string body, Action? clicked)
    {
    }

    public void ClearNotification()
    {
    }
}
