using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Sources;

namespace Shamash.Pc;

/// <summary>Checks GitHub Releases for a new version and applies it inside the update window.</summary>
public sealed class UpdateService(ILogger<UpdateService> log, HomeLinkService? home = null) : BackgroundService
{
    /// <summary>The longest the restart waits for the pending log lines and a heartbeat to reach the home server.</summary>
    internal static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan WindowPoll = TimeSpan.FromMinutes(5);

    /// <summary>How often the service notes that it is awake (a sleeping PC stops the ticks).</summary>
    internal static readonly TimeSpan AwakeTick = TimeSpan.FromSeconds(60);

    /// <summary>Minutes between update checks: SHAMASH_UPDATE_CHECK_MINUTES, default 360 (6 h), minimum 1.</summary>
    internal static TimeSpan CheckInterval =>
        TimeSpan.FromMinutes(Math.Max(1, int.TryParse(Environment.GetEnvironmentVariable("SHAMASH_UPDATE_CHECK_MINUTES"), out var m) ? m : 360));

    /// <summary>Minutes of no turn before a missed-window update applies: SHAMASH_UPDATE_IDLE_MINUTES, default 30.</summary>
    internal static TimeSpan IdleThreshold => Minutes("SHAMASH_UPDATE_IDLE_MINUTES", 30);

    /// <summary>Minutes the service must have been up before a missed-window update applies: SHAMASH_UPDATE_WARMUP_MINUTES, default 15.</summary>
    internal static TimeSpan WarmupThreshold => Minutes("SHAMASH_UPDATE_WARMUP_MINUTES", 15);

    /// <summary>Minutes a downloaded update may wait before it applies at the next quiet moment: SHAMASH_UPDATE_HARD_MINUTES, default 2880 (48 h).</summary>
    internal static TimeSpan HardThreshold => Minutes("SHAMASH_UPDATE_HARD_MINUTES", 2880);

    private static TimeSpan Minutes(string name, int fallback) =>
        TimeSpan.FromMinutes(int.TryParse(Environment.GetEnvironmentVariable(name), out var m) && m >= 0 ? m : fallback);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var mgr = new UpdateManager(new GithubSource("https://github.com/BackSlasher/shamash", null, false));
        log.LogInformation("Shamash.Pc {Version} starting, velopackInstalled={Installed}, currentVersion={Current}",
            HeartbeatService.AppVersion, mgr.IsInstalled, mgr.IsInstalled ? mgr.CurrentVersion?.ToString() : "n/a");
        if (!mgr.IsInstalled)
        {
            log.LogInformation("not installed via Velopack, skipping updates");
            ServiceStatus.Instance.UpdateChecked("not installed via Velopack, no updates");
            return;
        }

        var window = UpdateWindow.Parse(Environment.GetEnvironmentVariable("SHAMASH_UPDATE_WINDOW"));
        var now = Environment.GetEnvironmentVariable("SHAMASH_UPDATE_NOW") == "1";
        log.LogInformation("Update window {Start}-{End} local time, applyImmediately={Now}, checkEvery={Interval}",
            window.Start, window.End, now, CheckInterval);

