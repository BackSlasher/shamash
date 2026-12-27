using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>Page position of the document in front in a PDF reader; Page or Count may be unknown (null).</summary>
public sealed record ReaderPageInfo(int? Page, int? Count, string Note = "");

/// <summary>Pure parts of identify_screen_document: reader window titles, Reader's recent-files registry paths, candidate choice.</summary>
public static class ScreenDocument
{
    private static readonly string[] ReaderSuffixes =
    [
        "Adobe Acrobat Reader (64-bit)", "Adobe Acrobat Reader (32-bit)", "Adobe Acrobat Reader DC", "Adobe Acrobat Reader",
        "Adobe Reader", "Adobe Acrobat (64-bit)", "Adobe Acrobat",
    ];

    public static bool IsReaderProcess(string process) =>
        process.Equals("AcroRd32", StringComparison.OrdinalIgnoreCase) || process.Equals("Acrobat", StringComparison.OrdinalIgnoreCase)
        || process.Equals("AcroRd64", StringComparison.OrdinalIgnoreCase);

    /// <summary>"report.pdf - Adobe Acrobat Reader (64-bit)" gives "report.pdf". Null when the title carries no document name (the Home tab shows only the program).</summary>
    public static string? FileNameFromReaderTitle(string title)
    {
        var t = title.Trim();
        foreach (var s in ReaderSuffixes)
        {
            if (t.Equals(s, StringComparison.OrdinalIgnoreCase)) return null;
            foreach (var sep in new[] { " - ", " – ", " — " })
                if (t.EndsWith(sep + s, StringComparison.OrdinalIgnoreCase))
                    return Clean(t[..^(sep.Length + s.Length)]);
        }
        return null;
    }

    private static string? Clean(string name)
    {
        name = name.Trim().TrimStart('*').Trim();
        return name.Length == 0 ? null : name;
    }

    /// <summary>Reader stores recent files as "/C/Users/x/a.pdf" (drive letter as the first segment) or, for network paths, "//server/share/a.pdf"; anything else is returned as given when it is already a Windows path.</summary>
    public static string? RegistryPathToWindows(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var s = stored.Trim();
        if (s.Length >= 3 && char.IsLetter(s[0]) && s[1] == ':' && (s[2] is '\\' or '/')) return s.Replace('/', '\\');
        if (s.StartsWith("//", StringComparison.Ordinal)) return @"\\" + s[2..].Replace('/', '\\');
        if (s.Length >= 3 && s[0] == '/' && char.IsLetter(s[1]) && (s.Length == 2 || s[2] == '/'))
            return char.ToUpperInvariant(s[1]) + ":" + s[2..].Replace('/', '\\');
        return null;
    }

    /// <summary>Reader's hidden page-number Edit holds just the page ("5"); the first purely numeric text, 1 to 100000, else null (other Edit controls are empty or hold other text).</summary>
    public static int? PageFromEditTexts(IEnumerable<string> texts)
    {
        foreach (var t in texts)
        {
            var s = t.Trim();
            if (s.Length is > 0 and <= 6 && s.All(char.IsAsciiDigit) && int.Parse(s, CultureInfo.InvariantCulture) is > 0 and var n) return n;
        }
        return null;
    }

    /// <summary>Candidates whose file name equals the one in the title (case-insensitive), distinct by path, existing files only.</summary>
    public static List<string> CandidatesByName(string fileName, IEnumerable<string> paths, Func<string, bool> exists)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var p in paths)
        {
            if (!string.Equals(Path.GetFileName(p.Replace('\\', '/')), fileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!exists(p) || !seen.Add(DocumentIdentity.Normalize(p))) continue;
            list.Add(p);
        }
        return list;
    }

    /// <summary>One candidate is the answer. Several: those the reader process holds open (Restart Manager); exactly one of those is the answer, otherwise null with the remaining list.</summary>
    public static (string? Path, string Basis, List<string> Remaining) Pick(IReadOnlyList<string> candidates, int processId, Func<string, IReadOnlyList<int>> holders)
    {
        if (candidates.Count == 0) return (null, "no candidate", []);
        if (candidates.Count == 1) return (candidates[0], "the only file with this name", [candidates[0]]);
        var held = new List<string>();
        foreach (var c in candidates)
        {
            IReadOnlyList<int> pids;
            try { pids = holders(c); } catch (Exception e) when (e is not OperationCanceledException) { pids = []; }
            if (pids.Contains(processId)) held.Add(c);
        }
        if (held.Count == 1) return (held[0], "the reader process has this file open (Restart Manager)", held);
        return (null, held.Count == 0 ? "several files have this name and none could be seen open in the reader" : "several of them are open in the reader", held.Count > 0 ? held : [.. candidates]);
    }
}

