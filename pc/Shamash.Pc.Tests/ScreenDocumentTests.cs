using System.Text.Json;
using Xunit;

namespace Shamash.Pc.Tests;

public class ScreenDocumentTests
{
    [Theory]
    [InlineData("Shamash test reader.pdf - Adobe Acrobat Reader (64-bit)", "Shamash test reader.pdf")]
    [InlineData("דוח שנתי.pdf - Adobe Acrobat Reader (64-bit)", "דוח שנתי.pdf")]
    [InlineData("a - b.pdf - Adobe Acrobat Reader DC (64-bit)", null)] // unknown suffix variant is not guessed
    [InlineData("a - b.pdf - Adobe Acrobat Reader", "a - b.pdf")]
    [InlineData("* draft.pdf - Adobe Acrobat (64-bit)", "draft.pdf")]
    [InlineData("Adobe Acrobat Reader (64-bit)", null)]
    [InlineData("Notepad", null)]
    [InlineData("", null)]
    public void FileNameFromReaderTitle(string title, string? expected) => Assert.Equal(expected, ScreenDocument.FileNameFromReaderTitle(title));

    [Theory]
    [InlineData("/C/Users/shamash/Documents/Reader test/Shamash test reader.pdf", @"C:\Users\shamash\Documents\Reader test\Shamash test reader.pdf")]
    [InlineData("/d/Old/a.pdf", @"D:\Old\a.pdf")]
    [InlineData("//srv/share/a.pdf", @"\\srv\share\a.pdf")]
    [InlineData(@"C:\x\a.pdf", @"C:\x\a.pdf")]
    [InlineData("C:/x/a.pdf", @"C:\x\a.pdf")]
    [InlineData("https://www.adobe.com/go/x", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void RegistryPathToWindows(string? stored, string? expected) => Assert.Equal(expected, ScreenDocument.RegistryPathToWindows(stored));

    [Fact]
    public void PageFromEditTexts_FirstPurelyNumericText()
    {
        Assert.Equal(5, ScreenDocument.PageFromEditTexts(["", " 5 "]));
        Assert.Equal(12, ScreenDocument.PageFromEditTexts(["100%", "12", "3"]));
        Assert.Null(ScreenDocument.PageFromEditTexts(["", "abc", "0", "1234567"]));
        Assert.Null(ScreenDocument.PageFromEditTexts([]));
    }

    [Fact]
    public void IsReaderProcess_KnowsTheReaderNames()
    {
        Assert.True(ScreenDocument.IsReaderProcess("Acrobat"));
        Assert.True(ScreenDocument.IsReaderProcess("AcroRd32"));
        Assert.False(ScreenDocument.IsReaderProcess("notepad"));
    }

    [Fact]
    public void CandidatesByName_FiltersByNameExistenceAndDuplicates()
    {
        var all = new[] { "/a/x.pdf", "/b/X.PDF", "/a/x.pdf", "/c/y.pdf", "/d/x.pdf" };
        var r = ScreenDocument.CandidatesByName("x.pdf", all, p => p != "/d/x.pdf");
        Assert.Equal(["/a/x.pdf", "/b/X.PDF"], r);
    }

    [Fact]
    public void Pick_OneCandidateWins_NoneIsNull()
    {
        Assert.Equal("/a/x.pdf", ScreenDocument.Pick(["/a/x.pdf"], 7, _ => []).Path);
        Assert.Null(ScreenDocument.Pick([], 7, _ => []).Path);
    }

    [Fact]
    public void Pick_SeveralCandidates_RestartManagerDecides()
    {
        var r = ScreenDocument.Pick(["/a/x.pdf", "/b/x.pdf"], 7, p => p == "/b/x.pdf" ? [3, 7] : [3]);
        Assert.Equal("/b/x.pdf", r.Path);
    }

    [Fact]
    public void Pick_SeveralCandidates_NoOneHeld_IsAmbiguousAndListsAll()
    {
        var r = ScreenDocument.Pick(["/a/x.pdf", "/b/x.pdf"], 7, _ => []);
        Assert.Null(r.Path);
        Assert.Equal(2, r.Remaining.Count);
    }

    [Fact]
    public void Pick_HolderLookupThrowing_IsTreatedAsNotHeld()
    {
        var r = ScreenDocument.Pick(["/a/x.pdf", "/b/x.pdf"], 7, _ => throw new InvalidOperationException());
        Assert.Null(r.Path);
    }

    private sealed class Desk : IDesktopAutomation
    {
        public WindowInfo? Front;
        public string Process = "Acrobat";
        public ReaderPageInfo? Page;
        public IReadOnlyList<WindowInfo> Windows() => Front is null ? [] : [Front];
        public bool NoForeground;
        public WindowInfo? Foreground() => NoForeground ? null : Front;
        public string ProcessName(int processId) => Process;
        public bool IsMinimized(nint hwnd) => false;
        public WindowDescription? Describe(nint hwnd, int maxElements) => null;
        public string? Click(nint hwnd, string name, string? kind) => null;
        public bool Close(nint hwnd) => true;
        public string? BringToFront(nint hwnd) => null;
        public string? PressKey(string key) => null;
        public ReaderPageInfo? ReaderPage(nint hwnd) => Page;
    }

    private sealed class NoIndex : IDocumentIndex
    {
        public List<DocumentHit> Hits = [];
        public IReadOnlyList<DocumentHit> Search(IReadOnlyList<string> roots, string query, IReadOnlyList<string> words, string kind, int max, CancellationToken ct) => Hits;
    }

    private static string Run(Desk d, NoIndex idx, IReadOnlyList<RecentFile> recent, Func<string, IReadOnlyList<int>>? holders = null)
    {
        var tool = new IdentifyScreenDocumentTool(d, ["/docs"], idx, () => recent, holders ?? (_ => []), new NoDocs(), _ => true);
        return tool.RunAsync(JsonDocument.Parse("{}").RootElement, CancellationToken.None).Result;
    }

    private sealed class NoDocs : IOpenDocuments
    {
        public List<OpenDocument> Open = [];
        public IReadOnlyList<OpenDocument> List() => Open;
        public nint? Activate(OpenDocument doc) => null;
    }

    private static Desk Reader(ReaderPageInfo? page = null) =>
        new() { Front = new WindowInfo(5, "report.pdf - Adobe Acrobat Reader (64-bit)", 77), Page = page };

    [Fact]
    public void Reader_PathFromRecentFiles_PageFromUia()
    {
        var r = Run(Reader(new ReaderPageInfo(3, 5)), new NoIndex(), [new RecentFile("/docs/a/report.pdf", 5)]);
        Assert.Contains("program: Acrobat", r);
        Assert.Contains("path: /docs/a/report.pdf", r);
        Assert.Contains("page: 3 of 5", r);
    }

    [Fact]
    public void Reader_PageUnknown_GivesCountFromRegistryAndSaysSo()
    {
        var r = Run(Reader(), new NoIndex(), [new RecentFile("/docs/a/report.pdf", 5)]);
        Assert.Contains("page: unknown (the document has 5 pages)", r);
        Assert.Contains("look_at_screen", r);
    }

    [Fact]
    public void Reader_TwoSameNamedFiles_RestartManagerPicksTheOneTheReaderHolds()
    {
        var idx = new NoIndex { Hits = [new DocumentHit("report.pdf", "/docs/b/report.pdf", DateTime.Now, 10)] };
        var r = Run(Reader(new ReaderPageInfo(1, 2)), idx, [new RecentFile("/docs/a/report.pdf", 2)], p => p.StartsWith("/docs/b") ? [77] : []);
        Assert.Contains("path: /docs/b/report.pdf", r);
        Assert.Contains("Restart Manager", r);
    }

    [Fact]
    public void Reader_Ambiguous_ListsTheCandidates()
    {
        var idx = new NoIndex { Hits = [new DocumentHit("report.pdf", "/docs/b/report.pdf", DateTime.Now, 10)] };
        var r = Run(Reader(), idx, [new RecentFile("/docs/a/report.pdf", 2)]);
        Assert.Contains("path: ambiguous", r);
        Assert.Contains("/docs/a/report.pdf", r);
        Assert.Contains("/docs/b/report.pdf", r);
    }

    [Fact]
    public void Reader_NothingFound_PathUnknown()
    {
        var r = Run(Reader(), new NoIndex(), []);
        Assert.Contains("path: unknown", r);
    }

    [Fact]
    public void Reader_FileOutsideDocumentRoots_IsReportedWithAWarning()
    {
        var r = Run(Reader(new ReaderPageInfo(1, 1)), new NoIndex(), [new RecentFile("/elsewhere/report.pdf", 1)]);
        Assert.Contains("path: /elsewhere/report.pdf", r);
        Assert.Contains("outside his document folders", r);
    }

    [Fact]
    public void Reader_HomeScreen_NoDocument()
    {
        var d = new Desk { Front = new WindowInfo(5, "Adobe Acrobat Reader (64-bit)", 77) };
        Assert.Contains("document: none", Run(d, new NoIndex(), []));
    }

    [Fact]
    public void Word_ExactDocumentFromComByHandle()
    {
        var d = new Desk { Process = "WINWORD", Front = new WindowInfo(9, "letter.docx - Word", 1) };
        var tool = new IdentifyScreenDocumentTool(d, ["/docs"], new NoIndex(), () => [], _ => [], new NoDocs { Open = [new OpenDocument("/docs/letter.docx", "Word", false, 9)] });
        var r = tool.RunAsync(JsonDocument.Parse("{}").RootElement, CancellationToken.None).Result;
        Assert.Contains("path: /docs/letter.docx (has unsaved changes)", r);
        Assert.Contains("read_active_document", r);
    }

    [Fact]
    public void OtherProgram_ReportsOnlyProgramAndTitle()
    {
        var d = new Desk { Process = "notepad", Front = new WindowInfo(2, "notes.txt - Notepad", 3) };
        var r = Run(d, new NoIndex(), []);
        Assert.Contains("program: notepad", r);
        Assert.Contains("document: unknown", r);
    }

    [Fact]
    public void UntitledForeground_FallsBackToTheTopTitledWindow()
    {
        var d = Reader(new ReaderPageInfo(2, 5));
        d.NoForeground = true;
        var r = Run(d, new NoIndex(), [new RecentFile("/docs/a/report.pdf", 5)]);
        Assert.Contains("topmost titled window", r);
        Assert.Contains("page: 2 of 5", r);
    }

    [Fact]
    public void NoForegroundWindow()
    {
        Assert.Equal("no window is in front", Run(new Desk(), new NoIndex(), []));
    }

    [Fact]
    public void IsInBuiltTools_AndPromptMentionsIt()
    {
        Assert.Contains("identify_screen_document", ClaudeReplyModel.SystemPrompt);
        Assert.Contains("page", new ReadDocumentTool(["/docs"]).InputSchema);
    }

    [Fact]
    public void ReadDocument_PageOfAPdf_OnlyThatPage_AndPageErrors()
    {
        var dir = Path.Combine(Path.GetTempPath(), "shamash-pdf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pdf = Path.Combine(dir, "t.pdf");
            File.WriteAllBytes(pdf, MakePdf(4));
            var tool = new ReadDocumentTool([dir]);
            string Call(string json) => tool.RunAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None).Result;
            var one = Call($$"""{"path":{{JsonSerializer.Serialize(pdf)}},"page":3}""");
            Assert.Contains("[page 3 of 4]", one);
            Assert.Contains("Marker 3", one);
            Assert.DoesNotContain("Marker 2", one);
            var range = Call($$"""{"path":{{JsonSerializer.Serialize(pdf)}},"page":2,"last_page":3}""");
            Assert.Contains("Marker 2", range);
            Assert.Contains("Marker 3", range);
            Assert.DoesNotContain("Marker 4", range);
            Assert.StartsWith("error: the document has only 4 pages", Call($$"""{"path":{{JsonSerializer.Serialize(pdf)}},"page":9}"""));
            Assert.StartsWith("error: page starts at 1", Call($$"""{"path":{{JsonSerializer.Serialize(pdf)}},"page":0}"""));
            var txt = Path.Combine(dir, "t.txt");
            File.WriteAllText(txt, "x");
            Assert.StartsWith("error: page is only for PDF", Call($$"""{"path":{{JsonSerializer.Serialize(txt)}},"page":1}"""));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void PageTextIsEmpty_DetectsScannedPages()
    {
        Assert.True(ReadDocumentTool.PageTextIsEmpty("[page 2 of 4]\n\n"));
        Assert.False(ReadDocumentTool.PageTextIsEmpty("[page 2 of 4]\nhello\n"));
    }

    /// <summary>A minimal valid PDF whose page i holds "Marker i".</summary>
    private static byte[] MakePdf(int n)
    {
        var objs = new List<string> { "<< /Type /Catalog /Pages 2 0 R >>", $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, n).Select(i => $"{3 + 2 * i} 0 R"))}] /Count {n} >>" };
        var font = 3 + 2 * n;
        for (var i = 0; i < n; i++)
        {
            objs.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents {4 + 2 * i} 0 R /Resources << /Font << /F1 {font} 0 R >> >> >>");
            var t = $"BT /F1 12 Tf 72 700 Td (Marker {i + 1}) Tj ET";
            objs.Add($"<< /Length {t.Length} >>\nstream\n{t}\nendstream");
        }
        objs.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var sb = new System.Text.StringBuilder("%PDF-1.4\n");
        var offs = new List<int>();
        for (var k = 0; k < objs.Count; k++) { offs.Add(sb.Length); sb.Append($"{k + 1} 0 obj\n{objs[k]}\nendobj\n"); }
        var x = sb.Length;
        sb.Append($"xref\n0 {objs.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offs) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R >>\nstartxref\n{x}\n%%EOF\n");
        return System.Text.Encoding.ASCII.GetBytes(sb.ToString());
    }
}
