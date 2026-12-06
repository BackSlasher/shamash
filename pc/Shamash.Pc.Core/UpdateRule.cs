namespace Shamash.Pc;

/// <summary>The verdict of <see cref="UpdateRule.Decide"/>: apply now, or keep waiting; Text says why.</summary>
public readonly record struct UpdateDecision(bool Apply, string Text);

/// <summary>
/// When a downloaded update may be applied: inside the update window, or, when the PC was off or asleep during
/// the window (the service was not awake at any time in the latest completed occurrence), as soon as the PC has been idle for a while.
/// Whatever the window, an update pending for 48 h or more applies as soon as no turn is in progress.
/// </summary>
public static class UpdateRule
{
    public static UpdateDecision Decide(UpdateWindow window, DateTime now, DateTime serviceStartedAt,
        DateTime? lastTurnAt, int activeTurns, TimeSpan idle, TimeSpan warmup,
        DateTime? firstSeenAt = null, TimeSpan? hard = null, DateTime? lastAwakeWindowStart = null)
    {
        // Hard rule: an update pending for `hard` or longer applies at the next moment no turn is running.
        if (firstSeenAt is { } seen && hard is { } h && now - seen >= h)
        {
            var hours = (int)Math.Round((now - seen).TotalHours);
            return activeTurns > 0
                ? new(false, $"pending {hours} h, installing at the next quiet moment")
                : new(true, $"pending {hours} h (hard rule)");
        }

        if (window.Contains(TimeOnly.FromDateTime(now))) return new(true, "in the window");

        if (!Missed(window, now, serviceStartedAt, lastAwakeWindowStart))
            return new(false, $"waiting for the {window.Start:HH\\:mm}-{window.End:HH\\:mm} window");

        if (now - serviceStartedAt < warmup)
            return new(false, $"window missed (PC off or asleep), warming up ({Minutes(warmup)} min)");
        if (activeTurns > 0)
            return new(false, "window missed (PC off or asleep), a turn is in progress");
        if (lastTurnAt is { } last && now - last < idle)
            return new(false, $"window missed (PC off or asleep), waiting for {Minutes(idle)} min idle (last turn {(int)(now - last).TotalMinutes} min ago)");
        return new(true, $"window missed (PC off or asleep), idle for {Minutes(idle)} min");
    }

    private static int Minutes(TimeSpan t) => (int)Math.Round(t.TotalMinutes);

    /// <summary>
    /// True when the service was not awake during the most recent completed window occurrence: it started after
    /// the occurrence ended, or it never noted itself awake inside it (<paramref name="lastAwakeStart"/> differs).
    /// </summary>
    private static bool Missed(UpdateWindow window, DateTime now, DateTime startedAt, DateTime? lastAwakeStart)
    {
        if (window.Start == window.End) return false; // no window at all: nothing to miss
        var end = now.Date + window.End.ToTimeSpan();
        if (end > now) end = end.AddDays(-1);
        var start = window.Start < window.End ? end.Date + window.Start.ToTimeSpan() : end.Date.AddDays(-1) + window.Start.ToTimeSpan();
        return startedAt > end || lastAwakeStart != start;
    }
}
