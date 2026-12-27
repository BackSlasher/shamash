using System.Text.Json;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Shamash.Pc.Tests;

public class WebSearchTests
{
    private const string ResponseJson = """
    {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5","stop_reason":"end_turn","stop_sequence":null,
     "content":[
      {"type":"server_tool_use","id":"srvtoolu_1","name":"web_search","input":{"query":"טביעות חותם למלך 2026"}},
      {"type":"web_search_tool_result","tool_use_id":"srvtoolu_1","content":[
        {"type":"web_search_result","url":"https://example.org/a","title":"A","encrypted_content":"abc","page_age":"2 days"}]},
      {"type":"text","text":"בדקתי. ","citations":[{"type":"web_search_result_location","cited_text":"x","url":"https://example.org/a","title":"A","encrypted_index":"i"}]},
      {"type":"text","text":"נמצאו עוד שתיים."}],
     "usage":{"input_tokens":10,"output_tokens":5,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,
              "server_tool_use":{"web_search_requests":1}}}
    """;

    [Fact]
    public void ServerToolBlocks_GiveTextAndOneSearchRecord_AndNoToolToRun()
    {
        var msg = JsonSerializer.Deserialize<Message>(ResponseJson)!;
        var (text, uses, searches) = ClaudeReplyModel.ParseContent(msg.Content);
        Assert.Equal("בדקתי. נמצאו עוד שתיים.", text);
        Assert.Empty(uses);
        var s = Assert.Single(searches);
        Assert.Equal("web_search", s.Name);
        Assert.Equal(0, s.Ms);
        Assert.True(s.ResultChars > 20);
        using var d = JsonDocument.Parse(s.Input);
        Assert.Equal("טביעות חותם למלך 2026", d.RootElement.GetProperty("query").GetString());
        Assert.Equal(1, msg.Usage.ServerToolUse!.WebSearchRequests);
    }

    private const string DynamicFilteringJson = """
    {"id":"msg_2","type":"message","role":"assistant","model":"claude-opus-5-5","stop_reason":"end_turn","stop_sequence":null,
     "content":[
      {"type":"server_tool_use","id":"srvtoolu_1","name":"web_search","input":{"query":"q1"}},
      {"type":"web_search_tool_result","tool_use_id":"srvtoolu_1","content":[]},
      {"type":"server_tool_use","id":"srvtoolu_2","name":"code_execution","input":{"code":"print(1+1)"}},
      {"type":"code_execution_tool_result","tool_use_id":"srvtoolu_2","content":{"type":"code_execution_result","stdout":"2\n","stderr":"","return_code":0,"content":[]}},
      {"type":"text","text":"ok"}],
     "usage":{"input_tokens":10,"output_tokens":5,"server_tool_use":{"web_search_requests":1}}}
    """;

    [Fact]
    public void CodeExecutionSteps_AreRecordedUnderTheirOwnNameWithCompactInput()
    {
        var msg = JsonSerializer.Deserialize<Message>(DynamicFilteringJson)!;
        var (text, uses, searches) = ClaudeReplyModel.ParseContent(msg.Content);
        Assert.Equal("ok", text);
        Assert.Empty(uses);
        Assert.Equal(["web_search", "code_execution"], searches.Select(x => x.Name));
        Assert.Equal("""{"query":"q1"}""", searches[0].Input);
        Assert.Equal("""{"codeChars":10}""", searches[1].Input);
        Assert.All(searches, x => Assert.True(x.ResultChars > 0 || x.Name == "web_search"));
        Assert.True(searches[1].ResultChars > 20);
        var echoed = JsonSerializer.Serialize(ClaudeReplyModel.EchoPausedContent(msg.Content));
        Assert.Contains("code_execution_tool_result", echoed);
    }

