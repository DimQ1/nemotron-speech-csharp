using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Services;

/// <summary>A better model for the user of <paramref name="FromFolder"/>.</summary>
/// <param name="FromFolder">Folder name of the speech model in use.</param>
/// <param name="From">Its catalog entry, for the measured numbers; null when it has none.</param>
/// <param name="To">The model to offer.</param>
/// <param name="IsInstalled">It is on disk already: offer to switch, not to download.</param>
/// <param name="Languages">The languages of the user: the errors are shown for them when they were measured.</param>
public sealed record ModelUpgradeOffer(string FromFolder, ModelDescriptor? From, ModelDescriptor To, bool IsInstalled, IReadOnlyList<string> Languages);

/// <summary>What the choice of an offer depends on besides the catalog.</summary>
/// <param name="Languages">The languages the user dictates in (<see cref="SpokenLanguages.Of"/>).</param>
/// <param name="Device">What the device can run: a slower model is only offered on a strong one.</param>
/// <param name="IsInstalled">Whether a complete model folder of this name is on disk.</param>
public sealed record ModelUpgradeContext(IReadOnlyList<string> Languages, DeviceProfile Device, Func<string, bool> IsInstalled);

/// <summary>What to do with the new model when its download is done.</summary>
public enum ModelUpgradeSwitch
{
    /// <summary>Switch to it now.</summary>
    Now,

    /// <summary>A recording runs: switching would stop it, so wait for Stop.</summary>
    AfterRecording,

    /// <summary>The user chose another model in the meantime: leave the choice alone.</summary>
    No,
}

/// <summary>
/// "A better speech model is available": what to offer to the user of an older or weaker model. Either the model that would be installed for
/// them today (<see cref="ModelAdvisor"/>), when it makes at least a third fewer errors in their languages or knows one of the languages they chose
/// that their model does not know, or the next version of their model
/// (<see cref="ModelDescriptor.Replaces"/>). Both are data of the catalog, so a new model reaches the users with the app update that knows it.
/// Nothing is asked over the network.
/// </summary>
public static class ModelUpgrades
{
    /// <summary>"Later" hides the offer for this long.</summary>
    public static readonly TimeSpan SnoozeTime = TimeSpan.FromDays(7);

    /// <summary>
    /// Another model is offered only when the one in use makes this many times its errors. Less is not worth a new download, and the user may have
    /// chosen their model for its speed or size.
    /// </summary>
    public const double MuchBetter = 1.5;

    /// <summary>Measured speeds closer than this count as equal.</summary>
    private const double SpeedTolerance = 1.1;

    /// <summary>
    /// The offer for the model in use, or null: nothing better, not suitable for this user, declined for good
    /// (<see cref="AppSettings.DeclinedModelUpgrades"/>) or put off (<see cref="AppSettings.ModelUpgradeSnoozedUntil"/>).
    /// </summary>
    public static ModelUpgradeOffer? Find(string? activeFolder, AppSettings settings, ModelUpgradeContext context, DateTimeOffset now, IReadOnlyList<ModelDescriptor>? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(activeFolder) || settings.ModelUpgradeSnoozedUntil > now)
            return null;
        catalog ??= ModelCatalog.Models;
        var from = Entry(activeFolder, catalog);

