using System.Globalization;
using System.Text.Json;
using VoiceType.Uno.Localization;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Mcp;

public enum McpServerState
{
    /// <summary>Switched off in Settings (or never started).</summary>
    Off,
    Starting,
    Running,
    /// <summary>Another program already listens on the port.</summary>
    PortBusy,
    /// <summary>Anything else that kept the listener from starting.</summary>
    Error,
}

/// <param name="Port">The port the state is about.</param>
/// <param name="Detail">The technical reason for <see cref="McpServerState.Error"/> (English, from the exception); empty otherwise.</param>
public sealed record McpServerStatus(McpServerState State, int Port, string Detail = "")
{
    public static McpServerStatus Off { get; } = new(McpServerState.Off, McpSettings.DefaultPort);
}

/// <summary>
/// What Settings and the main view model see of the MCP server; the real one (Kestrel + the MCP SDK) lives in the desktop heads only,
/// so this interface is the whole Core knowledge of it. <see cref="ApplyAsync"/> brings the server in line with the setting: starts it,
/// stops it, or restarts it on a new port, and never throws (a failure is a <see cref="McpServerState.Error"/> status).
/// </summary>
public interface IMcpServerController
{
    McpServerStatus Status { get; }

    /// <summary>Raised (any thread) when <see cref="Status"/> changed.</summary>
    event Action? StatusChanged;

    Task ApplyAsync(McpSettings settings);
}

/// <summary>The words of the Settings status line and the client configuration the "Copy" buttons put on the clipboard.</summary>
public static class McpUiText
{
    public static string StatusLine(McpServerStatus status) => status.State switch
    {
        McpServerState.Running => Loc.F("Settings.Mcp.Status.Running", status.Port.ToString(CultureInfo.InvariantCulture)),
        McpServerState.Starting => Loc.T("Settings.Mcp.Status.Starting"),
        McpServerState.PortBusy => Loc.F("Settings.Mcp.Status.PortBusy", status.Port.ToString(CultureInfo.InvariantCulture)),
        McpServerState.Error => Loc.F("Settings.Mcp.Status.Error", status.Detail),
        _ => Loc.T("Settings.Mcp.Status.Off"),
    };

    /// <summary>The hub subtitle of the section.</summary>
    public static string HubSubtitle(McpSettings settings, McpServerStatus? status)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.Enabled)
            return Loc.T("Settings.Hub.Off");
        return status is { State: McpServerState.Running }
            ? Loc.F("Settings.Hub.Mcp.Running", status.Port.ToString(CultureInfo.InvariantCulture))
            : Loc.F("Settings.Hub.Mcp.Port", settings.EffectivePort.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The server entry for a client that takes remote servers as <c>url</c> + <c>headers</c> (Claude Code <c>.mcp.json</c>, Cursor, and
    /// the "mcpServers" files of most clients). With <paramref name="token"/> inside: the user asked for it with the Copy button.
    /// </summary>
    public static string ClientConfig(int port, string token) => Serialize(new Dictionary<string, object>
    {
        ["mcpServers"] = new Dictionary<string, object> { [ServerName] = Entry(port, token) },
    });

    /// <summary>The same entry in VS Code's <c>mcp.json</c> shape (<c>servers</c>).</summary>
    public static string VsCodeConfig(int port, string token) => Serialize(new Dictionary<string, object>
    {
        ["servers"] = new Dictionary<string, object> { [ServerName] = Entry(port, token) },
    });

    public const string ServerName = "voicetype";

    private static Dictionary<string, object> Entry(int port, string token) => new()
    {
        ["type"] = "http",
        ["url"] = McpSettings.EndpointUrl(port),
        ["headers"] = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
    };

    private static string Serialize(Dictionary<string, object> value) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
}
