using System.Text.Json;
using Xunit;

namespace Shamash.Pc.Tests;

public class PlanFrontTests
{
    private static string Run(Func<string, CancellationToken, bool>? front, out List<string> opened, out List<string> asked)
    {
        using var d = new TempDir();
        File.WriteAllText(d.File("a.txt"), "same words in both files here");
        File.WriteAllText(d.File("b.txt"), "same words in both files here");
        var op = new List<string>();
        var ask = new List<string>();
        var store = new OrganizeStore(Path.Combine(d.Path, "..", "pf-" + Guid.NewGuid().ToString("N") + ".log"), op.Add,
            front is null ? null : (f, ct) => { ask.Add(f); return front(f, ct); });
        var tool = new FindDuplicatesTool([d.Path], store);
        var r = tool.RunAsync(JsonDocument.Parse(JsonSerializer.Serialize(new { folder = d.Path })).RootElement, default).GetAwaiter().GetResult();
        opened = op; asked = ask;
        return r;
    }

    [Fact]
    public void FrontWorked_SaysSo()
    {
        var r = Run((_, _) => true, out var opened, out var asked);
        Assert.Contains("plan file: written and opened on screen; plan opened in front", r);
        Assert.Equal(opened, asked);
    }

    [Fact]
    public void FrontFailed_SaysSo()
    {
        var r = Run((_, _) => false, out _, out _);
        Assert.Contains("; plan opened (could not bring to front)", r);
    }

    [Fact]
    public void FrontThrowing_IsAFailureNotAnError()
    {
        var r = Run((_, _) => throw new InvalidOperationException(), out _, out _);
        Assert.Contains("; plan opened (could not bring to front)", r);
        Assert.Contains("groups: 1", r);
    }

    [Fact]
    public void NoFrontSeam_AddsNothing()
    {
        var r = Run(null, out _, out _);
        Assert.Contains("plan file: written and opened on screen\n", r);
        Assert.DoesNotContain("plan opened", r);
    }

    [Fact]
    public void Poll_RetriesUntilItWorks_AndGivesUpAfterFiveSeconds()
    {
        var slept = TimeSpan.Zero;
        var tries = 0;
        Assert.True(OrganizeStore.Poll(() => ++tries == 4, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250), t => slept += t, default));
        Assert.Equal(TimeSpan.FromMilliseconds(750), slept);

        slept = TimeSpan.Zero; tries = 0;
        Assert.False(OrganizeStore.Poll(() => { tries++; return false; }, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250), t => slept += t, default));
        Assert.Equal(TimeSpan.FromSeconds(5), slept);
        Assert.Equal(21, tries);
    }
}
