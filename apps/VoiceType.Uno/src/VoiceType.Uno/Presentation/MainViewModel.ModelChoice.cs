using SpeechLib.ModelDownload;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Presentation.SettingsUi;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Presentation;

/// <summary>
/// Which speech model the app installs by itself (first start, "model missing" banner) and recommends: the best one by measured errors for the
/// languages the user dictates in, on this device (<see cref="ModelAdvisor"/>).
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The first download does not wait longer than this for the first-run questions; the system language decides then.</summary>
    private static readonly TimeSpan LanguageAnswerWait = TimeSpan.FromMinutes(5);

    private static DeviceProfile Device { get; } = DeviceProfile.Current(PlatformUi.IsAndroidLayout || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS());

    /// <summary>The languages the user dictates in: the answer, or the best guess until there is one.</summary>
    public IReadOnlyList<string> DictationLanguages => SpokenLanguages.Of(Settings, Loc.Current.Code, Loc.SystemLanguage, Loc.HasInterface);

    /// <summary>The user was never asked (an installation from before the question).</summary>
    public bool AreDictationLanguagesUnknown => Settings.SpokenLanguages.Count == 0;

    /// <summary>The best model for this user on this device.</summary>
    public ModelDescriptor SuggestedAsrModel => ModelAdvisor.Best(DictationLanguages, Device);

    /// <summary>Stores the answer; the recognition language and the offer of a better model follow. UI thread.</summary>
    public async Task SetDictationLanguagesAsync(IReadOnlyList<string> codes)
    {
        var settings = await _settingsStore.MutateAsync(s => SpokenLanguages.Choose(s, codes));
        ProjectSettingsSnapshot(settings);
        await Task.Run(() => _recognition.ApplyRuntimeSettings(settings));
        RefreshModelUpgrade();
    }

    /// <summary>
    /// The download that gives the app a speech model: the selected model again when its files are damaged, else <see cref="SuggestedAsrModel"/>.
    /// </summary>
    private ModelDownloadRequest CreateAsrModelRequest(ModelStorageLayout layout)
    {
        var damaged = ModelPathResolver.CheckIntegrity(Settings.ModelPath) == ModelPathResolver.ModelIntegrity.Broken
            ? ModelCatalog.FindBySubfolder(Settings.SelectedModel ?? "")
            : null;
        var model = damaged ?? SuggestedAsrModel;
        Console.WriteLine($"[VoiceType.Uno] Speech model to install: {model.SubfolderName} (languages: {string.Join(' ', DictationLanguages)}; "
            + $"{Device.LogicalProcessors} processors, {Device.MemoryBytes >> 30} GB{(Device.IsPhone ? ", phone" : "")}{(damaged is null ? "" : ", damaged files")})");
        return ModelDownloadRequest.ForCatalogModel(model, layout.AsrDir);
    }
}
