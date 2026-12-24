using Tmds.DBus;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Services.Platform;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>
/// The Linux tray icon (StatusNotifierItem) with its menu (com.canonical.dbusmenu) and notifications
/// (org.freedesktop.Notifications). While meetings are not waited for, a click starts or stops recording as before; while
/// they are, it opens the window. Without a tray in the desktop only the notifications remain.
/// </summary>
public sealed class LinuxTray(Action<Action> post) : ITrayIndicator, IMeetingTray
{
    private const string ServiceName = "com.voicetype.uno.tray";

    private Connection? _connection;
    private TrayItem? _item;
    private TrayMenu? _menu;
    private INotifications? _notifications;
    private uint _notification;
    private Action? _clicked;
    private volatile bool _waiting;

    public Func<IReadOnlyList<VoiceType.Uno.Meetings.TrayItem>>? Menu { get; set; }

    /// <summary>A tray took the icon: without one the window must not be hidden.</summary>
    public bool IsAvailable { get; private set; }

    public event Action? Activated;
    public event Action? Open;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _connection = new Connection(Address.Session); // Connection.Session cannot serve objects
            await _connection.ConnectAsync();
            _menu = new TrayMenu(() => BuildMenu()).WithPost(post);
            _item = new TrayItem(() => post(() =>
            {
                if (_waiting)
                    Open?.Invoke();
                else
                    Activated?.Invoke();
            }));
            await _connection.RegisterObjectAsync(_item);
            await _connection.RegisterObjectAsync(_menu);
            await _connection.RegisterServiceAsync(ServiceName);
            _notifications = _connection.CreateProxy<INotifications>("org.freedesktop.Notifications", "/org/freedesktop/Notifications");
            try
            {
                await _notifications.WatchActionInvokedAsync(action =>
                {
                    if (action.id == _notification && _clicked is { } clicked)
                    {
                        _clicked = null;
                        post(clicked);
                    }
                });
            }
            catch (DBusException)
            {
                _notifications = null; // no notification service
            }

