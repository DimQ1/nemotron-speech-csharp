using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Dispatching;
using Uno.Resizetizer;
using SpeechLib.LiteRT;
using SpeechLib.ModelDownload;
using VoiceType.Hotkeys;
using VoiceType.Hotkeys.Windows;
using VoiceType.Uno.History;
using VoiceType.Uno.Presentation;
using VoiceType.Uno.Services;
using VoiceType.Uno.Services.Audio;
using VoiceType.Uno.Services.Jobs;
using VoiceType.Uno.Services.Playback;
using VoiceType.Uno.Services.Platform;
using VoiceType.Uno.Services.Platform.Linux;
#if VOICE_TYPE_MEETINGS
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Services.Meetings;
#endif

namespace VoiceType.Uno;

public partial class App : Application
{
    /// <summary>
    /// Initializes the singleton application object. This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        this.InitializeComponent();
        // A XAML failure on the WinUI head ends as a fail-fast 0xC000027B with no managed trace; keep its message.
        UnhandledException += (_, e) => LogError($"Unhandled: {e.Message}{Environment.NewLine}{e.Exception}");
    }

    /// <summary>Appends a line to errors.log in the data root.</summary>
    private static void LogError(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            File.AppendAllText(AppPaths.ErrorLogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // Best-effort file logging.
        }
    }

    protected Window? MainWindow { get; private set; }
    protected IHost? Host { get; private set; }

    /// <summary>Composition Root — service provider for the running app.</summary>
    public static IServiceProvider Services =>
        (Current as App)?.Host?.Services
        ?? throw new InvalidOperationException("App host is not initialized yet.");

    /// <summary>Appends a host lifecycle line (who disposed the Gemma host, worker failures) to host.log in the data root.</summary>
    private static void LogHostDiagnostics(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            File.AppendAllText(
                Path.Combine(AppPaths.DataRoot, "host.log"),
                $"{DateTime.Now:HH:mm:ss.fff} [GemmaHost] {message}{Environment.NewLine}");
        }
        catch
        {
            // Best-effort file logging.
        }
    }

    /// <summary>Appends a line about model-storage migration to models-migration.log in the data root.</summary>
    private static void LogModelStorage(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            File.AppendAllText(
                Path.Combine(AppPaths.DataRoot, "models-migration.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
            // Best-effort file logging.
        }
    }

    /// <summary>
    /// A pending "Move app data" (Settings > Storage): moves settings, chats, the queue and logs to the folder the user chose and flips
    /// the pointer, before anything reads <see cref="AppPaths.DataRoot"/>. Skipped in the DEBUG sandbox, whose root is fixed.
    /// </summary>
    private static void PrepareDataLocation()
    {
        try
        {
            if (!AppPaths.IsDataRootSandboxed)
                DataLocation.RunAtStartup(AppPaths.DefaultDataRoot);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] App data move failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The Microsoft Store update from VoiceType.WinUI (same package identity, so the same data folder): converts the WinUI
    /// settings.json once and moves its translation model into llm/, before the model-storage migration sorts the speech models.
    /// </summary>
    private static void ImportWinUiData()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            var report = WinUiDataImport.RunAtStartup(AppPaths.DataRoot, AppPaths.VirtualDataRoot, LogModelStorage);
            if (report.SettingsImported)
                LogModelStorage($"VoiceType.WinUI settings taken over (original in {WinUiDataImport.BackupFileName})"
                    + (report.DroppedSettings.Count == 0 ? "" : $"; defaults for {string.Join(", ", report.DroppedSettings)}"));
        }
        catch (Exception ex)
        {
            LogModelStorage($"VoiceType.WinUI import failed: {ex}");
        }
    }

    /// <summary>The Hugging Face address; a DEBUG build can point it at a local test server (<c>VOICETYPE_HF_BASE_URL</c>), a release build never does.</summary>
    private static string HubBaseUrl()
    {
#if DEBUG
        if (Environment.GetEnvironmentVariable("VOICETYPE_HF_BASE_URL") is { Length: > 0 } url)
            return url;
#endif
        return "https://huggingface.co";
    }

    private static void PrepareModelStorage()
    {
        try
        {
            var service = new SettingsService();
            var settings = service.Load();
            // Until the SettingsStore exists the layout follows this early copy.
            ModelStorageLayout.UseRootProvider(() => settings.ModelsRootPath);

            var report = ModelStorageMigrator.RunAtStartup(settings, LogModelStorage);
            // A pending "Move recordings" (Settings > Storage) is carried out before the history store opens.
            var recordingsChanged = RecordingStorageMigrator.RunAtStartup(settings, AppPaths.SessionsDir, LogModelStorage);
            if (report.SettingsChanged || recordingsChanged)
                service.Save(settings);
            ModelStorageLayout.Resolve(settings).EnsureDirectories();
        }
        catch (Exception ex)
        {
            LogModelStorage($"model storage start-up failed: {ex}");
        }
    }

