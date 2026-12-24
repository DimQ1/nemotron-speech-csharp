namespace VoiceType.Uno.Meetings;

/// <summary>Reads <c>/proc/&lt;pid&gt;/stat</c>: <c>pid (name) state ppid ... starttime ...</c>; the name may hold spaces and brackets.</summary>
public static class ProcStat
{
    public static (string Name, int ParentId, long StartTicks)? Parse(string text)
    {
        var open = text.IndexOf('(');
        var close = text.LastIndexOf(')');
        if (open < 0 || close < open)
            return null;
        var rest = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // rest[0] is field 3 (state); the parent is field 4, the start time field 22.
        return rest.Length > 19 && int.TryParse(rest[1], out var parent) && long.TryParse(rest[19], out var start)
            ? (text[(open + 1)..close], parent, start)
            : null;
    }
}