/// <summary>
/// identify_screen_document: which program is in front, which file it shows (full path) and, for Acrobat Reader, the page and page count.
/// All Windows access is injected: the automation seam (foreground, UI Automation page read), recent files, the document index, Restart Manager.
/// </summary>
public sealed class IdentifyScreenDocumentTool(
    IDesktopAutomation auto, IReadOnlyList<string> roots, IDocumentIndex? index = null,
    Func<IReadOnlyList<RecentFile>>? recentFiles = null, Func<string, IReadOnlyList<int>>? holders = null,
    IOpenDocuments? docs = null, Func<string, bool>? exists = null, ILogger? log = null) : IAgentTool
{
    public string Name => "identify_screen_document";
    public string Description =>
        "Says which program is in front on the screen and which document it shows: the program, the window title, the full path of the file and, for a PDF in Adobe Acrobat Reader, the page number and the number of pages. " +
        "Use it first when he asks to read or explain what is on the screen or this page while a document is open (a PDF in Reader, a Word or Excel document); then read_document with that path (and page for a PDF) gives the exact text, much better than a screenshot. " +
        "If the path or page is unknown, or read_document finds no text (a scanned PDF), use look_at_screen instead.";
    public string InputSchema => """{"type":"object","properties":{}}""";

    public Task<string> RunAsync(JsonElement input, CancellationToken ct) => Task.Run(() => Run(ct), ct);

    private string Run(CancellationToken ct)
    {
        var fg = auto.Foreground();
        var fallback = false;
        // A dialog or notification without a title can hold the foreground: then the topmost titled window is the one he is looking at.
        if (fg is null) { fg = auto.Windows().FirstOrDefault(); fallback = fg is not null; }
        if (fg is null) return "no window is in front";
        var process = auto.ProcessName(fg.ProcessId);
        var title = DesktopText.Clean(fg.Title);
        var sb = new StringBuilder($"program: {process}; window title: \"{title}\"");
        if (fallback) sb.Append(" (the front window has no title, so this is the topmost titled window)");
        if (ScreenDocument.IsReaderProcess(process)) return sb.Append(DescribeReader(fg, ct)).ToString();
        if (process.Equals("WINWORD", StringComparison.OrdinalIgnoreCase) || process.Equals("EXCEL", StringComparison.OrdinalIgnoreCase))
            return sb.Append(DescribeOffice(fg)).ToString();
        return sb.Append("; document: unknown (not a program this tool can read a file path from); use look_at_screen to see it").ToString();
    }

    private string DescribeOffice(WindowInfo fg)
    {
        IReadOnlyList<OpenDocument> list;
        try { list = (docs ?? new OfficeOpenDocuments()).List(); }
        catch (Exception e) when (e is not OperationCanceledException) { return "; document: unknown (the Office object model did not answer); use look_at_screen"; }
        var match = list.FirstOrDefault(d => d.Hwnd is { } h && h == fg.Handle) ?? list.FirstOrDefault(d => WindowMatcher.TitleMatches(fg.Title, d.FullPath));
        return match is null
            ? "; document: unknown (no open document matches the window); use look_at_screen"
            : $"; path: {match.FullPath}" + (match.Saved ? "" : " (has unsaved changes)") + "; for the text use read_active_document (it reads the version in Word or Excel, with unsaved changes)";
    }

    private string DescribeReader(WindowInfo fg, CancellationToken ct)
    {
        var name = ScreenDocument.FileNameFromReaderTitle(fg.Title);
        if (name is null) return "; document: none (Reader shows its home screen or no file name in the title); use look_at_screen if he says there is a document";
        var sb = new StringBuilder();
        var holdersFn = holders ?? (p => OperatingSystem.IsWindows() ? WindowNative.HoldingProcesses(p) : []);
        var existsFn = exists ?? File.Exists;
        var candidates = new List<string>();
        IReadOnlyList<RecentFile> recent = [];
        try { recent = (recentFiles ?? ReaderRecentFiles.Read)();
            candidates.AddRange(ScreenDocument.CandidatesByName(name, recent.Select(r => r.Path), existsFn)); }
        catch (Exception e) when (e is not OperationCanceledException) { log?.LogWarning(e, "identify_screen_document: recent files"); }
        if (index is not null || OperatingSystem.IsWindows())
        {
            try
            {
                var idx = index ?? new WindowsSearchIndex();
                var words = SearchDocumentsTool.Tokenize(Path.GetFileNameWithoutExtension(name));
                if (words.Count > 0 && roots.Count > 0)
                {
                    var hits = idx.Search(roots, Path.GetFileNameWithoutExtension(name), words, "any", 20, ct);
                    candidates = ScreenDocument.CandidatesByName(name, [.. candidates, .. hits.Select(h => h.FullPath)], existsFn);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { log?.LogWarning(e, "identify_screen_document: index"); }
        }
        var (path, basis, remaining) = ScreenDocument.Pick(candidates, fg.ProcessId, holdersFn);
        if (path is not null) sb.Append("; path: ").Append(path).Append(" (").Append(basis).Append(')');
        else if (remaining.Count == 0) sb.Append("; path: unknown (no file named \"").Append(name).Append("\" found in Reader's recent files or the document folders)");
        else sb.Append("; path: ambiguous, ").Append(basis).Append(": ").Append(string.Join(" | ", remaining));
        if (path is not null && !PathGuard.IsUnderRoots(path, roots)) sb.Append("; note: the file is outside his document folders, read_document will refuse it, use look_at_screen");

        ReaderPageInfo? pg = null;
        try { pg = auto.ReaderPage(fg.Handle); }
        catch (Exception e) when (e is not OperationCanceledException) { log?.LogWarning(e, "identify_screen_document: page"); }
        var count = pg?.Count ?? (path is null ? null : recent.FirstOrDefault(r => DocumentIdentity.SamePath(r.Path, path))?.PageCount);
        if (pg is { Page: { } p })
            sb.Append("; page: ").Append(p.ToString(CultureInfo.InvariantCulture)).Append(count is { } c ? " of " + c.ToString(CultureInfo.InvariantCulture) : "; page count unknown");
        else
        {
            sb.Append("; page: unknown").Append(count is { } n ? $" (the document has {n.ToString(CultureInfo.InvariantCulture)} pages)" : "");
            sb.Append(" - Reader does not give the current page number to this program; to know which page he is on, use look_at_screen and read the page number box (usually at the bottom right of the document)");
        }
        return sb.ToString();
    }
}

public sealed record RecentFile(string Path, int? PageCount);

/// <summary>Reader's recent-files list in the registry (HKCU\Software\Adobe\...\AVGeneral\cRecentFiles\c1..cN, value tDIText or sDI).</summary>
public static class ReaderRecentFiles
{
    private static readonly string[] Products = ["Adobe Acrobat\\DC", "Acrobat Reader\\DC", "Adobe Acrobat\\2020", "Acrobat Reader\\2020"];

    public static IReadOnlyList<RecentFile> Read()
    {
        if (!OperatingSystem.IsWindows()) return [];
        return ReadWindows();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<RecentFile> ReadWindows()
    {
        var list = new List<RecentFile>();
        foreach (var product in Products)
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Adobe\{product}\AVGeneral\cRecentFiles");
            if (key is null) continue;
            foreach (var sub in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(sub);
                if (k?.GetValue("tDIText") is string s && ScreenDocument.RegistryPathToWindows(s) is { } p)
                    list.Add(new RecentFile(p, k.GetValue("uPageCount") is int n and > 0 ? n : null));
            }
        }
        return list;
    }
}
