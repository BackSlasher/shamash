using System.Text.Json;
using Xunit;

namespace Shamash.Pc.Tests;

public class WaitForTestToolTests
{
    private static ShamashSettings Settings(bool allow) =>
        ShamashSettings.Load(k => k == "SHAMASH_ALLOW_TEXT_TURNS" && allow ? "1" : null, []);

    [Fact]
    public void AbsentWithoutAllowTextTurns_PresentWith()
    {
        Assert.DoesNotContain(TurnPipeline.BuildTools(Settings(false)), t => t.Name == "wait_for_test");
        var tool = Assert.Single(TurnPipeline.BuildTools(Settings(true)), t => t.Name == "wait_for_test");
        Assert.Contains("TEST TOOL", tool.Description);
    }

    [Fact]
    public async Task Waits_AndReportsSeconds()
    {
        var clock = new FakeClock();
        var run = new WaitForTestTool(clock).RunAsync(JsonDocument.Parse("""{"seconds":7}""").RootElement, default);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(6));
        Assert.False(run.IsCompleted);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("waited 7 s", await run.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("""{"seconds":0}""")]
    [InlineData("""{"seconds":121}""")]
    [InlineData("""{}""")]
    [InlineData("""{"seconds":"5"}""")]
    public async Task OutOfRange_IsAnError(string json)
    {
        var r = await new WaitForTestTool(new FakeClock()).RunAsync(JsonDocument.Parse(json).RootElement, default);
        Assert.StartsWith("error:", r);
    }
}
