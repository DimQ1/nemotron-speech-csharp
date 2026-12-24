using System.Runtime.InteropServices;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>Shows and hides the app's X11 window (Uno's desktop head cannot hide one itself).</summary>
public static class LinuxWindows
{
    /// <summary>The main window of this process (by <c>_NET_WM_PID</c> and title), or 0.</summary>
    public static nint FindMain()
    {
        var display = XOpenDisplay(0);
        if (display == 0)
            return 0;
        try
        {
            var pidAtom = XInternAtom(display, "_NET_WM_PID", false);
            return Find(display, XDefaultRootWindow(display), pidAtom, 0);
        }
        finally
        {
            XCloseDisplay(display);
        }
    }

    public static void Hide(nint window) => On(window, static (display, w) => XUnmapWindow(display, w));

    public static void Show(nint window) => On(window, static (display, w) => XMapRaised(display, w));

    private static void On(nint window, Action<nint, nint> action)
    {
        var display = XOpenDisplay(0);
        if (display == 0)
            return;
        action(display, window);
        XFlush(display);
        XCloseDisplay(display);
    }

    private static nint Find(nint display, nint window, nint pidAtom, int depth)
    {
        if (XGetWindowProperty(display, window, pidAtom, 0, 1, false, 0, out _, out _, out var count, out _, out var data) == 0 && data != 0)
        {
            var ours = count > 0 && Marshal.ReadInt32(data) == Environment.ProcessId;
            XFree(data);
            if (ours && XFetchName(display, window, out var name) != 0)
            {
                var title = Marshal.PtrToStringUTF8(name);
                XFree(name);
                if (title == "VoiceType")
                    return window;
            }
        }

        if (depth > 3 || XQueryTree(display, window, out _, out _, out var children, out var n) == 0 || children == 0)
            return 0;
        try
        {
            for (var i = 0; i < n; i++)
            {
                var found = Find(display, Marshal.ReadIntPtr(children, i * nint.Size), pidAtom, depth + 1);
                if (found != 0)
                    return found;
            }
            return 0;
        }
        finally
        {
            XFree(children);
        }
    }

    private const string X11 = "libX11.so.6";
    [DllImport(X11)] private static extern nint XOpenDisplay(nint name);
    [DllImport(X11)] private static extern int XCloseDisplay(nint display);
    [DllImport(X11)] private static extern nint XDefaultRootWindow(nint display);
    [DllImport(X11)] private static extern nint XInternAtom(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, bool onlyIfExists);
    [DllImport(X11)] private static extern int XQueryTree(nint display, nint window, out nint root, out nint parent, out nint children, out int count);
    [DllImport(X11)] private static extern int XGetWindowProperty(nint display, nint window, nint property, nint offset, nint length, bool delete, nint type, out nint actualType, out int format, out nint count, out nint after, out nint data);
    [DllImport(X11)] private static extern int XFetchName(nint display, nint window, out nint name);
    [DllImport(X11)] private static extern int XUnmapWindow(nint display, nint window);
    [DllImport(X11)] private static extern int XMapRaised(nint display, nint window);
    [DllImport(X11)] private static extern int XFlush(nint display);
    [DllImport(X11)] private static extern int XFree(nint data);
}
