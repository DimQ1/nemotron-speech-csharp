using SpeechLib.ModelDownload;

namespace VoiceType.Uno.Services;

/// <summary>What the device can run, for the choice of a speech model.</summary>
/// <param name="IsPhone">A phone or tablet: battery and heat count, only light models are chosen.</param>
/// <param name="LogicalProcessors">Logical processors.</param>
/// <param name="MemoryBytes">Physical memory, or the limit of the process when it is lower.</param>
public sealed record DeviceProfile(bool IsPhone, int LogicalProcessors, long MemoryBytes)
{
    /// <summary>From this many logical processors a model that needs half of a second per second of speech keeps up without being noticed.</summary>
    public const int StrongProcessors = 8;

    /// <summary>"8 GB" of a machine, less what the firmware and the graphics keep: the larger models take about 0.9 GB.</summary>
    public const long StrongMemoryBytes = 7L << 30;

    public static DeviceProfile Current(bool isPhone) =>
        new(isPhone, Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    public bool IsStrong => !IsPhone && LogicalProcessors >= StrongProcessors && MemoryBytes >= StrongMemoryBytes;
}

/// <summary>
/// The best speech model for a user: the fewest measured errors in the languages they dictate in among the models their device runs well. The first
/// start installs it, the Models page recommends it, and <see cref="ModelUpgrades"/> offers it to users of a much weaker one.
/// Everything it needs is in the catalog (<see cref="ModelResearch.ErrorsByLanguage"/>, <see cref="ModelDescriptor.Languages"/>, speed, size),
/// so a new model takes part as soon as it has an entry there.
/// </summary>
public static class ModelAdvisor
{
    /// <summary>
    /// Errors closer than this count as equal: a tenth is about what 250 clips can tell apart. Between equal models the recommended one of the
    /// catalog wins, then the one that makes fewer errors while other people talk in the background (not measured = last), then the faster one.
    /// </summary>
    public const double SameErrors = 1.10;

    /// <summary>A device that is not <see cref="DeviceProfile.IsStrong"/> gets models with a real-time factor (measured on our desktop) up to this.</summary>
    public const double LightRealTimeFactor = 0.2;

    /// <summary>Largest download for a strong device: leaves out the full-precision builds (2.5 GB for a few errors less).</summary>
    public const long MaxDownloadBytes = 1_000_000_000;

    /// <summary>Largest download for any other device; the memory a model takes grows with it.</summary>
    public const long MaxLightDownloadBytes = 800_000_000;

    /// <summary>
    /// The language the user speaks, as a primary code (<c>pt-BR</c> gives <c>pt</c>); null when nothing is known. The recognition language when
    /// one is chosen, else the language of the system when the app has no interface in it (the interface language is then a second choice), else
    /// the interface language.
    /// </summary>
    /// <param name="systemHasInterface">Whether the interface exists in the language of the system.</param>
    public static string? SpokenLanguage(string? recognition, string? ui, string? system, Func<string, bool> systemHasInterface)
    {
        if (Primary(recognition) is { } chosen && chosen != "auto")
            return chosen;
        if (Primary(system) is { } native && !systemHasInterface(native))
            return native;
        return Primary(ui) ?? Primary(system);
    }

    /// <summary>
    /// The model to install for these languages on this device: of the models that know the most of them the one with the fewest errors. No
    /// language = nothing is known about the user.
    /// </summary>
    public static ModelDescriptor Best(IReadOnlyList<string> languages, DeviceProfile device, IReadOnlyList<ModelDescriptor>? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(languages);
        ArgumentNullException.ThrowIfNull(device);
        var suitable = (catalog ?? ModelCatalog.Models).Where(m => RunsWell(m, device)).ToList();
        if (suitable.Count == 0)
            return ModelCatalog.Recommended;
        var known = suitable.Max(m => languages.Count(l => Knows(m, l)));
        suitable = suitable.Where(m => languages.Count(l => Knows(m, l)) == known).ToList();

        // Compared in the languages that were measured; a model without these measurements is never preferred on a guess.
        var measured = languages.Where(l => suitable.Any(m => m.Research.MeasuredErrors.ContainsKey(l))).ToList();
        if (measured.Count > 0 && suitable.Where(m => measured.All(m.Research.MeasuredErrors.ContainsKey)).ToList() is { Count: > 0 } complete)
            suitable = complete;
        else
            measured.Clear();

        var fewest = suitable.Min(m => Errors(m, measured));
        return suitable.Where(m => Errors(m, measured) <= fewest * SameErrors)
            .OrderBy(m => m.IsRecommended ? 0 : 1)
            .ThenBy(m => m.Research.BackgroundVoicesPercent ?? double.MaxValue)
            .ThenBy(m => m.Research.Speed!.RealTimeFactor)
            .ThenBy(m => m.SizeBytes)
            .First();
    }

    /// <summary>
    /// The errors in percent of two models side by side: on average over these languages, as far as both were measured in them, else over all
    /// languages both were measured in. Null without a common measurement.
    /// </summary>
    public static (double Model, double Other)? CommonErrors(ModelDescriptor model, ModelDescriptor other, IReadOnlyList<string> languages)
    {
        var (a, b) = (model.Research.MeasuredErrors, other.Research.MeasuredErrors);
        var both = a.Keys.Where(b.ContainsKey).ToList();
        var common = both.Where(languages.Contains).ToList();
        if (common.Count == 0)
            common = both;
        return common.Count == 0 ? null : (common.Average(l => a[l]), common.Average(l => b[l]));
    }

    /// <summary>The primary code of a language tag, null when empty.</summary>
    public static string? Primary(string? tag)
    {
        var code = tag?.Trim().Split('-', '_')[0].ToLowerInvariant();
        return string.IsNullOrEmpty(code) || code == "iv" ? null : code switch { "kz" => "kk", "no" => "nb", _ => code };
    }

    /// <summary>The model knows this language, or does not say which ones it knows.</summary>
    public static bool Knows(ModelDescriptor model, string language) =>
        model.Languages is null || model.Languages.Contains(language, StringComparer.OrdinalIgnoreCase);

    private static bool RunsWell(ModelDescriptor model, DeviceProfile device) =>
        model.Research is { Wer: not null, Speed: { } speed }
        && (device.IsStrong
            ? speed.IsRealtimeCapable && model.SizeBytes <= MaxDownloadBytes
            : speed.RealTimeFactor <= LightRealTimeFactor && model.SizeBytes <= MaxLightDownloadBytes);

    private static double Errors(ModelDescriptor model, List<string> languages)
    {
        var errors = model.Research.MeasuredErrors;
        return languages.Count > 0 ? languages.Average(l => errors[l]) : errors.Count > 0 ? errors.Values.Average() : model.Research.Wer!.TotalPercent;
    }
}
