using System.Text.Json;
using VoiceType.Uno.Mcp;
using VoiceType.Uno.Services;
using Xunit;

namespace VoiceType.Uno.Tests.Mcp;

public class McpTokenTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private McpTokenStore Store() => new(McpTokenStore.FileIn(_directory.Path));

    [Fact]
    public void Generate_ShouldGive256BitsAsUrlSafeText()
    {
        var token = McpToken.Generate();

        Assert.Equal(43, token.Length); // 32 bytes, base64url without padding
        Assert.True(McpToken.IsWellFormed(token));
        Assert.DoesNotContain('+', token);
        Assert.DoesNotContain('/', token);
        Assert.DoesNotContain('=', token);
    }

    [Fact]
    public void Generate_ShouldNeverRepeat()
    {
        var tokens = Enumerable.Range(0, 500).Select(_ => McpToken.Generate()).ToHashSet();

        Assert.Equal(500, tokens.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("0123456789012345678901234567890123456789012!")] // 43 characters, one not base64url
    [InlineData("01234567890123456789012345678901234567890123")] // 44 characters
    public void IsWellFormed_ShouldRejectAnythingElse(string? value) => Assert.False(McpToken.IsWellFormed(value));

    [Fact]
    public void Equal_ShouldAcceptOnlyTheSameToken()
    {
        var token = McpToken.Generate();

        Assert.True(McpToken.Equal(token, token));
        Assert.True(McpToken.Equal(new string(token), token));
        Assert.False(McpToken.Equal(McpToken.Generate(), token));
        Assert.False(McpToken.Equal(token[..^1], token));
        Assert.False(McpToken.Equal(token + "x", token));
        Assert.False(McpToken.Equal(token.ToUpperInvariant(), token));
        Assert.False(McpToken.Equal(null, token));
        Assert.False(McpToken.Equal("", token));
        Assert.False(McpToken.Equal(token, null));
        Assert.False(McpToken.Equal("", ""));
    }

    [Fact]
    public void Store_ShouldCreateTheFileOnFirstUseAndKeepTheTokenAcrossInstances()
    {
        var first = Store().Current;

        Assert.True(File.Exists(McpTokenStore.FileIn(_directory.Path)));
        Assert.Equal(first, Store().Current);
        Assert.True(McpToken.IsWellFormed(first));
    }

    [Fact]
    public void Regenerate_ShouldInvalidateTheOldTokenAtOnceAndRaiseChanged()
    {
        var store = Store();
        var old = store.Current;
        var changes = 0;
        store.Changed += () => changes++;

        var fresh = store.Regenerate();

        Assert.NotEqual(old, fresh);
        Assert.False(store.Matches(old));
        Assert.True(store.Matches(fresh));
        Assert.Equal(1, changes);
        Assert.Equal(fresh, Store().Current); // a second store reads the new one from the file
    }

    [Fact]
    public void Store_ShouldReplaceAnUnusableFile()
    {
        File.WriteAllText(McpTokenStore.FileIn(_directory.Path), "not a token");

        var token = Store().Current;

        Assert.True(McpToken.IsWellFormed(token));
        Assert.Equal(token, File.ReadAllText(McpTokenStore.FileIn(_directory.Path)).Trim());
    }

    [Fact]
    public void Store_ShouldKeepTheTokenOutOfSettingsJson()
    {
        var settingsPath = Path.Combine(_directory.Path, "settings.json");
        var service = new SettingsService(settingsPath);
        var settings = new AppSettings();
        settings.Mcp.Enabled = true;
        service.Save(settings);
        var token = Store().Current;

        Assert.DoesNotContain(token, File.ReadAllText(settingsPath), StringComparison.Ordinal);
        Assert.NotEqual(settingsPath, McpTokenStore.FileIn(_directory.Path));
    }
}

public class McpRequestGuardTests
{
    private const int Port = 47321;
    private static readonly string Good = McpToken.Generate();

    private static McpGuardResult Check(string? host = "127.0.0.1:47321", string? origin = null, string? authorization = null, string? token = null)
    {
        authorization ??= "Bearer " + Good;
        return McpRequestGuard.Check(host, origin, authorization, Port, t => McpToken.Equal(t, token ?? Good));
    }

    [Fact]
    public void Check_ShouldAllowALoopbackRequestWithTheToken() => Assert.True(Check().Allowed);

