using System.Text;

namespace VoiceType.Uno.History;

/// <summary>What the "Copy" menu of a recording puts in the clipboard.</summary>
public enum TranscriptCopyFormat
{
    /// <summary>The text only, segments joined as on screen.</summary>
    Text,

    /// <summary>One paragraph per speaker turn: <c>Anna: …</c>, a blank line between turns.</summary>
    Speakers,

    /// <summary><c>[hh:mm:ss] Anna: …</c> per segment (the name only where the version has speakers).</summary>
    Times,

    /// <summary>As <see cref="Times"/>, with the translated line under each segment.</summary>
    Translation,
}

/// <summary>
/// Clipboard text of a transcript version (any version, not only the one on screen). Pure, LF line endings; the
/// timed formats are the export's <c>.txt</c> (<see cref="TranscriptExport.ToText"/>), so a copy and an export read the same.
/// </summary>
public static class TranscriptCopy
{
    /// <summary>The formats worth offering for this version: speakers only with names, the translation only when there is one.</summary>
    public static IReadOnlyList<TranscriptCopyFormat> Available(bool hasSpeakerNames, bool hasTranslation)
    {
        var list = new List<TranscriptCopyFormat> { TranscriptCopyFormat.Text };
        if (hasSpeakerNames)
            list.Add(TranscriptCopyFormat.Speakers);
        list.Add(TranscriptCopyFormat.Times);
        if (hasTranslation)
            list.Add(TranscriptCopyFormat.Translation);
        return list;
    }

    /// <param name="speakers">Speaker name per segment index (<see cref="SpeakerExportOptions.NameBySegment"/>); null or empty = no names.</param>
    public static string Format(
        TranscriptDocument transcript, TranscriptCopyFormat format,
        IReadOnlyDictionary<int, string>? speakers = null, TranslationDocument? translation = null)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var names = speakers is { Count: > 0 } ? speakers : null;
        return format switch
        {
            TranscriptCopyFormat.Speakers when names is not null => ByTurns(transcript, names),
            TranscriptCopyFormat.Times => TranscriptExport.ToText(transcript, null, names).TrimEnd('\n'),
            TranscriptCopyFormat.Translation => TranscriptExport.ToText(transcript, translation, names).TrimEnd('\n'),
            _ => TranscriptDocument.JoinSegments(transcript.Segments),
        };
    }

    /// <summary>
    /// Consecutive segments of one speaker become one paragraph led by the name; a segment without a speaker starts a
    /// paragraph of its own without a name (it is not glued to the speaker before it).
    /// </summary>
    private static string ByTurns(TranscriptDocument transcript, IReadOnlyDictionary<int, string> names)
    {
        var sb = new StringBuilder();
        string? current = null;
        var open = false;
        foreach (var segment in transcript.Segments)
        {
            var text = segment.Text.Trim();
            if (text.Length == 0)
                continue;
            var name = names.TryGetValue(segment.Index, out var n) && !string.IsNullOrWhiteSpace(n) ? n.Trim() : null;
            if (open && name is not null && name == current)
            {
                sb.Append(' ').Append(text);
                continue;
            }
            if (open)
                sb.Append("\n\n");
            if (name is not null)
                sb.Append(name).Append(": ");
            sb.Append(text);
            current = name;
            open = true;
        }
        return sb.ToString();
    }
}
