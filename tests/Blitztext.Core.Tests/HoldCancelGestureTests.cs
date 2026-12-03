using Blitztext.Core.Workflows;
using static Blitztext.Core.Workflows.HoldCancelGesture;

namespace Blitztext.Core.Tests;

// NEIF-Anpassung: cancel gesture in hold mode.

/// <summary>Letting go of the whole shortcut pastes; holding part of it for a second cancels.</summary>
public class HoldCancelGestureTests
{
    private static HoldCancelGesture Gesture(double firstReleaseAt = 100, double cancelAfter = 1.0) => new(firstReleaseAt, cancelAfter);

    [Fact]
    public void StartsUndecided()
    {
        var gesture = Gesture();
        Assert.Equal(State.Deciding, gesture.Current);
        Assert.False(gesture.IsDecided);
        Assert.Equal(101, gesture.CancelAt);
    }

    [Fact]
    public void BothKeysAtOnceConfirms()
    {
        var gesture = Gesture();
        Assert.Equal(State.Confirmed, gesture.AllKeysReleased(100.004));
    }

    [Fact]
    public void SecondKeyJustInTimeConfirms()
    {
        var gesture = Gesture();
        Assert.Equal(State.Deciding, gesture.Update(100.99));
        Assert.Equal(State.Confirmed, gesture.AllKeysReleased(100.999));
    }

    [Fact]
    public void HoldingTheRestForTheFullTimeCancels()
    {
        var gesture = Gesture();
        Assert.Equal(State.Deciding, gesture.Update(100.5));
        Assert.Equal(State.Cancelled, gesture.Update(101));
    }

    [Fact]
    public void ReleaseSeenLateStillCountsByItsOwnTime()
    {
        // The release happened in time but the clock check ran first: no cancel as long as the clock did not decide.
        var gesture = Gesture();
        Assert.Equal(State.Confirmed, gesture.AllKeysReleased(100.8));
        Assert.Equal(State.Confirmed, gesture.Update(102));
    }

    [Fact]
    public void ReleaseAfterTheDeadlineCancels()
    {
        var gesture = Gesture();
        Assert.Equal(State.Cancelled, gesture.AllKeysReleased(101.2));
    }

    [Fact]
    public void FirstDecisionSticks()
    {
        var cancelled = Gesture();
        cancelled.Update(101.5);
        Assert.Equal(State.Cancelled, cancelled.AllKeysReleased(101.6));

        var confirmed = Gesture();
        confirmed.AllKeysReleased(100.2);
        Assert.Equal(State.Confirmed, confirmed.Update(105));
    }

    [Fact]
    public void ProgressFillsOverTheHold()
    {
        var gesture = Gesture(cancelAfter: 2);
        Assert.Equal(0, gesture.Progress(99));
        Assert.Equal(0.25, gesture.Progress(100.5), 6);
        Assert.Equal(1, gesture.Progress(103));
        gesture.Update(102);
        Assert.Equal(1, gesture.Progress(102));
    }

    [Fact]
    public void UsesTheConfiguredDuration()
    {
        var gesture = Gesture(cancelAfter: 0.4);
        Assert.Equal(State.Deciding, gesture.Update(100.39));
        Assert.Equal(State.Cancelled, gesture.Update(100.4));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void RejectsANonPositiveDuration(double cancelAfter)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HoldCancelGesture(100, cancelAfter));
    }
}
