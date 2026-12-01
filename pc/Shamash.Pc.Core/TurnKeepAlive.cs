using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>
/// What the turn is doing right now ("llm" or "tool", and the tool's name), so the keep-alive ticker can tell the phone.
/// <see cref="Begin"/> installs one in an AsyncLocal (like <see cref="UsageScope"/>); <see cref="Enter"/> marks a stage
/// and restores the previous one on dispose. Outside a turn Enter does nothing.
/// </summary>
public sealed class TurnActivity
{
    private static readonly AsyncLocal<TurnActivity?> Current = new();
    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    private string _stage = "";
    private string _name = "";
    private long _since;

    private TurnActivity(TimeProvider clock) { _clock = clock; }

    public static TurnActivity Begin(TimeProvider clock) { var a = new TurnActivity(clock); Current.Value = a; return a; }

    /// <summary>Marks a stage; dispose to go back to the stage before it (its clock restarts).</summary>
    public static IDisposable Enter(string stage, string name = "") => Current.Value is { } a ? a.Set(stage, name) : NoScope.Instance;

    private Scope Set(string stage, string name)
    {
        lock (_lock)
        {
            var prev = (_stage, _name);
            _stage = stage; _name = name; _since = _clock.GetTimestamp();
            return new Scope(this, prev.Item1, prev.Item2);
        }
    }

    private void Restore(string stage, string name)
    {
        lock (_lock) { _stage = stage; _name = name; _since = _clock.GetTimestamp(); }
    }

    public (string Stage, string Name, long Ms)? Snapshot()
    {
        lock (_lock)
            return _stage.Length == 0 ? null : (_stage, _name, (long)_clock.GetElapsedTime(_since).TotalMilliseconds);
    }

    private sealed class Scope(TurnActivity a, string stage, string name) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) a.Restore(stage, name); }
    }

    private sealed class NoScope : IDisposable { public static readonly NoScope Instance = new(); public void Dispose() { } }
}

/// <summary>Sends one frame at a time, so the keep-alive text frame never lands inside the turn's own sends.</summary>
public sealed class SerializedSender(ITurnSender inner) : ITurnSender
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task SendTextAsync(string json, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await inner.SendTextAsync(json, ct); } finally { _gate.Release(); }
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await inner.SendBinaryAsync(data, ct); } finally { _gate.Release(); }
    }
}

/// <summary>
/// Every <see cref="Interval"/> while a tool or model call has been running for at least that long, sends
/// {"type":"working","stage":"tool"|"llm","name":"...","ms":N}. Stop it (and await) before the reply, done or error goes out.
/// </summary>
public sealed class KeepAliveTicker
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts;
    private readonly Task _task;

    private KeepAliveTicker(ITurnSender sender, TurnActivity activity, TimeProvider clock, ILogger? log, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _task = Task.Run(() => LoopAsync(sender, activity, clock, log, _cts.Token));
    }

    public static KeepAliveTicker Start(ITurnSender sender, TurnActivity activity, TimeProvider clock, ILogger? log, CancellationToken ct) =>
        new(sender, activity, clock, log, ct);

    private static async Task LoopAsync(ITurnSender sender, TurnActivity activity, TimeProvider clock, ILogger? log, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(Interval, clock, ct);
                if (activity.Snapshot() is not { } s || s.Ms < Interval.TotalMilliseconds) continue;
                await sender.SendTextAsync(TurnJson.Message("working", ("stage", s.Stage), ("name", s.Name), ("ms", s.Ms)), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { log?.LogDebug("turn: keep-alive stopped: {Message}", e.Message); }
    }

    /// <summary>Stops the ticker and waits for a send in flight; nothing is sent after this returns.</summary>
    public async Task StopAsync()
    {
        _cts.Cancel();
        await _task;
        _cts.Dispose();
    }
}