#if VOICE_TYPE_MEETINGS
    private static bool StartedInBackground()
    {
        if (LaunchOptions.IsBackground(Environment.GetCommandLineArgs()))
            return true;
#if VOICE_TYPE_WINDOWS
        // A packaged app started by its StartupTask gets no arguments.
        try
        {
            return PackageIdentity.FamilyName is not null
                && Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs().Kind
                    == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask;
        }
        catch (Exception)
        {
            return false;
        }
#else
        return false;
#endif
    }
#endif

    [SuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Uno.Extensions APIs are used in a way that is safe for trimming in this template context.")]
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Before any service reads a model path: finish a pending "Move models", sort the flat model folders of older
        // versions into asr/, llm/ and diarization/ (instant renames, never deletes, never overwrites).
        // After "Restart now" the previous process may still be closing: wait, so no folder to move is locked.
        VoiceType.Uno.Presentation.SettingsUi.AppRestart.WaitForPreviousInstance();
#if VOICE_TYPE_MEETINGS
        // A second start while an instance waits for meetings only shows that instance's window.
        if ((OperatingSystem.IsWindows() && new SingleInstance(AppPaths.DataRoot).SignalRunning())
            || (OperatingSystem.IsLinux() && new SocketInstance(MeetingHost.LinuxInstancePath).SignalRunning()))
            Environment.Exit(0);
#endif
        PrepareDataLocation();
        ImportWinUiData();
        PrepareModelStorage();

        var builder = this.CreateBuilder(args)
            .Configure(host => host
#if DEBUG
                // Switch to Development environment when running in DEBUG
                .UseEnvironment(Environments.Development)
#endif
                .ConfigureServices((context, services) =>
                {
                    // ---- Platform-independent services ----
                    services.AddSingleton<SettingsService>();
                    // Single owner of the live settings instance and the only writer of
                    // settings.json: the UI thread, model init, download continuations and
                    // the settings dialog all mutate through it.
                    services.AddSingleton(sp =>
                    {
                        var store = new SettingsStore(sp.GetRequiredService<SettingsService>());
                        // Every model path comes from ModelStorageLayout.Current: it follows the live storage-folder setting.
                        ModelStorageLayout.UseRootProvider(() => store.Current.ModelsRootPath);
                        return store;
                    });
                    // UI dispatcher behind an interface, so the UI-free core
                    // (VoiceType.Uno.Core) can be unit-tested with a deterministic scheduler.
                    services.AddSingleton<IUiScheduler>(_ => new DispatcherQueueUiScheduler(
                        DispatcherQueue.GetForCurrentThread()
                            ?? throw new InvalidOperationException("The UI dispatcher is not available on this thread.")));

                    // One download pipeline for the whole app: the Hugging Face
                    // manager from SpeechLib.ModelDownload. Inside WSL the distro cannot
                    // reach huggingface.co, so downloads run through the Windows curl
                    // (WindowsCurlHubTransport); everywhere else plain HTTP is used.
                    services.AddSingleton(_ =>
                    {
                        IHubTransport transport = WindowsCurlHubTransport.TryCreate()
                            ?? (IHubTransport)new HttpHubTransport(HuggingFaceClient.CreateDefaultHttpClient());
                        return new ModelDownloadManager(new HuggingFaceClient(transport, HubBaseUrl()));
                    });
#if VOICE_TYPE_WINDOWS
#if DEBUG
                    // VOICETYPE_FILE_AUDIO=<wav>: a real-time file instead of a capture device (Services/Audio/DebugFileAudioSourceFactory.cs).
                    services.AddSingleton<SpeechLib.IAudioSourceFactory>(_ =>
                        DebugFileAudioSourceFactory.Wrap(new SpeechLib.Audio.NAudio3AudioSourceFactory()));
#else
                    services.AddSingleton<SpeechLib.IAudioSourceFactory, SpeechLib.Audio.NAudio3AudioSourceFactory>();
#endif
#elif __ANDROID__
                    // Android head: microphone capture via AudioRecord
                    // (Services/Audio/AndroidAudioSourceFactory.cs). Loopback/Mix are
                    // unavailable without elevated privileges — Mic only.
                    services.AddSingleton<SpeechLib.IAudioSourceFactory, AndroidAudioSourceFactory>();
#elif __IOS__
                    // iOS head: microphone capture via AVAudioEngine
                    // (Services/Audio/IosAudioSourceFactory.cs). Mic only: iOS has no system-audio capture.
                    services.AddSingleton<SpeechLib.IAudioSourceFactory, IosAudioSourceFactory>();
#else
                    // Skia desktop head. Audio capture is picked at runtime:
                    //   Windows → NAudio 3.0.1 (WASAPI) so dictation works on a dev box;
                    //   macOS   → the voicetype-audio helper in VoiceType.app (Packaging/macOS);
                    //   Linux   → PulseAudio (libpulse-simple) for the real target.
                    services.AddSingleton<SpeechLib.IAudioSourceFactory>(_ =>
                    {
                        SpeechLib.IAudioSourceFactory real =
                            OperatingSystem.IsWindows() ? new SpeechLib.Audio.NAudio3AudioSourceFactory()
                            : OperatingSystem.IsMacOS() ? new MacAudioSourceFactory()
                            : new PulseAudioSourceFactory();
#if DEBUG
                        // VOICETYPE_FILE_AUDIO=<wav>: a real-time file instead of a capture device.
                        real = DebugFileAudioSourceFactory.Wrap(real);
#endif
                        return real;
                    });
#endif
                    services.AddSingleton<RecognitionService>();

                    // ---- Recordings history (design docs/design/voicetype-uno-history) ----
                    // One writer per store: recording folders (sessions/, or the
                    // SessionsPath setting), chats (chats/) and the job queue (jobs/queue.json).
                    services.AddSingleton(sp =>
                    {
                        var sessionsPath = sp.GetRequiredService<SettingsStore>().Current.SessionsPath;
                        return new RecordingStore(string.IsNullOrWhiteSpace(sessionsPath) ? AppPaths.SessionsDir : sessionsPath);
                    });
                    services.AddSingleton(_ => new ChatStore(AppPaths.ChatsDir));
                    // [chat core] IChatService over RecordingStore + ChatStore + the shared Gemma host (ILlmHost, registered by the engine-host work).
                    services.AddSingleton<IChatService>(sp => new ChatService(
                        sp.GetRequiredService<RecordingStore>(),
                        sp.GetRequiredService<ChatStore>(),
                        sp.GetRequiredService<SpeechLib.Llm.ILlmHost>(),
                        jobs: sp.GetRequiredService<JobQueue>()));
                    services.AddSingleton(_ =>
                    {
                        AppPaths.EnsureJobsDir();
                        return new JobQueue(AppPaths.JobQueueFile);
                    });
                    // Startup recovery of crashed recordings + audio retention, off the UI thread.
                    services.AddSingleton<HistoryMaintenance>();
                    // Background jobs (re-recognition from the Queue): runner, executors, device conditions.
                    services.AddHistoryJobs();
#if !__ANDROID__ && !__IOS__
                    // Menu > Import audio files and the MCP import (desktop heads).
                    services.AddAudioImport();
#endif
                    // Playback of stored recordings: WASAPI / PulseAudio / AudioTrack, picked at runtime.
                    services.AddSingleton<IAudioPlayerFactory, AudioPlayerFactory>();

                    // ---- Platform abstractions (backends selected per-OS) ----
                    // Global hotkeys: Windows → RegisterHotKey (message-only
                    // window); Linux → XDG GlobalShortcuts portal (swapped in
                    // asynchronously by the ViewModel); Null elsewhere.
                    services.AddSingleton<IGlobalHotkeyService>(_ =>
                        OperatingSystem.IsWindows()
                            ? (IGlobalHotkeyService)new WindowsGlobalHotkeyService()
                            : new NullGlobalHotkeyService());
                    // Text injection: typed straight into the focused window. Windows
                    // uses SendInput; on Linux the injector picks the keyboard backend
                    // (XTest on X11, ydotool on Wayland) per session, with the clipboard
                    // (wl-copy/xclip/xsel) + paste chord only as fallback.
                    services.AddSingleton<IPlatformTextInjector>(_ =>
                        OperatingSystem.IsWindows() ? new WindowsTextInjector()
                        : OperatingSystem.IsLinux() ? new LinuxTextInjector()
                        : new NullTextInjector());
                    // Tray recording indicator: StatusNotifierItem on Linux
                    // (GNOME AppIndicator / KDE Plasma); Null elsewhere.
                    services.AddSingleton<ITrayIndicator>(sp =>
#if VOICE_TYPE_MEETINGS
                        OperatingSystem.IsWindows() ? new WindowsTray(action => sp.GetRequiredService<IUiScheduler>().Post(action))
                        : OperatingSystem.IsLinux() ? new LinuxTray(action => sp.GetRequiredService<IUiScheduler>().Post(action))
                        : new NullTrayIndicator());
#else
                        new NullTrayIndicator());
#endif
                    // Background recording: Android silences the mic for background apps, so a
                    // "microphone" foreground service + wake lock runs while recording
                    // (Platforms/Android/RecordingService.cs). Desktop heads need nothing.
#if __ANDROID__
                    services.AddSingleton<IRecordingKeepAlive, VoiceType.Uno.Droid.AndroidRecordingKeepAlive>();
#else
                    services.AddSingleton<IRecordingKeepAlive, NullRecordingKeepAlive>();
#endif
                    // Live translation via LiteRT-LM. Two engines, picked from settings:
                    //   native — in-process model (LiteRtLmSharp natives, no sidecar;
                    //            win-x64 + linux-x64), preferred; falls back to http
                    //            when the .litertlm model is not downloaded.
                    //   http   — external OpenAI-compatible server at TranslationServerUrl.
                    services.AddSingleton(sp =>
                    {
                        var settings = sp.GetRequiredService<SettingsService>().Load();
                        var backend = string.Equals(settings.TranslationBackend, "http", StringComparison.OrdinalIgnoreCase)
                            ? TranslationService.BackendKind.Http
                            : TranslationService.BackendKind.Native;
                        return new TranslationService(
                            new LiteRTLmOptions { BaseUrl = settings.TranslationServerUrl },
                            backend,
                            sp.GetRequiredService<SpeechLib.Llm.ILlmHost>()); // M: live translation on the shared engine
                    });

                    // >>> Wave 2 / agent M: the process's ONE on-device Gemma engine. Everything that needs the
                    // LLM (live translation, chat, saved-transcript translation, titles) takes ILlmHost and never
                    // touches LiteRtLmSharp directly: the host loads the model lazily (3.2 GB at 4096 tokens),
                    // unloads it when idle and schedules Live > Interactive > Background.
                    //
                    // The container owns the real GemmaEngineHost (and disposes it at shutdown). Components get ILlmHost
                    // = SharedLlmHost, whose DisposeAsync is a no-op, so no component can shut the engine down for the
                    // others by disposing "its" host.
                    services.AddSingleton(sp =>
                    {
                        // The selected language model (falls back to the default while it is not installed), its
                        // context window and the CPU/GPU choice come from the settings; ILlmModelService switches them live.
                        var settings = sp.GetRequiredService<SettingsStore>().Current;
                        var model = LlmModelCatalog.Resolve(settings.LlmModelId);
                        return new SpeechLib.LiteRT.Native.GemmaEngineHost(
                            new SpeechLib.LiteRT.Native.GemmaEngineHostOptions
                            {
                                ModelPath = model.LocalPath,
                                MaxNumTokens = model.ContextTokens,
                                Backend = LlmModelService.NormalizeBackend(settings.TranslationComputeBackend),
                                Diagnostics = LogHostDiagnostics,
                            });
                    });
                    services.AddSingleton<SpeechLib.Llm.ILlmHost>(sp => new SpeechLib.Llm.SharedLlmHost(
                        sp.GetRequiredService<SpeechLib.LiteRT.Native.GemmaEngineHost>())
                    {
                        OnIgnoredDispose = LogHostDiagnostics,
                    });
                    // <<< Wave 2 / agent M
                    // >>> larger Gemma: model catalog state, downloads and live switching over the shared host
                    services.AddSingleton<SpeechLib.Llm.ILlmHostConfiguration>(sp =>
                        sp.GetRequiredService<SpeechLib.LiteRT.Native.GemmaEngineHost>());
                    services.AddSingleton<ILlmModelService>(sp => new LlmModelService(
                        sp.GetRequiredService<SettingsStore>(),
                        sp.GetRequiredService<ModelDownloadManager>(),
                        sp.GetRequiredService<SpeechLib.Llm.ILlmHostConfiguration>()));
                    // <<< larger Gemma
                    // Speaker-detection model (INT8 / FP32 download, validation, switch) over the same download queue.
                    services.AddSingleton<IDiarizationModelService>(sp => DiarizationModelService.ForSettings(
                        sp.GetRequiredService<ModelDownloadManager>(),
                        sp.GetRequiredService<SettingsStore>(),
                        OperatingSystem.IsAndroid()));
                    // Voice models: download, check, install, delete over the same queue.
                    services.AddSingleton<VoiceType.Uno.Voices.IVoiceModelService>(sp => VoiceType.Uno.Voices.VoiceModelService.ForSettings(
                        sp.GetRequiredService<ModelDownloadManager>(),
                        sp.GetRequiredService<SettingsStore>(),
                        sp.GetRequiredService<VoiceType.Uno.Voices.IVoiceEmbedderFactory>(),
                        OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()));
                    // The small speaker models (diarizer INT8 and the voice model in use) arrive on their own in the background:
                    // no question, quiet retries, and a model the user deleted by hand stays deleted.
                    services.AddSingleton(sp => SpeakerModelAutoDownloader.ForServices(
                        sp.GetRequiredService<IDiarizationModelService>(),
                        sp.GetRequiredService<VoiceType.Uno.Voices.IVoiceModelService>(),
                        new SettingsSpeakerModelChoices(sp.GetRequiredService<SettingsStore>()),
                        OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()));

#if DEBUG
                    // [llm-ui] Debug stand-in with simulated downloads; keep this LAST so a real ILlmModelService wins.
                    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
                        .TryAddSingleton<ILlmModelService, FakeLlmModelService>(services);
                    // [speakers-ui] Debug stand-ins for the speaker service and the Reprocess chain; a real registration above wins.
                    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
                        .TryAddSingleton<VoiceType.Uno.History.ISpeakerService>(services,
                            sp => new Presentation.History.FakeSpeakerService(sp.GetRequiredService<VoiceType.Uno.History.RecordingStore>()));
                    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
                        .TryAddSingleton<VoiceType.Uno.History.IReprocessChainEnqueuer>(services,
                            sp => new Presentation.History.FakeReprocessChainEnqueuer(sp.GetRequiredService<VoiceType.Uno.History.JobQueue>()));
#endif

                    // Updates from GitHub Releases (off in the Store package).
                    services.AddSingleton<UpdateService>();

#if VOICE_TYPE_MCP
                    // MCP server inside the app (Settings > Integrations): desktop heads only, off until the user switches it on.
                    VoiceType.Uno.Mcp.McpComposition.Register(services);
#endif

                    // ---- ViewModels ----
                    services.AddSingleton<MainViewModel>();
                })
            );
        MainWindow = builder.Window;

        // Uno Studio exists only on the Skia heads; a Debug build of the WinAppSDK head has no UseStudio.