        var status = ServiceStatus.Instance;
        status.NoteAwake(window, DateTime.Now);
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(AwakeTick);
                while (await timer.WaitForNextTickAsync(stoppingToken)) status.NoteAwake(window, DateTime.Now);
            }
            catch (OperationCanceledException) { }
        }, stoppingToken);
        var seen = new UpdateSeenStore(new FileSeenBacking(Path.Combine(HomeKey.DefaultDir(), "update-seen.json"), log));
        while (!stoppingToken.IsCancellationRequested)
        {
            // The home server's hold stops every check, periodic or triggered.
            if (UpdateControl.Instance.Hold) status.UpdateChecked("held by the home server");
            else try
            {
                var update = await mgr.CheckForUpdatesAsync();
                if (update != null)
                {
                    var reason = "";
                    var v = update.TargetFullRelease.Version.ToString();
                    log.LogInformation("update: available {Version}", v);
                    status.UpdateChecked($"downloading {v}", v);
                    await mgr.DownloadUpdatesAsync(update, cancelToken: stoppingToken);
                    log.LogInformation("update: {Version} downloaded", v);
                    var firstSeen = seen.FirstSeen(v, DateTime.UtcNow, mgr.CurrentVersion?.ToString());
                    var hardLogged = false;

                    string? lastText = null;
                    var lastCheck = DateTime.UtcNow;
                    var superseded = false;
                    while (!now && !stoppingToken.IsCancellationRequested)
                    {
                        var d = UpdateRule.Decide(window, DateTime.Now, status.StartedAt, status.LastTurnAt,
                            status.ActiveTurns, IdleThreshold, WarmupThreshold, firstSeen.ToLocalTime(), HardThreshold, status.LastAwakeWindowStart);
                        if (d.Text.StartsWith("pending ") && !hardLogged)
                        {
                            hardLogged = true;
                            log.LogInformation("update: hard rule, {Version} pending {Hours} h, applying at the next quiet moment", v, (int)Math.Round((DateTime.UtcNow - firstSeen).TotalHours));
                        }
                        if (status.ApplyNowRequested) { reason = "install requested from the tray menu"; break; }
                        if (d.Apply) { reason = d.Text; break; }
                        if (d.Text != lastText)
                        {
                            log.LogInformation("update: holding {Version}: {Reason}", v, d.Text);
                            lastText = d.Text;
                        }
                        status.UpdateChecked($"{v} downloaded, {d.Text}", v);

                        // The tray menu's "Install update now" ends the wait early.
                        await status.WaitForCheckRequestAsync(WindowPoll, stoppingToken);

                        if (!UpdateControl.Instance.Hold && DateTime.UtcNow - lastCheck >= CheckInterval)
                        {
                            lastCheck = DateTime.UtcNow;
                            var newer = await mgr.CheckForUpdatesAsync();
                            if (newer == null) { superseded = true; break; }
                            var nv = newer.TargetFullRelease.Version.ToString();
                            if (nv != v)
                            {
                                log.LogInformation("update: newer {New} found while holding {Old}", nv, v);
                                status.UpdateChecked($"downloading {nv}", nv);
                                await mgr.DownloadUpdatesAsync(newer, cancelToken: stoppingToken);
                                log.LogInformation("update: {Version} downloaded", nv);
                                update = newer; v = nv; lastText = null;
                                firstSeen = seen.FirstSeen(v, DateTime.UtcNow, mgr.CurrentVersion?.ToString());
                                hardLogged = false;
                            }
                        }
                    }
                    if (stoppingToken.IsCancellationRequested) return;
                    if (superseded)
                    {
                        log.LogInformation("update: {Version} is no longer newer, back to normal checks", v);
                        status.UpdateChecked("up to date");
                        goto next;
                    }

                    log.LogInformation("update: applying {Version}: {Reason}", v, now ? "SHAMASH_UPDATE_NOW=1" : reason);
                    status.UpdateChecked($"applying {v}", v);
                    if (home is not null)
                    {
                        // The restart kills the process: ship the update lines first, but never let the flush hold the update.
                        try { await home.FlushAsync(FlushTimeout); }
                        catch (Exception e) { log.LogWarning("update: flush before restart failed: {Error}", e.Message); }
                    }
                    mgr.ApplyUpdatesAndRestart(update);
                    return;
                }
                log.LogInformation("update: no update available");
                status.UpdateChecked("up to date");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "update: check failed; will retry");
                status.UpdateChecked("check failed: " + ex.Message);
            }

            next:
            // Sleep until the next scheduled check, or until the tray menu asks for one.
            try { await status.WaitForCheckRequestAsync(CheckInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
