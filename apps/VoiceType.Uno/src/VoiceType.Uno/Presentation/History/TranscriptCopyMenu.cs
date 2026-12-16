using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using Windows.ApplicationModel.DataTransfer;

namespace VoiceType.Uno.Presentation.History;

/// <summary>
/// The "Copy" menu of a recording: the text of ANY version, plain, by speaker turns, with times, or with the translation
/// (<see cref="TranscriptCopy"/>). Opened by the copy button of the transcript (the version on screen) and by "Copy" in the
/// menu of a version card.
/// </summary>
internal static class TranscriptCopyMenu
{
    private sealed record CopySource(
        TranscriptDocument Transcript, IReadOnlyDictionary<int, string> Names, TranslationDocument? Translation, string? Language);

    /// <summary>Loads the version off the UI thread and shows the formats it has under <paramref name="anchor"/>.</summary>
    public static async Task ShowAsync(FrameworkElement anchor, string recordingId, string? versionId)
    {
        if (await LoadAsync(recordingId, versionId) is not { } source)
            return;
        var menu = new MenuFlyout();
        foreach (var item in Items(source))
            menu.Items.Add(item);
        menu.ShowAt(anchor);
    }

    /// <summary>
    /// "Copy" as a sub-menu for a menu that is about to open (the version card menu): loaded first, because a second flyout
    /// opened from an item of the first one on the same anchor is closed together with it. Null when the version is not readable.
    /// </summary>
    public static async Task<MenuFlyoutSubItem?> SubItemAsync(string recordingId, string? versionId)
    {
        if (await LoadAsync(recordingId, versionId) is not { } source)
            return null;
        var sub = new MenuFlyoutSubItem { Text = Loc.T("Recording.VersionMenu.Copy"), Icon = new SymbolIcon(Symbol.Copy), MinHeight = 44 };
        foreach (var item in Items(source))
            sub.Items.Add(item);
        return sub;
    }

    private static async Task<CopySource?> LoadAsync(string recordingId, string? versionId)
    {
        try
        {
            return await Task.Run(() => Load(recordingId, versionId));
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Console.WriteLine($"[VoiceType.Uno] Copy: version not readable: {ex.Message}");
            return null;
        }
    }

    private static IEnumerable<MenuFlyoutItem> Items(CopySource source)
    {
        foreach (var format in TranscriptCopy.Available(source.Names.Count > 0, source.Translation is not null))
        {
            var item = new MenuFlyoutItem { Text = Label(format, source), MinHeight = 44 };
            item.Click += (_, _) => Copy(TranscriptCopy.Format(source.Transcript, format, source.Names, source.Translation));
            yield return item;
        }
    }

    private static CopySource? Load(string recordingId, string? versionId)
    {
        var store = HistoryServices.Recordings;
        var entry = store.Get(recordingId);
        var version = versionId ?? entry?.Manifest.CurrentVersion;
        if (entry is null || version is null || entry.Manifest.FindVersion(version) is null)
            return null;
        var transcript = store.LoadTranscript(recordingId, version);

        TranslationDocument? translation = null;
        string? language = null;
        try
        {
            if (HistoryUiExport.PickTranslation(entry.Manifest, version) is { } info)
            {
                translation = store.LoadTranslation(recordingId, info.Id);
                language = info.TargetLanguage;
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            // The translation is optional.
        }

        IReadOnlyDictionary<int, string> names = new Dictionary<int, string>();
        try
        {
            names = SpeakerExportOptions.From(SpeakerServices.Current?.GetLayer(recordingId, version), includeNames: true).NameBySegment;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            // Speaker names are optional.
        }
        return new CopySource(transcript, names, translation, language);
    }

    private static string Label(TranscriptCopyFormat format, CopySource source) => format switch
    {
        TranscriptCopyFormat.Speakers => Loc.T("Recording.Copy.Speakers"),
        TranscriptCopyFormat.Times => source.Names.Count > 0 ? Loc.T("Recording.Copy.SpeakersTimes") : Loc.T("Recording.Copy.Times"),
        TranscriptCopyFormat.Translation => Loc.F("Recording.Copy.Translation", (source.Language ?? "").ToUpperInvariant()),
        _ => Loc.T("Recording.Copy.Text"),
    };

    private static void Copy(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
