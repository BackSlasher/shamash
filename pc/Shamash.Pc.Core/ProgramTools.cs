using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Shamash.Pc;

/// <summary>What open_program needs from Windows; a fake stands in for it in the tests.</summary>
public interface IProgramHost
{
    IReadOnlyList<WindowInfo> Windows();
    string ProcessName(int pid);
    string ClassName(nint hwnd);
    /// <summary>The focus step that worked, or null when Windows would not let the window take the foreground.</summary>
    string? BringToFront(nint hwnd);
    bool IsRunning(string processName);
    /// <summary>Starts the program in <paramref name="workingDirectory"/> (Win32Exception when it is not installed).</summary>
    void Start(string exe, string? arguments, string workingDirectory);
    void Sleep(int ms);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsProgramHost : IProgramHost
{
    public IReadOnlyList<WindowInfo> Windows() => WindowNative.VisibleWindows();
    public string ProcessName(int pid) => WindowNative.ProcessName(pid);
    public string ClassName(nint hwnd) => WindowNative.ClassName(hwnd);
    public string? BringToFront(nint hwnd) => WindowNative.BringToFront(hwnd);
    public bool IsRunning(string processName) => Process.GetProcessesByName(processName).Length > 0;
    public void Start(string exe, string? arguments, string workingDirectory) =>
        ChildProcess.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Arguments = arguments ?? "", WorkingDirectory = workingDirectory });
    public void Sleep(int ms) => Thread.Sleep(ms);
}

/// <summary>One allowlisted program: its process, the window class of its main windows (preferred when several exist) and the exe that starts it.</summary>
public sealed record ProgramSpec(string Key, string Process, string? WindowClass, string Exe);

/// <summary>Starts or focuses a program from a fixed short list. Never runs anything else.</summary>
public sealed class OpenProgramTool(IReadOnlyList<string> roots, IProgramHost? host = null, int waitMs = 10_000, int stepMs = 500) : IAgentTool
{
    public static readonly IReadOnlyList<ProgramSpec> Programs =
    [
        new("outlook", "OUTLOOK", "rctrl_renwnd32", "outlook.exe"),
        new("word", "WINWORD", "OpusApp", "winword.exe"),
        new("explorer", "explorer", "CabinetWClass", "explorer.exe"),
    ];

    // Windows shows these well-known folders under their localised names.
    private static readonly Dictionary<string, string> Localised = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Documents"] = "מסמכים", ["Desktop"] = "שולחן העבודה", ["Pictures"] = "תמונות",
    };

    public string Name => "open_program";
    public string Description =>
        "Brings a program's window to the front, or starts it when it has no window. program is one of outlook, word, explorer. " +
        "For explorer an optional folder (as search shows it: Desktop/..., Documents/..., a Hebrew root name, or a full path under the document folders) opens that folder, or focuses its window when already open. " +
        "Returns focused \"<title>\", opened \"<title>\" or started <program>; no window yet. Never starts a second Outlook. Use it for \"open Outlook / Word / the folder X\"; to open a document use open_file.";
    public string InputSchema => """
        {"type":"object","properties":{"program":{"type":"string","enum":["outlook","word","explorer"]},"folder":{"type":"string","description":"explorer only: a folder under the document roots"}},"required":["program"]}
        """;

    public Task<string> RunAsync(JsonElement input, CancellationToken ct) => Task.Run(() => Run(input), ct);

    private string Run(JsonElement input)
    {
        var key = ToolText.GetString(input, "program")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(key)) return "error: program is required";
        var spec = Programs.FirstOrDefault(p => p.Key == key);
        if (spec is null) return $"error: program not allowed; use one of {string.Join(", ", Programs.Select(p => p.Key))}";
        var folderArg = ToolText.GetString(input, "folder");
        string? folder = null;
        if (!string.IsNullOrWhiteSpace(folderArg))
        {
            if (spec.Key != "explorer") return "error: folder applies to explorer only";
            folder = PathResolver.ResolveFolder(folderArg, roots);
            if (folder is null) return "error: folder not found under a document root";
        }
        var h = host;
        if (h is null)
        {
            if (!OperatingSystem.IsWindows()) return WindowToolBase.WindowsOnly;
            h = CreateWindowsHost();
        }
        try { return Open(h, spec, folder); }
        catch (Exception e) when (e is not OperationCanceledException) { return $"error: {e.GetType().Name}: {e.Message}"; }
    }

    [SupportedOSPlatform("windows")]
    private static IProgramHost CreateWindowsHost() => new WindowsProgramHost();

    private string Open(IProgramHost h, ProgramSpec spec, string? folder)
    {
        if (Find(h, spec, folder) is { } w)
            return h.BringToFront(w.Handle) is not null
                ? $"focused \"{DesktopText.Clean(w.Title)}\""
                : "error: window found but Windows would not let it take the foreground";

        // Outlook is single-instance: launching outlook.exe while it runs (windowless, e.g. in the tray) hands over to that instance.
        // The child must not inherit our working directory (the install folder), or the installer/updater cannot rename it later.
        try { h.Start(spec.Exe, folder is null ? null : $"\"{folder}\"", folder ?? ChildProcess.DefaultWorkingDirectory); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        { return $"error: could not start {spec.Key}: {e.Message}"; }

        for (var waited = 0; waited < waitMs; waited += stepMs)
        {
            h.Sleep(stepMs);
            if (Find(h, spec, folder) is { } opened)
            {
                h.BringToFront(opened.Handle);
                return $"opened \"{DesktopText.Clean(opened.Title)}\"";
            }
        }
        return $"started {spec.Key}; no window yet";
    }

    private static WindowInfo? Find(IProgramHost h, ProgramSpec spec, string? folder)
    {
        var mine = h.Windows()
            .Where(w => !string.IsNullOrWhiteSpace(w.Title) && string.Equals(h.ProcessName(w.ProcessId), spec.Process, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (spec.Key == "explorer")
        {
            var folders = mine.Where(w => h.ClassName(w.Handle) == spec.WindowClass).ToList();
            return folder is null ? folders.FirstOrDefault() : folders.FirstOrDefault(w => TitleIsFolder(w.Title, folder));
        }
        return mine.FirstOrDefault(w => h.ClassName(w.Handle) == spec.WindowClass) ?? mine.FirstOrDefault();
    }

    /// <summary>Explorer titles a folder by its name (or its full path, by a setting), and shows well-known folders under local names.</summary>
    internal static bool TitleIsFolder(string title, string folder)
    {
        var t = title.Trim();
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        if (leaf.Length == 0) return t.Contains(folder, StringComparison.OrdinalIgnoreCase);
        if (t.Equals(leaf, StringComparison.OrdinalIgnoreCase) || t.Contains(folder, StringComparison.OrdinalIgnoreCase)) return true;
        return Localised.TryGetValue(leaf, out var local) && t.Equals(local, StringComparison.OrdinalIgnoreCase);
    }
}
