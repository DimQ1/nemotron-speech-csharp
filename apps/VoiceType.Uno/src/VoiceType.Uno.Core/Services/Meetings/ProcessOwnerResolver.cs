namespace VoiceType.Uno.Meetings;

/// <param name="Name">Executable name without extension.</param>
/// <param name="StartedAt">Null when the system does not tell.</param>
public sealed record ProcessInfo(int ProcessId, int ParentId, string Name, DateTimeOffset? StartedAt);

/// <summary>Looks a process up; null when it is gone or unreadable.</summary>
public delegate ProcessInfo? ProcessLookup(int processId);

/// <summary>
/// Which catalog program an audio stream belongs to. A program's sound often comes from a child process (new Teams:
/// <c>msedgewebview2</c> under <c>ms-teams</c>), so the parents are walked up to the first catalog program. A "parent" that
/// started after its child is a reused process id and ends the walk.
/// </summary>
public static class ProcessOwnerResolver
{
    private const int MaxDepth = 6;

    public static MeetingProgram? Resolve(AudioClient client, ProcessLookup lookup)
    {
        if (MeetingCatalog.Find(client.Name) is { } direct)
            return direct;
        if (client.ProcessId <= 0)
            return null;

        var current = lookup(client.ProcessId);
        for (var depth = 0; current is not null && depth < MaxDepth; depth++)
        {
            if (MeetingCatalog.Find(current.Name) is { } program)
                return program;
            if (current.ParentId <= 0 || current.ParentId == current.ProcessId)
                return null;
            var parent = lookup(current.ParentId);
            if (parent is null || parent.StartedAt > current.StartedAt)
                return null;
            current = parent;
        }

        return null;
    }
}
