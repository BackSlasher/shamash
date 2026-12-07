using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>
/// Whether the Windows Search index answers, as the owner's UI shows it (heartbeat <c>machine.indexOk</c>).
/// Null until the first probe ran, true when the index answered, false when the probe threw or returned false.
/// The probe is injected; the heartbeat only reads the cached value.
/// </summary>
public sealed class IndexHealth(Func<CancellationToken, bool> probe, ILogger log)
{
    private readonly object _lock = new();
    private bool? _ok;

    public bool? Ok { get { lock (_lock) return _ok; } }

    /// <summary>Runs the probe (an exception counts as failure) and stores the result.</summary>
    public bool? Check(CancellationToken ct = default)
    {
        bool ok;
        string? why = null;
        try { ok = probe(ct); if (!ok) why = "the probe returned no answer"; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Ok; }
        catch (Exception e) { ok = false; why = e.Message; }
        Set(ok, why);
        return ok;
    }

    /// <summary>A real search call just failed or succeeded; keeps the cached value honest between probes.</summary>
    public void Report(bool ok, string? why = null) => Set(ok, why);

    private void Set(bool ok, string? why)
    {
        bool? before;
        lock (_lock) { before = _ok; _ok = ok; }
        if (before == ok) return;
        if (!ok) log.LogWarning("Windows Search index is not answering: {Why}", why ?? "unknown");
        else if (before == false) log.LogInformation("Windows Search index answers again");
    }

    public string StatusLine() => Ok switch
    {
        true => "Search index: ok",
        false => "Search index: NOT ANSWERING",
        null => "Search index: not checked yet",
    };
}

/// <summary>Probes the index at startup and every few minutes, off the heartbeat path.</summary>
public sealed class IndexHealthService(ILogger<IndexHealthService> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var health = new IndexHealth(WindowsSearchIndex.Probe, log);
        ServiceStatus.Instance.Index = health;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            await Task.Run(() => health.Check(stoppingToken), stoppingToken).ConfigureAwait(false);
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
