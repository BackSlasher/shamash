using System.Text.Json;
using Xunit;

namespace Shamash.Pc.Tests;

public class NearBudgetTests
{
    private sealed class Env : IDisposable
    {
        public readonly TempDir Root = new();
        public readonly string Journal = Path.Combine(Path.GetTempPath(), "nb-" + Guid.NewGuid().ToString("N") + ".log");
        public void Dispose() { Root.Dispose(); try { File.Delete(Journal); } catch (IOException) { } }
        public string Find(NearPassBudget budget)
        {
            var tool = new FindDuplicatesTool([Root.Path], new OrganizeStore(Journal, _ => { }), 3000, budget);
            return tool.RunAsync(JsonDocument.Parse(JsonSerializer.Serialize(new { folder = Root.Path })).RootElement, default).GetAwaiter().GetResult();
        }
    }

    private static string Words(string seed, int n) => string.Join(' ', Enumerable.Range(0, n).Select(i => $"{seed}{i}"));

    [Fact]
    public void Defaults_AreTheSpecifiedBudget()
    {
        var b = new NearPassBudget();
        Assert.Equal(20_000, b.MaxChars);
        Assert.Equal(5L * 1024 * 1024, b.MaxPdfBytes);
        Assert.Equal(TimeSpan.FromSeconds(20), b.Time);
    }

    [Fact]
    public void ReaderIsAskedForAtMostTheCap()
    {
        using var e = new Env();
        File.WriteAllText(e.Root.File("a.txt"), Words("a", 50));
        File.WriteAllText(e.Root.File("b.txt"), Words("b", 50));
        var asked = new List<int>();
        e.Find(new NearPassBudget(Reader: (p, max) => { asked.Add(max); return File.ReadAllText(p); }));
        Assert.Equal([20_000, 20_000], asked);
    }

    [Fact]
    public void DocumentReader_StopsAtTheCap()
    {
        using var d = new TempDir();
        var p = d.File("big.txt");
        File.WriteAllText(p, new string('x', 100_000));
        Assert.Equal(20_000, DocumentReader.ReadText(p, 20_000).Length);
        File.WriteAllText(p, "short");
        Assert.Equal("short", DocumentReader.ReadText(p, 20_000));
    }

    [Fact]
    public void PdfOverTheSizeLimit_IsNotRead()
    {
        using var e = new Env();
        File.WriteAllText(e.Root.File("small.pdf"), new string('s', 40));
        File.WriteAllText(e.Root.File("large.pdf"), new string('l', 400));
        var read = new List<string>();
        e.Find(new NearPassBudget(MaxPdfBytes: 100, Reader: (p, _) => { read.Add(Path.GetFileName(p)); return Words("w", 20); }));
        Assert.Equal(["small.pdf"], read);
    }

    [Fact]
    public void BudgetExceeded_StopsReading_AndSaysPartial()
    {
        using var e = new Env();
        foreach (var n in new[] { "a", "b", "c" }) File.WriteAllText(e.Root.File(n + ".txt"), Words(n, 30));
        var clock = new FakeClock();
        var reads = 0;
        var r = e.Find(new NearPassBudget(Clock: clock, Reader: (p, _) => { reads++; clock.Jump(TimeSpan.FromSeconds(30)); return File.ReadAllText(p); }));
        Assert.Equal(1, reads);
        Assert.Contains("near-duplicate check: partial (time budget)", r);
    }

    [Fact]
    public void WithinBudget_NoPartialLine()
    {
        using var e = new Env();
        foreach (var n in new[] { "a", "b" }) File.WriteAllText(e.Root.File(n + ".txt"), Words(n, 30));
        var r = e.Find(new NearPassBudget(Clock: new FakeClock()));
        Assert.DoesNotContain("partial", r);
    }

    [Fact]
    public void ExactDuplicates_AreCompleteWhenTheBudgetIsGone()
    {
        using var e = new Env();
        for (var i = 0; i < 4; i++) File.WriteAllText(e.Root.File($"same{i}.txt"), "identical text of a file in the folder");
        File.WriteAllText(e.Root.File("other1.txt"), Words("o", 30));
        File.WriteAllText(e.Root.File("other2.txt"), Words("p", 30));
        var clock = new FakeClock();
        var r = e.Find(new NearPassBudget(MaxTime: TimeSpan.FromMilliseconds(1), Clock: new JumpyClock(clock), Reader: (p, _) => File.ReadAllText(p)));
        Assert.Contains("partial (time budget)", r);
        Assert.Contains("exact", r);
        Assert.Contains("duplicate files: 3", r);
    }

    /// <summary>Every clock read moves time by a second, so the pass is out of budget after the first file.</summary>
    private sealed class JumpyClock(FakeClock inner) : TimeProvider
    {
        public override long GetTimestamp() { inner.Jump(TimeSpan.FromSeconds(1)); return inner.GetTimestamp(); }
        public override long TimestampFrequency => inner.TimestampFrequency;
    }
}