            var watcher = _connection.CreateProxy<VoiceType.Hotkeys.StatusNotifier.IStatusNotifierWatcher>(
                "org.kde.StatusNotifierWatcher", "/StatusNotifierWatcher");
            await watcher.RegisterStatusNotifierItemAsync(ServiceName).WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
            IsAvailable = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] No tray icon: {ex.Message}");
        }
    }

    public void SetRecording(bool isRecording)
    {
        _item?.Set(isRecording ? "NeedsAttention" : "Active", isRecording ? Loc.T("Services.Tray.Recording") : "VoiceType");
        _menu?.Changed();
    }

    /// <summary>The icon is always there on Linux; this only says whether meetings are waited for.</summary>
    public void SetVisible(bool visible)
    {
        _waiting = visible;
        _menu?.Changed();
    }

    public void Notify(string title, string body, Action? clicked)
    {
        _clicked = clicked;
        _menu?.Changed();
        _ = NotifyAsync(title, body, clicked is not null);
    }

    public void ClearNotification()
    {
        _clicked = null;
        _menu?.Changed();
        if (_notifications is { } notifications && _notification != 0)
            _ = notifications.CloseNotificationAsync(_notification).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    public void Dispose() => _connection?.Dispose();

    private async Task NotifyAsync(string title, string body, bool clickable)
    {
        if (_notifications is not { } notifications)
            return;
        try
        {
            var record = Loc.T("Meetings.Banner.Record");
            _notification = await notifications.NotifyAsync("VoiceType", _notification, "audio-input-microphone", title, body,
                clickable ? ["default", record, "record", record] : [], new Dictionary<string, object>(), clickable ? 60_000 : -1);
        }
        catch (DBusException ex)
        {
            Console.WriteLine($"[VoiceType.Uno] Notification failed: {ex.Message}");
        }
    }

    // The menu belongs to the UI thread.
    private IReadOnlyList<VoiceType.Uno.Meetings.TrayItem> BuildMenu()
    {
        var built = new TaskCompletionSource<IReadOnlyList<VoiceType.Uno.Meetings.TrayItem>>();
        post(() => built.TrySetResult(Menu?.Invoke() ?? []));
        return built.Task.Wait(TimeSpan.FromSeconds(2)) ? built.Task.Result : [];
    }

    private sealed class TrayItem(Action activate) : ILinuxTrayItem
    {
        private readonly TrayItemProperties _properties = new()
        {
            Category = "ApplicationStatus", Id = "VoiceType", Title = "VoiceType", Status = "Active",
            IconName = "audio-input-microphone", Menu = TrayMenu.Path, ItemIsMenu = false,
        };

        public event Action? TitleChanged;
        public event Action<string>? StatusChanged;

        public ObjectPath ObjectPath { get; } = new("/StatusNotifierItem");

        public void Set(string status, string title)
        {
            _properties.Status = status;
            _properties.Title = title;
            StatusChanged?.Invoke(status);
            TitleChanged?.Invoke();
        }

        public Task ActivateAsync(int x, int y)
        {
            activate();
            return Task.CompletedTask;
        }

        public Task SecondaryActivateAsync(int x, int y) => Task.CompletedTask;
        public Task ContextMenuAsync(int x, int y) => Task.CompletedTask;
        public Task ScrollAsync(int delta, string orientation) => Task.CompletedTask;

        public Task<object> GetAsync(string prop) => Task.FromResult(prop switch
        {
            nameof(TrayItemProperties.Category) => (object)_properties.Category,
            nameof(TrayItemProperties.Id) => _properties.Id,
            nameof(TrayItemProperties.Title) => _properties.Title,
            nameof(TrayItemProperties.Status) => _properties.Status,
            nameof(TrayItemProperties.IconName) => _properties.IconName,
            nameof(TrayItemProperties.Menu) => _properties.Menu,
            _ => false,
        });

        public Task<TrayItemProperties> GetAllAsync() => Task.FromResult(_properties);
        public Task SetAsync(string prop, object val) => Task.CompletedTask;
        public Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler) => SignalWatcher.AddAsync(this, nameof(PropertiesChanged), handler);
        public Task<IDisposable> WatchNewTitleAsync(Action handler) => SignalWatcher.AddAsync(this, nameof(TitleChanged), handler);
        public Task<IDisposable> WatchNewStatusAsync(Action<string> handler) => SignalWatcher.AddAsync(this, nameof(StatusChanged), handler);
        public event Action<PropertyChanges>? PropertiesChanged;
    }

    private sealed class TrayMenu(Func<IReadOnlyList<VoiceType.Uno.Meetings.TrayItem>> build) : IDbusMenu
    {
        public static readonly ObjectPath Path = new("/MenuBar");

        private IReadOnlyList<VoiceType.Uno.Meetings.TrayItem> _items = [];
        private uint _revision = 1;

        public event Action<(uint revision, int parent)>? LayoutUpdated;

        public ObjectPath ObjectPath => Path;

        public void Changed() => LayoutUpdated?.Invoke((++_revision, 0));

        public Task<(uint revision, (int, IDictionary<string, object>, object[]) layout)> GetLayoutAsync(
            int parentId, int recursionDepth, string[] propertyNames)
        {
            _items = build();
            var children = parentId != 0 || recursionDepth == 0
                ? []
                : _items.Select((item, i) => (object)(i + 1, Properties(item), Array.Empty<object>())).ToArray();
            var root = new Dictionary<string, object> { ["children-display"] = "submenu" };
            return Task.FromResult((_revision, (parentId, (IDictionary<string, object>)root, children)));
        }

        public Task<(int, IDictionary<string, object>)[]> GetGroupPropertiesAsync(int[] ids, string[] propertyNames) =>
            Task.FromResult(_items.Select((item, i) => (i + 1, Properties(item)))
                .Where(p => ids.Length == 0 || ids.Contains(p.Item1)).ToArray());

        public Task<object> GetPropertyAsync(int id, string name) =>
            Task.FromResult(id > 0 && id <= _items.Count && Properties(_items[id - 1]).TryGetValue(name, out var value) ? value : "");

        public Task EventAsync(int id, string eventId, object data, uint timestamp)
        {
            if (eventId == "clicked" && id > 0 && id <= _items.Count && _items[id - 1].Invoke is { } invoke)
                _post?.Invoke(invoke);
            return Task.CompletedTask;
        }

        public Task<bool> AboutToShowAsync(int id) => Task.FromResult(true);

        public Task<object> GetAsync(string prop) => Task.FromResult<object>(prop == "Version" ? 3u : prop == "Status" ? "normal" : "ltr");
        public Task<MenuProperties> GetAllAsync() => Task.FromResult(new MenuProperties { Version = 3, Status = "normal", TextDirection = "ltr" });
        public Task SetAsync(string prop, object val) => Task.CompletedTask;
        public Task<IDisposable> WatchLayoutUpdatedAsync(Action<(uint revision, int parent)> handler) =>
            SignalWatcher.AddAsync(this, nameof(LayoutUpdated), handler);

        private Action<Action>? _post;

        public TrayMenu WithPost(Action<Action> run)
        {
            _post = run;
            return this;
        }

        private static IDictionary<string, object> Properties(VoiceType.Uno.Meetings.TrayItem item)
        {
            if (item.Text is null)
                return new Dictionary<string, object> { ["type"] = "separator" };
            var properties = new Dictionary<string, object> { ["label"] = item.Text.Replace("_", "__") };
            if (item.Checked)
            {
                properties["toggle-type"] = "checkmark";
                properties["toggle-state"] = 1;
            }
            return properties;
        }
    }
}