#if DEBUG && !VOICE_TYPE_WINDOWS
        MainWindow.UseStudio();
#endif

        Host = builder.Build();

        // Interface language before any page or view model text exists: the stored choice, else the system language
        // (the first-run question below confirms it).
        var settingsStore = Host.Services.GetRequiredService<SettingsStore>();
        VoiceType.Uno.Localization.Loc.SetLanguage(
            Presentation.Localization.LanguageSwitcher.StartLanguage(settingsStore.Current.UiLanguage).Code);
#if DEBUG
        // Debug-only: fake recordings and chats in a VOICETYPE_DATA_ROOT sandbox (chat UI checks).
        Presentation.Chat.DebugChatSeed.RunIfRequested(Host.Services);
#endif

        var background = false;
#if VOICE_TYPE_MEETINGS
        // Without a window only when there is a tray icon to reach the app by.
        var meetings = settingsStore.Current.Meetings;
        background = MeetingHost.IsSupported && (meetings.Enabled || meetings.StayInTray) && StartedInBackground();
        MainViewModel.StartInBackground = background;
#endif

        // Finalize recordings a crash left behind and apply audio retention before the
        // first recording starts (the view model waits for recovery); never on the UI thread.
        Host.Services.GetRequiredService<HistoryMaintenance>().Start();

        // The job runner holds "when idle" jobs while a live recording runs.
        var activity = Host.Services.GetRequiredService<RecordingActivity>();
        var mainViewModel = Host.Services.GetRequiredService<MainViewModel>();
        mainViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsRecording))
                activity.Report(mainViewModel.IsRecording);
        };
        Host.Services.GetRequiredService<JobRunner>().Start();
        Host.Services.GetRequiredService<SpeakerModelAutoDownloader>().Start();
        Host.Services.GetRequiredService<VoiceType.Uno.Voices.VoiceUpkeep>().Start();
        // Reads the voice library, which may be a large file, before a page asks for it on the UI thread.
        _ = Task.Run(() => Host.Services.GetService<VoiceType.Uno.Voices.VoiceService>());
        if (UpdateService.IsSupported)
            _ = mainViewModel.CheckForUpdatesOnStartAsync(Host.Services.GetRequiredService<UpdateService>());
