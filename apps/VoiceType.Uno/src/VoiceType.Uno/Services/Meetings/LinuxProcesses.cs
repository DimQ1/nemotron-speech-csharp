using VoiceType.Uno.Meetings;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>Name and parent of a process from <c>/proc</c>.</summary>
public static class LinuxProcesses
{
    public static ProcessInfo? Get(int processId)
    {
        try
        {
            if (ProcStat.Parse(File.ReadAllText($"/proc/{processId}/stat")) is not { } stat)
                return null;
            // The command name is cut at 15 characters; the program file is not.
            var program = new FileInfo($"/proc/{processId}/exe").LinkTarget;
            // Ticks since boot: only the order of start matters to the owner search.
            return new ProcessInfo(processId, stat.ParentId, program is null ? stat.Name : Path.GetFileName(program),
                DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(stat.StartTicks / 100.0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
