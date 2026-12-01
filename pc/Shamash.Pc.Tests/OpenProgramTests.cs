using System.Text.Json;
using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class OpenProgramTests
{
    private static JsonElement J(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement.Clone();

    private sealed class FakeHost : IProgramHost
    {
        public readonly List<WindowInfo> Open = [];
        public readonly Dictionary<nint, string> Classes = [];
        public readonly Dictionary<int, string> Procs = [];
        public readonly List<(string Exe, string? Args)> Started = [];
        public readonly List<nint> Fronted = [];
        public bool FrontWorks = true;
        public bool Running { get; set; }
        /// <summary>Window that appears after this many sleeps once Start was called; null = never.</summary>
        public (int AfterSleeps, WindowInfo Win, string Class, string Proc)? Appears;
        public int Sleeps;
        public Exception? StartFails;

        public IReadOnlyList<WindowInfo> Windows() => Open.ToList();
        public string ProcessName(int pid) => Procs.GetValueOrDefault(pid, "other");
        public string ClassName(nint hwnd) => Classes.GetValueOrDefault(hwnd, "");
        public string? BringToFront(nint hwnd) { Fronted.Add(hwnd); return FrontWorks ? "SetForegroundWindow" : null; }
        public bool IsRunning(string processName) => Running;
        public List<string> StartedIn = [];
        public void Start(string exe, string? arguments, string workingDirectory) { if (StartFails is not null) throw StartFails; Started.Add((exe, arguments)); StartedIn.Add(workingDirectory); }
        public void Sleep(int ms)
        {
            Sleeps++;
            if (Started.Count > 0 && Appears is { } a && Sleeps >= a.AfterSleeps && !Open.Any(w => w.Handle == a.Win.Handle))
            {
                Open.Add(a.Win); Classes[a.Win.Handle] = a.Class; Procs[a.Win.ProcessId] = a.Proc;
            }
        }
        public FakeHost Add(nint h, string title, int pid, string proc, string cls) { Open.Add(new WindowInfo(h, title, pid)); Procs[pid] = proc; Classes[h] = cls; return this; }
    }

    private static Task<string> Run(FakeHost h, object args, params string[] roots) =>
        new OpenProgramTool(roots, h, 2000, 500).RunAsync(J(args), default);

    [Fact]
    public async Task Outlook_WindowExists_IsFocusedAndNothingStarted()
    {
        var h = new FakeHost().Add(1, "Report - Word", 10, "WINWORD", "OpusApp").Add(2, "Inbox - Outlook", 20, "OUTLOOK", "rctrl_renwnd32");
        Assert.Equal("focused \"Inbox - Outlook\"", await Run(h, new { program = "outlook" }));
        Assert.Equal([(nint)2], h.Fronted);
        Assert.Empty(h.Started);
    }

    [Fact]
    public async Task Outlook_PrefersTheMainWindowOverAReminder()
    {
        var h = new FakeHost().Add(3, "1 Reminder", 20, "OUTLOOK", "#32770").Add(4, "Inbox - Outlook", 20, "OUTLOOK", "rctrl_renwnd32");
        Assert.Equal("focused \"Inbox - Outlook\"", await Run(h, new { program = "outlook" }));
    }

    [Fact]
    public async Task Outlook_Minimised_IsRestoredByTheSameFocusPath()
    {
        // BringToFront restores minimised windows (WindowNative.BringToFront); the tool must go through it, never start a copy.
        var h = new FakeHost().Add(2, "Inbox - Outlook", 20, "OUTLOOK", "rctrl_renwnd32");
        await Run(h, new { program = "outlook" });
        Assert.Single(h.Fronted);
        Assert.Empty(h.Started);
    }

    [Fact]
    public async Task Outlook_NotRunning_IsStartedOnceAndTheWindowReported()
    {
        var h = new FakeHost { Appears = (2, new WindowInfo(9, "Inbox - Outlook", 77), "rctrl_renwnd32", "OUTLOOK") };
        Assert.Equal("opened \"Inbox - Outlook\"", await Run(h, new { program = "outlook" }));
        Assert.Equal([("outlook.exe", (string?)null)], h.Started);
        Assert.Contains((nint)9, h.Fronted);
    }

    [Fact]
    public async Task StartedProgram_NeverInheritsOurWorkingDirectory()
    {
        // A child sitting in the install folder blocks the installer and updater from renaming it (VM, 2026-12-01).
        var h = new FakeHost();
        await Run(h, new { program = "outlook" });
        Assert.Equal([ChildProcess.DefaultWorkingDirectory], h.StartedIn);
        Assert.False(string.IsNullOrEmpty(ChildProcess.DefaultWorkingDirectory));
    }

    [Fact]
    public async Task Word_NoWindowEver_ReportsStartedWithNoWindowYet()
    {
        var h = new FakeHost();
        Assert.Equal("started word; no window yet", await Run(h, new { program = "word" }));
        Assert.Equal([("winword.exe", (string?)null)], h.Started);
        Assert.Equal(4, h.Sleeps); // 2000 ms in 500 ms steps
    }

    [Fact]
    public async Task FocusFailure_IsAnError()
    {
        var h = new FakeHost { FrontWorks = false }.Add(1, "x - Word", 10, "WINWORD", "OpusApp");
        Assert.StartsWith("error: window found but", await Run(h, new { program = "word" }));
        Assert.Empty(h.Started);
    }

    [Fact]
    public async Task StartFailure_IsAnError()
    {
        var h = new FakeHost { StartFails = new System.ComponentModel.Win32Exception("not installed") };
        Assert.Equal("error: could not start word: not installed", await Run(h, new { program = "word" }));
    }

    [Fact]
    public async Task Explorer_WithFolder_FocusesItsWindowOrStartsOne()
    {
        using var d = new TempDir();
        Directory.CreateDirectory(Path.Combine(d.Path, "Pictures"));
        var root = Path.Combine(d.Path);
        // an existing window of another folder does not count
        var h = new FakeHost().Add(5, "Downloads", 30, "explorer", "CabinetWClass");
        h.Appears = (1, new WindowInfo(6, "Pictures", 30), "CabinetWClass", "explorer");
        var r = await Run(h, new { program = "explorer", folder = "Pictures" }, root);
        Assert.Equal("opened \"Pictures\"", r);
        Assert.Equal("explorer.exe", h.Started[0].Exe);
        Assert.Equal($"\"{Path.Combine(root, "Pictures")}\"", h.Started[0].Args);

        // now the folder window exists: focus, no second start
        h.Started.Clear(); h.Fronted.Clear();
        Assert.Equal("focused \"Pictures\"", await Run(h, new { program = "explorer", folder = "Pictures" }, root));
        Assert.Equal([(nint)6], h.Fronted);
        Assert.Empty(h.Started);
    }

    [Fact]
    public async Task Explorer_AliasFolder_MatchesTheLocalisedTitle()
    {
        using var d = new TempDir();
        var docs = Path.Combine(d.Path, "Documents");
        Directory.CreateDirectory(docs);
        var h = new FakeHost().Add(8, "מסמכים", 30, "explorer", "CabinetWClass");
        Assert.Equal("focused \"מסמכים\"", await Run(h, new { program = "explorer", folder = "מסמכים" }, docs));
        Assert.Empty(h.Started);
    }

    [Fact]
    public async Task Explorer_WithoutFolder_AnyFolderWindow_TaskbarDoesNotCount()
    {
        var h = new FakeHost().Add(1, "Program Manager", 30, "explorer", "Progman").Add(2, "Downloads", 30, "explorer", "CabinetWClass");
        Assert.Equal("focused \"Downloads\"", await Run(h, new { program = "explorer" }));
        var none = new FakeHost().Add(1, "Program Manager", 30, "explorer", "Progman");
        Assert.StartsWith("started explorer", await Run(none, new { program = "explorer" }));
        Assert.Equal([("explorer.exe", (string?)null)], none.Started);
    }

    [Fact]
    public async Task Guards_AllowlistFolderRootsAndWindowsOnly()
    {
        using var d = new TempDir();
        var h = new FakeHost();
        Assert.Equal("error: program is required", await Run(h, new { }));
        Assert.StartsWith("error: program not allowed", await Run(h, new { program = "cmd" }));
        Assert.StartsWith("error: program not allowed", await Run(h, new { program = "powershell.exe" }));
        Assert.Equal("error: folder applies to explorer only", await Run(h, new { program = "word", folder = "Documents" }, d.Path));
        Assert.Equal("error: folder not found under a document root", await Run(h, new { program = "explorer", folder = "C:/Windows" }, d.Path));
        Assert.Equal("error: folder not found under a document root", await Run(h, new { program = "explorer", folder = "../x" }, d.Path));
        Assert.Empty(h.Started);
        if (!OperatingSystem.IsWindows())
            Assert.Equal("error: Windows only", await new OpenProgramTool([d.Path]).RunAsync(J(new { program = "word" }), default));
    }

    [Fact]
    public void BuildTools_RegistersOpenProgram() =>
        Assert.Contains("open_program", TurnPipeline.BuildTools(ShamashSettings.Load(_ => null, [])).Select(t => t.Name));
}
