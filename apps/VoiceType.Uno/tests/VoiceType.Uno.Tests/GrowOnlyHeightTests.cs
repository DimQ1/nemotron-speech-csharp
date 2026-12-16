using VoiceType.Uno.Services;
using Xunit;

namespace VoiceType.Uno.Tests;

public class GrowOnlyHeightTests
{
    [Fact]
    public void Observe_ShouldKeepTheLineADraftAdded()
    {
        var height = new GrowOnlyHeight();

        Assert.Equal(40, height.Observe(300, 40));   // two lines
        Assert.Equal(60, height.Observe(300, 60));   // a draft wraps to a third line
        Assert.Equal(60, height.Observe(300, 40));   // the next draft is shorter: the line stays reserved
        Assert.Equal(80, height.Observe(300, 80));   // more text grows it again
    }

    [Fact]
    public void Observe_ShouldStartOverWhenTheWidthChanges()
    {
        var height = new GrowOnlyHeight();
        height.Observe(300, 40);
        height.Observe(300, 80);

        Assert.Equal(0, height.Observe(500, 80));    // drop the reservation so the text is measured again
        Assert.Equal(60, height.Observe(500, 60));   // the new width's own height
        Assert.Equal(60, height.Observe(500.3, 40)); // sub-pixel width noise is not a width change
    }

    [Fact]
    public void Reset_ShouldDropTheReservation()
    {
        var height = new GrowOnlyHeight();
        height.Observe(300, 120);

        Assert.Equal(0, height.Reset());
        Assert.Equal(20, height.Observe(300, 20));
    }

    [Theory]
    [InlineData(0, 40)]
    [InlineData(double.NaN, 40)]
    [InlineData(300, double.PositiveInfinity)]
    public void Observe_ShouldIgnoreAnElementThatIsNotLaidOut(double width, double h)
    {
        var height = new GrowOnlyHeight();
        height.Observe(300, 60);

        Assert.Equal(60, height.Observe(width, h));
        Assert.Equal(60, height.Observe(300, 40));
    }
}