    [Theory]
    [InlineData("127.0.0.1:47321")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost:47321")]
    [InlineData("LOCALHOST:47321")]
    [InlineData("[::1]:47321")]
    [InlineData("[::1]")]
    public void Check_ShouldAcceptLoopbackHostNames(string host) => Assert.True(Check(host: host).Allowed);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("evil.example.com")]
    [InlineData("evil.example.com:47321")]
    [InlineData("127.0.0.1.evil.example.com:47321")]
    [InlineData("localhost.evil.example.com")]
    [InlineData("localhost.:47321")]
    [InlineData("192.168.1.20:47321")]
    [InlineData("0.0.0.0:47321")]
    [InlineData("127.0.0.1:8080")] // a loopback name on a port that is not ours
    [InlineData("user@127.0.0.1:47321")]
    [InlineData("127.0.0.1:47321/path")]
    public void Check_ShouldRefuseAForeignHostWith403BeforeLookingAtTheToken(string? host)
    {
        var result = Check(host: host);

        Assert.Equal(403, result.StatusCode);
    }

    [Theory]
    [InlineData("http://localhost:5173")]
    [InlineData("http://127.0.0.1:47321")]
    [InlineData("https://localhost")]
    [InlineData("http://[::1]:3000")]
    public void Check_ShouldAcceptLoopbackOrigins(string origin) => Assert.True(Check(origin: origin).Allowed);

    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("http://localhost.evil.example.com")]
    [InlineData("http://evil.example.com:47321")]
    [InlineData("null")]
    [InlineData("file://")]
    [InlineData("vscode-webview://abc")]
    [InlineData("not a url")]
    public void Check_ShouldRefuseAForeignOriginWith403EvenWithTheRightToken(string origin)
    {
        var result = Check(origin: origin);

        Assert.Equal(403, result.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer")]
    [InlineData("Bearer ")]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Token abc")]
    public void Check_ShouldAnswer401WithoutABearerToken(string? authorization)
    {
        var result = McpRequestGuard.Check("127.0.0.1:47321", null, authorization, Port, t => McpToken.Equal(t, Good));

        Assert.Equal(401, result.StatusCode);
    }

    [Fact]
    public void Check_ShouldAnswer401ForAWrongToken()
    {
        var result = Check(authorization: "Bearer " + McpToken.Generate());

        Assert.Equal(401, result.StatusCode);
    }

    [Fact]
    public void Check_ShouldAcceptTheBearerSchemeInAnyCaseAndExtraSpaces()
    {
        Assert.True(Check(authorization: "bearer " + Good).Allowed);
        Assert.True(Check(authorization: "BEARER   " + Good + "  ").Allowed);
    }

    [Fact]
    public void Check_ShouldNeverPutTheTokenIntoTheReason()
    {
        var wrong = McpToken.Generate();
        var result = Check(authorization: "Bearer " + wrong);

        Assert.DoesNotContain(wrong, result.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(Good, result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_ShouldUseTheStoreWhenGivenOne()
    {
        using var directory = new TempDirectory();
        var store = new McpTokenStore(McpTokenStore.FileIn(directory.Path));
        var old = store.Current;

        Assert.True(McpRequestGuard.Check("127.0.0.1:47321", null, "Bearer " + old, Port, store).Allowed);
        store.Regenerate();
        Assert.Equal(401, McpRequestGuard.Check("127.0.0.1:47321", null, "Bearer " + old, Port, store).StatusCode);
    }

    [Theory]
    [InlineData("Bearer abc", "abc")]
    [InlineData("bearer   abc  ", "abc")]
    [InlineData("Bearer", null)]
    [InlineData("Bearerabc", null)]
    [InlineData("Basic abc", null)]
    [InlineData(null, null)]
    public void BearerToken_ShouldParseOnlyTheBearerScheme(string? header, string? expected) =>
        Assert.Equal(expected, McpRequestGuard.BearerToken(header));
}

public class McpSettingsTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Defaults_ShouldBeOffOnTheDefaultPort()
    {
        var settings = new AppSettings();

        Assert.False(settings.Mcp.Enabled);
        Assert.Equal(McpSettings.DefaultPort, settings.Mcp.Port);
    }

    [Theory]
    [InlineData(1023, false)]
    [InlineData(1024, true)]
    [InlineData(47321, true)]
    [InlineData(65535, true)]
    [InlineData(65536, false)]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    public void IsValidPort_ShouldAcceptUnprivilegedPorts(int port, bool valid) => Assert.Equal(valid, McpSettings.IsValidPort(port));

    [Fact]
    public void EffectivePort_ShouldFallBackToTheDefaultForAHandEditedValue() =>
        Assert.Equal(McpSettings.DefaultPort, new McpSettings { Port = 80 }.EffectivePort);

    [Fact]
    public void Clone_ShouldBeIndependent()
    {
        var settings = new AppSettings();
        var copy = settings.Clone();
        copy.Mcp.Enabled = true;
        copy.Mcp.Port = 5000;

        Assert.False(settings.Mcp.Enabled);
        Assert.Equal(McpSettings.DefaultPort, settings.Mcp.Port);
    }

    [Fact]
    public void Settings_ShouldRoundTripAndLoadFromAFileWithoutTheSection()
    {
        var path = Path.Combine(_directory.Path, "settings.json");
        var service = new SettingsService(path);
        var settings = new AppSettings();
        settings.Mcp.Enabled = true;
        settings.Mcp.Port = 5123;
        service.Save(settings);

        var loaded = service.Load();
        Assert.True(loaded.Mcp.Enabled);
        Assert.Equal(5123, loaded.Mcp.Port);

        File.WriteAllText(path, """{ "Language": "ru" }""");
        var old = service.Load();
        Assert.False(old.Mcp.Enabled); // a settings file of an older version: the server stays off
        Assert.Equal("ru", old.Language);
    }

    [Fact]
    public void ResetOptions_ShouldNotSwitchTheServerOnOrOff()
    {
        var settings = new AppSettings();
        settings.Mcp.Enabled = true;
        settings.Mcp.Port = 5123;

        SettingsDefaults.ResetOptions(settings);

        Assert.True(settings.Mcp.Enabled);
        Assert.Equal(5123, settings.Mcp.Port);
    }

    [Fact]
    public void EndpointUrl_ShouldBeLoopbackOnly() => Assert.Equal("http://127.0.0.1:5123/mcp", McpSettings.EndpointUrl(5123));
}

public class McpClientConfigTests
{
    [Fact]
    public void ClientConfig_ShouldHoldUrlAndBearerHeaderUnderMcpServers()
    {
        var token = McpToken.Generate();

        using var doc = JsonDocument.Parse(McpUiText.ClientConfig(5123, token));
        var entry = doc.RootElement.GetProperty("mcpServers").GetProperty("voicetype");

        Assert.Equal("http", entry.GetProperty("type").GetString());
        Assert.Equal("http://127.0.0.1:5123/mcp", entry.GetProperty("url").GetString());
        Assert.Equal("Bearer " + token, entry.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [Fact]
    public void VsCodeConfig_ShouldUseTheServersKey()
    {
        var token = McpToken.Generate();

        using var doc = JsonDocument.Parse(McpUiText.VsCodeConfig(5123, token));
        var entry = doc.RootElement.GetProperty("servers").GetProperty("voicetype");

        Assert.Equal("http://127.0.0.1:5123/mcp", entry.GetProperty("url").GetString());
        Assert.Equal("Bearer " + token, entry.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [Fact]
    public void StatusLine_ShouldNameEveryState()
    {
        Assert.Equal("Off", McpUiText.StatusLine(McpServerStatus.Off));
        Assert.Equal("Starting…", McpUiText.StatusLine(new McpServerStatus(McpServerState.Starting, 5123)));
        Assert.Equal("Running at http://127.0.0.1:5123/mcp", McpUiText.StatusLine(new McpServerStatus(McpServerState.Running, 5123)));
        Assert.Contains("Port 5123 is already in use", McpUiText.StatusLine(new McpServerStatus(McpServerState.PortBusy, 5123)));
        Assert.Equal("Could not start: boom", McpUiText.StatusLine(new McpServerStatus(McpServerState.Error, 5123, "boom")));
    }

    [Fact]
    public void HubSubtitle_ShouldFollowTheSwitchAndTheStatus()
    {
        Assert.Equal("Off", McpUiText.HubSubtitle(new McpSettings(), null));
        var on = new McpSettings { Enabled = true, Port = 5123 };
        Assert.Equal("Port 5123", McpUiText.HubSubtitle(on, null));
        Assert.Equal("Running on port 5123", McpUiText.HubSubtitle(on, new McpServerStatus(McpServerState.Running, 5123)));
    }
}
