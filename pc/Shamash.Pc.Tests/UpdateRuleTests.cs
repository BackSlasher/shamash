using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class UpdateRuleTests
{
    private static readonly UpdateWindow Night = new(new TimeOnly(3, 0), new TimeOnly(5, 0));
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(30), Warm = TimeSpan.FromMinutes(15);
    private static DateTime D(int day, int h, int m = 0) => new(2026, 12, day, h, m, 0);

    private static UpdateDecision Run(DateTime now, DateTime started, DateTime? last = null, int active = 0, UpdateWindow? w = null) =>
        UpdateRule.Decide(w ?? Night, now, started, last, active, Idle, Warm);

    [Fact]
    public void InWindow_Applies()
    {
        var d = Run(D(5, 4), D(4, 20), D(5, 3, 59), active: 1);
        Assert.True(d.Apply);
        Assert.Equal("in the window", d.Text);
    }

    [Fact]
    public void StartedBeforeWindow_NowAfter_WaitsForNextWindow()
    {
        var d = Run(D(5, 10), D(4, 20), D(5, 9, 0));
        Assert.False(d.Apply);
        Assert.Equal("waiting for the 03:00-05:00 window", d.Text);
    }

    [Fact]
    public void StartedAfterWindow_Idle_Applies()
    {
        var d = Run(D(5, 12), D(5, 7), D(5, 11, 0));
        Assert.True(d.Apply);
        Assert.Equal("window missed, idle for 30 min", d.Text);
    }

    [Fact]
    public void StartedAfterWindow_NoTurnEver_Applies()
    {
        Assert.True(Run(D(5, 12), D(5, 7)).Apply);
    }

    [Fact]
    public void TurnInProgress_Waits()
    {
        var d = Run(D(5, 12), D(5, 7), D(5, 8), active: 1);
        Assert.False(d.Apply);
        Assert.Equal("window missed, a turn is in progress", d.Text);
    }

    [Fact]
    public void TurnTenMinutesAgo_Waits()
    {
        var d = Run(D(5, 12), D(5, 7), D(5, 11, 50));
        Assert.False(d.Apply);
        Assert.Equal("window missed, waiting for 30 min idle (last turn 10 min ago)", d.Text);
    }

    [Fact]
    public void UpFiveMinutes_Waits()
    {
        var d = Run(D(5, 7, 5), D(5, 7));
        Assert.False(d.Apply);
        Assert.Equal("window missed, warming up (15 min)", d.Text);
    }

    [Fact]
    public void MidnightWindow_RunningThroughIt_IsNotMissed()
    {
        var w = new UpdateWindow(new TimeOnly(23, 0), new TimeOnly(1, 0));
        var d = Run(D(5, 10), D(4, 22), w: w);
        Assert.False(d.Apply);
        Assert.Equal("waiting for the 23:00-01:00 window", d.Text);
    }

    [Fact]
    public void MidnightWindow_StartedAfterItsEnd_IsMissed()
    {
        var w = new UpdateWindow(new TimeOnly(23, 0), new TimeOnly(1, 0));
        Assert.True(Run(D(5, 10), D(5, 1, 30), w: w).Apply);
    }

    [Fact]
    public void MidnightWindow_NowBeforeEndOfPreviousOccurrence_UsesYesterdaysEnd()
    {
        // 00:30 is inside 23:00-01:00; 02:00 is not, and the service started at 01:30 (after the end): missed.
        var w = new UpdateWindow(new TimeOnly(23, 0), new TimeOnly(1, 0));
        Assert.True(Run(D(5, 0, 30), D(4, 8), w: w).Apply);
        Assert.True(Run(D(5, 2), D(5, 1, 30), w: w).Apply);
        Assert.False(Run(D(5, 2), D(4, 12), w: w).Apply);
    }
}
