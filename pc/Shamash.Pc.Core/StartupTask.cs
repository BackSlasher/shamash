using System.Diagnostics;
using System.Xml.Linq;

namespace Shamash.Pc;

/// <summary>
/// The logon scheduled task that starts the service for the installing user. Registered by the
/// Velopack after-install hook, removed by the before-uninstall hook (Program.cs). A scheduled task
/// rather than a Startup-folder shortcut so there is no console window and no execution time limit.
/// Uses schtasks.exe with a task XML because schtasks' own switches cannot clear the 72 h limit.
/// </summary>
public static class StartupTask
{
    public const string TaskName = "Shamash.Pc";

    /// <summary>The Velopack stub next to <c>current\</c>; it relaunches the current version and exits.</summary>
    public static string StubExePath()
    {
        var stub = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Shamash.Pc.exe"));
        return File.Exists(stub) ? stub : Environment.ProcessPath ?? stub;
    }

    /// <summary>Event log query for "the system resumed from sleep" (System log, Power-Troubleshooter event 1).</summary>
    public const string WakeSubscription =
        "<QueryList><Query Id=\"0\" Path=\"System\"><Select Path=\"System\">" +
        "*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]</Select></Query></QueryList>";

    /// <summary>True when the registered task's XML (<c>schtasks /Query /XML</c>) lacks the watchdog triggers.</summary>
    public static bool NeedsUpgrade(string? queriedXml)
    {
        if (string.IsNullOrWhiteSpace(queriedXml)) return false; // no task or no answer: nothing to compare, do not touch it
        try
        {
            var doc = XDocument.Parse(queriedXml.Trim());
            var triggers = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Triggers");
            return triggers is null || !triggers.Elements().Any(e => e.Name.LocalName == "TimeTrigger");
        }
        catch (System.Xml.XmlException) { return false; }
    }

    /// <summary>Service start: re-registers (without running) a task that predates the watchdog triggers. Never throws.</summary>
    public static bool UpgradeIfNeeded(Action<string> info, Action<string> warn, Func<string, string>? schtasks = null, Action? register = null)
    {
        try
        {
            schtasks ??= Schtasks;
            var q = schtasks($"/Query /TN \"{TaskName}\" /XML");
            var i = q.IndexOf('<');
            if (!q.StartsWith("exit 0") || i < 0 || !NeedsUpgrade(q[i..])) return false;
            (register ?? (() => Register(run: false)))();
            info("startup task: upgraded");
            return true;
        }
        catch (Exception e) { warn($"startup task: upgrade failed: {e.GetType().Name}: {e.Message}"); return false; }
    }

    public static string TaskXml(string userId, string exePath, string workingDirectory)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(ns + "Task", new XAttribute("version", "1.2"),
                new XElement(ns + "RegistrationInfo",
                    new XElement(ns + "Description", "Starts the Shamash PC service at logon and restarts it if it is not running (every 5 minutes, unlock, wake).")),
                new XElement(ns + "Triggers",
                    new XElement(ns + "LogonTrigger",
                        new XElement(ns + "Enabled", "true"),
                        new XElement(ns + "UserId", userId),
                        new XElement(ns + "Delay", "PT10S")),
                    // Watchdog: every 5 minutes, forever (no Duration). A start while the service runs exits at the mutex.
                    new XElement(ns + "TimeTrigger",
                        new XElement(ns + "Repetition",
                            new XElement(ns + "Interval", "PT5M"),
                            new XElement(ns + "StopAtDurationEnd", "false")),
                        new XElement(ns + "StartBoundary", "2020-01-01T00:00:00"),
                        new XElement(ns + "Enabled", "true")),
                    new XElement(ns + "SessionStateChangeTrigger",
                        new XElement(ns + "Enabled", "true"),
                        new XElement(ns + "UserId", userId),
                        new XElement(ns + "StateChange", "SessionUnlock")),
                    new XElement(ns + "EventTrigger",
                        new XElement(ns + "Enabled", "true"),
                        new XElement(ns + "Subscription", WakeSubscription))),
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal", new XAttribute("id", "Author"),
                        new XElement(ns + "UserId", userId),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "LeastPrivilege"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(ns + "AllowHardTerminate", "true"),
                    new XElement(ns + "StartWhenAvailable", "true"),
                    new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(ns + "AllowStartOnDemand", "true"),
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "Hidden", "false"),
                    new XElement(ns + "RunOnlyIfIdle", "false"),
                    new XElement(ns + "WakeToRun", "false"),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(ns + "Priority", "7")),
                new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                    new XElement(ns + "Exec",
                        new XElement(ns + "Command", exePath),
                        new XElement(ns + "WorkingDirectory", workingDirectory)))));
        return doc.Declaration + Environment.NewLine + doc.ToString();
    }

    /// <summary>Creates or replaces the task for the current user and, if <paramref name="run"/>, starts it. Returns schtasks output.</summary>
    public static string Register(Action<string>? log = null, bool run = true)
    {
        var exe = StubExePath();
        var user = Environment.UserDomainName + "\\" + Environment.UserName;
        var xmlPath = Path.Combine(Path.GetTempPath(), "Shamash.Pc.task.xml");
        File.WriteAllText(xmlPath, TaskXml(user, exe, Path.GetDirectoryName(exe)!), System.Text.Encoding.Unicode);
        try
        {
            var created = Schtasks($"/Create /TN \"{TaskName}\" /XML \"{xmlPath}\" /F");
            log?.Invoke($"startup task: create -> {created}");
            if (run)
            {
                var started = Schtasks($"/Run /TN \"{TaskName}\"");
                log?.Invoke($"startup task: run -> {started}");
            }
            return created;
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { /* best effort */ }
        }
    }

    public static string Unregister(Action<string>? log = null)
    {
        var r = Schtasks($"/Delete /TN \"{TaskName}\" /F");
        log?.Invoke($"startup task: delete -> {r}");
        return r;
    }

    private static string Schtasks(string arguments)
    {
        var psi = new ProcessStartInfo("schtasks.exe", arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("schtasks.exe did not start");
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(30_000);
        return $"exit {p.ExitCode}: {output.Trim()}";
    }
}
