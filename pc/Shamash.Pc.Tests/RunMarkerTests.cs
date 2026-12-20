using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class RunMarkerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shamash-marker-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void FirstStart_NoWarning_WritesMarker_EndDeletesIt()
    {
        Assert.Null(RunMarker.Begin(_dir, "0.1.40", DateTimeOffset.Parse("2026-12-20T10:00:00Z"), pid: 42));
        var json = File.ReadAllText(Path.Combine(_dir, RunMarker.FileName));
        Assert.Contains("\"pid\":42", json);
        Assert.Contains("0.1.40", json);
        RunMarker.End(_dir);
        Assert.False(File.Exists(Path.Combine(_dir, RunMarker.FileName)));
        Assert.Null(RunMarker.Begin(_dir, "0.1.40", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void LeftoverMarker_WarnsWithVersionStartAndLastSample()
    {
        var store = new StatusSampleStore(Path.Combine(_dir, "samples.jsonl"));
        store.Append("{\"at\":\"2026-12-20T09:58:00Z\"}");
        store.Append("{\"at\":\"2026-12-20T09:59:00Z\"}");
        RunMarker.Begin(_dir, "0.1.39", DateTimeOffset.Parse("2026-12-20T08:00:00Z"));
        var w = RunMarker.Begin(_dir, "0.1.40", DateTimeOffset.Parse("2026-12-20T10:00:00Z"), store);
        Assert.Equal("service: previous run (version 0.1.39, started 2026-12-20T08:00:00Z) did not shut down cleanly; last status sample at 2026-12-20T09:59:00Z", w);
        Assert.Contains("0.1.40", File.ReadAllText(Path.Combine(_dir, RunMarker.FileName)));
    }

    [Fact]
    public void UnreadableMarker_StillWarns_NoSamples()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, RunMarker.FileName), "{not json");
        var w = RunMarker.Begin(_dir, "0.1.40", DateTimeOffset.UtcNow, new StatusSampleStore(Path.Combine(_dir, "none.jsonl")));
        Assert.StartsWith("service: previous run did not shut down cleanly", w);
        Assert.EndsWith("at none", w);
    }
}
