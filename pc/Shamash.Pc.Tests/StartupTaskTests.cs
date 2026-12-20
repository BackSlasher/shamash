using System.Xml.Linq;
using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class StartupTaskTests
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void TaskXml_IsWellFormedTaskSchedulerXml()
    {
        var xml = StartupTask.TaskXml(@"PC\shamash", @"C:\Users\shamash\AppData\Local\Shamash.Pc\Shamash.Pc.exe", @"C:\Users\shamash\AppData\Local\Shamash.Pc");
        var doc = XDocument.Parse(xml);
        Assert.Equal(Ns + "Task", doc.Root!.Name);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"UTF-16\"?>", xml);
    }

    [Fact]
    public void TaskXml_LogonTriggerForTheUser_NoTimeLimit_LeastPrivilege()
    {
        var doc = XDocument.Parse(StartupTask.TaskXml(@"PC\shamash", @"C:\x\Shamash.Pc.exe", @"C:\x"));
        var trigger = doc.Root!.Element(Ns + "Triggers")!.Element(Ns + "LogonTrigger")!;
        Assert.Equal(@"PC\shamash", trigger.Element(Ns + "UserId")!.Value);
        var settings = doc.Root.Element(Ns + "Settings")!;
        Assert.Equal("PT0S", settings.Element(Ns + "ExecutionTimeLimit")!.Value);
        Assert.Equal("false", settings.Element(Ns + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", settings.Element(Ns + "StopIfGoingOnBatteries")!.Value);
        Assert.Equal("IgnoreNew", settings.Element(Ns + "MultipleInstancesPolicy")!.Value);
        var principal = doc.Root.Element(Ns + "Principals")!.Element(Ns + "Principal")!;
        Assert.Equal("LeastPrivilege", principal.Element(Ns + "RunLevel")!.Value);
        Assert.Equal("InteractiveToken", principal.Element(Ns + "LogonType")!.Value);
    }

    [Fact]
    public void TaskXml_RunsTheStubFromItsDirectory()
    {
        var doc = XDocument.Parse(StartupTask.TaskXml("u", @"C:\x\Shamash.Pc.exe", @"C:\x"));
        var exec = doc.Root!.Element(Ns + "Actions")!.Element(Ns + "Exec")!;
        Assert.Equal(@"C:\x\Shamash.Pc.exe", exec.Element(Ns + "Command")!.Value);
        Assert.Equal(@"C:\x", exec.Element(Ns + "WorkingDirectory")!.Value);
    }

    [Fact]
    public void TaskXml_EscapesSpecialCharacters()
    {
        var doc = XDocument.Parse(StartupTask.TaskXml("DOM\\a&b", @"C:\Program Files <x>\Shamash.Pc.exe", @"C:\Program Files <x>"));
        Assert.Equal("DOM\\a&b", doc.Root!.Element(Ns + "Principals")!.Element(Ns + "Principal")!.Element(Ns + "UserId")!.Value);
    }

    private static XElement[] Triggers() =>
        XDocument.Parse(StartupTask.TaskXml(@"PC\u", @"C:\x\Shamash.Pc.exe", @"C:\x")).Root!.Element(Ns + "Triggers")!.Elements().ToArray();

    private static string[] Names(XElement e) => e.Elements().Select(x => x.Name.LocalName).ToArray();

    [Fact]
    public void TaskXml_HasWatchdogTriggers_InSchemaOrder()
    {
        var t = Triggers();
        Assert.Equal(["LogonTrigger", "TimeTrigger", "SessionStateChangeTrigger", "EventTrigger"], t.Select(x => x.Name.LocalName));

        var time = t[1];
        Assert.Equal(["Repetition", "StartBoundary", "Enabled"], Names(time));
        var rep = time.Element(Ns + "Repetition")!;
        Assert.Equal("PT5M", rep.Element(Ns + "Interval")!.Value);
        Assert.Null(rep.Element(Ns + "Duration"));
        Assert.Equal("false", rep.Element(Ns + "StopAtDurationEnd")!.Value);
        Assert.True(DateTime.Parse(time.Element(Ns + "StartBoundary")!.Value) < DateTime.Now);

        Assert.Equal(["Enabled", "UserId", "StateChange"], Names(t[2]));
        Assert.Equal("SessionUnlock", t[2].Element(Ns + "StateChange")!.Value);
        Assert.Equal(@"PC\u", t[2].Element(Ns + "UserId")!.Value);

        Assert.Equal(["Enabled", "Subscription"], Names(t[3]));
        var sub = XElement.Parse(t[3].Element(Ns + "Subscription")!.Value);
        Assert.Equal("System", (string?)sub.Element("Query")!.Attribute("Path"));
        Assert.Contains("Microsoft-Windows-Power-Troubleshooter", sub.Value);
        Assert.Contains("EventID=1", sub.Value);
    }

    [Fact]
    public void NeedsUpgrade_DetectsMissingTimeTrigger()
    {
        var current = StartupTask.TaskXml("u", @"C:\x\a.exe", @"C:\x");
        Assert.False(StartupTask.NeedsUpgrade(current));
        var old = current.Replace("TimeTrigger", "Gone");
        Assert.True(StartupTask.NeedsUpgrade(old));
        Assert.True(StartupTask.NeedsUpgrade("<Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Triggers><LogonTrigger/></Triggers></Task>"));
        Assert.False(StartupTask.NeedsUpgrade(""));
        Assert.False(StartupTask.NeedsUpgrade("ERROR: The system cannot find the file"));
    }

    [Fact]
    public void UpgradeIfNeeded_ReregistersOnceAndLogs_AndNeverThrows()
    {
        var info = new List<string>(); var warn = new List<string>(); var registered = 0;
        var oldXml = "exit 0: <Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Triggers><LogonTrigger/></Triggers></Task>";
        Assert.True(StartupTask.UpgradeIfNeeded(info.Add, warn.Add, _ => oldXml, () => registered++));
        Assert.Equal(["startup task: upgraded"], info);
        Assert.Equal(1, registered);

        var newXml = "exit 0: " + StartupTask.TaskXml("u", "a", "b");
        Assert.False(StartupTask.UpgradeIfNeeded(info.Add, warn.Add, _ => newXml, () => registered++));
        Assert.False(StartupTask.UpgradeIfNeeded(info.Add, warn.Add, _ => throw new IOException("boom"), () => registered++));
        Assert.Single(warn);
        Assert.Equal(1, registered);
    }
}
