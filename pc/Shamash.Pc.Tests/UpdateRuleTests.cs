using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class UpdateRuleTests
{
    private static readonly UpdateWindow Night = new(new TimeOnly(3, 0), new TimeOnly(5, 0));
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(30), Warm = TimeSpan.FromMinutes(15);
    private static DateTime D(int day, int h, int m = 0) => new(2026, 12, day, h, m, 0);

    private static UpdateDecision Run(DateTime now, DateTime started, DateTime? last = null, int active = 0, UpdateWindow? w = null, DateTime? awake = null) =>
        UpdateRule.Decide(w ?? Night, now, started, last, active, Idle, Warm, lastAwakeWindowStart: awake);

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
        var d = Run(D(5, 10), D(4, 20), D(5, 9, 0), awake: D(5, 3));
        Assert.False(d.Apply);
        Assert.Equal("waiting for the 03:00-05:00 window", d.Text);
    }

    [Fact]
    public void StartedAfterWindow_Idle_Applies()
    {
        var d = Run(D(5, 12), D(5, 7), D(5, 11, 0));
        Assert.True(d.Apply);
        Assert.Equal("window missed (PC off or asleep), idle for 30 min", d.Text);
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
        Assert.Equal("window missed (PC off or asleep), a turn is in progress", d.Text);
    }

    [Fact]
    public void TurnTenMinutesAgo_Waits()
    {
        var d = Run(D(5, 12), D(5, 7), D(5, 11, 50));
        Assert.False(d.Apply);
        Assert.Equal("window missed (PC off or asleep), waiting for 30 min idle (last turn 10 min ago)", d.Text);
    }

    [Fact]
    public void UpFiveMinutes_Waits()
    {
        var d = Run(D(5, 7, 5), D(5, 7));
        Assert.False(d.Apply);
        Assert.Equal("window missed (PC off or asleep), warming up (15 min)", d.Text);
    }

    [Fact]
    public void MidnightWindow_RunningThroughIt_IsNotMissed()
    {
        var w = new UpdateWindow(new TimeOnly(23, 0), new TimeOnly(1, 0));
        var d = Run(D(5, 10), D(4, 22), w: w, awake: D(4, 23));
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
        Assert.False(Run(D(5, 2), D(4, 12), w: w, awake: D(4, 23)).Apply);
    }

    [Fact]
    public void SleptThroughWindow_ServiceRunningAllAlong_IsMissed()
    {
        // started 18:47 the day before, asleep 03:00-05:00 (no awake mark for today's occurrence), now 06:50
        var started = D(4, 18, 47);
        var d = Run(D(5, 6, 50), started, awake: D(4, 3));
        Assert.True(d.Apply);
        Assert.Equal("window missed (PC off or asleep), idle for 30 min", d.Text);
        Assert.True(Run(D(5, 6, 50), started).Apply); // never noted awake
        var warm = Run(D(5, 6, 50), D(5, 6, 40));
        Assert.Equal("window missed (PC off or asleep), warming up (15 min)", warm.Text);
    }

    [Fact]
    public void AwakeInTodaysWindow_IsNotMissed()
    {
        var d = Run(D(5, 6, 50), D(4, 18, 47), awake: D(5, 3));
        Assert.False(d.Apply);
        Assert.Equal("waiting for the 03:00-05:00 window", d.Text);
    }

    [Fact]
    public void StartedAfterWindowEnd_IsMissedEvenWithStaleAwakeMark()
    {
        Assert.True(Run(D(5, 12), D(5, 7), awake: D(5, 3)).Apply);
    }

    [Fact]
    public void NoteAwake_SetsOnlyInsideWindow()
    {
        var st = new ServiceStatus();
        st.NoteAwake(Night, D(5, 2, 59));
        Assert.Null(st.LastAwakeWindowStart);
        st.NoteAwake(Night, D(5, 3, 30));
        Assert.Equal(D(5, 3), st.LastAwakeWindowStart);
        st.NoteAwake(Night, D(5, 5));
        Assert.Equal(D(5, 3), st.LastAwakeWindowStart);
    }

    [Fact]
    public void NoteAwake_WindowCrossingMidnight_StartIsYesterdayAfterMidnight()
    {
        var w = new UpdateWindow(new TimeOnly(23, 0), new TimeOnly(1, 0));
        var st = new ServiceStatus();
        st.NoteAwake(w, D(5, 0, 30));
        Assert.Equal(D(4, 23), st.LastAwakeWindowStart);
        st.NoteAwake(w, D(5, 23, 10));
        Assert.Equal(D(5, 23), st.LastAwakeWindowStart);
    }
}

