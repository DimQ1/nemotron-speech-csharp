using System.Security.Cryptography;
using System.Text;

namespace VoiceType.Uno.Mcp;

/// <summary>
/// The secret a client sends as <c>Authorization: Bearer &lt;token&gt;</c>: 256 random bits from the operating system's CSPRNG,
/// written as 43 URL-safe characters. Comparison is constant time. Never logged.
/// </summary>
public static class McpToken
{
    public const int ByteLength = 32;

    /// <summary>A new token: <see cref="ByteLength"/> bytes of <see cref="RandomNumberGenerator"/> output, base64url without padding.</summary>
    public static string Generate() => Base64Url(RandomNumberGenerator.GetBytes(ByteLength));

    /// <summary>True for a string that looks like something <see cref="Generate"/> made (43 base64url characters); a stored file that fails this is replaced.</summary>
    public static bool IsWellFormed(string? token)
    {
        if (token is not { Length: 43 })
            return false;
        foreach (var c in token)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// <paramref name="supplied"/> equals <paramref name="expected"/>, in time that does not depend on how many leading characters agree
    /// (and not on the length either: both sides are hashed first). A missing token never matches.
    /// </summary>
    public static bool Equal(string? supplied, string? expected)
    {
        if (string.IsNullOrEmpty(supplied) || string.IsNullOrEmpty(expected))
            return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// The token of this installation, kept in its own file in the app's data root (<c>mcp-token.txt</c>, owner-only on Unix): not in
/// <c>settings.json</c> (which users export and attach to bug reports), not in History. Created on first use; Regenerate replaces it
/// at once, so the old one stops working with the next request. Thread-safe.
/// </summary>
public sealed class McpTokenStore
{
    public const string FileName = "mcp-token.txt";

    private readonly string _path;
    private readonly Lock _gate = new();
    private string? _token;

    public McpTokenStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    /// <summary>The token file of the data root <paramref name="dataRoot"/>.</summary>
    public static string FileIn(string dataRoot) => Path.Combine(dataRoot, FileName);

    /// <summary>Raised after <see cref="Regenerate"/> (any thread).</summary>
    public event Action? Changed;

    public string FilePath => _path;

    /// <summary>The token; read from the file, or created when there is none (or the file is unusable).</summary>
    public string Current
    {
        get
        {
            lock (_gate)
                return _token ??= LoadOrCreate();
        }
    }

    /// <summary>A new token replaces the old one at once.</summary>
    public string Regenerate()
    {
        string token;
        lock (_gate)
        {
            token = McpToken.Generate();
            Write(token);
            _token = token;
        }
        Changed?.Invoke();
        return token;
    }

    /// <summary>True when <paramref name="supplied"/> is the current token.</summary>
    public bool Matches(string? supplied) => McpToken.Equal(supplied, Current);

    private string LoadOrCreate()
    {
        try
        {
            if (File.Exists(_path))
            {
                var stored = File.ReadAllText(_path).Trim();
                if (McpToken.IsWellFormed(stored))
                    return stored;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable file is replaced below.
        }
        var token = McpToken.Generate();
        Write(token);
        return token;
    }

    private void Write(string token)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = _path + ".tmp";
        File.WriteAllText(temp, token + Environment.NewLine);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, _path, overwrite: true);
    }
}
