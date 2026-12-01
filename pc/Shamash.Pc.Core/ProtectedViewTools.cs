using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Shamash.Pc;

/// <summary>Counts Word itself reports for a document in Protected View; each is null when Word did not expose it.</summary>
public sealed record ProtectedStats(int? Words, int? Paragraphs);

/// <summary>
/// A document Word holds in Protected View (a mail attachment or a download, yellow bar "Enable Editing"). There
/// <c>Application.ActiveDocument</c> throws, so every document tool sees nothing. A fake in the tests, <see cref="ComProtectedView"/> on Windows.
/// </summary>
public interface IProtectedViewWindow
{
    /// <summary>Full path of the file, from <c>ActiveProtectedViewWindow.Document.FullName</c>.</summary>
    string Path { get; }
    /// <summary>Statistics through <c>ActiveProtectedViewWindow.Document</c> (not verified what it exposes); may throw.</summary>
    ProtectedStats ReadStats();
    /// <summary>Text through <c>ActiveProtectedViewWindow.Document.Content</c>; may throw.</summary>
    string ReadText();
    /// <summary>The Enable Editing button: <c>ActiveProtectedViewWindow.Edit()</c>. Returns the editable document's name and path.</summary>
    (string Name, string Path) Edit();
}

/// <summary>Texts and decisions for documents in Protected View. Read-only answers come from the file on disk; editing is only ever enabled by word_enable_editing.</summary>
public static class ProtectedViewText
{
    /// <summary>Every editing tool answers this instead of a COM exception.</summary>
    public const string EditRefusal = "error: document is in protected view; ask before enabling editing";
    public const string CannotRead = "error: the document is in protected view and its text could not be read; ask before enabling editing";
    public const int DefaultMaxChars = 6000, HardMaxChars = 30000;

    public static string FileName(string path)
    {
        var i = path.LastIndexOfAny(['\\', '/']);
        return i >= 0 ? path[(i + 1)..] : path;
    }

