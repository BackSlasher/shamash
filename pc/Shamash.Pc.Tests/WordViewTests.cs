using System.Text.Json;
using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class WordViewTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>Word's window view as the object model behaves: leaving Read Mode first, then the type; a stubborn one refuses the change.</summary>
    private sealed class FakeView(int type, bool reading = false, int zoom = 100, bool stubborn = false) : IWordViewWindow
    {
        private int _type = type;
        private bool _reading = reading;
        private int _zoom = zoom;
        public int ViewType { get => _reading ? WordViewLogic.Reading : _type; set { if (!stubborn && !_reading) _type = value; } }
        public bool ReadingLayout { get => _reading; set { if (!stubborn) _reading = value; } }
        public int ZoomPercent { get => _zoom; set { if (!stubborn) _zoom = value; } }
    }

    [Theory]
    [InlineData(1, false, "Draft")]
    [InlineData(2, false, "Outline")]
    [InlineData(3, false, "Print Layout")]
    [InlineData(6, false, "Web Layout")]
    [InlineData(3, true, "Read Mode")]
    [InlineData(7, false, "Read Mode")]
    public void ViewName_NamesEveryViewWordHas(int type, bool reading, string expected) =>
        Assert.Equal(expected, WordViewLogic.ViewName(new FakeView(type, reading)));

    [Fact]
    public void DescribeSuffix_IsEmptyForPrintLayoutAt100_AndNamesViewAndZoomOtherwise()
    {
        Assert.Equal("", WordViewLogic.DescribeSuffix(new FakeView(3)));
        Assert.Equal("view: Read Mode", WordViewLogic.DescribeSuffix(new FakeView(3, reading: true)));
        Assert.Equal("view: Web Layout; zoom: 50%", WordViewLogic.DescribeSuffix(new FakeView(6, zoom: 50)));
        Assert.Equal("zoom: 150%", WordViewLogic.DescribeSuffix(new FakeView(3, zoom: 150)));
    }

    [Fact]
    public void Parse_AcceptsGetAndPrintLayout_ZoomDefaultsTo100_AndRejectsTheRest()
    {
        Assert.Equal(("get", 100, (string?)null), WordViewLogic.Parse(J("""{"action":"get"}""")));
        Assert.Equal(("print_layout", 100, (string?)null), WordViewLogic.Parse(J("""{"action":"print_layout"}""")));
        Assert.Equal(("print_layout", 120, (string?)null), WordViewLogic.Parse(J("""{"action":"Print_Layout","zoom":120}""")));
        Assert.StartsWith("error: action", WordViewLogic.Parse(J("{}")).Error);
        Assert.StartsWith("error: action", WordViewLogic.Parse(J("""{"action":"read_mode"}""")).Error);
        foreach (var bad in new[] { "49", "201", "\"100\"", "99.5" })
            Assert.StartsWith("error: zoom", WordViewLogic.Parse(J($$"""{"action":"print_layout","zoom":{{bad}}}""")).Error);
    }

    [Fact]
    public void Get_ReportsViewAndZoom_AndChangesNothing()
    {
        var w = new FakeView(6, zoom: 50);
        Assert.Equal("view: Web Layout; zoom: 50%; document: a.docx", WordViewLogic.Run("get", 100, w, "a.docx"));
        Assert.Equal(6, w.ViewType);
        Assert.Equal(50, w.ZoomPercent);
    }

    [Fact]
    public void PrintLayout_LeavesReadMode_AndReportsTheResult()
    {
        var w = new FakeView(3, reading: true);
        var r = WordViewLogic.Run("print_layout", 100, w, "a.docx");
        Assert.StartsWith("view: Print Layout; zoom: 100% (was Read Mode, 100%)", r);
        Assert.Contains("document: a.docx", r);
        Assert.Contains("the document was not changed", r);
        Assert.True(WordViewLogic.IsPlain(w));
    }

    [Fact]
    public void PrintLayout_FromWebLayoutAt50_SetsPrintLayoutAnd100_OrTheRequestedZoom()
    {
        var w = new FakeView(6, zoom: 50);
        Assert.StartsWith("view: Print Layout; zoom: 100% (was Web Layout, 50%)", WordViewLogic.Run("print_layout", 100, w, "a.docx"));
        var w2 = new FakeView(1, zoom: 80);
        Assert.StartsWith("view: Print Layout; zoom: 130% (was Draft, 80%)", WordViewLogic.Run("print_layout", 130, w2, "a.docx"));
    }

    [Fact]
    public void PrintLayout_WhenWordRefuses_SaysSoInsteadOfClaimingSuccess()
    {
        var r = WordViewLogic.Run("print_layout", 100, new FakeView(3, reading: true, stubborn: true), "a.docx");
        Assert.StartsWith("error: Word stays in Read Mode", r);
        var r2 = WordViewLogic.Run("print_layout", 100, new FakeView(3, zoom: 50, stubborn: true), "a.docx");
        Assert.StartsWith("error: zoom reads back as 50%", r2);
    }

    [Fact]
    public async Task Tool_ValidatesBeforeAnyComCall_AndIsRegistered()
    {
        var tool = new WordViewTool();
        Assert.StartsWith("error: action", await tool.RunAsync(J("{}"), default));
        Assert.StartsWith("error: zoom", await tool.RunAsync(J("""{"action":"print_layout","zoom":500}"""), default));
        if (!OperatingSystem.IsWindows()) Assert.Equal(OfficeCom.WindowsOnly, await tool.RunAsync(J("""{"action":"get"}"""), default));
        JsonDocument.Parse(tool.InputSchema).Dispose();
        var tools = TurnPipeline.BuildTools(ShamashSettings.Load(_ => null, []));
        Assert.Contains("word_view", tools.Select(t => t.Name));
    }

    [Fact]
    public void SystemPrompt_TellsTheModelToRestorePrintLayout()
    {
        Assert.Contains("word_view", ClaudeReplyModel.SystemPrompt);
        Assert.Contains("print_layout", ClaudeReplyModel.SystemPrompt);
    }
}
