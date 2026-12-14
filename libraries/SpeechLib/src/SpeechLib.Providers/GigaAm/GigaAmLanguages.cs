namespace SpeechLib.GigaAm;

/// <summary>
/// Maps what callers pass as a language (<c>auto</c>, ISO 639-1, BCP-47 such as <c>de-DE</c>, the legacy <c>kz</c> for Kazakh, or a
/// Nemotron numeric language id from <see cref="LanguageMapper"/>) to the model's conditioning slot: 0 is auto, language <c>i</c> of the
/// manifest is slot <c>i + 1</c>.
/// </summary>
internal static class GigaAmLanguages
{
    /// <summary>The slot and the normalised code for <paramref name="value"/>; null when the model does not know the language.</summary>
    public static int? TrySlot(GigaAmModelConfig config, string? value, out string code)
    {
        code = "auto";
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return 0;

        if (int.TryParse(text, out var id))
        {
            var mapped = LanguageMapper.CodeForId(id);
            if (mapped is null || mapped.Equals("auto", StringComparison.OrdinalIgnoreCase))
                return mapped is null ? null : 0;
            text = mapped;
        }

        var primary = text.Split('-', '_')[0].ToLowerInvariant();
        if (config.LanguageAliases.TryGetValue(primary, out var alias))
            primary = alias;
        for (var i = 0; i < config.Languages.Count; i++)
        {
            if (config.Languages[i] == primary)
            {
                code = primary;
                return i + 1;
            }
        }
        return null;
    }

    /// <summary>The normalised code (<c>auto</c> included) or null when unsupported.</summary>
    public static string? Normalize(GigaAmModelConfig config, string? value) =>
        TrySlot(config, value, out var code) is null ? null : code;
}
