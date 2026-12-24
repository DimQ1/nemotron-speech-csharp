using SpeechLib.ModelDownload;

namespace VoiceType.Uno.Services;

/// <summary>A language to dictate in, with its name in the language itself.</summary>
public sealed record SpokenLanguage(string Code, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// The languages the user dictates in (<see cref="AppSettings.SpokenLanguages"/>): asked at the first start and changed in Settings, they decide
/// which speech model is installed and offered (<see cref="ModelAdvisor"/>).
/// </summary>
public static class SpokenLanguages
{
    /// <summary>Names in the languages themselves, like the choice of the interface language: everybody finds their own in any interface.</summary>
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ar"] = "العربية", ["az"] = "Azərbaycanca", ["ba"] = "Башҡортса", ["be"] = "Беларуская", ["bg"] = "Български", ["cs"] = "Čeština",
        ["da"] = "Dansk", ["de"] = "Deutsch", ["el"] = "Ελληνικά", ["en"] = "English", ["es"] = "Español", ["et"] = "Eesti", ["fi"] = "Suomi",
        ["fr"] = "Français", ["hi"] = "हिन्दी", ["hr"] = "Hrvatski", ["hu"] = "Magyar", ["hy"] = "Հայերեն", ["it"] = "Italiano", ["ja"] = "日本語",
        ["ka"] = "ქართული", ["kk"] = "Қазақша", ["ko"] = "한국어", ["ky"] = "Кыргызча", ["lt"] = "Lietuvių", ["lv"] = "Latviešu", ["mt"] = "Malti",
        ["nb"] = "Norsk", ["nl"] = "Nederlands", ["pl"] = "Polski", ["pt"] = "Português", ["ro"] = "Română", ["ru"] = "Русский",
        ["sk"] = "Slovenčina", ["sl"] = "Slovenščina", ["sv"] = "Svenska", ["tg"] = "Тоҷикӣ", ["tk"] = "Türkmençe", ["tr"] = "Türkçe",
        ["tt"] = "Татарча", ["uk"] = "Українська", ["uz"] = "Oʻzbekcha", ["vi"] = "Tiếng Việt", ["zh"] = "中文",
    };

    /// <summary>The name of a language in itself, or its code.</summary>
    public static string NameOf(string code) => Names.GetValueOrDefault(code, code);

    /// <summary>"Русский, English": the names of these languages.</summary>
    public static string Describe(IEnumerable<string> codes) => string.Join(", ", codes.Select(NameOf));

    /// <summary>
    /// Every language a model of the catalog knows, by name; the likely ones first: those chosen already, the languages of the interface and of the
    /// system, English.
    /// </summary>
    public static IReadOnlyList<SpokenLanguage> Options(IEnumerable<string> chosen, string? ui, string? system)
    {
        var likely = chosen.Append(ModelAdvisor.Primary(ui)).Append(ModelAdvisor.Primary(system)).Append("en")
            .Where(l => l is not null && ModelCatalog.Languages.Contains(l)).Select(l => l!).Distinct().ToList();
        return likely.Concat(ModelCatalog.Languages.Except(likely).OrderBy(NameOf, StringComparer.InvariantCultureIgnoreCase))
            .Select(l => new SpokenLanguage(l, NameOf(l))).ToList();
    }

    /// <summary>
    /// The languages the models are chosen for: the answer of the user (and the recognition language, when one is set besides), else the best guess
    /// (<see cref="ModelAdvisor.SpokenLanguage"/>).
    /// </summary>
    public static IReadOnlyList<string> Of(AppSettings settings, string? ui, string? system, Func<string, bool> systemHasInterface)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var recognition = ModelAdvisor.Primary(settings.Language) is { } set && set != "auto" ? set : null;
        if (settings.SpokenLanguages.Count > 0)
            return recognition is null || settings.SpokenLanguages.Contains(recognition) ? settings.SpokenLanguages : [.. settings.SpokenLanguages, recognition];
        return ModelAdvisor.SpokenLanguage(recognition, ui, system, systemHasInterface) is { } guess ? [guess] : [];
    }

    /// <summary>
    /// Stores the answer. One language only is also the recognition language, for the models that take one; it goes back to automatic when more
    /// languages are added. A recognition language the user set by hand is left alone.
    /// </summary>
    public static void Choose(AppSettings settings, IEnumerable<string> codes)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var before = settings.SpokenLanguages;
        var after = codes.Distinct().ToList();
        var automatic = ModelAdvisor.Primary(settings.Language) is null or "auto";
        if (automatic || (before.Count == 1 && string.Equals(settings.Language, before[0], StringComparison.OrdinalIgnoreCase)))
            settings.Language = after.Count == 1 && SettingsText.LanguageCodes.Contains(after[0]) ? after[0] : "auto";
        settings.SpokenLanguages = after;
    }
}
