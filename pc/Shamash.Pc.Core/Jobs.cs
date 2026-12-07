using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>The job machinery of the turn that is running (an AsyncLocal, like <see cref="UsageScope"/>); tools run by <see cref="ToolLoop"/> outside a turn are never promoted.</summary>
public sealed record JobContext(JobManager Jobs, bool NoTts)
{
    private static readonly AsyncLocal<JobContext?> Slot = new();
    public static JobContext? Current => Slot.Value;
    public static void Begin(JobManager jobs, bool noTts) => Slot.Value = new JobContext(jobs, noTts);
}

/// <summary>A promoted job that has finished; handed to the pipeline, which tells the model and the phone.</summary>
public sealed record FinishedJob(int Id, string Tool, string Input, string Result, TimeSpan Elapsed, bool NoTts);

/// <summary>
/// Runs promotable tools. A call that has not finished after <see cref="PromoteAfter"/> becomes a background job: the
/// caller gets "still running as job N; ..." at once and the work goes on, independent of the turn. A second call
/// with the same tool and input while the first job runs does not start anything: "job N still running".
/// </summary>
public sealed class JobManager(TimeProvider clock, TimeSpan promoteAfter, ILogger? log, Func<FinishedJob, Task> onFinished)
{
    public const int DefaultPromoteSeconds = 15;

    private sealed record Running(int Id, string Key, string Tool, CancellationTokenSource Cts, bool MustFinish);

    private readonly object _lock = new();
    private readonly List<Running> _running = [];
    private readonly List<Task> _handlers = [];
    private int _next;

    public TimeSpan PromoteAfter => promoteAfter;

    public static TimeSpan PromoteAfterFromEnvironment() =>
        TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("SHAMASH_JOB_PROMOTE_SECONDS"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : DefaultPromoteSeconds);

    public int RunningCount { get { lock (_lock) return _running.Count; } }

    /// <summary>Waits until every promoted job and its finish handler (history, notify) is done. For tests and shutdown.</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (_lock) { _handlers.RemoveAll(t => t.IsCompleted); pending = [.. _handlers]; }
            if (pending.Length == 0) return;
            await Task.WhenAll(pending);
        }
    }

    /// <summary>Service stop: cancels jobs that may be cut short (a MustFinish job keeps going until the process ends).</summary>
    public void CancelAll()
    {
        lock (_lock) foreach (var j in _running.Where(j => !j.MustFinish)) j.Cts.Cancel();
    }

    public static string PromotedText(int id) => $"still running as job {id}; tell him you will report back";

    public async Task<ToolResult> RunAsync(IBackgroundTool tool, JsonElement input, bool noTts, CancellationToken turnCt)
    {
        var inputText = input.ValueKind == JsonValueKind.Undefined ? "" : input.GetRawText();
        var key = tool.Name + "|" + inputText;
        lock (_lock)
        {
            if (_running.FirstOrDefault(j => j.Key == key) is { } dup)
            {
                log?.LogInformation("job {Id}: {Tool} asked again while running, not started twice", dup.Id, dup.Tool);
                return new ToolResult($"job {dup.Id} still running");
            }
        }

        var cts = new CancellationTokenSource();
        var startedAt = clock.GetTimestamp();
        var data = input.ValueKind == JsonValueKind.Undefined ? input : input.Clone();
        var work = Task.Run(() => ExecuteAsync(tool, data, cts.Token));
        // A turn that ends (phone gone, cancel) before promotion stops a read-only tool; a MustFinish tool is detached instead.
        var reg = turnCt.Register(() => { if (!tool.MustFinish) cts.Cancel(); });
        var delay = Task.Delay(promoteAfter, clock, turnCt);
        var first = await Task.WhenAny(work, delay);
        if (first == work)
        {
            reg.Dispose();
            var text = await work;
            cts.Dispose();
            return new ToolResult(text);
        }
        if (turnCt.IsCancellationRequested)
        {
            reg.Dispose();
            if (tool.MustFinish) Promote(tool, key, inputText, cts, work, startedAt, noTts, announce: false);
            else
            {
                try { await work; } catch (Exception) { }
                cts.Dispose();
            }
            turnCt.ThrowIfCancellationRequested();
        }
        reg.Dispose();
        var id = Promote(tool, key, inputText, cts, work, startedAt, noTts, announce: true);
        return new ToolResult(PromotedText(id), RecordText: $"promoted to job {id}");
    }

    private static async Task<string> ExecuteAsync(IBackgroundTool tool, JsonElement input, CancellationToken ct)
    {
        try
        {
            return tool is IRichAgentTool rich ? (await rich.RunRichAsync(input, ct)).Text : await tool.RunAsync(input, ct);
        }
        catch (OperationCanceledException) { return "error: cancelled"; }
        catch (Exception e) { return $"error: {e.GetType().Name}: {e.Message}"; }
    }

    private int Promote(IBackgroundTool tool, string key, string inputText, CancellationTokenSource cts, Task<string> work, long startedAt, bool noTts, bool announce)
    {
        int id;
        lock (_lock)
        {
            id = ++_next;
            _running.Add(new Running(id, key, tool.Name, cts, tool.MustFinish));
        }
        var shortInput = inputText.Length <= 200 ? inputText : inputText[..200];
        log?.LogInformation("job {Id}: {Tool} {Input} {How} after {Seconds} s", id, tool.Name, shortInput,
            announce ? "promoted" : "detached (turn cancelled)", (int)promoteAfter.TotalSeconds);
        var handler = Task.Run(async () =>
        {
            var result = await work;
            var elapsed = clock.GetElapsedTime(startedAt);
            lock (_lock) _running.RemoveAll(j => j.Id == id);
            cts.Dispose();
            log?.LogInformation("job {Id}: done in {Seconds} s", id, (long)Math.Round(elapsed.TotalSeconds));
            try { await onFinished(new FinishedJob(id, tool.Name, shortInput, result, elapsed, noTts)); }
            catch (Exception e) { log?.LogWarning("job {Id}: finish handling failed: {Type}: {Message}", id, e.GetType().Name, e.Message); }
        });
        lock (_lock) _handlers.Add(handler);
        return id;
    }
}

