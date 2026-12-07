using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>A capability the model can call. Errors are returned as text "error: ...", not thrown.</summary>
public interface IAgentTool
{
    string Name { get; }
    string Description { get; }
    /// <summary>JSON schema of the input object (type "object" with properties and optional required).</summary>
    string InputSchema { get; }
    Task<string> RunAsync(JsonElement input, CancellationToken ct);
}

/// <summary>An encoded picture a tool hands to the model (look_at_screen); Width and Height are the pixels of the encoded image.</summary>
public sealed record ToolImage(byte[] Data, string MediaType, int Width, int Height);

/// <summary>What a tool returns: the text, and optionally a picture the model gets to see next to it.</summary>
/// <remarks>RecordText, when set, is what the turn record shows as the result instead of Text (a promoted job: the model is told "still running as job N", the record says "promoted to job N").</remarks>
public sealed record ToolResult(string Text, ToolImage? Image = null, string? RecordText = null);

/// <summary>
/// A tool that may outlive the turn: still running after the promotion threshold (15 s), the call is promoted to a
/// background job (<see cref="JobManager"/>). Only tools that never ask the user a question and whose run does not depend
/// on the turn belong here.
/// </summary>
public interface IBackgroundTool : IAgentTool
{
    /// <summary>True for tools that change things (apply_plan): the run is never cancelled by the turn ending or being cancelled, it finishes in the background.</summary>
    bool MustFinish => false;

    /// <summary>False for a call that must stay in the foreground whatever its length (wait_for_test with sync=true, the keep-alive scenario).</summary>
    bool CanPromote(JsonElement input) => true;
}

/// <summary>
/// A tool whose result can carry an image. Kept apart from <see cref="IAgentTool"/> so the many text-only tools stay
/// untouched; <see cref="ToolLoop"/> prefers <see cref="RunRichAsync"/> and everything else (the link's direct tool message) uses RunAsync, the text part.
/// </summary>
public interface IRichAgentTool : IAgentTool
{
    Task<ToolResult> RunRichAsync(JsonElement input, CancellationToken ct);
}

/// <summary>One executed tool call, kept in the turn record. ImageBytes is the size of the picture sent to the model (0 when none).</summary>
public sealed record ToolCallRecord(string Name, string Input, long Ms, int ResultChars, string ResultPrefix = "", int ImageBytes = 0);

public sealed record ToolUseRequest(string Id, string Name, JsonElement Input);

/// <summary>One model response: the text and the tool calls it asked for. Raw is the provider's own content, handed back to the conversation.</summary>
/// <remarks>Searches are the server-side web searches the API ran inside this response (nothing for the client to execute); the loop copies them into the turn record.</remarks>
public sealed record ModelStep(string Text, IReadOnlyList<ToolUseRequest> ToolUses, object? Raw = null, LlmUsage? Usage = null, IReadOnlyList<ToolCallRecord>? Searches = null, bool Paused = false);

/// <summary>Token counts of one or more model calls (Anthropic usage: input excludes cached tokens). WebSearches is usage.server_tool_use.web_search_requests.</summary>
public sealed record LlmUsage(int Calls, long Input, long CacheWrite, long CacheRead, long Output, int WebSearches = 0)
{
    public static readonly LlmUsage Zero = new(0, 0, 0, 0, 0);
    public static LlmUsage operator +(LlmUsage a, LlmUsage b) =>
        new(a.Calls + b.Calls, a.Input + b.Input, a.CacheWrite + b.CacheWrite, a.CacheRead + b.CacheRead, a.Output + b.Output, a.WebSearches + b.WebSearches);
    public override string ToString() => $"calls={Calls} input={Input} cacheWrite={CacheWrite} cacheRead={CacheRead} output={Output} webSearches={WebSearches}";
}

/// <summary>
/// Per-turn usage accumulator. <see cref="Begin"/> installs a fresh one in an AsyncLocal, so every model call made
/// under that turn (the tool loop and ClaudeTranslator, which runs inside a tool) adds to it without any plumbing
/// through the tool interfaces. Calls outside a turn are ignored.
/// </summary>
public sealed class UsageScope
{
    private static readonly AsyncLocal<UsageScope?> Current = new();
    private LlmUsage _total = LlmUsage.Zero;
    private readonly object _lock = new();

    public LlmUsage Total { get { lock (_lock) return _total; } }

    public static UsageScope Begin() { var s = new UsageScope(); Current.Value = s; return s; }

    public static void Record(LlmUsage? u)
    {
        var s = Current.Value;
        if (s is null || u is null) return;
        lock (s._lock) s._total += u;
    }
}

/// <summary>The "call the model" side of the loop, so the loop can be tested without the SDK.</summary>
public interface IToolConversation
{
    /// <summary>Calls the model with the messages so far. With <paramref name="withTools"/> false the model must answer in text. Refusals throw a StageException.</summary>
    Task<ModelStep> NextAsync(bool withTools, CancellationToken ct);

    /// <summary>Appends the assistant turn of <paramref name="step"/> and a user turn holding one result per tool call.</summary>
    void AddToolResults(ModelStep step, IReadOnlyList<(string Id, ToolResult Result)> results);

    /// <summary>Appends a plain user turn (the nudge after an empty reply). Default: nothing, for conversations that need no history.</summary>
    void AddUserText(string text) { }

    /// <summary>Appends the assistant turn of a paused <paramref name="step"/> (stop_reason pause_turn) as returned, so the next call continues it. Default: nothing.</summary>
    void AddAssistantContent(ModelStep step) { }
}

public static class ToolLoop
{
    public const int MaxRounds = 8;

