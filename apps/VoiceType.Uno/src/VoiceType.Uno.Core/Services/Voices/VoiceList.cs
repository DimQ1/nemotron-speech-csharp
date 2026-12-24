using System.Globalization;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Voices;

/// <summary>
/// One person of the voices sheet. The library may hold tens of thousands of people and the list shows a dozen at a time, so the texts are made when a row is shown.
/// </summary>
/// <param name="Title">The name, or "Voice 12".</param>
/// <param name="Seconds">Speech behind the vectors of the model in use; null when there are none.</param>
/// <param name="Heard">The recordings of the voice; null when none is left.</param>
public sealed record VoiceListItem(string Id, string Title, bool IsNamed, int? Number, double? Seconds, VoiceHeard? Heard, DateTimeOffset LastHeard)
{
    /// <summary>"0:45 of speech · 3 recordings, last on 24 Dec 12:10".</summary>
    public string Line => VoiceUi.PersonLine(Seconds) + (Heard is null ? "" : " · " + VoiceUi.HeardLine(Heard, DateTimeOffset.Now));

    public string RenameText => Loc.T(IsNamed ? "Voices.Sheet.Rename" : "Voices.Sheet.GiveName");

    /// <summary>Accessible name of the rename button.</summary>
    public string RenameName => Loc.F("Voices.Sheet.RenameName", Title);

    /// <summary>Accessible name of the forget button.</summary>
    public string ForgetName => Loc.F("Voices.Sheet.ForgetName", Title);
}

/// <summary>What the voices sheet shows.</summary>
/// <param name="Items">Everybody, in the order of the list.</param>
public sealed record VoiceListData(VoiceStatus Status, IReadOnlyList<VoiceListItem> Items);

/// <summary>The people of the library as the voices sheet lists, searches and compares them. No UI types; the calls read the library and all manifests: off the UI thread.</summary>
public static class VoiceList
{
    /// <summary>People with names in alphabetical order, then the numbers, the voice heard last first. Empty without a voice model.</summary>
    public static VoiceListData Load(VoiceService service)
    {
        var status = service.Status;
        if (status.Model is not { } model)
            return new VoiceListData(status, []);
        var heard = service.HeardIn();
        var items = service.Library.People.Select(p => ItemOf(p, model.Space, heard.GetValueOrDefault(p.Id)));
        return new VoiceListData(status, Sort(items));
    }

    internal static VoiceListItem ItemOf(VoicePerson person, string space, VoiceHeard? heard) =>
        new(person.Id, VoiceUi.DisplayName(person), person.IsNamed, person.Number,
            person.Vectors.Any(v => v.Space == space) ? VoiceLibrary.SecondsOf(person, space) : null,
            heard, heard?.Last ?? person.HeardAt ?? person.UpdatedAt);

    internal static IReadOnlyList<VoiceListItem> Sort(IEnumerable<VoiceListItem> items)
    {
        var groups = items.ToLookup(i => i.IsNamed);
        return
        [
            .. groups[true].OrderBy(i => i.Title, StringComparer.Create(Loc.Culture, ignoreCase: true)),
            .. groups[false].OrderByDescending(i => i.LastHeard).ThenBy(i => i.Number),
        ];
    }

    /// <summary>
    /// The people a query finds, in the order of the list: every word of it is part of the title, case and accents aside ("mull" finds "Anna Müller", "12" finds "Voice 12"
    /// and "Voice 120"). The voice with exactly the number that was typed comes first. An empty query finds everybody.
    /// </summary>
    public static IReadOnlyList<VoiceListItem> Search(IReadOnlyList<VoiceListItem> items, string? query)
    {
        var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return items;
        var compare = Loc.Culture.CompareInfo;
        var found = items.Where(i => words.All(w => compare.IndexOf(i.Title, w, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0)).ToList();
        if (int.TryParse(words[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            var exact = found.FindIndex(i => !i.IsNamed && i.Number == number);
            if (exact > 0)
            {
                var item = found[exact];
                found.RemoveAt(exact);
                found.Insert(0, item);
            }
        }
        return found;
    }

    /// <summary>
    /// The two most alike people the user was not asked about yet ("Find duplicates"), or null. The first one stays when they are merged: the one with a name, else the
    /// older number.
    /// </summary>
    public static (VoicePerson Keep, VoicePerson Drop)? FindDuplicate(VoiceService service)
    {
        if (service.ActiveModel is not { } model || VoiceDuplicates.FindPairs(service.Library, model) is not [var best, ..])
            return null;
        return VoiceService.Order(best.A, best.B);
    }
}