        var next = NextVersion(activeFolder, from, context, catalog);
        var offered = new[] { MuchBetterModel(from, next, settings, context, catalog), next }.FirstOrDefault(m =>
            m is not null && settings.DeclinedModelUpgrades?.Contains(m.SubfolderName, StringComparer.OrdinalIgnoreCase) != true);
        return offered is null ? null : new ModelUpgradeOffer(activeFolder, from, offered, context.IsInstalled(offered.SubfolderName), context.Languages);
    }

    /// <summary>
    /// The model for this user, when it is much better than the one in use, or better than the next version of that one (a download is due then
    /// anyway); null for a model the catalog does not know.
    /// </summary>
    private static ModelDescriptor? MuchBetterModel(ModelDescriptor? from, ModelDescriptor? next, AppSettings settings, ModelUpgradeContext context, IReadOnlyList<ModelDescriptor> catalog)
    {
        if (from is null)
            return null;
        var best = ModelAdvisor.Best(context.Languages, context.Device, catalog);
        if (ReferenceEquals(best, from) || context.Languages.Any(l => ModelAdvisor.Knows(from, l) && !ModelAdvisor.Knows(best, l)))
            return null; // in use already, or a loss: no gain is worth a language
        // A guessed language is no reason to leave a model that does not know it: the user may well dictate in another one.
        if (settings.SpokenLanguages.Any(l => !ModelAdvisor.Knows(from, l) && ModelAdvisor.Knows(best, l)))
            return best;
        return Worse(from, best, MuchBetter) || (next is not null && Worse(next, best, ModelAdvisor.SameErrors)) ? best : null;

        bool Worse(ModelDescriptor model, ModelDescriptor other, double times) =>
            ModelAdvisor.CommonErrors(model, other, context.Languages) is { } errors && errors.Model >= errors.Other * times;
    }

    /// <summary>Follows the chain (A is replaced by B, B by C) to the newest version that suits this user.</summary>
    private static ModelDescriptor? NextVersion(string activeFolder, ModelDescriptor? from, ModelUpgradeContext context, IReadOnlyList<ModelDescriptor> catalog)
    {
        ModelDescriptor? best = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { activeFolder };
        for (var folder = activeFolder; ;)
        {
            var next = catalog.FirstOrDefault(m => m.Replaces?.Contains(folder, StringComparer.OrdinalIgnoreCase) == true && !seen.Contains(m.SubfolderName));
            if (next is null)
                return best;
            folder = next.SubfolderName;
            seen.Add(folder);
            if (Suits(activeFolder, from, next, context))
                best = next;
        }
    }

    /// <summary>The user does not want this model: it is not offered again, a later one is.</summary>
    public static void Decline(AppSettings settings, ModelUpgradeOffer offer)
    {
        if (!settings.DeclinedModelUpgrades.Contains(offer.To.SubfolderName, StringComparer.OrdinalIgnoreCase))
            settings.DeclinedModelUpgrades.Add(offer.To.SubfolderName);
    }

    /// <summary>What to do when the offered model is on disk.</summary>
    /// <param name="activeFolder">Folder name of the model in use now.</param>
    public static ModelUpgradeSwitch WhenReady(ModelUpgradeOffer offer, string? activeFolder, bool isRecording) =>
        !string.Equals(offer.FromFolder, activeFolder, StringComparison.OrdinalIgnoreCase) ? ModelUpgradeSwitch.No
        : isRecording ? ModelUpgradeSwitch.AfterRecording
        : ModelUpgradeSwitch.Now;

    private static bool Suits(string fromFolder, ModelDescriptor? from, ModelDescriptor to, ModelUpgradeContext context)
    {
        // A loss is no upgrade: a newer build can be weaker in a language and no longer state it (Alloy and Slovenian).
        if (from is not null && context.Languages.Any(l => ModelAdvisor.Knows(from, l) && !ModelAdvisor.Knows(to, l)))
            return false;
        // A newer build of the same repository: the same class of model.
        if (fromFolder.StartsWith(to.RepoId[(to.RepoId.LastIndexOf('/') + 1)..] + "-", StringComparison.OrdinalIgnoreCase))
            return true;
        return CoversLanguage(from, to, context) && (context.Device.IsStrong || !IsSlower(from, to));
    }

    private static bool CoversLanguage(ModelDescriptor? from, ModelDescriptor to, ModelUpgradeContext context) =>
        context.Languages.All(l => ModelAdvisor.Knows(to, l))
        || (from?.Languages is { } known && known.All(l => to.Languages!.Contains(l, StringComparer.OrdinalIgnoreCase)));

    /// <summary>Slower, or not known to be as fast.</summary>
    private static bool IsSlower(ModelDescriptor? from, ModelDescriptor to) =>
        from?.Research.Speed is not { } old || to.Research.Speed is not { } now || now.RealTimeFactor > old.RealTimeFactor * SpeedTolerance;

    /// <summary>
    /// The catalog entry, or the former one, with the measured numbers of an installed folder. The first-run model of the versions before the choice by language and
    /// device is not in the catalog; it is the INT4 0.56 s build with another opset stamp (docs/research/onnx/opset24-conversion.md).
    /// </summary>
    private static ModelDescriptor? Entry(string folder, IReadOnlyList<ModelDescriptor> catalog)
    {
        var name = folder.Equals(KnownModels.DefaultFolder, StringComparison.OrdinalIgnoreCase) ? KnownModels.DefaultMeasuredAs : folder;
        return catalog.Concat(ModelCatalog.Retired).FirstOrDefault(m => m.SubfolderName.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>The texts of a <see cref="ModelUpgradeOffer"/>: the banner of the main screen and the dialog behind it.</summary>
public static class ModelUpgradeText
{
    public static string Banner(ModelUpgradeOffer offer) => Loc.F("Models.Upgrade.Banner", offer.To.CommercialName);

    public static string Intro(ModelUpgradeOffer offer) =>
        Loc.F("Models.Upgrade.Intro", KnownModels.Describe(offer.FromFolder), ModelCatalogText.Title(offer.To));

    /// <summary>The measured differences, one line each; a number that is not known is left out.</summary>
    public static IReadOnlyList<string> Facts(ModelUpgradeOffer offer)
    {
        var lines = new List<string>();
        if (offer.From is { } known && offer.Languages.Where(l => !ModelAdvisor.Knows(known, l) && ModelAdvisor.Knows(offer.To, l)).ToList() is { Count: > 0 } added)
            lines.Add(Loc.F("Models.Upgrade.Languages", SpokenLanguages.Describe(added)));
        if (offer.From is { } from && ModelAdvisor.CommonErrors(offer.To, from, offer.Languages) is { } errors)
            lines.Add(Loc.F("Models.Upgrade.Errors", errors.Model, errors.Other));
        else if (offer.To.Research.Wer is { } wer)
            lines.Add(Loc.F("Models.Upgrade.ErrorsOnly", ModelAdvisor.CommonErrors(offer.To, offer.To, offer.Languages)?.Model ?? wer.TotalPercent));
        if (offer.To.Research.LongSpeechPercent is { } longNew && offer.From?.Research.LongSpeechPercent is { } longOld)
            lines.Add(Loc.F("Models.Upgrade.LongErrors", longNew, longOld));
        if (offer.To.Research.Speed is { } speed)
        {
            lines.Add(offer.From?.Research.Speed is { } old
                ? Loc.F("Models.Upgrade.Speed", speed.SpeedMultiplier, old.SpeedMultiplier)
                : Loc.F("Models.Upgrade.SpeedOnly", speed.SpeedMultiplier));
        }
        lines.Add(offer.IsInstalled ? Loc.T("Models.Upgrade.Installed") : Loc.F("Models.Upgrade.Size", offer.To.SizeText));
        return lines;
    }

    /// <summary>What happens after the button.</summary>
    public static string After(ModelUpgradeOffer offer) =>
        Loc.T(offer.IsInstalled ? "Models.Upgrade.AfterSwitch" : "Models.Upgrade.AfterDownload");
}
