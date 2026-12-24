using VoiceType.Uno.History;
using VoiceType.Uno.Presentation;
using VoiceType.Uno.Presentation.History;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Mcp;

/// <summary>Wires the MCP server into the app's service container (desktop heads only; this file is not compiled for Android and iOS).</summary>
internal static class McpComposition
{
    public static void Register(IServiceCollection services)
    {
        // The token lives in its own file in the data root, next to settings.json but never inside it.
        services.AddSingleton(_ => new McpTokenStore(McpTokenStore.FileIn(AppPaths.DataRoot)));
        services.AddSingleton(sp => new UiInvoker(sp.GetRequiredService<IUiScheduler>()));
        services.AddSingleton<McpServerHost>(sp => new McpServerHost(sp.GetRequiredService<McpTokenStore>(), () => BuildTools(sp), Log));
        services.AddSingleton<IMcpServerController>(sp => sp.GetRequiredService<McpServerHost>());
    }

    /// <summary>Starts the server at launch when Settings have it on. Off the UI thread, never throws.</summary>
    public static void StartIfEnabled(IServiceProvider services, McpSettings settings)
    {
        if (!settings.Enabled)
            return;
        var controller = services.GetRequiredService<IMcpServerController>();
        _ = Task.Run(() => controller.ApplyAsync(settings.Clone()));
    }

    private static McpToolSet BuildTools(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<SettingsStore>();
        var ui = sp.GetRequiredService<UiInvoker>();
        var history = new McpHistoryTools(
            sp.GetRequiredService<RecordingStore>(),
            sp.GetService<ISpeakerService>(),
            new HistoryRecordingRemover(ui),
            // A recording whose delete waits for its Undo window is gone for the client too (read without touching the UI-thread-bound coordinator).
            id => HistoryServices.DeletesIfCreated?.Pending.IsRecordingHidden(id) == true);
        var recording = new McpRecordingTools(new MainViewModelRecordingControl(sp.GetRequiredService<MainViewModel>(), ui));
        var transcriber = new McpFileTranscriber(
            new AppAudioFileReader(), new SelectedModelRecognizerSource(settings), sp.GetService<IDiarizerFactory>(), () => settings.Current.History,
            sp.GetService<VoiceType.Uno.Voices.IVoiceEmbedderFactory>());
        var import = new McpImportTools(
            sp.GetRequiredService<AudioImportCoordinator>(), sp.GetRequiredService<JobQueue>(), sp.GetRequiredService<RecordingStore>());
        return new McpToolSet(history, recording, transcriber, import);
    }

    /// <summary>One line per event in <c>mcp.log</c> of the data root: start, stop, port problems. Never a token, never a request.</summary>
    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            File.AppendAllText(Path.Combine(AppPaths.DataRoot, "mcp.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
            // Best-effort file logging.
        }
    }
}
