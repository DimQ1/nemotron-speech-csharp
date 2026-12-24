using VoiceType.Uno.Meetings;
using Xunit;

namespace VoiceType.Uno.Tests.Meetings;

public sealed class MeetingSystemTests
{
    [Fact]
    public void ProcStat_ReadsNameWithSpacesAndBrackets()
    {
        var parsed = ProcStat.Parse("42 (Web (Content)) S 7 1 1 0 -1 4194560 1 0 0 0 0 0 0 0 20 0 1 0 12345 100 5");
        Assert.Equal(("Web (Content)", 7, 12345L), parsed);
        Assert.Null(ProcStat.Parse("nonsense"));
    }

    [Fact]
    public void HelperLines_AreParsed_AndRubbishIsIgnored()
    {
        var clients = HelperActivity.Parse("""[{"pid":5,"name":"us.zoom.xos","capture":true,"active":false}]""");
        Assert.Equal([new AudioClient(5, "us.zoom.xos", true, false)], clients);
        Assert.Empty(HelperActivity.Parse("[]")!);
        Assert.Null(HelperActivity.Parse("warning: something"));
        Assert.Null(HelperActivity.Parse("""[{"pid":1}]"""));
    }

    [Fact]
    public async Task SecondInstance_ReachesTheFirst_AndALeftOverSocketDoesNot()
    {
        var path = Path.Combine(Path.GetTempPath(), "vt" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        using var second = new SocketInstance(path);
        var shown = new TaskCompletionSource();
        using (var first = new SocketInstance(path))
        {
            Assert.False(second.SignalRunning());
            first.Claim(() => shown.TrySetResult());
            Assert.True(second.SignalRunning());
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        File.WriteAllText(path, "");
        Assert.False(second.SignalRunning());
        File.Delete(path);
    }
}
