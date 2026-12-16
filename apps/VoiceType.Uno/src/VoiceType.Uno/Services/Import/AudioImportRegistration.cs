using Microsoft.Extensions.DependencyInjection;
using VoiceType.Uno.History;
using VoiceType.Uno.Services.Jobs;

namespace VoiceType.Uno.Services;

/// <summary>
/// Registers Menu > Import audio files and the MCP import: <see cref="AudioImportService"/> over the History store, the job queue and the Reprocess chain,
/// and the <see cref="AudioImportCoordinator"/> the menu, the Queue page and the MCP tool share. Desktop heads only: the phones offer no import yet
/// (they decode only WAV and Ogg Opus, not what a phone records). Needs <see cref="RecordingStore"/>, <see cref="JobQueue"/>, <see cref="ReprocessChain"/>,
/// <see cref="HistoryMaintenance"/> and <see cref="SettingsStore"/> registered (<c>AddHistoryJobs</c>).
/// </summary>
internal static class AudioImportRegistration
{
    public static IServiceCollection AddAudioImport(this IServiceCollection services)
    {
        services.AddSingleton(sp => new AudioImportService(
            sp.GetRequiredService<RecordingStore>(),
            sp.GetRequiredService<JobQueue>(),
            sp.GetRequiredService<ReprocessChain>(),
            new AppAudioFileReader(),
            () => BuildContext(sp),
            ready: () => sp.GetRequiredService<HistoryMaintenance>().Recovered));
        services.AddSingleton(sp => new AudioImportCoordinator(sp.GetRequiredService<AudioImportService>()));
        return services;
    }

    /// <summary>What the import decides on: the selected speech model, the language and History settings, the speaker and Gemma models.</summary>
    private static ImportContext BuildContext(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<SettingsStore>().Snapshot();
        var path = ModelPathResolver.FindExistingModelPath(settings) ?? settings.ModelPath;
        var model = string.IsNullOrWhiteSpace(path) ? null : InstalledAsrModels.TryDescribe(path);
        return new ImportContext(
            settings.History.Clone(),
            model?.Folder,
            model?.Descriptor?.RepoId,
            string.IsNullOrWhiteSpace(settings.Language) ? "auto" : settings.Language,
            sp.GetService<ISpeakerService>()?.IsModelAvailable ?? false,
            GemmaAvailability.IsInstalled,
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS());
    }
}
