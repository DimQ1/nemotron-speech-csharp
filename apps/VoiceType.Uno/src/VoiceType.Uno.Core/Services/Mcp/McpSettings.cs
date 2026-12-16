namespace VoiceType.Uno.Mcp;

/// <summary>
/// The "mcp" section of <c>settings.json</c>: the MCP server inside the running desktop app (Settings > Integrations).
/// Off by default. The access token is NOT here: it lives in its own file (<see cref="McpTokenStore"/>), so a copy of
/// <c>settings.json</c> never carries it.
/// </summary>
public sealed class McpSettings
{
    /// <summary>The port offered first: an unassigned, rarely used one, so a fresh install does not fight a dev server on 3000/5000/8080.</summary>
    public const int DefaultPort = 47321;

    public const int MinPort = 1024;
    public const int MaxPort = 65535;

    /// <summary>Serve MCP on 127.0.0.1 while the app runs.</summary>
    public bool Enabled { get; set; }

    /// <summary>TCP port on 127.0.0.1.</summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>An unprivileged port: 1024 to 65535.</summary>
    public static bool IsValidPort(int port) => port is >= MinPort and <= MaxPort;

    /// <summary>The port to listen on: the stored one, or the default when it is out of range (a hand-edited file).</summary>
    public int EffectivePort => IsValidPort(Port) ? Port : DefaultPort;

    public McpSettings Clone() => (McpSettings)MemberwiseClone();

    /// <summary>The endpoint clients connect to (the Streamable HTTP endpoint is the root path <c>/mcp</c>).</summary>
    public static string EndpointUrl(int port) => $"http://127.0.0.1:{port}/mcp";
}