    private sealed class Script(params ModelStep[] steps) : IToolConversation
    {
        private int _n;
        public Task<ModelStep> NextAsync(bool withTools, CancellationToken ct) => Task.FromResult(steps[_n++]);
        public void AddToolResults(ModelStep step, IReadOnlyList<(string Id, ToolResult Result)> results) => throw new InvalidOperationException("no tool should run");
    }

    [Fact]
    public async Task Loop_CopiesSearchesIntoTheRecord_WithoutRunningTools()
    {
        var rec = new ToolCallRecord("web_search", """{"query":"q"}""", 0, 100);
        var calls = new List<ToolCallRecord>();
        var text = await ToolLoop.RunAsync(new Script(new ModelStep("בדקתי", [], null, new LlmUsage(1, 1, 0, 0, 1, 1), [rec])),
            [new NoopTool()], calls, NullLogger.Instance, CancellationToken.None);
        Assert.Equal("בדקתי", text);
        Assert.Equal([rec], calls);
    }

    private sealed class NoopTool : IAgentTool
    {
        public string Name => "noop";
        public string Description => "d";
        public string InputSchema => """{"type":"object","properties":{}}""";
        public Task<string> RunAsync(JsonElement input, CancellationToken ct) => Task.FromResult("");
    }

    [Fact]
    public void TimeLine_HebrewWeekday_24HourClock()
    {
        Assert.Equal("עכשיו יום רביעי, 2 בדצמבר 2026, 18:40 (שעון ישראל)", ClaudeReplyModel.TimeLine(new DateTime(2026, 12, 2, 18, 40, 59)));
        Assert.Equal("עכשיו יום שבת, 5 בדצמבר 2026, 07:05 (שעון ישראל)", ClaudeReplyModel.TimeLine(new DateTime(2026, 12, 5, 7, 5, 0)));
        Assert.Equal("עכשיו יום ראשון, 3 בינואר 2027, 00:00 (שעון ישראל)", ClaudeReplyModel.TimeLine(new DateTime(2027, 1, 3, 0, 0, 0)));
    }

    [Fact]
    public void TimeLine_IsTheLastSystemBlock_WithoutCacheBreakpoint()
    {
        var pr = ClaudeReplyModel.BuildParams("m", "sys", [], [], true, "TIME");
        Assert.True(pr.System!.TryPickTextBlockParams(out var blocks));
        Assert.Equal(2, blocks!.Count);
        Assert.NotNull(blocks[0].CacheControl);
        Assert.Equal("TIME", blocks[1].Text);
        Assert.Null(blocks[1].CacheControl);
    }

    [Fact]
    public void ToolList_HasWebSearchOnlyWhenEnabled()
    {
        var tools = new IAgentTool[] { new NoopTool() };
        var on = ClaudeReplyModel.BuildToolDefs(tools, true);
        var off = ClaudeReplyModel.BuildToolDefs(tools, false);
        Assert.Equal(2, on.Count);
        Assert.Single(off);
        var json = JsonSerializer.Serialize(on[0]);
        Assert.Contains("\"web_search_20260209\"", json);
        Assert.Contains("\"web_search\"", json);
        Assert.Contains("\"max_uses\":2", json);
        Assert.True(on[1].TryPickTool(out var last) && last!.CacheControl is not null);
        Assert.DoesNotContain("web_search", JsonSerializer.Serialize(off));
    }

    [Fact]
    public void Setting_DefaultOn_EnvAndFileSwitchOff()
    {
        Assert.True(ShamashSettings.Load(_ => null, []).WebSearch);
        Assert.False(ShamashSettings.Load(k => k == "SHAMASH_WEB_SEARCH" ? "0" : null, []).WebSearch);
        var cfg = Path.GetTempFileName();
        try
        {
            File.WriteAllText(cfg, """{"webSearch": false}""");
            Assert.False(ShamashSettings.Load(_ => null, [cfg]).WebSearch);
            Assert.True(ShamashSettings.Load(k => k == "SHAMASH_WEB_SEARCH" ? "1" : null, [cfg]).WebSearch);
        }
        finally { File.Delete(cfg); }
    }

