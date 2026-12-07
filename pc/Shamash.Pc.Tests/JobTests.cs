using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Shamash.Pc.Tests;

public class JobTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private sealed class SlowTool(FakeClock clock, int seconds, bool mustFinish = false, string result = "found 12 duplicates") : IBackgroundTool
    {
        public int Starts;
        public int Completed;
        public bool Cancelled;
        public bool MustFinish => mustFinish;
        public string Name => "slow_tool";
        public string Description => "";
        public string InputSchema => "{}";
        public async Task<string> RunAsync(JsonElement input, CancellationToken ct)
        {
            Interlocked.Increment(ref Starts);
            try { await Task.Delay(TimeSpan.FromSeconds(seconds), clock, ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
            Interlocked.Increment(ref Completed);
            return result;
        }
    }

    private sealed class Rig
    {
        public readonly FakeClock Clock = new();
        public readonly List<FinishedJob> Finished = [];
        public readonly JobManager Jobs;
        public Rig(int promoteSeconds = 15) =>
            Jobs = new JobManager(Clock, TimeSpan.FromSeconds(promoteSeconds), null, j => { lock (Finished) Finished.Add(j); return Task.CompletedTask; });
    }

    [Fact]
    public async Task ToolUnderThreshold_ReturnsItsResult_NoJob()
    {
        var rig = new Rig();
        var tool = new SlowTool(rig.Clock, 5);
        var run = rig.Jobs.RunAsync(tool, Json("{}"), false, default);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(6));
        var r = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("found 12 duplicates", r.Text);
        Assert.Null(r.RecordText);
        Assert.Equal(0, rig.Jobs.RunningCount);
        Assert.Empty(rig.Finished);
    }

    [Fact]
    public async Task ToolOverThreshold_IsPromotedAtFifteenSeconds_AndKeepsRunning()
    {
        var rig = new Rig();
        var tool = new SlowTool(rig.Clock, 40);
        var run = rig.Jobs.RunAsync(tool, Json("""{"folder":"a"}"""), false, default);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(14));
        Assert.False(run.IsCompleted);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(2));
        var r = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("still running as job 1; tell him you will report back", r.Text);
        Assert.Equal("promoted to job 1", r.RecordText);
        Assert.Equal(1, rig.Jobs.RunningCount);
        Assert.Equal(0, tool.Completed);
        Assert.Empty(rig.Finished);

        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        await rig.Jobs.WhenIdleAsync();
        var f = Assert.Single(rig.Finished);
        Assert.Equal(1, f.Id);
        Assert.Equal("slow_tool", f.Tool);
        Assert.Equal("found 12 duplicates", f.Result);
        Assert.InRange(f.Elapsed.TotalSeconds, 39, 46);
        Assert.Equal(0, rig.Jobs.RunningCount);
    }

    [Fact]
    public async Task PromoteThreshold_IsConfigurable()
    {
        var rig = new Rig(promoteSeconds: 3);
        var run = rig.Jobs.RunAsync(new SlowTool(rig.Clock, 10), Json("{}"), false, default);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(4));
        Assert.StartsWith("still running as job", (await run.WaitAsync(TimeSpan.FromSeconds(5))).Text);
    }

    [Fact]
    public async Task SameToolAndArgs_WhileRunning_DoNotStartASecondJob()
    {
        var rig = new Rig();
        var tool = new SlowTool(rig.Clock, 60);
        var first = rig.Jobs.RunAsync(tool, Json("""{"folder":"a"}"""), false, default);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(16));
        await first;
        var again = await rig.Jobs.RunAsync(tool, Json("""{"folder":"a"}"""), false, default);
        Assert.Equal("job 1 still running", again.Text);
        Assert.Equal(1, tool.Starts);
        Assert.Equal(1, rig.Jobs.RunningCount);

        // other arguments are another ask
        var other = rig.Jobs.RunAsync(tool, Json("""{"folder":"b"}"""), false, default);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(16));
        Assert.Equal("still running as job 2; tell him you will report back", (await other).Text);
        Assert.Equal(2, tool.Starts);
    }

    [Fact]
    public async Task SameAsk_AfterTheJobFinished_StartsAgain()
    {
        var rig = new Rig();
        var tool = new SlowTool(rig.Clock, 20);
        var first = rig.Jobs.RunAsync(tool, Json("{}"), false, default);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(25));
        await first;
        await rig.Jobs.WhenIdleAsync();
        var again = rig.Jobs.RunAsync(tool, Json("{}"), false, default);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(16));
        Assert.Equal("still running as job 2; tell him you will report back", (await again).Text);
        Assert.Equal(2, tool.Starts);
    }

    [Fact]
    public async Task TurnCancelledBeforePromotion_StopsAReadOnlyTool()
    {
        var rig = new Rig();
        var tool = new SlowTool(rig.Clock, 60);
        using var cts = new CancellationTokenSource();
        var run = rig.Jobs.RunAsync(tool, Json("{}"), false, cts.Token);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(tool.Cancelled);
        Assert.Equal(0, rig.Jobs.RunningCount);
        Assert.Empty(rig.Finished);
    }

    [Fact]
    public async Task TurnCancelledBeforePromotion_NeverLeavesAMustFinishToolPartial()
    {
        var rig = new Rig();
        var tool = new SlowTool(rig.Clock, 30, mustFinish: true, result: "applied plan p1");
        using var cts = new CancellationTokenSource();
        var run = rig.Jobs.RunAsync(tool, Json("{}"), false, cts.Token);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(tool.Cancelled);
        Assert.Equal(1, rig.Jobs.RunningCount); // detached, still running
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        await rig.Jobs.WhenIdleAsync();
        Assert.Equal(1, tool.Completed);
        Assert.Equal("applied plan p1", Assert.Single(rig.Finished).Result);
    }

    [Fact]
    public async Task PromotedMustFinishTool_IsNotCancelledByALaterTurnCancel()
    {
        var rig = new Rig();
        var tool = new SlowTool(rig.Clock, 40, mustFinish: true);
        using var cts = new CancellationTokenSource();
        var run = rig.Jobs.RunAsync(tool, Json("{}"), false, cts.Token);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(16));
        await run;
        cts.Cancel();
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        await rig.Jobs.WhenIdleAsync();
        Assert.False(tool.Cancelled);
        Assert.Single(rig.Finished);
    }

    [Fact]
    public async Task ThrowingTool_BecomesAnErrorResult_AndStillFinishes()
    {
        var rig = new Rig();
        var run = rig.Jobs.RunAsync(new ThrowingTool(rig.Clock), Json("{}"), false, default);
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(16));
        await run;
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(10));
        await rig.Jobs.WhenIdleAsync();
        Assert.StartsWith("error: InvalidOperationException", Assert.Single(rig.Finished).Result);
    }

    private sealed class ThrowingTool(FakeClock clock) : IBackgroundTool
    {
        public string Name => "boom";
        public string Description => "";
        public string InputSchema => "{}";
        public async Task<string> RunAsync(JsonElement input, CancellationToken ct) { await Task.Delay(TimeSpan.FromSeconds(20), clock, ct); throw new InvalidOperationException("nope"); }
    }

    // ---- through the pipeline ----

    private sealed class ListSender : ITurnSender
    {
        public readonly List<string> Texts = [];
        public Task SendTextAsync(string json, CancellationToken ct) { lock (Texts) Texts.Add(json); return Task.CompletedTask; }
        public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;
        public List<JsonElement> Messages(string type) { lock (Texts) return Texts.Select(Json).Where(m => m.GetProperty("type").GetString() == type).ToList(); }
    }

    private sealed class Stt(string text = "תסדר לי את התיקייה") : ISpeechToText { public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct) => Task.FromResult(text); }

    private sealed class Tts : ITextToSpeech
    {
        public int Calls;
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(string text, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            await Task.Yield();
            yield return new byte[640];
        }
    }

    /// <summary>Round 1: call slow_tool. Round 2: reply with the tool result's first word. Summaries answer "סיימתי: ..." and remember what they saw.</summary>
    private sealed class Llm(FakeClock clock, IBackgroundTool tool) : IToolReplyModel, IJobSummaryModel
    {
        public readonly List<string> ToolResultsSeen = [];
        public readonly List<(int HistoryCount, string Note)> Summaries = [];
        public bool ThrowOnSummary;
        public bool UseTool = true;

        public Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, CancellationToken ct) => ReplyAsync(history, userText, [], ct);
        public Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, List<ToolCallRecord> toolCalls, CancellationToken ct) =>
            ToolLoop.RunAsync(new Conv(this), [tool], toolCalls, null, ct);

        public Task<string> SummarizeAsync(IReadOnlyList<ChatTurn> history, string note, CancellationToken ct)
        {
            Summaries.Add((history.Count, note));
            if (ThrowOnSummary) throw new StageException("llm", "boom");
            return Task.FromResult("סיימתי: מצאתי 12 כפילויות");
        }

        private sealed class Conv(Llm owner) : IToolConversation
        {
            private int _n;
            public Task<ModelStep> NextAsync(bool withTools, CancellationToken ct) =>
                Task.FromResult(_n++ == 0 && owner.UseTool
                    ? new ModelStep("", [new ToolUseRequest("t1", "slow_tool", Json("""{"folder":"Documents/x"}"""))])
                    : new ModelStep("אני עדיין עובד על זה ואדווח", []));
            public void AddToolResults(ModelStep step, IReadOnlyList<(string Id, ToolResult Result)> results) =>
                owner.ToolResultsSeen.AddRange(results.Select(r => r.Result.Text));
        }
    }

    private sealed class PipeRig
    {
        public readonly FakeClock Clock = new();
        public readonly SlowTool Tool;
        public readonly Llm Model;
        public readonly Tts Speech = new();
        public readonly List<HomeTurn> Records = [];
        public readonly TurnPipeline Pipe;
        public PipeRig(int toolSeconds = 40, bool mustFinish = false)
        {
            Tool = new SlowTool(Clock, toolSeconds, mustFinish);
            Model = new Llm(Clock, Tool);
            Pipe = new TurnPipeline(new Stt(), Model, Speech, NullLogger.Instance, clock: Clock, jobPromoteAfter: TimeSpan.FromSeconds(15))
            { JobRecordSink = r => { lock (Records) Records.Add(r); } };
        }

        public async Task<(TurnResult Result, ListSender Sender)> TurnAsync(int advanceSeconds = 17)
        {
            var s = new ListSender();
            var run = Pipe.RunAsync(new byte[32000], 16000, s, CancellationToken.None);
            for (var i = 0; i < advanceSeconds && !run.IsCompleted; i++) await Clock.AdvanceAsync(TimeSpan.FromSeconds(1));
            return (await run.WaitAsync(TimeSpan.FromSeconds(10)), s);
        }
    }

    [Fact]
    public async Task Turn_WithLongTool_EndsNormallyAfterPromotion_ModelToldItIsAJob()
    {
        var rig = new PipeRig();
        var (r, s) = await rig.TurnAsync();
        Assert.True(r.Done);
        Assert.Equal(["still running as job 1; tell him you will report back"], rig.Model.ToolResultsSeen);
        var call = Assert.Single(r.ToolCalls);
        Assert.Equal("slow_tool", call.Name);
        Assert.Equal("promoted to job 1", call.ResultPrefix);
        Assert.Equal("אני עדיין עובד על זה ואדווח", r.Reply);
        Assert.Single(s.Messages("reply"));
        Assert.Single(s.Messages("done"));
        Assert.Equal(1, rig.Speech.Calls); // the reply was spoken, the job is still running
        Assert.Equal(1, rig.Pipe.Jobs.RunningCount);
        Assert.Equal(2, rig.Pipe.HistorySnapshot().Count);
    }

    [Fact]
    public async Task JobCompletion_AppendsResultAndSummaryToHistory_AndQueuesANotify()
    {
        var rig = new PipeRig();
        await rig.TurnAsync();
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        await rig.Pipe.Jobs.WhenIdleAsync();

        var h = rig.Pipe.HistorySnapshot();
        Assert.Equal(4, h.Count);
        Assert.Equal(["user", "assistant", "user", "assistant"], h.Select(t => t.Role));
        Assert.Contains("[הודעת מערכת", h[2].Text);
        Assert.Contains("found 12 duplicates", h[2].Text);
        Assert.Contains("מספר 1", h[2].Text);
        Assert.Equal("סיימתי: מצאתי 12 כפילויות", h[3].Text);
        var summary = Assert.Single(rig.Model.Summaries);
        Assert.Equal(2, summary.HistoryCount); // same conversation, before the note
        var n = Assert.Single(rig.Pipe.Notifications.PendingSnapshot());
        Assert.Equal("סיימתי: מצאתי 12 כפילויות", n.Text);
        Assert.Equal(1, n.JobId);
        Assert.NotNull(n.Audio);
        Assert.Equal(2, rig.Speech.Calls);
        var rec = Assert.Single(rig.Records);
        Assert.EndsWith("-job1", rec.TurnId);
        using var d = JsonDocument.Parse(rec.Json);
        Assert.Equal("job", d.RootElement.GetProperty("kind").GetString());
        Assert.Equal("סיימתי: מצאתי 12 כפילויות", d.RootElement.GetProperty("reply").GetString());
        Assert.Equal("slow_tool", d.RootElement.GetProperty("job").GetProperty("tool").GetString());
    }

    [Fact]
    public async Task JobCompletion_WhenSummaryFails_StillNotifiesWithTheFixedSentence()
    {
        var rig = new PipeRig();
        rig.Model.ThrowOnSummary = true;
        await rig.TurnAsync();
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        await rig.Pipe.Jobs.WhenIdleAsync();
        Assert.Equal(TurnPipeline.FallbackNotify, Assert.Single(rig.Pipe.Notifications.PendingSnapshot()).Text);
    }

    [Fact]
    public async Task NoTtsTextTurn_SkipsTheNotifyAudioToo()
    {
        var rig = new PipeRig();
        var pipe = new TurnPipeline(new Stt(), rig.Model, rig.Speech, NullLogger.Instance, allowTextTurns: true, clock: rig.Clock, jobPromoteAfter: TimeSpan.FromSeconds(15)) { JobRecordSink = _ => { } };
        var run = pipe.RunAsync([], 16000, new ListSender(), default, "x", noTts: true);
        for (var i = 0; i < 17 && !run.IsCompleted; i++) await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await run;
        await rig.Clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        await pipe.Jobs.WhenIdleAsync();
        Assert.Null(Assert.Single(pipe.Notifications.PendingSnapshot()).Audio);
        Assert.Equal(0, rig.Speech.Calls);
    }

    [Fact]
    public async Task JobFinishingDuringAnotherTurn_WaitsForThatTurnBeforeTouchingHistory()
    {
        var clock = new FakeClock();
        var tool = new SlowTool(clock, 20);
        var model = new Llm(clock, tool);
        var stt = new SwitchStt(clock);
        var pipe = new TurnPipeline(stt, model, new Tts(), NullLogger.Instance, clock: clock, jobPromoteAfter: TimeSpan.FromSeconds(15)) { JobRecordSink = _ => { } };
        var first = pipe.RunAsync(new byte[32000], 16000, new ListSender(), default);
        for (var i = 0; i < 17 && !first.IsCompleted; i++) await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await first;                                              // job 1 promoted at 15 s, ends at 20 s
        stt.Slow = true;
        model.UseTool = false;
        var second = pipe.RunAsync(new byte[32000], 16000, new ListSender(), default);  // 10 s of speech-to-text
        await clock.AdvanceAsync(TimeSpan.FromSeconds(6));        // the job is done now, the second turn is still running
        Assert.Equal(2, pipe.HistorySnapshot().Count);
        Assert.Empty(pipe.Notifications.PendingSnapshot());
        await clock.AdvanceAsync(TimeSpan.FromSeconds(10));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await pipe.Jobs.WhenIdleAsync();
        var h = pipe.HistorySnapshot();
        Assert.Equal(6, h.Count);
        Assert.Equal("שאלה", h[2].Text);                 // the turn first,
        Assert.Contains("[הודעת מערכת", h[4].Text);      // then the job note
        Assert.Single(pipe.Notifications.PendingSnapshot());
    }

    private sealed class SwitchStt(FakeClock clock) : ISpeechToText
    {
        public bool Slow;
        public async Task<string> TranscribeAsync(byte[] wav, CancellationToken ct)
        {
            if (!Slow) return "תסדר";
            await Task.Delay(TimeSpan.FromSeconds(10), clock, ct);
            return "שאלה";
        }
    }

    // ---- the notify hub ----

    private sealed class CapturingSender : ITurnSender
    {
        public readonly List<JsonElement> Sent = [];
        public bool Fail;
        public Task SendTextAsync(string json, CancellationToken ct)
        {
            if (Fail) throw new IOException("gone");
            lock (Sent) Sent.Add(Json(json));
            return Task.CompletedTask;
        }
        public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;
        public async Task<int> WaitForAsync(int count)
        {
            for (var i = 0; i < 200; i++) { lock (Sent) if (Sent.Count >= count) return Sent.Count; await Task.Delay(10); }
            lock (Sent) return Sent.Count;
        }
    }

    [Fact]
    public async Task Notify_QueuedWhileNoPhoneIsConnected_IsSentWhenOneConnects()
    {
        var hub = new NotifyHub();
        var id = hub.Enqueue(3, "סיימתי: מצאתי 12 כפילויות", [1, 2, 3, 4]);
        Assert.Equal(1, hub.PendingCount);
        var phone = new CapturingSender();
        using var sub = hub.Subscribe(phone);
        Assert.Equal(1, await phone.WaitForAsync(1));
        var m = phone.Sent[0];
        Assert.Equal("notify", m.GetProperty("type").GetString());
        Assert.Equal(id, m.GetProperty("id").GetInt32());
        Assert.Equal(3, m.GetProperty("jobId").GetInt32());
        Assert.Equal("סיימתי: מצאתי 12 כפילויות", m.GetProperty("text").GetString());
        Assert.Equal(16000, m.GetProperty("sampleRate").GetInt32());
        Assert.Equal([1, 2, 3, 4], Convert.FromBase64String(m.GetProperty("audio").GetString()!));
        Assert.Equal(1, hub.PendingCount); // not acked yet
    }

    [Fact]
    public async Task Notify_ConnectedPhone_GetsNewNotifyAtOnce_WithoutAudioFieldWhenThereIsNone()
    {
        var hub = new NotifyHub();
        var phone = new CapturingSender();
        using var sub = hub.Subscribe(phone);
        hub.Enqueue(1, "סיימתי", null);
        Assert.Equal(1, await phone.WaitForAsync(1));
        Assert.False(phone.Sent[0].TryGetProperty("audio", out _));
    }

    [Fact]
    public async Task Notify_Ack_RemovesIt_AndAnUnackedOneIsResentOnTheNextConnection()
    {
        var hub = new NotifyHub();
        var a = hub.Enqueue(1, "אחד", null);
        var b = hub.Enqueue(2, "שניים", null);
        var p1 = new CapturingSender();
        using (hub.Subscribe(p1))
        {
            Assert.Equal(2, await p1.WaitForAsync(2));
            Assert.True(hub.Ack(a));
            Assert.False(hub.Ack(a)); // a repeated ack is harmless
        }
        Assert.Equal(1, hub.PendingCount);
        var p2 = new CapturingSender();
        using var sub2 = hub.Subscribe(p2);
        Assert.Equal(1, await p2.WaitForAsync(1));
        Assert.Equal(b, p2.Sent[0].GetProperty("id").GetInt32());
        await Task.Delay(50);
        Assert.Single(p2.Sent); // sent once per connection
    }

    [Fact]
    public async Task Notify_FailedSend_KeepsItForLater()
    {
        var hub = new NotifyHub();
        var broken = new CapturingSender { Fail = true };
        using (hub.Subscribe(broken)) { hub.Enqueue(1, "x", null); await Task.Delay(100); }
        Assert.Equal(1, hub.PendingCount);
        var ok = new CapturingSender();
        using var sub = hub.Subscribe(ok);
        Assert.Equal(1, await ok.WaitForAsync(1));
    }

    [Fact]
    public void Notify_Clear_ForgetsPending()
    {
        var hub = new NotifyHub();
        hub.Enqueue(1, "x", null);
        hub.Clear();
        Assert.Equal(0, hub.PendingCount);
    }

    [Fact]
    public void Notify_QueueIsCapped_OldestDropped()
    {
        var hub = new NotifyHub();
        for (var i = 0; i < NotifyHub.Capacity + 5; i++) hub.Enqueue(i, "t" + i, null);
        Assert.Equal(NotifyHub.Capacity, hub.PendingCount);
        Assert.Equal("t5", hub.PendingSnapshot()[0].Text);
    }

    // ---- over the wss link ----

    [Fact]
    public async Task ListenSocket_ReceivesPendingNotify_AndAckClearsIt()
    {
        var pipe = new TurnPipeline(new Stt(), new EchoReplyModel(), new Tts(), NullLogger.Instance);
        pipe.Notifications.Enqueue(7, "סיימתי: הכול בסדר", null);
        await using var kit = new LinkKit(pipe);
        await kit.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var ws = await kit.ConnectAsync(cts.Token);
        await kit.SendTokenAsync(ws, """{"type":"hello","mode":"listen","device":"test"}""", cts.Token);
        var buf = new byte[1 << 16];
        var r = await ws.ReceiveAsync(buf, cts.Token);
        using var msg = JsonDocument.Parse(buf.AsMemory(0, r.Count));
        Assert.Equal("notify", msg.RootElement.GetProperty("type").GetString());
        var id = msg.RootElement.GetProperty("id").GetInt32();
        await LinkKit.SendAsync(ws, $"{{\"type\":\"notify_ack\",\"id\":{id}}}", cts.Token);
        for (var i = 0; i < 100 && pipe.Notifications.PendingCount > 0; i++) await Task.Delay(20);
        Assert.Equal(0, pipe.Notifications.PendingCount);

        // a notify queued later arrives on the open socket
        pipe.Notifications.Enqueue(8, "עוד אחד", null);
        r = await ws.ReceiveAsync(buf, cts.Token);
        using var second = JsonDocument.Parse(buf.AsMemory(0, r.Count));
        Assert.Equal("עוד אחד", second.RootElement.GetProperty("text").GetString());
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
        await kit.Server.StopAsync();
    }

    [Fact]
    public async Task ListenSocket_WithABadToken_IsRefused()
    {
        var pipe = new TurnPipeline(new Stt(), new EchoReplyModel(), new Tts(), NullLogger.Instance);
        pipe.Notifications.Enqueue(1, "secret", null);
        await using var kit = new LinkKit(pipe);
        await kit.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var ws = await kit.ConnectAsync(cts.Token);
        await LinkKit.SendAsync(ws, LinkKit.WithToken("""{"type":"hello","mode":"listen"}""", "wrong"), cts.Token);
        var buf = new byte[4096];
        var r = await ws.ReceiveAsync(buf, cts.Token);
        Assert.Contains("bad token", Encoding.UTF8.GetString(buf, 0, r.Count));
        Assert.Equal(1, pipe.Notifications.PendingCount);
    }

    [Fact]
    public void WaitForTest_SyncTrue_StaysInTheForeground()
    {
        var t = new WaitForTestTool();
        Assert.True(t.CanPromote(Json("""{"seconds":40}""")));
        Assert.True(t.CanPromote(Json("""{"seconds":40,"sync":false}""")));
        Assert.False(t.CanPromote(Json("""{"seconds":70,"sync":true}""")));
        Assert.Contains("\"sync\"", t.InputSchema);
    }

    [Fact]
    public async Task ToolLoop_RunsASyncWaitForTestInTheForeground_EvenPastTheThreshold()
    {
        var clock = new FakeClock();
        var jobs = new JobManager(clock, TimeSpan.FromSeconds(15), null, _ => Task.CompletedTask);
        JobContext.Begin(jobs, false);
        var calls = new List<ToolCallRecord>();
        var conv = new OnceConv("wait_for_test", """{"seconds":20,"sync":true}""");
        var run = ToolLoop.RunAsync(conv, [new WaitForTestTool(clock)], calls, null, CancellationToken.None);
        for (var i = 0; i < 22 && !run.IsCompleted; i++) await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("waited 20 s", Assert.Single(calls).ResultPrefix);
        Assert.Equal(0, jobs.RunningCount);
    }

    private sealed class OnceConv(string tool, string input) : IToolConversation
    {
        private int _n;
        public Task<ModelStep> NextAsync(bool withTools, CancellationToken ct) =>
            Task.FromResult(_n++ == 0 ? new ModelStep("", [new ToolUseRequest("t", tool, Json(input))]) : new ModelStep("בסדר", []));
        public void AddToolResults(ModelStep step, IReadOnlyList<(string Id, ToolResult Result)> results) { }
    }

    // ---- settings and tool registration ----

    [Theory]
    [InlineData(null, 15)]
    [InlineData("3", 3)]
    [InlineData("0", 15)]
    [InlineData("abc", 15)]
    public void Settings_JobPromoteSeconds_FromEnvironment(string? env, int expected)
    {
        var s = ShamashSettings.Load(k => k == "SHAMASH_JOB_PROMOTE_SECONDS" ? env : null, []);
        Assert.Equal(expected, s.JobPromoteSeconds);
    }

    [Fact]
    public void Settings_JobPromoteSeconds_FromConfigFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "shamash-jp-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """{"jobPromoteSeconds": 4}""");
        try { Assert.Equal(4, ShamashSettings.Load(_ => null, [path]).JobPromoteSeconds); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void OnlyTheLongCapableToolsArePromotable_AndOnlyMovingOnesMustFinish()
    {
        var tools = TurnPipeline.BuildTools(new ShamashSettings(null, null, "echo", "v", "m") { AllowTextTurns = true });
        var promotable = tools.OfType<IBackgroundTool>().ToDictionary(t => t.Name, t => t.MustFinish);
        Assert.Equal(["apply_plan", "find_duplicates", "translate_document", "undo_plan", "wait_for_test"], promotable.Keys.Order().ToArray());
        Assert.True(promotable["apply_plan"]);
        Assert.True(promotable["undo_plan"]);
        Assert.False(promotable["find_duplicates"]);
        Assert.False(promotable["wait_for_test"]);
        // anything that asks a question or confirms a step stays synchronous
        Assert.DoesNotContain(tools.OfType<IBackgroundTool>(), t => t.Name.StartsWith("sort_folder") || t.Name.StartsWith("copy_paragraph") || t.Name.StartsWith("review_changes") || t.Name == "send_draft" || t.Name == "close_document");
    }

    [Fact]
    public void SystemPrompt_TellsTheModelWhatToSayForAPromotedJob()
    {
        Assert.Contains("still running as job", ClaudeReplyModel.SystemPrompt);
        Assert.Contains("job N still running", ClaudeReplyModel.SystemPrompt);
        Assert.Contains("הודעת מערכת", ClaudeReplyModel.SystemPrompt);
    }
}
