using System.Text.Json;
using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class AttachmentTests
{
    private static JsonElement J(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement.Clone();

    private sealed class FakeMail(params MailAttachment[] list) : IMailAttachments
    {
        public bool NotMail;
        public readonly List<(int Index, string Path)> Saved = [];
        public IReadOnlyList<MailAttachment>? List((string EntryId, string StoreId) mail) => NotMail ? null : list;
        public void Save((string EntryId, string StoreId) mail, int index, string path)
        {
            Saved.Add((index, path));
            File.WriteAllText(path, "content of " + list[index - 1].Name);
        }
    }

    private static (SaveAttachmentTool Tool, string Id) Make(FakeMail mail, params string[] roots)
    {
        var ids = new MailIdMap();
        var id = ids.Add("entry1", "store1");
        return (new SaveAttachmentTool(ids, roots, mail), id);
    }

    private static string Docs(TempDir d) { var p = Path.Combine(d.Path, "Documents"); Directory.CreateDirectory(p); return p; }

    [Fact]
    public void Format_ListsNumberedNamesWithSizes()
    {
        Assert.Equal("none", AttachmentRules.Format([]));
        Assert.Equal("1. חוות דעת.docx (12 KB), 2. a.pdf (1 KB)",
            AttachmentRules.Format([new MailAttachment("חוות דעת.docx", 12 * 1024), new MailAttachment("a.pdf", 10)]));
        Assert.Equal("2 KB", AttachmentRules.Kb(1025));
    }

    [Fact]
    public async Task Saves_UnderDocumentsShamashAttachments_AndReturnsARootRelativePath_ThatTheDocumentToolsAccept()
    {
        using var d = new TempDir();
        var docs = Docs(d);
        var mail = new FakeMail(new MailAttachment("חוות דעת.docx", 5000), new MailAttachment("x.pdf", 100));
        var (tool, id) = Make(mail, docs);
        var r = await tool.RunAsync(J(new { id, attachment = "1" }), default);
        Assert.Equal("Documents/Shamash/מצורפים/חוות דעת.docx", r);
        var full = Path.Combine(docs, "Shamash", "מצורפים", "חוות דעת.docx");
        Assert.True(File.Exists(full));
        Assert.Equal(full, PathResolver.ResolveFile(r, [docs]));
        Assert.True(PathGuard.IsUnderRoots(full, [docs]));
    }

    [Fact]
    public async Task NeverOverwrites_AddsNumberedSuffixes()
    {
        using var d = new TempDir();
        var docs = Docs(d);
        var (tool, id) = Make(new FakeMail(new MailAttachment("a.docx", 10)), docs);
        var first = await tool.RunAsync(J(new { id, attachment = "a.docx" }), default);
        var second = await tool.RunAsync(J(new { id, attachment = 1 }), default); // a JSON number is accepted
        var third = await tool.RunAsync(J(new { id, attachment = "a" }), default);  // so is a unique name fragment
        Assert.Equal("Documents/Shamash/מצורפים/a.docx", first);
        Assert.Equal("Documents/Shamash/מצורפים/a (2).docx", second);
        Assert.Equal("Documents/Shamash/מצורפים/a (3).docx", third);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(docs, "Shamash", "מצורפים")).Length);
    }

    [Theory]
    [InlineData("tool.exe", "error: attachment type not supported (.exe)")]
    [InlineData("macro.docm", "error: attachment type not supported (.docm)")]
    [InlineData("run.BAT", "error: attachment type not supported (.bat)")]
    [InlineData("page.html", "error: attachment type not supported (.html)")]
    [InlineData("noext", "error: attachment type not supported (no extension)")]
    public async Task UnsupportedTypes_AreRefused_AndNothingIsWritten(string name, string expected)
    {
        using var d = new TempDir();
        var docs = Docs(d);
        var mail = new FakeMail(new MailAttachment(name, 10));
        var (tool, id) = Make(mail, docs);
        Assert.Equal(expected, await tool.RunAsync(J(new { id, attachment = "1" }), default));
        Assert.Empty(mail.Saved);
        Assert.False(Directory.Exists(Path.Combine(docs, "Shamash")));
    }

    [Theory]
    [InlineData("a.docx")] [InlineData("a.doc")] [InlineData("a.pdf")] [InlineData("a.txt")] [InlineData("a.rtf")] [InlineData("a.xlsx")]
    [InlineData("a.jpg")] [InlineData("a.JPEG")] [InlineData("a.png")] [InlineData("a.gif")] [InlineData("a.tif")]
    public async Task SupportedTypes_AreSaved(string name)
    {
        using var d = new TempDir();
        var (tool, id) = Make(new FakeMail(new MailAttachment(name, 10)), Docs(d));
        Assert.StartsWith("Documents/Shamash/מצורפים/", await tool.RunAsync(J(new { id, attachment = "1" }), default));
    }

    [Fact]
    public async Task NonFileAttachments_AreRefused()
    {
        using var d = new TempDir();
        var mail = new FakeMail(new MailAttachment("note.docx", 10, IsFile: false));
        var (tool, id) = Make(mail, Docs(d));
        Assert.StartsWith("error: attachment type not supported", await tool.RunAsync(J(new { id, attachment = "1" }), default));
        Assert.Empty(mail.Saved);
    }

    [Fact]
    public async Task HostileNames_NeverEscapeTheFolder()
    {
        using var d = new TempDir();
        var docs = Docs(d);
        var (tool, id) = Make(new FakeMail(new MailAttachment(@"..\..\evil.docx", 10), new MailAttachment("a/b/c.pdf", 10)), docs);
        var r1 = await tool.RunAsync(J(new { id, attachment = "1" }), default);
        var r2 = await tool.RunAsync(J(new { id, attachment = "2" }), default);
        Assert.Equal("Documents/Shamash/מצורפים/evil.docx", r1);
        Assert.Equal("Documents/Shamash/מצורפים/c.pdf", r2);
        Assert.Equal(2, Directory.GetFiles(docs, "*", SearchOption.AllDirectories).Length);
        Assert.Empty(Directory.GetFiles(d.Path));
    }

    [Fact]
    public async Task Guards_ArgumentsIdsAmbiguityAndRoots()
    {
        using var d = new TempDir();
        var docs = Docs(d);
        var mail = new FakeMail(new MailAttachment("a.docx", 10), new MailAttachment("a.pdf", 10));
        var (tool, id) = Make(mail, docs);
        Assert.Equal("error: id is required", await tool.RunAsync(J(new { attachment = "1" }), default));
        Assert.Equal("error: attachment is required", await tool.RunAsync(J(new { id }), default));
        Assert.StartsWith("error: unknown id", await tool.RunAsync(J(new { id = "m99", attachment = "1" }), default));
        var amb = await tool.RunAsync(J(new { id, attachment = "a" }), default);
        Assert.StartsWith("error: no single attachment matches \"a\"; attachments: 1. a.docx (1 KB), 2. a.pdf (1 KB)", amb);
        Assert.StartsWith("error: no single attachment matches", await tool.RunAsync(J(new { id, attachment = "3" }), default));
        Assert.Empty(mail.Saved);

        var (noRoot, id2) = Make(mail);
        Assert.Equal("error: no document root is configured", await noRoot.RunAsync(J(new { id = id2, attachment = "1" }), default));
        var (none, id3) = Make(new FakeMail(), docs);
        Assert.Equal("error: the mail has no attachments", await none.RunAsync(J(new { id = id3, attachment = "1" }), default));
        var (notMail, id4) = Make(new FakeMail { NotMail = true }, docs);
        Assert.Equal("error: not a mail message", await notMail.RunAsync(J(new { id = id4, attachment = "1" }), default));
    }

    [Fact]
    public void DocumentsRoot_PrefersTheDocumentsRoot() =>
        Assert.Equal("/x/Documents", AttachmentRules.DocumentsRoot(["/x/Desktop", "/x/Documents"]));

    [Fact]
    public void Registered_InOutlookTools_AndBuildTools()
    {
        Assert.Contains("save_attachment", OutlookTools.Create().Select(t => t.Name));
        Assert.Contains("save_attachment", TurnPipeline.BuildTools(ShamashSettings.Load(_ => null, [])).Select(t => t.Name));
    }
}