/// <summary>
/// Spoken results waiting for the phone. A notify stays here until the phone acks it (docs/link-protocol.md, "Notify"):
/// listeners (phone sockets in listen mode) get every pending notify when they connect and every new one as it is queued.
/// In memory only; at most <see cref="Capacity"/> are kept, the oldest are dropped.
/// </summary>
public sealed class NotifyHub(ILogger? log = null)
{
    public const int Capacity = 20;
    public const int SampleRate = 16000;

    public sealed record Pending(int Id, int JobId, string Text, byte[]? Audio);

    private sealed class Listener(ITurnSender sender)
    {
        public readonly ITurnSender Sender = sender;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly HashSet<int> Sent = [];
        public volatile bool Dead;
    }

    private readonly object _lock = new();
    private readonly List<Pending> _pending = [];
    private readonly List<Listener> _listeners = [];
    private int _next;

    public int PendingCount { get { lock (_lock) return _pending.Count; } }
    public int ListenerCount { get { lock (_lock) return _listeners.Count; } }
    public IReadOnlyList<Pending> PendingSnapshot() { lock (_lock) return [.. _pending]; }

    /// <summary>Queues a notify and offers it to the connected listeners; returns its id.</summary>
    public int Enqueue(int jobId, string text, byte[]? audio)
    {
        Pending p;
        Listener[] now;
        lock (_lock)
        {
            p = new Pending(++_next, jobId, text, audio);
            _pending.Add(p);
            if (_pending.Count > Capacity) _pending.RemoveRange(0, _pending.Count - Capacity);
            now = [.. _listeners];
        }
        log?.LogInformation("notify {Id}: queued for job {Job}, {Listeners} listener(s)", p.Id, jobId, now.Length);
        foreach (var l in now) _ = DeliverAsync(l, p);
        return p.Id;
    }

    /// <summary>A phone connected in listen mode: it gets every pending notify at once. Dispose when the socket ends.</summary>
    public IDisposable Subscribe(ITurnSender sender)
    {
        var l = new Listener(sender);
        Pending[] backlog;
        lock (_lock) { _listeners.Add(l); backlog = [.. _pending]; }
        log?.LogInformation("notify: listener connected, {Count} pending", backlog.Length);
        _ = Task.Run(async () => { foreach (var p in backlog) await DeliverAsync(l, p); });
        return new Sub(this, l);
    }

    /// <summary>Test aid (link message "reset"): forgets every pending notify.</summary>
    public void Clear() { lock (_lock) _pending.Clear(); }

    /// <summary>The phone played (or dismissed) a notify. Unknown ids are ignored (a repeated ack).</summary>
    public bool Ack(int id)
    {
        bool removed;
        lock (_lock) removed = _pending.RemoveAll(p => p.Id == id) > 0;
        if (removed) log?.LogInformation("notify {Id}: delivered (acked by the phone)", id);
        return removed;
    }

    public static string Frame(Pending p)
    {
        var o = new JsonObject { ["type"] = "notify", ["id"] = p.Id, ["jobId"] = p.JobId, ["text"] = p.Text };
        if (p.Audio is { Length: > 0 } a) { o["sampleRate"] = SampleRate; o["audio"] = Convert.ToBase64String(a); }
        return o.ToJsonString(TurnJson.Options);
    }

    private async Task DeliverAsync(Listener l, Pending p)
    {
        await l.Gate.WaitAsync();
        try
        {
            if (l.Dead || !l.Sent.Add(p.Id)) return;
            lock (_lock) if (!_pending.Contains(p)) return; // acked meanwhile
            await l.Sender.SendTextAsync(Frame(p), CancellationToken.None);
            log?.LogInformation("notify {Id}: sent to the phone", p.Id);
        }
        catch (Exception e)
        {
            l.Dead = true;
            log?.LogInformation("notify {Id}: send failed, kept for the next connection: {Message}", p.Id, e.Message);
        }
        finally { l.Gate.Release(); }
    }

    private sealed class Sub(NotifyHub hub, Listener l) : IDisposable
    {
        public void Dispose()
        {
            l.Dead = true;
            lock (hub._lock) hub._listeners.Remove(l);
        }
    }
}
