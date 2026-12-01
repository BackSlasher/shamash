using System.Runtime.Versioning;
using System.Text.Json;

namespace Shamash.Pc;

/// <summary>The view of one Word window: what the tool reads and sets. A fake in the tests, <see cref="ComViewWindow"/> on Windows.</summary>
public interface IWordViewWindow
{
    /// <summary>WdViewType (1 draft, 2 outline, 3 print layout, 4 print preview, 5 master, 6 web layout, 7 reading).</summary>
    int ViewType { get; set; }
    /// <summary>View.ReadingLayout: true in Read Mode (Word 2013+ also reports ViewType 7 there).</summary>
    bool ReadingLayout { get; set; }
    /// <summary>View.Zoom.Percentage.</summary>
    int ZoomPercent { get; set; }
}

/// <summary>Decisions and result texts of word_view. It never touches the document, only the window.</summary>
public static class WordViewLogic
{
    public const int Draft = 1, Outline = 2, PrintLayout = 3, PrintPreview = 4, Master = 5, WebLayout = 6, Reading = 7;
    public const int MinZoom = 50, MaxZoom = 200, DefaultZoom = 100;

    public static bool InReadMode(IWordViewWindow w) => w.ReadingLayout || w.ViewType == Reading;

    public static string ViewName(IWordViewWindow w) => InReadMode(w) ? "Read Mode" : w.ViewType switch
    {
        Draft => "Draft",
        Outline => "Outline",
        PrintLayout => "Print Layout",
        PrintPreview => "Print Preview",
        Master => "Master Document",
        WebLayout => "Web Layout",
        _ => $"view type {w.ViewType}",
    };

    public static bool IsPlain(IWordViewWindow w) => !InReadMode(w) && w.ViewType == PrintLayout && w.ZoomPercent == DefaultZoom;

    /// <summary>"view: Web Layout; zoom: 50%" (the zoom only when it is not 100), "" for Print Layout at 100%: what describe_active_document appends so the model notices.</summary>
    public static string DescribeSuffix(IWordViewWindow w)
    {
        var parts = new List<string>();
        if (InReadMode(w) || w.ViewType != PrintLayout) parts.Add($"view: {ViewName(w)}");
        if (w.ZoomPercent != DefaultZoom) parts.Add($"zoom: {w.ZoomPercent}%");
        return string.Join("; ", parts);
    }

    public static string State(IWordViewWindow w) => $"view: {ViewName(w)}; zoom: {w.ZoomPercent}%";

    public static (string? Action, int Zoom, string? Error) Parse(JsonElement input)
    {
        var action = ToolText.GetString(input, "action")?.Trim().ToLowerInvariant();
        if (action is not ("get" or "print_layout")) return (null, 0, "error: action must be get or print_layout");
        var zoom = DefaultZoom;
        if (input.TryGetProperty("zoom", out var z) && z.ValueKind != JsonValueKind.Null)
        {
            if (z.ValueKind != JsonValueKind.Number || !z.TryGetInt32(out zoom) || zoom < MinZoom || zoom > MaxZoom)
                return (null, 0, $"error: zoom must be a whole number from {MinZoom} to {MaxZoom}");
        }
        return (action, zoom, null);
    }

    /// <summary>get: reports the view. print_layout: leaves Read Mode, sets Print Layout and the zoom, reads both back.</summary>
    public static string Run(string action, int zoom, IWordViewWindow w, string documentName)
    {
        var tag = WordEditText.DocumentTag(documentName);
        if (action == "get") return $"{State(w)}; {tag}";
        var before = State(w);
        if (InReadMode(w)) w.ReadingLayout = false;
        if (w.ViewType != PrintLayout) w.ViewType = PrintLayout;
        if (w.ZoomPercent != zoom) w.ZoomPercent = zoom;
        if (InReadMode(w) || w.ViewType != PrintLayout)
            return $"error: Word stays in {ViewName(w)} and did not switch to Print Layout; {tag}";
        if (w.ZoomPercent != zoom)
            return $"error: zoom reads back as {w.ZoomPercent}%, not {zoom}%; {tag}";
        return $"{State(w)} (was {before.Replace("view: ", "").Replace("; zoom: ", ", ")}); {tag}; the document was not changed";
    }
}

/// <summary>The active window's View, late bound.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ComViewWindow(object view) : IWordViewWindow
{
    private readonly dynamic _v = view;

    public int ViewType { get => (int)_v.Type; set => _v.Type = value; }
    public bool ReadingLayout { get => (bool)_v.ReadingLayout; set => _v.ReadingLayout = value; }
    public int ZoomPercent
    {
        get { dynamic z = _v.Zoom; try { return (int)z.Percentage; } finally { ComInterop.Release((object?)z); } }
        set { dynamic z = _v.Zoom; try { z.Percentage = value; } finally { ComInterop.Release((object?)z); } }
    }

    /// <summary>Runs <paramref name="f"/> on the View of the application's active window.</summary>
    public static T With<T>(dynamic app, Func<IWordViewWindow, T> f)
    {
        dynamic? win = null, view = null;
        try { win = app.ActiveWindow; view = win.View; return f(new ComViewWindow((object)view)); }
        finally { ComInterop.Release((object?)view, (object?)win); }
    }
}

public sealed class WordViewTool : WordEditTool
{
    public override string Name => "word_view";
    public override string Description =>
        "Reads or resets how the Word window shows the document (never changes the document itself). action=get returns the view (Print Layout, Read Mode, Web Layout, Outline or Draft) and the zoom. " +
        "action=print_layout leaves Read Mode, switches to Print Layout (the normal page) and sets the zoom (default 100). Use it for 'תחזיר את וורד למצב רגיל', 'המסמך נראה מוזר', 'איך חוזרים לעמוד הרגיל'.";
    public override string InputSchema => """
        {"type":"object","properties":{"action":{"type":"string","enum":["get","print_layout"]},"zoom":{"type":"integer","description":"Zoom percent 50 to 200 for print_layout, default 100"}},"required":["action"]}
        """;

    protected override string? Validate(JsonElement input) => WordViewLogic.Parse(input).Error;

    public override string OnProtectedView(JsonElement input, IProtectedViewWindow window) =>
        WordViewLogic.Parse(input).Action == "get" ? $"{ProtectedViewText.Banner(window)}; Word shows the file read-only" : ProtectedViewText.EditRefusal;

    [SupportedOSPlatform("windows")]
    protected override string Execute(JsonElement input, dynamic app, dynamic doc)
    {
        var (action, zoom, _) = WordViewLogic.Parse(input);
        return ComViewWindow.With(app, (Func<IWordViewWindow, string>)(w => WordViewLogic.Run(action!, zoom, w, ActiveWord.Name(doc))));
    }
}
