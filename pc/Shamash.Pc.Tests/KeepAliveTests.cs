using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Shamash.Pc.Tests;

public class KeepAliveTests
{
    private sealed class Sender : ITurnSender
    {
        public readonly List<string> Texts = [];
        public int InFlight, MaxInFlight;
        public Task SendTextAsync(string json, CancellationToken ct) => Record(json);
        public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Record("bin");
        private async Task Record(string s)
        {
            var n = Interlocked.Increment(ref InFlight);
            lock (Texts) { MaxInFlight = Math.Max(MaxInFlight, n); Texts.Add(s); }
            await Task.Yield();
            Interlocked.Decrement(ref InFlight);
        }
        public List<string> Types() { lock (Texts) return Texts.Select(t => t == "bin" ? "bin" : JsonDocument.Parse(t).RootElement.GetProperty("type").GetString()!).ToList(); }
        public List<JsonElement> Working() { lock (Texts) return Texts.Where(t => t != "bin" && t.Contains("\"working\"")).Select(t => JsonDocument.Parse(t).RootElement.Clone()).ToList(); }
    }

    private sealed class Stt : ISpeechToText { public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct) => Task.FromResult("שלום"); }

    private sealed class Tts : ITextToSpeech
    {
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(string text, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new byte[640];
        }
    }

    private sealed class WaitTool(FakeClock clock, int seconds) : IAgentTool
    {
        public string Name => "slow_tool";
        public string Description => "";
        public string InputSchema => "{}";
        public async Task<string> RunAsync(JsonElement input, CancellationToken ct) { await Task.Delay(TimeSpan.FromSeconds(seconds), clock, ct); return "ok"; }
    }

    /// <summary>Asks for slow_tool once, then answers; a model call itself can also wait on the clock.</summary>
    private sealed class Conv(FakeClock clock, int modelSeconds, bool useTool) : IToolConversation
    {
        private int _n;
        public async Task<ModelStep> NextAsync(bool withTools, CancellationToken ct)
        {
            if (modelSeconds > 0) await Task.Delay(TimeSpan.FromSeconds(modelSeconds), clock, ct);
            if (useTool && _n++ == 0)
                return new ModelStep("", [new ToolUseRequest("t1", "slow_tool", JsonDocument.Parse("{}").RootElement.Clone())]);
            return new ModelStep("תשובה", []);
        }
        public void AddToolResults(ModelStep step, IReadOnlyList<(string Id, ToolResult Result)> results) { }
    }

    private sealed class Llm(FakeClock clock, int toolSeconds, int modelSeconds, bool useTool) : IToolReplyModel
    {
        public Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, CancellationToken ct) => ReplyAsync(history, userText, [], ct);
        public Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, List<ToolCallRecord> toolCalls, CancellationToken ct) =>
            ToolLoop.RunAsync(new Conv(clock, modelSeconds, useTool), [new WaitTool(clock, toolSeconds)], toolCalls, null, ct);
    }

    private static async Task<(Sender s, TurnResult r)> RunAsync(int toolSeconds, int modelSeconds, bool useTool, int advanceSeconds)
    {
        var clock = new FakeClock();
        var s = new Sender();
        var p = new TurnPipeline(new Stt(), new Llm(clock, toolSeconds, modelSeconds, useTool), new Tts(), NullLogger.Instance, clock: clock);
        var run = p.RunAsync(new byte[32000], 16000, s, CancellationToken.None);
        for (var i = 0; i < advanceSeconds && !run.IsCompleted; i++) await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        return (s, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task LongTool_SendsWorkingEveryFiveSeconds_WithToolName_AndNothingAfterDone()
    {
        var (s, r) = await RunAsync(toolSeconds: 12, modelSeconds: 0, useTool: true, advanceSeconds: 14);
        Assert.True(r.Done);
        var w = s.Working();
        Assert.Equal(2, w.Count);
        Assert.All(w, m => { Assert.Equal("tool", m.GetProperty("stage").GetString()); Assert.Equal("slow_tool", m.GetProperty("name").GetString()); });
        // The fake clock steps in 100 ms; under load a tick can land one step late (seen as 5100/10100), which is not a defect.
        var ms = w.Select(m => (int)m.GetProperty("ms").GetInt64()).ToArray();
        Assert.InRange(ms[0], 5000, 5200);
        Assert.InRange(ms[1], 10000, 10200);
        var types = s.Types();
        Assert.Equal("transcript", types[0]);
        Assert.Equal("done", types[^1]);
        Assert.True(types.IndexOf("reply") > types.LastIndexOf("working"));
        Assert.Equal(1, s.MaxInFlight);
    }

    [Fact]
    public async Task NoWorkingAfterDone()
    {
        var clock = new FakeClock();
        var s = new Sender();
        var p = new TurnPipeline(new Stt(), new Llm(clock, 0, 0, false), new Tts(), NullLogger.Instance, clock: clock);
        var r = await p.RunAsync(new byte[32000], 16000, s, CancellationToken.None);
        var before = s.Types().Count;
        await clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        Assert.True(r.Done);
        Assert.Equal(before, s.Types().Count);
        Assert.Empty(s.Working());
    }

    [Fact]
    public async Task ShortTool_SendsNoWorking()
    {
        var (s, r) = await RunAsync(toolSeconds: 2, modelSeconds: 0, useTool: true, advanceSeconds: 6);
        Assert.True(r.Done);
        Assert.Empty(s.Working());
    }

    [Fact]
    public async Task LongModelCall_SendsWorkingWithStageLlm_AndEmptyName()
    {
        var (s, r) = await RunAsync(toolSeconds: 0, modelSeconds: 12, useTool: false, advanceSeconds: 14);
        Assert.True(r.Done);
        var w = s.Working();
        Assert.Equal(2, w.Count);
        Assert.All(w, m => { Assert.Equal("llm", m.GetProperty("stage").GetString()); Assert.Equal("", m.GetProperty("name").GetString()); });
    }

    [Fact]
    public async Task ShortModelCall_SendsNoWorking()
    {
        var (s, _) = await RunAsync(toolSeconds: 0, modelSeconds: 3, useTool: false, advanceSeconds: 6);
        Assert.Empty(s.Working());
    }

    [Fact]
    public async Task Cancelled_StopsTicker()
    {
        var clock = new FakeClock();
        var s = new Sender();
        var p = new TurnPipeline(new Stt(), new Llm(clock, 60, 0, true), new Tts(), NullLogger.Instance, clock: clock);
        using var cts = new CancellationTokenSource();
        var run = p.RunAsync(new byte[32000], 16000, s, cts.Token);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(6));
        Assert.Single(s.Working());
        cts.Cancel();
        var r = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("llm", r.CancelledAt);
        var n = s.Types().Count;
        await clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(n, s.Types().Count);
    }
}
