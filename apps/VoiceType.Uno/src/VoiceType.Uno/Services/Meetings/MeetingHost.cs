using Microsoft.UI.Windowing;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Presentation;
using VoiceType.Uno.Services.Platform;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>
/// The meeting feature in the running app: the watcher and the controller, the tray icon and its menu, the window that
/// stays in the tray, one instance, and starting with the system.
/// </summary>
public sealed class MeetingHost : IAsyncDisposable
{
    private readonly MainViewModel _viewModel;
    private readonly SettingsStore _settings;
    private readonly IUiScheduler _scheduler;
    private readonly Window _window;
    private readonly IMeetingTray _tray;
    private readonly IAutostart _autostart;
    private readonly IDisposable? _instance;
    private readonly Action? _claimInstance, _releaseInstance;
    private bool _quitting, _shown;
    private bool? _autostartApplied;
    private nint _handle;

    public static MeetingHost? Current { get; private set; }

    private MeetingHost(IServiceProvider services, Window window, bool startedInBackground)
    {
        _viewModel = services.GetRequiredService<MainViewModel>();
        _settings = services.GetRequiredService<SettingsStore>();
        _scheduler = services.GetRequiredService<IUiScheduler>();
        _window = window;
        _shown = !startedInBackground;
        _viewModel.UnloadModelAfterMeeting = startedInBackground;
        _autostartApplied = _settings.Current.Meetings.StartWithSystem;

        var tray = services.GetRequiredService<ITrayIndicator>() as IMeetingTray ?? new NoMeetingTray();
        _tray = tray;
        _autostart = CreateAutostart();

        Func<IAudioActivitySource> source;
        ProcessLookup processes;
#pragma warning disable CA1416 // the lambdas run only inside this branch, which the analyzer does not follow
        if (OperatingSystem.IsWindows())
        {
            var windows = new WindowsProcesses();
            source = () => new WindowsAudioActivitySource(windows);
            processes = windows.Get;
            var instance = new SingleInstance(AppPaths.DataRoot);
            _instance = instance;
            _claimInstance = () => instance.Claim(() => _scheduler.Post(ShowWindow));
            _releaseInstance = instance.Dispose;
        }
        else if (OperatingSystem.IsLinux())
        {
            source = () => new LinuxAudioActivitySource();
            processes = LinuxProcesses.Get;
            var instance = new SocketInstance(LinuxInstancePath);
            _instance = instance;
            _claimInstance = () => instance.Claim(() => _scheduler.Post(ShowWindow));
            _releaseInstance = instance.Dispose;
        }
        else
        {
            var helper = Audio.MacAudioSourceFactory.FindHelper()
                ?? throw new InvalidOperationException(Loc.T("Main.Capture.HelperMissing"));
            source = () => new MacAudioActivitySource(helper);
            processes = _ => null; // programs are recognised by their bundle id
        }
#pragma warning restore CA1416

#if DEBUG
        if (DebugMeetingSource.Requested is { } requested)
        {
            var seconds = DebugMeetingSource.SecondsFor(services.GetRequiredService<SpeechLib.IAudioSourceFactory>(), requested);
            source = () => new DebugMeetingSource(seconds);
            processes = _ => null;
        }
#endif

        Controller = new MeetingController(
            source, services.GetRequiredService<SpeechLib.IAudioSourceFactory>(), _viewModel, new MeetingPrompter(tray), _scheduler,
            () => _settings.Current.Meetings,
            (key, mode) => _settings.Post(s => s.Meetings.Programs[key] = mode.ToString()),
            processes);
    }

    public MeetingController Controller { get; }

    /// <summary>Whether this system can watch for meetings at all.</summary>
    public static bool IsSupported =>
        OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
        || (OperatingSystem.IsMacOSVersionAtLeast(14, 2) && Audio.MacAudioSourceFactory.FindHelper() is not null);

    public static string LinuxInstancePath => Path.Combine(AppPaths.DataRoot, "instance.sock");

    public static MeetingHost Start(IServiceProvider services, Window window, bool startedInBackground)
    {
        var host = new MeetingHost(services, window, startedInBackground);
        Current = host;
        host.Wire();
        _ = host.ApplyAsync();
        return host;
    }