    public static int CountWords(string text) =>
        text.Split([' ', '\r', '\n', '\t', '\v', '\a', '\f', ' '], StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Copies the file with shared access (Word holds it open) to a temp file without its Zone.Identifier stream, reads it with the .docx reader, deletes the copy. The original is never touched.</summary>
    public static string ReadFromDisk(string path)
    {
        if (!string.Equals(System.IO.Path.GetExtension(path), ".docx", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("only .docx is read from disk");
        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shamash-pv-" + Guid.NewGuid().ToString("N") + ".docx");
        try
        {
            using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                src.CopyTo(dst);
            return DocumentReader.ReadText(tmp);
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    /// <summary>The text, from the file on disk first; for other formats or an unreadable file, through Word's own object. Null when neither works.</summary>
    public static (string? Text, string Source) GetText(IProtectedViewWindow w, Func<string, string> readFile)
    {
        try { return (readFile(w.Path), "file"); } catch (Exception e) when (IsReadFailure(e)) { }
        try { var t = w.ReadText(); if (!string.IsNullOrWhiteSpace(t)) return (t, "Word"); } catch (Exception e) when (IsReadFailure(e)) { }
        return (null, "none");
    }

    private static bool IsReadFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException or ArgumentException or COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
        || e.GetType().Namespace?.StartsWith("DocumentFormat") == true;

    /// <summary>Word's own count when its Protected View object gives one, else the count of the file's text.</summary>
    public static (int? Words, string Source, ProtectedStats? Stats) Words(IProtectedViewWindow w, Func<string, string> readFile)
    {
        ProtectedStats? stats = null;
        try { stats = w.ReadStats(); } catch (Exception e) when (IsReadFailure(e)) { }
        if (stats?.Words is { } n) return (n, "Word", stats);
        var (text, _) = GetText(w, readFile);
        return text is null ? (null, "none", stats) : (CountWords(text), "counted from the file", stats);
    }

    public static string Banner(IProtectedViewWindow w) => $"protected view: {w.Path}";

    public const string Hint = "Word opened this file read-only because it came from outside; editing tools are refused until the user agrees to enable editing (word_enable_editing)";

    /// <summary>describe_active_document while the active document is in Protected View.</summary>
    public static string Describe(IProtectedViewWindow w, Func<string, string> readFile)
    {
        var (words, source, stats) = Words(w, readFile);
        var s = $"{Banner(w)}; document: {FileName(w.Path)}";
        if (words is { } n) s += $"; words: {n} ({source})";
        if (stats?.Paragraphs is { } p) s += $"; paragraphs: {p}";
        return s + "; " + Hint;
    }

    /// <summary>read_active_document while the active document is in Protected View: words, then the text cut at <paramref name="max"/>.</summary>
    public static string Read(IProtectedViewWindow w, int max, Func<string, string> readFile)
    {
        var (text, _) = GetText(w, readFile);
        if (text is null) return CannotRead;
        var (words, source, _) = Words(w, readFile);
        var wordsText = words is { } n ? $"; words: {n} ({source})" : "";
        return $"{Banner(w)}; document: {FileName(w.Path)}{wordsText}; text:\n{ToolText.Truncate(text.TrimEnd(), max)}";
    }

    public static string Enabled(string name, string path) => $"editing enabled; protected view: off; document: {name}; path: {path}";
    public static string AlreadyEditable(string name) => $"protected view: off; editing was already enabled; document: {name}";
}

/// <summary>The window Word keeps for a Protected View document, late bound.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ComProtectedView(object window) : IProtectedViewWindow
{
    private readonly dynamic _w = window;

    public string Path
    {
        get
        {
            try { dynamic d = _w.Document; try { return (string)d.FullName; } finally { ComInterop.Release((object?)d); } }
            catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                // The window's own properties, in case its Document object is not readable.
                string dir = _w.SourcePath, name = _w.SourceName;
                return dir.TrimEnd('\\') + "\\" + name;
            }
        }
    }

    public ProtectedStats ReadStats()
    {
        dynamic d = _w.Document;
        try
        {
            int? words = null, paragraphs = null;
            try { words = (int)d.ComputeStatistics(0); } catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }   // wdStatisticWords
            try { paragraphs = (int)d.ComputeStatistics(4); } catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }   // wdStatisticParagraphs
            return new ProtectedStats(words, paragraphs);
        }
        finally { ComInterop.Release((object?)d); }
    }

    public string ReadText()
    {
        dynamic d = _w.Document; dynamic? c = null;
        try { c = d.Content; return LegacyDocReader.CleanWordText((string)c.Text); }
        finally { ComInterop.Release((object?)c, (object?)d); }
    }

    public (string Name, string Path) Edit()
    {
        dynamic doc = _w.Edit();
        try { return ((string)doc.Name, (string)doc.FullName); }
        finally { ComInterop.Release((object?)doc); }
    }

    /// <summary>The Protected View window that is in front, or null: no such windows, or a normal document is active (then ActiveDocument works).</summary>
    public static ComProtectedView? Active(dynamic app)
    {
        dynamic? pvs = null;
        try
        {
            pvs = app.ProtectedViewWindows;
            if ((int)pvs.Count == 0) return null;
        }
        catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
        finally { ComInterop.Release((object?)pvs); }
        try
        {
            dynamic? w = app.ActiveProtectedViewWindow;
            return w is null ? null : new ComProtectedView((object)w);
        }
        catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
    }

    public void Release() => ComInterop.Release((object?)_w);
}

/// <summary>Reads the text and the word count of the document open in Word, also while it is in Protected View (then from the file on disk).</summary>
public sealed class ReadActiveDocumentTool : WordEditTool
{
    public override string Name => "read_active_document";
    public override string Description =>
        "Reads the text and the word count of the document that is open in Word right now (never changes anything). Works also while the document is in Protected View (a mail attachment or download; the result then starts with 'protected view:'). " +
        "Use it for 'כמה מילים יש במסמך', 'תקרא לי את המסמך', 'מה כתוב פה'. Long text is cut at max_chars; summarise instead of reading all of it aloud.";
    public override string InputSchema => """{"type":"object","properties":{"max_chars":{"type":"integer","description":"Maximum characters of text to return, default 6000, cap 30000"}}}""";

    private static int Max(JsonElement input) => Math.Clamp(ToolText.GetInt(input, "max_chars") ?? ProtectedViewText.DefaultMaxChars, 100, ProtectedViewText.HardMaxChars);

    [SupportedOSPlatform("windows")]
    protected override string Execute(JsonElement input, dynamic app, dynamic doc)
    {
        dynamic? content = null;
        try
        {
            content = doc.Content;
            var text = LegacyDocReader.CleanWordText((string)content.Text);
            return $"document: {ActiveWord.Name(doc)}; words: {(int)doc.ComputeStatistics(0)}; text:\n{ToolText.Truncate(text.TrimEnd(), Max(input))}";
        }
        finally { ComInterop.Release((object?)content); }
    }

    public override string OnProtectedView(JsonElement input, IProtectedViewWindow w) => ProtectedViewText.Read(w, Max(input), ProtectedViewText.ReadFromDisk);
}

/// <summary>The Enable Editing button. The model calls it only after the user said yes to "לאפשר עריכה?".</summary>
public sealed class WordEnableEditingTool : WordEditTool
{
    public override string Name => "word_enable_editing";
    public override string Description =>
        "Presses Enable Editing for the document that Word holds in Protected View (ActiveProtectedViewWindow.Edit()). Call it ONLY after the user said yes to 'לאפשר עריכה?'. " +
        "It does not touch the file's mark-of-the-web. Returns the new state; when the document was not protected it says so and does nothing.";
    public override string InputSchema => """{"type":"object","properties":{}}""";

    [SupportedOSPlatform("windows")]
    protected override string Execute(JsonElement input, dynamic app, dynamic doc) => ProtectedViewText.AlreadyEditable(ActiveWord.Name(doc));

    public override string OnProtectedView(JsonElement input, IProtectedViewWindow w)
    {
        var (name, path) = w.Edit();
        return ProtectedViewText.Enabled(name, path);
    }
}
