using System.Text.Json;
using Xunit;

namespace Shamash.Pc.Tests;

public class IndexHealthTests
{
    [Fact]
    public void Starts_Unknown_ThenTrueOrFalse_ExceptionCountsAsFalse()
    {
        var logs = new ListLoggerFactory();
        var answer = true; var boom = false;
        var h = new IndexHealth(_ => boom ? throw new InvalidOperationException("service stopped") : answer, logs.CreateLogger("t"));
        Assert.Null(h.Ok);
        Assert.Equal("Search index: not checked yet", h.StatusLine());
        h.Check(); Assert.True(h.Ok);
        answer = false; h.Check(); Assert.False(h.Ok);
        answer = true; h.Check(); Assert.True(h.Ok);
        boom = true; h.Check(); Assert.False(h.Ok);
        Assert.Equal("Search index: NOT ANSWERING", h.StatusLine());
    }

    [Fact]
    public void LogsOnlyOnFlips()
    {
        var logs = new ListLoggerFactory();
        var ok = true;
        var h = new IndexHealth(_ => ok, logs.CreateLogger("t"));
        h.Check(); h.Check();                       // first true and repeats: silent
        Assert.Empty(logs.Lines);
        ok = false; h.Check(); h.Check();           // one warning
        Assert.Single(logs.Lines);
        Assert.Contains("not answering", logs.Lines[0]);
        ok = true; h.Check(); h.Check();            // one recovery
        Assert.Equal(2, logs.Lines.Count);
        Assert.Contains("answers again", logs.Lines[1]);
    }

    [Fact]
    public void Report_FromSearchFailure_FlipsWithoutProbe()
    {
        var logs = new ListLoggerFactory();
        var h = new IndexHealth(_ => throw new Exception("never called"), logs.CreateLogger("t"));
        h.Report(false, "query failed");
        Assert.False(h.Ok);
        h.Report(true);
        Assert.True(h.Ok);
        Assert.Equal(2, logs.Lines.Count);
    }

    [Fact]
    public void Heartbeat_CarriesCachedValue()
    {
        var st = ServiceStatus.Instance;
        var saved = st.Index;
        try
        {
            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            string? Machine(string prop) => JsonSerializer.SerializeToElement(HomeLinkService.BuildBody(), web).GetProperty("machine").GetProperty(prop).ToString();

            st.Index = null;
            Assert.Equal("Null", JsonSerializer.SerializeToElement(HomeLinkService.BuildBody(), web).GetProperty("machine").GetProperty("indexOk").ValueKind.ToString());
            var ok = true;
            var h = new IndexHealth(_ => ok, new ListLoggerFactory().CreateLogger("t"));
            st.Index = h;
            Assert.Equal("Null", JsonSerializer.SerializeToElement(HomeLinkService.BuildBody(), web).GetProperty("machine").GetProperty("indexOk").ValueKind.ToString());
            h.Check(); Assert.Equal("True", Machine("indexOk"));
            ok = false; h.Check(); Assert.Equal("False", Machine("indexOk"));
        }
        finally { st.Index = saved; }
    }
}