    private void Wire()
    {
        Controller.Changed += RefreshOffer;
        Controller.Changed += () => Log($"state: {Controller.Detector.Stage} {Controller.Detector.Program?.Key}");
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsRecording) or nameof(MainViewModel.StatusText))
                Log($"recording={_viewModel.IsRecording} status: {_viewModel.StatusText}");
        };
        Controller.Seen += Log;
        Controller.Error += ex => _scheduler.Post(() => _viewModel.ReportMeetingWatchError(ex));
        _viewModel.MeetingOfferAnswered += Controller.Answer;
        _viewModel.MeetingSettingsApplied += applied => _scheduler.Post(() => _ = ApplyAsync());

        _tray.Open += ShowWindow;
        _tray.Menu = () => MeetingTrayMenu.Build(
            Controller.OpenOffer, _viewModel.IsRecording, _settings.Current.Meetings.Enabled, ShowWindow, Controller.Answer,
            () => _viewModel.ToggleCommand.Execute(null), ToggleWatching, () => _ = QuitAsync());

        _window.AppWindow.Closing += OnClosing;
    }

    /// <summary>Brings watching, the tray icon, the single instance and autostart in line with the settings.</summary>
    public async Task ApplyAsync()
    {
        var meetings = _settings.Current.Meetings;
        var waits = meetings.Enabled || meetings.StayInTray;
        try
        {
            _tray.SetVisible(waits);
            try
            {
                if (waits)
                    _claimInstance?.Invoke();
                else
                    _releaseInstance?.Invoke();
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or ArgumentException)
            {
                Console.WriteLine($"[VoiceType.Uno] A second start will not be noticed: {ex.Message}");
            }
            await Controller.ApplyAsync();

            if (_autostartApplied != meetings.StartWithSystem)
            {
                _autostartApplied = meetings.StartWithSystem;
                await _autostart.SetAsync(meetings.StartWithSystem);
            }
        }
        catch (Exception ex)
        {
            _viewModel.ReportMeetingWatchError(ex);
        }
    }

    public void ShowWindow()
    {
        _shown = true;
        _viewModel.UnloadModelAfterMeeting = false;
        _window.Activate();
        _window.Title = "VoiceType";
        if (OperatingSystem.IsWindows() && (_handle != 0 || (_handle = WindowsWindows.FindMain()) != 0))
            WindowsWindows.Show(_handle);
        else if (OperatingSystem.IsLinux() && (_handle != 0 || (_handle = LinuxWindows.FindMain()) != 0))
            LinuxWindows.Show(_handle);
        _viewModel.LoadModelForWindow();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (_quitting || !_settings.Current.Meetings.StayInTray || !_tray.IsAvailable)
            return;
        if (OperatingSystem.IsWindows() && (_handle != 0 || (_handle = WindowsWindows.FindMain()) != 0))
        {
            e.Cancel = true;
            _shown = false;
            WindowsWindows.Hide(_handle);
        }
        else if (OperatingSystem.IsLinux() && (_handle != 0 || (_handle = LinuxWindows.FindMain()) != 0))
        {
            e.Cancel = true;
            _shown = false;
            LinuxWindows.Hide(_handle);
        }

        // A model loaded from here on for a meeting goes away with it.
        _viewModel.UnloadModelAfterMeeting = !_shown;
    }

    private void RefreshOffer() =>
        _viewModel.MeetingOfferText = Controller.OpenOffer is { } offer ? Loc.F("Meetings.Banner", offer.Name) : "";

    private void ToggleWatching()
    {
        var enabled = !_settings.Current.Meetings.Enabled;
        _settings.Post(s => s.Meetings.Enabled = enabled);
        // The store applies the change on its own thread.
        _ = Task.Delay(100).ContinueWith(_ => _scheduler.Post(() => _ = ApplyAsync()), TaskScheduler.Default);
    }

    /// <summary>The app is about to exit for an update or a restart: closing must not end in the tray, and no icon may stay behind.</summary>
    public static void PrepareExit()
    {
        if (Current is not { } host)
            return;
        host._quitting = true;
        host._tray.SetVisible(false);
        (host._tray as IDisposable)?.Dispose();
    }

    private async Task QuitAsync()
    {
        _quitting = true;
        await Controller.DisposeAsync();
        await _viewModel.FinishForExitAsync();
        _tray.SetVisible(false);
        (_tray as IDisposable)?.Dispose();
        _instance?.Dispose();
        Application.Current.Exit();
    }

    /// <summary>
    /// The debug log of program names, to correct the catalog: only with <c>VOICETYPE_MEETING_LOG=1</c> are all names
    /// written, otherwise nothing.
    /// </summary>
    private static void Log(string line)
    {
        if (Environment.GetEnvironmentVariable("VOICETYPE_MEETING_LOG") != "1")
            return;
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            File.AppendAllText(Path.Combine(AppPaths.DataRoot, "meetings.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static IAutostart CreateAutostart()
    {
        // A sandboxed development run never writes into the real system.
        if (AppPaths.IsDataRootSandboxed || Environment.ProcessPath is not { } executable)
            return new NoAutostart();
#if VOICE_TYPE_WINDOWS
        if (VoiceType.Uno.Services.PackageIdentity.FamilyName is not null)
            return new StartupTaskAutostart();
#endif
#pragma warning disable CA1416 // the lambdas run only inside this branch, which the analyzer does not follow
        if (OperatingSystem.IsWindows())
            return new RunKeyAutostart(new WindowsRunKey(), executable);
#pragma warning restore CA1416
        if (OperatingSystem.IsLinux())
        {
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } set
                ? set
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return new XdgAutostart(Path.Combine(config, "autostart"), executable);
        }
        return new NoAutostart();
    }

    public async ValueTask DisposeAsync()
    {
        await Controller.DisposeAsync();
        _instance?.Dispose();
    }
}
