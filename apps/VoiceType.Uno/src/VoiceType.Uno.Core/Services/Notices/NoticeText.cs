using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Notices;

/// <summary>The lines of one notice on the notices screen (labels in the interface language, the texts as written in <see cref="ThirdPartyNotices"/>). No UI types.</summary>
public static class NoticeText
{
    public static string SectionTitle(NoticeKind kind) => kind switch
    {
        NoticeKind.VoiceModel => Loc.T("Notices.Section.Voice"),
        NoticeKind.Export => Loc.T("Notices.Section.Exports"),
        _ => Loc.T("Notices.Section.Other"),
    };

    /// <summary>Author, licence (with the link to its text), source, changes: one line each, in this order; the credit line comes separately.</summary>
    public static IReadOnlyList<string> Lines(ThirdPartyNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        var lines = new List<string>
        {
            Loc.F("Notices.Field.Author", notice.Author),
            Loc.F("Notices.Field.Licence", notice.Licence),
        };
        if (!string.IsNullOrWhiteSpace(notice.LicenceUrl))
            lines.Add(Loc.F("Notices.Field.LicenceLink", notice.LicenceUrl));
        lines.Add(Loc.F("Notices.Field.Source", notice.Source));
        lines.Add(string.IsNullOrWhiteSpace(notice.Changes) ? Loc.T("Notices.Field.Unchanged") : Loc.F("Notices.Field.Changes", notice.Changes));
        return lines;
    }

    /// <summary>The notices of one kind, in the order of the list; an empty kind gives an empty list.</summary>
    public static IReadOnlyList<ThirdPartyNotice> Section(NoticeKind kind) => ThirdPartyNotices.OfKind(kind);
}
