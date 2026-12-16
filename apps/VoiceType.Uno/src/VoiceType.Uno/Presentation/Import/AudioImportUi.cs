using VoiceType.Uno.History;
using VoiceType.Uno.Localization;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace VoiceType.Uno.Presentation.Import;

/// <summary>
/// Menu > Import audio files: the system file picker with several files selected, then the files go to <see cref="AudioImportCoordinator"/>, which
/// saves them to History and queues their recognition. The picker and the work are separate: the import runs in the background and the Queue page
/// shows its progress, so the user can leave the page.
/// </summary>
internal static class AudioImportUi
{
    /// <summary>What the picker offers (the formats that decode somewhere: WAV and Opus everywhere, the rest through Media Foundation on Windows).</summary>
    public static readonly string[] Extensions = [".wav", ".mp3", ".ogg", ".opus", ".flac", ".m4a", ".aac", ".wma"];

    /// <summary>The import is offered on the desktop heads (the registration happens there only).</summary>
    public static bool IsAvailable => App.Services.GetService<AudioImportCoordinator>() is not null;

    /// <summary>Asks for the files and starts the import. False when nothing was picked.</summary>
    public static async Task<bool> PickAndStartAsync(XamlRoot? xamlRoot)
    {
        if (App.Services.GetService<AudioImportCoordinator>() is not { } coordinator)
            return false;

        var paths = await PickAsync(xamlRoot);
        if (paths.Count == 0)
            return false;

        var candidates = paths.Select(p => new ImportCandidate(p)).ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                await coordinator.ImportAsync(candidates);
            }
            catch (AudioImportException)
            {
                // Shown on the Queue page as the import's notice.
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[VoiceType.Uno] Import failed: {ex}");
            }
        });
        return true;
    }

    private static async Task<IReadOnlyList<string>> PickAsync(XamlRoot? xamlRoot)
    {
#if DEBUG
        // UI checks cannot drive the system file picker: VOICETYPE_IMPORT_PICK names the files it would return (separated by ';').
        if (Environment.GetEnvironmentVariable("VOICETYPE_IMPORT_PICK") is { Length: > 0 } scripted)
            return scripted.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
#endif
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            foreach (var extension in Extensions)
                picker.FileTypeFilter.Add(extension);
#if VOICE_TYPE_WINDOWS
            // WinAppSDK pickers need the owner window handle.
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(xamlRoot!.ContentIslandEnvironment.AppWindowId);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
#endif
            var files = await picker.PickMultipleFilesAsync();
            return files is null ? [] : files.Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] File picker unavailable: {ex.Message}");
            return [];
        }
    }
}
