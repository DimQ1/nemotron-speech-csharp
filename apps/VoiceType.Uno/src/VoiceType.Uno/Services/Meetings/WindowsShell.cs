using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using VoiceType.Uno.Meetings;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>Shows and hides the app's window (Uno's desktop head cannot hide one itself).</summary>
[SupportedOSPlatform("windows")]
public static class WindowsWindows
{
    /// <summary>The main window of this process, shown or not; 0 before it exists.</summary>
    public static nint FindMain()
    {
        nint found = 0;
        var title = new StringBuilder(64);
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var process);
            title.Clear();
            if (process != Environment.ProcessId || GetWindowTextW(window, title, title.Capacity) == 0 || title.ToString() != "VoiceType")
                return true;
            found = window;
            return false;
        }, 0);
        return found;
    }

    public static void Hide(nint window) => ShowWindow(window, 0);

    public static void Show(nint window)
    {
        ShowWindow(window, IsIconic(window) ? 9 : 5); // restore, or show
        SetForegroundWindow(window);
    }

    private delegate bool EnumProc(nint window, nint parameter);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
}

/// <summary>
/// One VoiceType while meetings are watched: the watching instance holds a named mutex, and a second start asks it to show
/// its window and ends. Nothing is held while the feature is off, so several instances stay possible as before. The names
/// include the data folder, so a sandboxed development run never meets the installed app.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SingleInstance(string dataRoot) : IDisposable
{
    private readonly string _name = "Local\\VoiceType." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataRoot.ToUpperInvariant())), 0, 8);
    private Mutex? _mutex;
    private EventWaitHandle? _show;
    private RegisteredWaitHandle? _wait;

    /// <summary>True when another instance watches: it was asked to show its window.</summary>
    public bool SignalRunning()
    {
        if (_mutex is not null || !EventWaitHandle.TryOpenExisting(_name + ".show", out var show))
            return false;
        using (show)
            show.Set();
        return true;
    }

    public void Claim(Action showRequested)
    {
        if (_mutex is not null)
            return;
        _mutex = new Mutex(false, _name);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, _name + ".show");
        _wait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => showRequested(), null, Timeout.Infinite, false);
    }

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show?.Dispose();
        _mutex?.Dispose();
        _wait = null;
        _show = null;
        _mutex = null;
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsRunKey : IRunKey
{
    private const string Path = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public void Set(string name, string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Path);
        key.SetValue(name, command);
    }

    public void Remove(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Path, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

#if VOICE_TYPE_WINDOWS
/// <summary>The Store package: its StartupTask (Package.appxmanifest), which the user also controls in Windows settings.</summary>
public sealed class StartupTaskAutostart : IAutostart
{
    public const string TaskId = "VoiceTypeStartup";

    public bool IsSupported => true;

    public async Task SetAsync(bool enabled)
    {
        var task = await Windows.ApplicationModel.StartupTask.GetAsync(TaskId);
        if (enabled)
            await task.RequestEnableAsync();
        else
            task.Disable();
    }
}
#endif
