using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class ProtectedViewTests
{
    private const string Path1 = @"C:\Users\x\Downloads\מכתב מהעירייה.docx";
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>What Word's ProtectedViewWindow gives: a path always, statistics and text only when <c>wordReads</c>, Edit counted.</summary>
    private sealed class FakePv(string path = Path1, bool wordReads = true, int words = 1200, string wordText = "text from Word") : IProtectedViewWindow
    {
        public int Edits;
        public string Path => path;
        public ProtectedStats ReadStats() => wordReads ? new ProtectedStats(words, 7) : throw new System.Runtime.InteropServices.COMException("not available in Protected View", unchecked((int)0x800A11FD));
        public string ReadText() => wordReads ? wordText : throw new System.Runtime.InteropServices.COMException("not available", unchecked((int)0x800A11FD));
        public (string Name, string Path) Edit() { Edits++; return (ProtectedViewText.FileName(path), path); }
    }

    private static readonly Func<string, string> OnDisk = _ => "אחת שתיים שלוש\nארבע חמש";
    private static readonly Func<string, string> NoDisk = p => throw new FileNotFoundException(p);

    [Fact]
    public void Describe_ReportsProtectedViewWithPath_AndWordsFromWordWhenItReadsThem()
    {
        var r = ProtectedViewText.Describe(new FakePv(), OnDisk);
        Assert.StartsWith($"protected view: {Path1}; document: מכתב מהעירייה.docx; words: 1200 (Word); paragraphs: 7", r);
        Assert.Contains("word_enable_editing", r);
    }

    [Fact]
    public void Describe_WhenWordExposesNothing_CountsTheWordsOfTheFileOnDisk()
    {
        var r = ProtectedViewText.Describe(new FakePv(wordReads: false), OnDisk);
        Assert.StartsWith($"protected view: {Path1}", r);
        Assert.Contains("words: 5 (counted from the file)", r);
        Assert.DoesNotContain("paragraphs:", r);
    }

    [Fact]
    public void Describe_WhenNothingCanBeRead_StillReportsProtectedViewInsteadOfAnError()
    {
        var r = ProtectedViewText.Describe(new FakePv(wordReads: false), NoDisk);
        Assert.StartsWith($"protected view: {Path1}; document: מכתב מהעירייה.docx; Word opened this file read-only", r);
        Assert.DoesNotContain("words:", r);
        Assert.DoesNotContain("error", r);
    }

    [Fact]
    public void Read_TakesTheTextFromDiskFirst_CutsIt_AndCountsWithWordsOwnNumber()
    {
        var r = ProtectedViewText.Read(new FakePv(), 10, OnDisk);
        Assert.StartsWith($"protected view: {Path1}; document: מכתב מהעירייה.docx; words: 1200 (Word); text:\nאחת שתיים ", r);
        Assert.Contains("[truncated, 23 chars total]", r);
        Assert.DoesNotContain("text from Word", r);
    }

    [Fact]
    public void Read_ForAFormatTheDiskReaderCannotDo_FallsBackToWordsText()
    {
        var r = ProtectedViewText.Read(new FakePv(@"C:\d\old.doc", wordReads: true), 6000, p => throw new NotSupportedException());
        Assert.Contains("text:\ntext from Word", r);
    }

    [Fact]
    public void Read_WhenNeitherRoute_SaysSoAndAsksBeforeEnabling()
    {
        var r = ProtectedViewText.Read(new FakePv(wordReads: false), 6000, NoDisk);
        Assert.Equal(ProtectedViewText.CannotRead, r);
        Assert.StartsWith("error:", r);
    }

    [Fact]
    public void ReadFromDisk_ReadsADocxThroughACopy_LeavesTheOriginalAndNoTempBehind()
    {
        using var d = new TempDir();
        var path = d.File("letter.docx");
        using (var doc = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("שלום עולם"))), new Paragraph(new Run(new Text("שורה שנייה")))));
        }
        var before = File.GetLastWriteTimeUtc(path);
        var tmpBefore = Directory.GetFiles(System.IO.Path.GetTempPath(), "shamash-pv-*").Length;
        var text = ProtectedViewText.ReadFromDisk(path);
        Assert.Contains("שלום עולם", text);
        Assert.Equal(4, ProtectedViewText.CountWords(text));
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
        Assert.Equal(tmpBefore, Directory.GetFiles(System.IO.Path.GetTempPath(), "shamash-pv-*").Length);
        Assert.Throws<NotSupportedException>(() => ProtectedViewText.ReadFromDisk(d.File("x.doc")));
    }

    [Fact]
    public void EveryEditingToolRefusesInProtectedView_WithTheFixedErrorAndNeverEdits()
    {
        var pv = new FakePv();
        var editing = new WordEditTool[]
        {
            new UndoLastEditTool(), new SetTrackChangesTool(), new SetParagraphSpacingTool(), new InsertTextAtCursorTool(), new AddFootnoteTool(),
        }.Concat(WordCopyPictureTools.Create(ShamashSettings.Load(_ => null, [])).OfType<WordEditTool>())
         .Concat(WordReviewTools.Create().OfType<WordEditTool>()).ToList();
        Assert.True(editing.Count > 10);
        foreach (var t in editing)
            Assert.Equal("error: document is in protected view; ask before enabling editing", t.OnProtectedView(J("{}"), pv));
        Assert.Equal(0, pv.Edits);
    }

    [Fact]
    public void ReadOnlyTools_AnswerFromTheFile_WithoutEnablingEditing()
    {
        var pv = new FakePv(wordReads: false);
        Assert.StartsWith("protected view: ", ProtectedViewText.Describe(pv, OnDisk));
        Assert.StartsWith("protected view: ", ProtectedViewText.Read(pv, 6000, OnDisk));
        Assert.Equal(0, pv.Edits);
        Assert.StartsWith("protected view: ", new DescribeActiveDocumentTool().OnProtectedView(J("{}"), new FakePv(@"C:\no\such\file.docx", wordReads: false)));
    }

    [Fact]
    public void ReadActiveDocument_InProtectedView_EndsWithTheTextOrAnErrorButNeverACOMException()
    {
        var r = new ReadActiveDocumentTool().OnProtectedView(J("""{"max_chars":100}"""), new FakePv(@"C:\no\such\file.docx", wordReads: true));
        Assert.StartsWith("protected view: C:\\no\\such\\file.docx; document: file.docx; words: 1200 (Word); text:\ntext from Word", r);
        var none = new ReadActiveDocumentTool().OnProtectedView(J("{}"), new FakePv(@"C:\no\such\file.docx", wordReads: false));
        Assert.Equal(ProtectedViewText.CannotRead, none);
    }

    [Fact]
    public void WordEnableEditing_CallsEditOnce_AndReturnsTheNewState()
    {
        var pv = new FakePv();
        var r = new WordEnableEditingTool().OnProtectedView(J("{}"), pv);
        Assert.Equal(1, pv.Edits);
        Assert.Equal($"editing enabled; protected view: off; document: מכתב מהעירייה.docx; path: {Path1}", r);
        Assert.StartsWith("protected view: off; editing was already enabled", ProtectedViewText.AlreadyEditable("a.docx"));
    }

    [Fact]
    public void WordView_InProtectedView_GetReportsIt_AndPrintLayoutIsRefused()
    {
        var t = new WordViewTool();
        Assert.StartsWith("protected view: ", t.OnProtectedView(J("""{"action":"get"}"""), new FakePv()));
        Assert.Equal(ProtectedViewText.EditRefusal, t.OnProtectedView(J("""{"action":"print_layout"}"""), new FakePv()));
    }

    [Fact]
    public async Task NewTools_AreRegistered_ValidateAndRefuseOffWindows()
    {
        var names = TurnPipeline.BuildTools(ShamashSettings.Load(_ => null, [])).Select(t => t.Name).ToList();
        foreach (var n in new[] { "read_active_document", "word_enable_editing" }) Assert.Contains(n, names);
        Assert.Equal(names.Count, names.Distinct().Count());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(OfficeCom.WindowsOnly, await new WordEnableEditingTool().RunAsync(J("{}"), default));
            Assert.Equal(OfficeCom.WindowsOnly, await new ReadActiveDocumentTool().RunAsync(J("{}"), default));
        }
        JsonDocument.Parse(new ReadActiveDocumentTool().InputSchema).Dispose();
        JsonDocument.Parse(new WordEnableEditingTool().InputSchema).Dispose();
    }

    [Fact]
    public void SystemPrompt_SaysWhatToTellHimAndWhenToEnableEditing()
    {
        var p = ClaudeReplyModel.SystemPrompt;
        Assert.Contains("המסמך פתוח בתצוגה מוגנת כי הגיע מבחוץ", p);
        Assert.Contains("לאפשר עריכה?", p);
        Assert.Contains("word_enable_editing", p);
        Assert.Contains("read_active_document", p);
    }
}
