using VoiceType.Uno.Meetings;
using Xunit;

namespace VoiceType.Uno.Tests.Meetings;

public sealed class MeetingShellTests
{
    private sealed class Key : IRunKey
    {
        public readonly Dictionary<string, string> Values = [];
        public void Set(string name, string command) => Values[name] = command;
        public void Remove(string name) => Values.Remove(name);
    }

    private sealed class Tray : IMeetingTray
    {
        public bool IsAvailable => true;
        public Func<IReadOnlyList<TrayItem>>? Menu { get; set; }
        public event Action? Open { add { } remove { } }
        public Action? Clicked;
        public string? Title;
        public void SetVisible(bool visible)
        {
        }
        public void Notify(string title, string body, Action? clicked) => (Title, Clicked) = (title, clicked);
        public void ClearNotification() => (Title, Clicked) = (null, null);
    }

    [Fact]
    public async Task RunKey_StartsInTheBackground_AndIsRemoved()
    {
        var key = new Key();
        var autostart = new RunKeyAutostart(key, @"C:\Apps\Voice Type\VoiceType.Uno.exe");

        await autostart.SetAsync(true);
        Assert.Equal("\"C:\\Apps\\Voice Type\\VoiceType.Uno.exe\" --background", key.Values["VoiceType"]);

        await autostart.SetAsync(false);
        Assert.Empty(key.Values);
    }

    [Fact]
    public async Task XdgEntry_QuotesThePath_AndIsDeleted()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vt-autostart-" + Guid.NewGuid().ToString("N"));
        try
        {
            var autostart = new XdgAutostart(folder, "/opt/voice type/$x/VoiceType.Uno");
            await autostart.SetAsync(true);
            var text = File.ReadAllText(autostart.FilePath);
            Assert.Contains("Exec=\"/opt/voice type/\\\\$x/VoiceType.Uno\" --background\n", text);

            await autostart.SetAsync(false);
            Assert.False(File.Exists(autostart.FilePath));
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void OfferNotification_ClickMeansRecord()
    {
        var tray = new Tray();
        var prompter = new MeetingPrompter(tray);
        var answers = new List<MeetingAnswer>();
        prompter.Answered += answers.Add;

        prompter.Offer(MeetingCatalog.ByKey("zoom")!);
        Assert.Contains("Zoom", tray.Title);
        tray.Clicked!();
        Assert.Equal([MeetingAnswer.Record], answers);

        prompter.Withdraw();
        Assert.Null(tray.Title);
    }

    [Fact]
    public void TrayMenu_OffersTheAnswersOnlyWhileAnOfferIsOpen()
    {
        var answers = new List<MeetingAnswer>();
        IReadOnlyList<TrayItem> Build(MeetingProgram? offer) =>
            MeetingTrayMenu.Build(offer, false, true, () => { }, answers.Add, () => { }, () => { }, () => { });

        var idle = Build(null).Where(i => i.Text is not null).ToList();
        var offered = Build(MeetingCatalog.ByKey("teams")).Where(i => i.Text is not null).ToList();

        Assert.Equal(offered.Count - 3, idle.Count);
        Assert.Contains(idle, i => i.Checked);
        offered[2].Invoke!();
        Assert.Equal([MeetingAnswer.NotNow], answers);
    }

    [Fact]
    public void BackgroundSwitch_IsRecognised()
    {
        Assert.True(LaunchOptions.IsBackground(["x.exe", "--background"]));
        Assert.False(LaunchOptions.IsBackground(["x.exe"]));
    }
}
