using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>Lines taken from the front of the sample queue: the valid ones, and how many raw lines (corrupt ones included) they cover.</summary>
public sealed record SampleBatch(IReadOnlyList<string> Lines, int RawLines);

/// <summary>
/// The bounded on-disk queue of status samples (docs/home-protocol.md, "Status samples"): one JSON object per line in
/// <c>samples.jsonl</c>, oldest first, capped at <see cref="DefaultCapacity"/> lines (the oldest are dropped). Survives restarts;
/// a line that is not a JSON object is skipped on read and dropped with the batch it sits in front of.
/// </summary>
public sealed class StatusSampleStore(string path, int capacity = StatusSampleStore.DefaultCapacity)
{
    public const int DefaultCapacity = 20160;
    public const int BatchSize = 500;

    private static readonly Lazy<StatusSampleStore> DefaultStore = new(() => new(Path.Combine(HomeKey.DefaultDir(), "samples.jsonl")));
    public static StatusSampleStore Default => DefaultStore.Value;

    private readonly object _lock = new();
    private int _count = -1;

    public string FilePath => path;
    public int Capacity => capacity;

    public int Count { get { lock (_lock) { EnsureCount(); return _count; } } }

    /// <summary>Appends one sample line; drops the oldest lines beyond the capacity.</summary>
    public void Append(string json)
    {
        var line = json.ReplaceLineEndings(" ");
        lock (_lock)
        {
            EnsureCount();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.AppendAllText(path, line + "\n", Encoding.UTF8);
            _count++;
            if (_count > capacity) Rewrite(ReadRaw().Skip(_count - capacity));
        }
    }

    /// <summary>The oldest valid lines (at most <paramref name="max"/>), left in the file until <see cref="Remove"/>.</summary>
    public SampleBatch Peek(int max = BatchSize)
    {
        lock (_lock)
        {
            var lines = new List<string>();
            var raw = 0;
            foreach (var l in ReadRaw())
            {
                if (IsSample(l))
                {
                    if (lines.Count >= max) break;
                    lines.Add(l);
                }
                raw++;
            }
            return new SampleBatch(lines, raw);
        }
    }

    /// <summary>Drops the batch's raw lines from the front (after the server answered 200).</summary>
    public void Remove(SampleBatch batch)
    {
        if (batch.RawLines == 0) return;
        lock (_lock) Rewrite(ReadRaw().Skip(batch.RawLines));
    }

    private void EnsureCount() { if (_count < 0) _count = ReadRaw().Count(); }

    private IEnumerable<string> ReadRaw()
    {
        if (!File.Exists(path)) return [];
        try { return File.ReadAllLines(path, Encoding.UTF8).Where(l => l.Trim().Length > 0).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private void Rewrite(IEnumerable<string> keep)
    {
        var kept = keep.ToList();
        var tmp = path + ".tmp";
        File.WriteAllLines(tmp, kept, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        _count = kept.Count;
    }

    private static bool IsSample(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>The <c>/api/samples</c> request body; each line is passed through as is.</summary>
    public static byte[] BuildBody(IEnumerable<string> lines) => Encoding.UTF8.GetBytes("{\"samples\":[" + string.Join(",", lines) + "]}");
}

/// <summary>Builds the PC sample JSON (docs/home-protocol.md, "PC sample"). Never carries the link token or the certificate hash.</summary>
public static class StatusSample
{
    public static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Takes a sample now: reads the status and resets its per-sample counters.</summary>
    public static string Build(ServiceStatus status, DateTimeOffset utcNow, long clockOffsetSeconds)
    {
        var at = utcNow.AddSeconds(clockOffsetSeconds);
        var c = status.TakeSampleCounters();
        var link = status.CurrentLink();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("at", Stamp(at));
            w.WriteString("v", status.Version);
            w.WriteString("health", status.Overall.ToString().ToLowerInvariant());
            w.WriteBoolean("linkListening", status.LinkUrl is not null);
            w.WriteStartArray("addresses");
            foreach (var a in link?.Addresses ?? []) w.WriteStringValue(a);
            w.WriteEndArray();
            w.WriteNumber("listeners", c.Listeners);
            w.WriteNumber("listenOpens", c.ListenOpens);
            w.WriteNumber("listenCloses", c.ListenCloses);
            w.WriteNumber("turnHellos", c.TurnHellos);
            w.WriteNumber("badTokens", c.BadTokens);
            if (c.LastPhoneAt is { } p) w.WriteString("lastPhoneAt", Stamp(p.AddSeconds(clockOffsetSeconds))); else w.WriteNull("lastPhoneAt");
            w.WriteBoolean("homeOk", c.HomeOk);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

/// <summary>
/// Takes one status sample every 60 s (the first at start) into <see cref="StatusSampleStore"/>, whether or not home is
/// configured; <see cref="HomeLinkService"/> uploads them. Independent of UpdateService, whose tick only runs under Velopack.
/// </summary>
public sealed class StatusSampler : BackgroundService
{
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(60);

    private readonly ILogger<StatusSampler> _log;
    private readonly ServiceStatus _status;
    private readonly StatusSampleStore _store;
    private readonly TimeProvider _time;

    public StatusSampler(ILogger<StatusSampler> log) : this(log, ServiceStatus.Instance, StatusSampleStore.Default, TimeProvider.System) { }

    public StatusSampler(ILogger<StatusSampler> log, ServiceStatus status, StatusSampleStore store, TimeProvider time)
    {
        _log = log; _status = status; _store = store; _time = time;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(Period, _time);
            do SampleOnce(); while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Takes and stores one sample. Never throws (a full disk must not stop the service).</summary>
    public void SampleOnce()
    {
        try { _store.Append(StatusSample.Build(_status, _time.GetUtcNow(), _status.HomeClockOffsetSeconds)); }
        catch (Exception e) { _log.LogWarning("samples: could not record a sample: {Error}", e.GetType().Name + ": " + e.Message); }
    }
}
