using System.Text.RegularExpressions;
using VoiceType.Uno.Mcp;
using VoiceType.Uno.Services.Updates;
using Xunit;

namespace VoiceType.Uno.Tests.Mcp;

/// <summary>
/// What assistants and users read about VoiceType must match the product: the MCP server instructions, docs/voicetype.md and the
/// texts of the release workflow are written by hand, the tools and the updater are code.
/// </summary>
public class McpServerTextTests
{
    // Claude Code cuts server instructions at 2,048 characters, without telling the user.
    private const int ClientLimit = 2048;

    private static readonly string Root = FindRoot();

    public static TheoryData<string> Tools()
    {
        var source = Read("apps/VoiceType.Uno/src/VoiceType.Uno/Services/Mcp/VoiceTypeMcpTools.cs");
        var data = new TheoryData<string>();
        foreach (Match match in Regex.Matches(source, @"McpServerTool\(Name = ""(?<name>[a-z_]+)"""))
            data.Add(match.Groups["name"].Value);
        return data;
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public void EveryTool_ShouldBeNamedInTheInstructionsAndTheFactSheet(string tool)
    {
        Assert.Contains(tool, McpServerText.Instructions);
        Assert.Contains($"`{tool}`", Read("docs/voicetype.md"));
    }

    [Fact]
    public void Instructions_ShouldFitTheLimitOfTheClients() =>
        Assert.InRange(McpServerText.Instructions.ReplaceLineEndings("\r\n").Length, 1, ClientLimit);

    [Fact]
    public void Instructions_ShouldLinkTheFactSheetThatExists()
    {
        Assert.Contains(McpServerText.AboutUrl, McpServerText.Instructions);
        Assert.EndsWith("/docs/voicetype.md", McpServerText.AboutUrl);
        Assert.True(File.Exists(Path.Combine(Root, "docs", "voicetype.md")));
        Assert.Contains("docs/voicetype.md", Read("llms.txt"));
    }

    [Fact]
    public void FactSheet_ShouldNameTheDefaultPort()
    {
        var address = $"http://127.0.0.1:{McpSettings.DefaultPort}/mcp";
        Assert.Contains(address, Read("docs/voicetype.md"));
        Assert.Contains(address, Read("llms.txt"));
    }

    [Fact]
    public void Release_ShouldBeTitledVoiceTypeAndKeepWhatTheUpdaterLooksFor()
    {
        var workflow = Read(".github/workflows/release-voicetype-uno.yml");

        Assert.Contains("name: VoiceType ${{ needs.meta.outputs.version }}", workflow);
        Assert.Contains($"'{AppVersion.TagPrefix}*'", workflow);
        Assert.Contains("release-assets/VoiceType.Uno-win-x64.zip", workflow);
        Assert.Contains("release-assets/VoiceType.Uno-linux-x64.tar.gz", workflow);
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(Root, path));

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "NemotronSpeech.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found above the test binaries.");
    }
}