    [Fact]
    public void Prompt_RuleAndTimeSentence()
    {
        Assert.Contains("בדקתי", ClaudeReplyModel.WebSearchRule);
        Assert.Contains("משני חיפושים", ClaudeReplyModel.WebSearchRule);
        Assert.Contains("השעה והתאריך הנוכחיים", ClaudeReplyModel.SystemPrompt);
    }

    [Fact]
    public void Prompt_GeneralQuestionsAndProvenance()
    {
        // always in the prompt (also with web search off): welcome, spoken shape, "from memory" qualifier
        Assert.Contains(ClaudeReplyModel.GeneralQuestionsRule, ClaudeReplyModel.SystemPrompt);
        Assert.Contains("לא סטייה מהמסמכים והמייל", ClaudeReplyModel.SystemPrompt);
        Assert.Contains("רוצה שאפרט", ClaudeReplyModel.SystemPrompt);
        Assert.Contains("מהזיכרון", ClaudeReplyModel.SystemPrompt);
        Assert.Contains("לא על המסמכים, המייל", ClaudeReplyModel.SystemPrompt);
        // with web search: "I checked in <source>", not a URL, and the unsettled-search case
        Assert.Contains("בדקתי ב", ClaudeReplyModel.WebSearchRule);
        Assert.Contains("החיפוש לא הכריע", ClaudeReplyModel.WebSearchRule);
        Assert.Contains("לעולם אל תחפש באינטרנט על המסמכים", ClaudeReplyModel.WebSearchRule);
    }

    private sealed class PauseScript(params ModelStep[] steps) : IToolConversation
    {
        public int Calls, Echoed;
        public Task<ModelStep> NextAsync(bool withTools, CancellationToken ct) => Task.FromResult(steps[Calls++]);
        public void AddToolResults(ModelStep step, IReadOnlyList<(string Id, ToolResult Result)> results) => throw new InvalidOperationException("no tool should run");
        public void AddAssistantContent(ModelStep step) => Echoed++;
    }

    private static ModelStep Paused(string text) => new(text, [], null, new LlmUsage(1, 1, 0, 0, 1), null, true);

    [Fact]
    public async Task Loop_PauseTurn_ContinuesAndCountsTheExtraCall()
    {
        var conv = new PauseScript(Paused(""), new ModelStep("בדקתי, זה עונה", [], null, new LlmUsage(1, 2, 0, 0, 3)));
        var scope = UsageScope.Begin();
        var text = await ToolLoop.RunAsync(conv, [new NoopTool()], [], NullLogger.Instance, CancellationToken.None);
        Assert.Equal("בדקתי, זה עונה", text);
        Assert.Equal(2, conv.Calls);
        Assert.Equal(1, conv.Echoed);
        Assert.Equal(2, scope.Total.Calls);
    }

    [Fact]
    public async Task Loop_PauseTurn_StopsAtTheCap_AndUsesTheTextThatCameBack()
    {
        var conv = new PauseScript(Paused("a"), Paused("b"), Paused("c"), Paused("חלקי"));
        var scope = UsageScope.Begin();
        var text = await ToolLoop.RunAsync(conv, [new NoopTool()], [], NullLogger.Instance, CancellationToken.None);
        Assert.Equal("חלקי", text);
        Assert.Equal(4, conv.Calls);
        Assert.Equal(3, conv.Echoed);
        Assert.Equal(4, scope.Total.Calls);
    }

    [Fact]
    public void EchoPausedContent_KeepsServerToolBlocks()
    {
        var msg = JsonSerializer.Deserialize<Message>(ResponseJson)!;
        var json = JsonSerializer.Serialize(ClaudeReplyModel.EchoPausedContent(msg.Content));
        Assert.Contains("srvtoolu_1", json);
        Assert.Contains("server_tool_use", json);
        Assert.Contains("web_search_tool_result", json);
        Assert.Contains("encrypted_content", json);
    }
}
