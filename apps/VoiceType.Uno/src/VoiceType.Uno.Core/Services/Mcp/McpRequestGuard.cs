using System.Net;

namespace VoiceType.Uno.Mcp;

/// <summary>The verdict of <see cref="McpRequestGuard.Check"/>: let the request through, or answer it with a status code.</summary>
/// <param name="StatusCode">200 = allowed; 401 = token missing or wrong; 403 = Host or Origin not loopback.</param>
/// <param name="Reason">A short text for the response body (never contains the token).</param>
public readonly record struct McpGuardResult(int StatusCode, string Reason)
{
    public bool Allowed => StatusCode == 200;

    public static McpGuardResult Ok { get; } = new(200, "");
}

/// <summary>
/// The checks every MCP request passes before the protocol layer sees it (pure; the Kestrel middleware in the app only feeds it the
/// headers). Order matters: Host and Origin first, so a DNS-rebinding page is refused without ever reaching the token compare, then the
/// bearer token.
/// <list type="bullet">
/// <item>Host: only <c>127.0.0.1</c>, <c>localhost</c> or <c>[::1]</c> (with the listening port, or none). A rebinding attack arrives
/// with the attacker's own name in Host.</item>
/// <item>Origin (MCP spec, Streamable HTTP security warning): absent is fine (command line tools, SDK clients send none); present it must
/// be an http(s) origin whose host is loopback. <c>null</c>, another site or a <c>file:</c> origin gets 403.</item>
/// <item>Authorization: <c>Bearer &lt;token&gt;</c>, scheme case-insensitive, token compared in constant time.</item>
/// </list>
/// </summary>
public static class McpRequestGuard
{
    public static McpGuardResult Check(string? host, string? origin, string? authorization, int port, McpTokenStore tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        return Check(host, origin, authorization, port, tokens.Matches);
    }

    public static McpGuardResult Check(string? host, string? origin, string? authorization, int port, Func<string?, bool> tokenMatches)
    {
        ArgumentNullException.ThrowIfNull(tokenMatches);

        if (!IsLoopbackHost(host, port))
            return new McpGuardResult(403, "Host not allowed: only 127.0.0.1, localhost and [::1] are served.");
        if (!string.IsNullOrEmpty(origin) && !IsLoopbackOrigin(origin))
            return new McpGuardResult(403, "Origin not allowed: only loopback origins are served.");

        var token = BearerToken(authorization);
        if (token is null || !tokenMatches(token))
            return new McpGuardResult(401, "A valid bearer token is required.");
        return McpGuardResult.Ok;
    }

    /// <summary>The token of an <c>Authorization: Bearer ...</c> value, or null for anything else.</summary>
    public static string? BearerToken(string? authorization)
    {
        if (string.IsNullOrWhiteSpace(authorization))
            return null;
        var value = authorization.AsSpan().Trim();
        const string scheme = "Bearer";
        if (value.Length <= scheme.Length || !value[..scheme.Length].Equals(scheme, StringComparison.OrdinalIgnoreCase)
            || !char.IsWhiteSpace(value[scheme.Length]))
            return null;
        var token = value[scheme.Length..].Trim();
        return token.Length == 0 ? null : token.ToString();
    }

    /// <summary><paramref name="hostHeader"/> (<c>host</c> or <c>host:port</c>) names this machine's loopback and, if it has a port, ours.</summary>
    public static bool IsLoopbackHost(string? hostHeader, int port)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
            return false;
        // Host is never a URI; parse it as the authority of one.
        if (!Uri.TryCreate("http://" + hostHeader.Trim(), UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.UserInfo) || uri.PathAndQuery != "/")
            return false;
        if (!IsLoopbackName(uri.Host))
            return false;
        // "host" alone parses with the scheme's default port 80; a given port must be ours.
        var hasPort = hostHeader.TrimEnd().LastIndexOf(':') > hostHeader.LastIndexOf(']');
        return !hasPort || uri.Port == port;
    }

    /// <summary>An <c>Origin</c> value such as <c>http://localhost:5173</c> whose host is loopback (any port).</summary>
    public static bool IsLoopbackOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin) || !Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;
        return IsLoopbackName(uri.Host);
    }

    private static bool IsLoopbackName(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        // 127.0.0.0/8 and ::1 as literal addresses; no other name resolves to loopback for certain.
        return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }
}