    /// <summary>How many times one model call is continued after stop_reason pause_turn.</summary>
    public const int MaxPauseContinuations = 3;

    /// <summary>Sent once when the model's final response has no text.</summary>
    public const string EmptyReplyNudge = "ענה עכשיו במשפט אחד או שניים.";

    public static async Task<string> RunAsync(IToolConversation conversation, IReadOnlyList<IAgentTool> tools,
        List<ToolCallRecord> calls, ILogger? log, CancellationToken ct)
    {
        var text = await LoopAsync(conversation, tools, calls, log, ct);
        if (text.Trim().Length > 0) return text;
        // The model sometimes answers with no text block at all. One retry, tools off so it must speak; not a loop round.
        log?.LogWarning("turn: empty reply, retrying once");
        ct.ThrowIfCancellationRequested();
        conversation.AddUserText(EmptyReplyNudge);
        ModelStep retry;
        using (TurnActivity.Enter("llm")) retry = await conversation.NextAsync(false, ct);
        UsageScope.Record(retry.Usage);
        RecordSearches(retry, calls, log);
        return retry.Text;
    }

    private static async Task<string> LoopAsync(IToolConversation conversation, IReadOnlyList<IAgentTool> tools,
        List<ToolCallRecord> calls, ILogger? log, CancellationToken ct)
    {
        for (var round = 0; round < MaxRounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            var step = await CallAsync(conversation, tools.Count > 0, calls, log, ct);
            if (step.ToolUses.Count == 0 || tools.Count == 0) return step.Text;

            var results = new List<(string, ToolResult)>();
            foreach (var use in step.ToolUses)
            {
                ct.ThrowIfCancellationRequested();
                results.Add((use.Id, await RunOneAsync(use, tools, calls, log, ct)));
            }
            conversation.AddToolResults(step, results);
        }
        ct.ThrowIfCancellationRequested();
        log?.LogWarning("tools: round limit {Max} reached, asking for a final answer without tools", MaxRounds);
        ModelStep last;
        using (TurnActivity.Enter("llm")) last = await conversation.NextAsync(false, ct);
        UsageScope.Record(last.Usage);
        RecordSearches(last, calls, log);
        return last.Text;
    }

    /// <summary>One model call; while the reply is a pause_turn, appends it and calls again (at most <see cref="MaxPauseContinuations"/> times). Past the cap the last reply stands.</summary>
    private static async Task<ModelStep> CallAsync(IToolConversation conversation, bool withTools, List<ToolCallRecord> calls, ILogger? log, CancellationToken ct)
    {
        ModelStep step;
        using (TurnActivity.Enter("llm")) step = await conversation.NextAsync(withTools, ct);
        UsageScope.Record(step.Usage);
        RecordSearches(step, calls, log);
        for (var n = 1; step.Paused && n <= MaxPauseContinuations; n++)
        {
            log?.LogInformation("llm: pause_turn, continuing ({N}/{Max})", n, MaxPauseContinuations);
            ct.ThrowIfCancellationRequested();
            conversation.AddAssistantContent(step);
            using (TurnActivity.Enter("llm")) step = await conversation.NextAsync(withTools, ct);
            UsageScope.Record(step.Usage);
            RecordSearches(step, calls, log);
        }
        return step;
    }

    /// <summary>Server-side searches show in the turn record like tool calls; one log line each.</summary>
    private static void RecordSearches(ModelStep step, List<ToolCallRecord> calls, ILogger? log)
    {
        if (step.Searches is not { Count: > 0 } searches) return;
        foreach (var s in searches)
        {
            calls.Add(s);
            string query;
            try { using var d = JsonDocument.Parse(s.Input); query = d.RootElement.TryGetProperty("query", out var q) ? q.GetString() ?? "" : ""; }
            catch (JsonException) { query = ""; }
            log?.LogInformation("search: \"{Query}\"", query);
        }
    }

    private static async Task<ToolResult> RunOneAsync(ToolUseRequest use, IReadOnlyList<IAgentTool> tools,
        List<ToolCallRecord> calls, ILogger? log, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ToolResult result;
        using var activity = TurnActivity.Enter("tool", use.Name);
        var tool = tools.FirstOrDefault(t => t.Name == use.Name);
        if (tool is null) result = new ToolResult($"error: unknown tool {use.Name}");
        else
        {
            try
            {
                if (tool is IBackgroundTool bg && bg.CanPromote(use.Input) && JobContext.Current is { } jobs)
                    result = await jobs.Jobs.RunAsync(bg, use.Input, jobs.NoTts, ct);
                else
                result = tool is IRichAgentTool rich
                    ? await rich.RunRichAsync(use.Input, ct)
                    : new ToolResult(await tool.RunAsync(use.Input, ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { result = new ToolResult($"error: {e.GetType().Name}: {e.Message}"); }
        }
        var input = Compact(use.Input);
        var text = result.Text;
        var imageBytes = result.Image?.Data.Length ?? 0;
        var shown = result.RecordText ?? text;
        calls.Add(new ToolCallRecord(use.Name, input, sw.ElapsedMilliseconds, text.Length, shown.Length <= 80 ? shown : shown[..80], imageBytes));
        log?.LogInformation("tool: {Name} {Input} -> {Chars} chars, {ImageBytes} image bytes in {Ms} ms", use.Name, input, text.Length, imageBytes, sw.ElapsedMilliseconds);
        return result;
    }

    internal static string Compact(JsonElement input)
    {
        var s = input.ValueKind == JsonValueKind.Undefined ? "" : input.GetRawText();
        return s.Length <= 200 ? s : s[..200];
    }
}
