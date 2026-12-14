using VoiceType.Uno.Services;
using Xunit;

namespace VoiceType.Uno.Tests;

public class ModelPreparationTrackerTests
{
    [Fact]
    public void Begin_ShouldBeActiveUntilTheScopeIsDisposed()
    {
        var tracker = new ModelPreparationTracker();
        Assert.False(tracker.IsActive);

        var scope = tracker.Begin();
        Assert.True(tracker.IsActive);

        scope.Dispose();
        Assert.False(tracker.IsActive);
    }

    [Fact]
    public void Dispose_ShouldCloseTheScopeOnce()
    {
        var tracker = new ModelPreparationTracker();
        var first = tracker.Begin();
        using var second = tracker.Begin();

        first.Dispose();
        first.Dispose();

        Assert.Equal(1, tracker.ActiveCount);
        Assert.True(tracker.IsActive);
    }

    [Fact]
    public async Task Scope_ShouldCloseWhenTheJobEndsEarlyOrThrows()
    {
        var tracker = new ModelPreparationTracker();

        // A reload that a newer settings change superseded returns before loading anything.
        async Task Superseded()
        {
            using var scope = tracker.Begin();
            await Task.Yield();
            return;
        }

        async Task Throws()
        {
            using var scope = tracker.Begin();
            await Task.Yield();
            throw new InvalidOperationException("load failed");
        }

        await Superseded();
        await Assert.ThrowsAsync<InvalidOperationException>(Throws);

        Assert.False(tracker.IsActive);
    }

    [Fact]
    public void Changed_ShouldFireOnOpenAndClose()
    {
        var tracker = new ModelPreparationTracker();
        var raised = 0;
        tracker.Changed += () => raised++;

        tracker.Begin().Dispose();

        Assert.Equal(2, raised);
    }

    [Theory]
    [InlineData(false, false, false, false, false)] // nothing loaded, nothing running
    [InlineData(false, false, true, false, true)]   // loaded and idle
    [InlineData(true, false, true, true, false)]    // a reload is running over a loaded model
    [InlineData(false, true, false, true, false)]   // the recognizer itself is loading
    [InlineData(true, true, false, true, false)]
    public void Flags_ShouldDeriveLoadingAndReady(bool job, bool loading, bool loaded, bool expectLoading, bool expectReady)
    {
        var (isLoading, isReady) = ModelPreparationTracker.Flags(job, loading, loaded);

        Assert.Equal(expectLoading, isLoading);
        Assert.Equal(expectReady, isReady);
    }
}