#if VOICE_TYPE_MCP
        VoiceType.Uno.Mcp.McpComposition.StartIfEnabled(Host.Services, settingsStore.Current.Mcp);
#endif

        // Do not repeat app initialization when the Window already has content,
        // just ensure that the window is active
        var rootFrame = (MainWindow.Content as Grid)?.Children.OfType<Frame>().FirstOrDefault();
        if (rootFrame is null)
        {
            // Create a Frame to act as the navigation context and navigate to the first page
            rootFrame = new Frame();

            // System bars (status bar, navigation/gesture bar, cut-outs) are kept out once,
            // here on a root that is never reloaded. Insets on the pages themselves were
            // lost: page code sets Padding on resize, and SafeArea applies its inset
            // through that same Padding.
            var shell = new Grid
            {
                Background = (Microsoft.UI.Xaml.Media.Brush)Resources["ApplicationPageBackgroundThemeBrush"],
                Children = { rootFrame }
            };
            global::Uno.Toolkit.UI.SafeArea.SetInsets(shell, global::Uno.Toolkit.UI.SafeArea.InsetMask.VisibleBounds);
            MainWindow.Content = shell;
            // A language change rebuilds this frame's pages (no restart); Arabic flips the shell right to left.
            Presentation.Localization.LanguageSwitcher.Attach(shell, rootFrame);
        }

        if (rootFrame.Content == null)
        {
            // When the navigation stack isn't restored navigate to the first page,
            // configuring the new page by passing required information as a navigation
            // parameter
            rootFrame.Navigate(typeof(MainPage), args.Arguments);
        }
#if DEBUG
        Presentation.Chat.DebugChatSeed.NavigateIfRequested(rootFrame, Host.Services);
#endif
        // First start: which interface language?
        if (!background)
            Presentation.Localization.LanguagePrompt.ShowOnFirstRun(rootFrame, settingsStore);
#if DEBUG
        Presentation.Localization.LanguagePrompt.RunDebugSwitches(rootFrame.DispatcherQueue, settingsStore);
#endif
        // Ensure the current window is active
        if (!background)
            MainWindow.Activate();
        // Apply the app icon now that the native window handle exists.
        MainWindow.SetWindowIcon();
        // The Skia desktop head otherwise shows the template's "Uno Platform" caption.
        MainWindow.Title = "VoiceType";
#if VOICE_TYPE_MEETINGS
        if (MeetingHost.IsSupported)
            MeetingHost.Start(Host.Services, MainWindow, background);
#endif
    }
}
