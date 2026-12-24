using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VoiceType.Uno.Meetings;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>Name and parent of a process, from one system snapshot kept for a few seconds.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcesses
{
    private const uint SnapProcess = 0x2;

    private readonly Lock _gate = new();
    private Dictionary<int, (int Parent, string Name)> _snapshot = [];
    private long _taken;

    public ProcessInfo? Get(int processId)
    {
        lock (_gate)
        {
            var age = Environment.TickCount64 - _taken;
            if (age > 5000 || (!_snapshot.ContainsKey(processId) && age > 500))
                Take();
            if (!_snapshot.TryGetValue(processId, out var entry))
                return null;
            return new ProcessInfo(processId, entry.Parent, entry.Name, StartedAt(processId));
        }
    }

    private static DateTimeOffset? StartedAt(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private void Take()
    {
        _taken = Environment.TickCount64;
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == -1)
            return;
        try
        {
            var processes = new Dictionary<int, (int, string)>();
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            {
                var name = entry.ExeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? entry.ExeFile[..^4] : entry.ExeFile;
                processes[(int)entry.ProcessId] = ((int)entry.ParentProcessId, name);
            }
            _snapshot = processes;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
