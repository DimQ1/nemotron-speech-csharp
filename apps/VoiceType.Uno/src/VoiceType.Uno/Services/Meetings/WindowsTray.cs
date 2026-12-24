using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Services.Platform;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>
/// The notification-area icon of Windows (Shell_NotifyIcon) with its menu and clickable notifications, on its own thread
/// with a hidden window. Menu entries and clicks run through <paramref name="post"/> (the UI thread).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsTray(Action<Action> post) : ITrayIndicator, IMeetingTray
{
    private const int CallbackMessage = 0x8001, WorkMessage = 0x8002;
    private const int WmDestroy = 0x2, WmLeftUp = 0x202, WmRightUp = 0x205, WmContextMenu = 0x7B, BalloonClicked = 0x405;
    private const int NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const int NifMessage = 1, NifIcon = 2, NifTip = 4, NifInfo = 0x10;

    private readonly ConcurrentQueue<Action> _work = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _startGate = new();
    private Thread? _thread;
    private WindowProc? _proc; // kept alive while the window exists
    private nint _window, _icon;
    private uint _taskbarCreated;
    private bool _visible;
    private string _tip = "VoiceType";
    private Action? _clicked;

    public Func<IReadOnlyList<TrayItem>>? Menu { get; set; }

    public bool IsAvailable => true;

    public event Action? Open;

    /// <summary>Unused: a click on this icon opens the window (<see cref="Open"/>), it does not start recording.</summary>
    public event Action? Activated { add { } remove { } }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void SetRecording(bool isRecording) => Post(() =>
    {
        _tip = isRecording ? Loc.T("Services.Tray.Recording") : "VoiceType";
        if (_visible)
            Send(NimModify, NifTip, Data());
    });

    public void SetVisible(bool visible) => Post(() =>
    {
        if (visible == _visible)
            return;
        _visible = visible;
        Send(visible ? NimAdd : NimDelete, NifMessage | NifIcon | NifTip, Data());
    });

    public void Notify(string title, string body, Action? clicked) => Post(() =>
    {
        if (!_visible)
            return;
        _clicked = clicked;
        var data = Data();
        data.InfoTitle = Trim(title, 63);
        data.Info = Trim(body, 255);
        data.InfoFlags = 1; // information
        Send(NimModify, NifInfo, data);
    });

    public void ClearNotification() => Post(() =>
    {
        _clicked = null;
        if (_visible)
            Send(NimModify, NifInfo, Data()); // an empty text removes the notification
    });

    public void Dispose()
    {
        if (_thread is null)
            return;
        Post(() =>
        {
            if (_visible)
                Send(NimDelete, 0, Data());
            _visible = false;
            DestroyWindow(_window);
        });
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private static string Trim(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private void Post(Action action)
    {
        lock (_startGate)
        {
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "VoiceType tray" };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
                _ready.Wait(TimeSpan.FromSeconds(5));
            }
        }
        _work.Enqueue(action);
        PostMessageW(_window, WorkMessage, 0, 0);
    }

    private void Run()
    {
        _proc = HandleMessage;
        var instance = GetModuleHandleW(null);
        var windowClass = new WindowClass
        {
            Size = Marshal.SizeOf<WindowClass>(),
            Proc = Marshal.GetFunctionPointerForDelegate(_proc),
            Instance = instance,
            ClassName = "VoiceTypeTray",
        };
        RegisterClassExW(ref windowClass);
        // A real (never shown) top-level window: message-only windows get no TaskbarCreated broadcast.
        _window = CreateWindowExW(0, "VoiceTypeTray", "VoiceType tray", 0, 0, 0, 0, 0, 0, 0, instance, 0);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        var path = Environment.ProcessPath;
        if (path is null || ExtractIconExW(path, 0, out _, out _icon, 1) == 0 || _icon == 0)
            _icon = LoadIconW(0, 32512); // the standard application icon
        _ready.Set();

        while (GetMessageW(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
    }

    private nint HandleMessage(nint window, uint message, nint wParam, nint lParam)
    {
        if (message == WorkMessage)
        {
            while (_work.TryDequeue(out var action))
                action();
            return 0;
        }

        if (message == CallbackMessage)
        {
            switch ((int)(lParam & 0xFFFF))
            {
                case WmLeftUp:
                    post(() => Open?.Invoke());
                    break;
                case WmRightUp or WmContextMenu:
                    ShowMenu();
                    break;
                case BalloonClicked:
                    if (_clicked is { } clicked)
                    {
                        _clicked = null;
                        post(clicked);
                    }
                    else
                    {
                        post(() => Open?.Invoke());
                    }
                    break;
            }
            return 0;
        }

        if (message == _taskbarCreated && _visible)
            Send(NimAdd, NifMessage | NifIcon | NifTip, Data()); // Explorer restarted
        if (message == WmDestroy)
            PostQuitMessage(0);
        return DefWindowProcW(window, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        // The menu is built from the app's state, which belongs to the UI thread.
        IReadOnlyList<TrayItem>? items = null;
        using var built = new ManualResetEventSlim();
        post(() =>
        {
            items = Menu?.Invoke();
            built.Set();
        });
        if (!built.Wait(TimeSpan.FromSeconds(2)) || items is null)
            return;

        var menu = CreatePopupMenu();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Text is { } text)
                AppendMenuW(menu, items[i].Checked ? 0x8u : 0u, i + 1, text.Replace("&", "&&"));
            else
                AppendMenuW(menu, 0x800u, 0, null);
        }

        GetCursorPos(out var point);
        SetForegroundWindow(_window); // or the menu does not close when the user clicks elsewhere
        var chosen = TrackPopupMenuEx(menu, 0x100 | 0x2, point.X, point.Y, _window, 0); // return the id, right button
        DestroyMenu(menu);
        if (chosen > 0 && items[chosen - 1].Invoke is { } invoke)
            post(invoke);
    }

    private NotifyIconData Data() => new()
    {
        Size = Marshal.SizeOf<NotifyIconData>(),
        Window = _window,
        Id = 1,
        CallbackMessage = CallbackMessage,
        Icon = _icon,
        Tip = Trim(_tip, 127),
        Info = "",
        InfoTitle = "",
    };

    private static void Send(int message, int flags, NotifyIconData data)
    {
        data.Flags = flags;
        Shell_NotifyIconW(message, ref data);
    }

    private delegate nint WindowProc(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public nint Window;
        public int Id;
        public int Flags;
        public int CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public int State;
        public int StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public int TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public int InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int Size;
        public int Style;
        public nint Proc;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam, LParam;
        public uint Time;
        public Point Point;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int index, out nint large, out nint small, uint count);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(int exStyle, string className, string name, int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern nint LoadIconW(nint instance, nint name);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(nint menu, uint flags, nint id, string? text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
}