[DBusInterface("org.kde.StatusNotifierItem")]
public interface ILinuxTrayItem : IDBusObject
{
    Task ActivateAsync(int x, int y);
    Task SecondaryActivateAsync(int x, int y);
    Task ContextMenuAsync(int x, int y);
    Task ScrollAsync(int delta, string orientation);
    Task<object> GetAsync(string prop);
    Task<TrayItemProperties> GetAllAsync();
    Task SetAsync(string prop, object val);
    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);
    Task<IDisposable> WatchNewTitleAsync(Action handler);
    Task<IDisposable> WatchNewStatusAsync(Action<string> handler);
}

[Dictionary]
public sealed class TrayItemProperties
{
    public string Category = "";
    public string Id = "";
    public string Title = "";
    public string Status = "";
    public string IconName = "";
    public ObjectPath Menu;
    public bool ItemIsMenu;
}

[DBusInterface("com.canonical.dbusmenu")]
public interface IDbusMenu : IDBusObject
{
    Task<(uint revision, (int, IDictionary<string, object>, object[]) layout)> GetLayoutAsync(int parentId, int recursionDepth, string[] propertyNames);
    Task<(int, IDictionary<string, object>)[]> GetGroupPropertiesAsync(int[] ids, string[] propertyNames);
    Task<object> GetPropertyAsync(int id, string name);
    Task EventAsync(int id, string eventId, object data, uint timestamp);
    Task<bool> AboutToShowAsync(int id);
    Task<object> GetAsync(string prop);
    Task<MenuProperties> GetAllAsync();
    Task SetAsync(string prop, object val);
    Task<IDisposable> WatchLayoutUpdatedAsync(Action<(uint revision, int parent)> handler);
}

[Dictionary]
public sealed class MenuProperties
{
    public uint Version;
    public string Status = "";
    public string TextDirection = "";
}

[DBusInterface("org.freedesktop.Notifications")]
public interface INotifications : IDBusObject
{
    Task<uint> NotifyAsync(string appName, uint replacesId, string appIcon, string summary, string body, string[] actions,
        IDictionary<string, object> hints, int expireTimeout);
    Task CloseNotificationAsync(uint id);
    Task<IDisposable> WatchActionInvokedAsync(Action<(uint id, string actionKey)> handler);
}