public class UpdateHardRuleTests
{
    private static readonly UpdateWindow Night = new(new TimeOnly(3, 0), new TimeOnly(5, 0));
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(30), Warm = TimeSpan.FromMinutes(15), Hard = TimeSpan.FromHours(48);
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0);

    private static UpdateDecision Run(DateTime seen, DateTime started, DateTime? last, int active) =>
        UpdateRule.Decide(Night, Now, started, last, active, Idle, Warm, seen, Hard);

    [Fact]
    public void Hard_IdleRegardlessOfWarmupAndIdleTime_Applies()
    {
        var d = Run(Now.AddHours(-50), Now.AddMinutes(-2), Now.AddMinutes(-1), active: 0);
        Assert.True(d.Apply);
        Assert.Equal("pending 50 h (hard rule)", d.Text);
    }

    [Fact]
    public void Hard_TurnActive_WaitsForQuietMoment()
    {
        var d = Run(Now.AddHours(-50), Now.AddMinutes(-2), Now.AddMinutes(-1), active: 1);
        Assert.False(d.Apply);
        Assert.Equal("pending 50 h, installing at the next quiet moment", d.Text);
    }

    [Fact]
    public void Hard_ExactlyAtThreshold_Fires()
    {
        Assert.True(Run(Now.AddHours(-48), Now.AddDays(-3), null, 0).Apply);
    }

    [Fact]
    public void Under48h_ExistingRulesDecide()
    {
        var d = Run(Now.AddHours(-47), Now.AddMinutes(-2), Now.AddMinutes(-1), active: 0);
        Assert.False(d.Apply);
        Assert.Equal("window missed (PC off or asleep), warming up (15 min)", d.Text);
    }
}

public class UpdateSeenStoreTests
{
    private sealed class Mem : ISeenBacking
    {
        public string? Json;
        public string? Read() => Json;
        public void Write(string json) => Json = json;
    }

    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RecordsOnce_ReturnsSameTimeLater()
    {
        var m = new Mem();
        Assert.Equal(T0, new UpdateSeenStore(m).FirstSeen("0.2.0", T0));
        Assert.Equal(T0, new UpdateSeenStore(m).FirstSeen("0.2.0", T0.AddDays(3)));
        Assert.Contains("2026-12-01T08:00:00", m.Json);
    }

    [Fact]
    public void Prunes_OtherVersions_KeepsRunning()
    {
        var m = new Mem();
        var s = new UpdateSeenStore(m);
        s.FirstSeen("0.1.9", T0);
        s.FirstSeen("0.2.0", T0, "0.1.0");
        s.FirstSeen("0.2.1", T0.AddDays(1), "0.1.0");
        Assert.DoesNotContain("0.2.0", m.Json);
        Assert.Contains("0.2.1", m.Json);
        s.FirstSeen("0.1.0", T0);
        s.FirstSeen("0.2.1", T0, "0.1.0");
        Assert.Contains("0.1.0", m.Json);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[1,2]")]
    [InlineData("")]
    [InlineData("{\"0.2.0\":\"garbage\"}")]
    public void CorruptJson_StartsOver(string json)
    {
        var m = new Mem { Json = json };
        Assert.Equal(T0, new UpdateSeenStore(m).FirstSeen("0.2.0", T0));
    }
}
