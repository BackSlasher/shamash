using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shamash.Pc;
using Xunit;

namespace Shamash.Pc.Tests;

public class StatusSampleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shamash-samples-" + Guid.NewGuid().ToString("N"));

    public StatusSampleTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "home-client.json"), """{"clientId":"c_x"}""");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 15, 22, 5, TimeSpan.Zero);

    private StatusSampleStore Store(int cap = StatusSampleStore.DefaultCapacity) => new(Path.Combine(_dir, "samples.jsonl"), cap);

    private static string Line(int i) => $$"""{"at":"2026-12-18T10:{{i / 60 % 60:D2}}:{{i % 60:D2}}Z","n":{{i}}}""";

    [Fact]
    public void Sample_HasExactlyTheSpecFields_InOrder()
    {
        var st = new ServiceStatus();
        var json = StatusSample.Build(st, T0, 0);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(
            ["at", "v", "health", "linkListening", "addresses", "listeners", "listenOpens", "listenCloses", "turnHellos", "badTokens", "lastPhoneAt", "homeOk"],
            doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("2026-12-18T15:22:05Z", doc.RootElement.GetProperty("at").GetString());
        Assert.Equal(st.Version, doc.RootElement.GetProperty("v").GetString());
        Assert.Equal("starting", doc.RootElement.GetProperty("health").GetString());
        Assert.False(doc.RootElement.GetProperty("linkListening").GetBoolean());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("lastPhoneAt").ValueKind);
        Assert.True(doc.RootElement.GetProperty("homeOk").GetBoolean());
    }

    [Fact]
    public void Sample_AtUsesTheClockOffset_AndLinkFieldsComeFromTheStatus()
    {
        var st = new ServiceStatus();
        st.SetLink("https://0.0.0.0:8777", null);
        st.LinkProvider = () => new HeartbeatLink(["10.0.0.4", "192.168.1.9"], 8777, "ab12cafe", "SECRET-TOKEN-xyz");
        st.ListenOpened(T0);
        var json = StatusSample.Build(st, T0, 90);
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        Assert.Equal("2026-12-18T15:23:35Z", r.GetProperty("at").GetString());
        Assert.Equal("2026-12-18T15:23:35Z", r.GetProperty("lastPhoneAt").GetString());
        Assert.True(r.GetProperty("linkListening").GetBoolean());
        Assert.Equal(["10.0.0.4", "192.168.1.9"], r.GetProperty("addresses").EnumerateArray().Select(a => a.GetString()).ToArray());
        Assert.Equal("idle", r.GetProperty("health").GetString());
        Assert.DoesNotContain("SECRET-TOKEN", json);
        Assert.DoesNotContain("ab12cafe", json);
    }

    [Fact]
    public void Counters_AreReadAndResetPerSample_ListenersAndLastPhoneStay()
    {
        var st = new ServiceStatus();
        st.ListenOpened(T0); st.ListenOpened(T0); st.ListenClosed(); st.TurnHello(T0.AddSeconds(5)); st.BadToken(); st.BadToken(); st.HomeOk = false;
        using (var a = JsonDocument.Parse(StatusSample.Build(st, T0, 0)))
        {
            var r = a.RootElement;
            Assert.Equal(1, r.GetProperty("listeners").GetInt32());
            Assert.Equal(2, r.GetProperty("listenOpens").GetInt32());
            Assert.Equal(1, r.GetProperty("listenCloses").GetInt32());
            Assert.Equal(1, r.GetProperty("turnHellos").GetInt32());
            Assert.Equal(2, r.GetProperty("badTokens").GetInt32());
            Assert.Equal("2026-12-18T15:22:10Z", r.GetProperty("lastPhoneAt").GetString());
            Assert.False(r.GetProperty("homeOk").GetBoolean());
        }
        using var b = JsonDocument.Parse(StatusSample.Build(st, T0.AddMinutes(1), 0));
        var s = b.RootElement;
        Assert.Equal(1, s.GetProperty("listeners").GetInt32());
        foreach (var f in new[] { "listenOpens", "listenCloses", "turnHellos", "badTokens" }) Assert.Equal(0, s.GetProperty(f).GetInt32());
        Assert.Equal("2026-12-18T15:22:10Z", s.GetProperty("lastPhoneAt").GetString());
    }

    [Fact]
    public void Store_AppendsPersistsAndCapsDroppingTheOldest()
    {
        var s = Store(cap: 5);
        for (var i = 0; i < 8; i++) s.Append(Line(i));
        Assert.Equal(5, s.Count);
        var again = Store(cap: 5);   // a restart
        var batch = again.Peek();
        Assert.Equal(Enumerable.Range(3, 5).Select(Line), batch.Lines);
        Assert.Equal(5, batch.RawLines);
    }

    [Fact]
    public void Store_SkipsCorruptLines_AndDropsThemWithTheBatch()
    {
        var path = Path.Combine(_dir, "samples.jsonl");
        File.WriteAllText(path, Line(0) + "\n{\"at\":\"trunc\n\nnot json\n" + Line(1) + "\n[1,2]\n" + Line(2) + "\n");
        var s = Store();
        var b = s.Peek(2);
        Assert.Equal([Line(0), Line(1)], b.Lines);
        Assert.Equal(5, b.RawLines);  // blank line ignored; the corrupt lines up to the next valid one go with the batch
        s.Remove(b);
        var rest = s.Peek();
        Assert.Equal([Line(2)], rest.Lines);
        Assert.Equal(1, rest.RawLines);
        s.Remove(rest);
        Assert.Equal(0, s.Peek().RawLines);
    }

    [Fact]
    public async Task Sampler_TakesTheFirstSampleAtStart_ThenOneEveryMinute()
    {
        var clock = new FakeClock();
        var st = new ServiceStatus();
        var store = Store();
        var sampler = new StatusSampler(NullLogger<StatusSampler>.Instance, st, store, clock);
        await sampler.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.Equal(1, store.Count);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(185));
        Assert.Equal(4, store.Count);
        await sampler.StopAsync(CancellationToken.None);
        var ats = store.Peek().Lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("at").GetString()).ToArray();
        Assert.Equal(["1970-01-01T00:00:00Z", "1970-01-01T00:01:00Z", "1970-01-01T00:02:00Z", "1970-01-01T00:03:00Z"], ats);
    }

    // ---- upload ----

    private sealed class FakeHandler(Func<int, HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Path, byte[] Body)> Calls { get; } = [];
        public List<string> Paths { get { lock (Calls) return Calls.Select(c => c.Path).ToList(); } }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            int n;
            lock (Calls) { Calls.Add((request.RequestUri!.AbsolutePath, body)); n = Calls.Count(c => c.Path == "/api/samples"); }
            return respond(request.RequestUri.AbsolutePath == "/api/samples" ? n : 0, request);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Route(int sampleCall, HttpRequestMessage r, int failFrom = int.MaxValue) =>
        r.RequestUri!.AbsolutePath switch
        {
            "/api/heartbeat" => Json("""{"desiredVersion":null,"hold":false,"commands":[]}"""),
            "/api/samples" => sampleCall >= failFrom ? Json("{}", HttpStatusCode.InternalServerError) : Json("""{"accepted":1,"duplicates":0}"""),
            _ => Json("""{"accepted":0,"duplicates":0}"""),
        };

    private static ShamashSettings Settings() => new(null, null, "echo", "v", "m")
    {
        HomeUrl = "https://home.example", HomeEnrolToken = "secret-token", HomeHeartbeatMinutes = 5,
    };

    private HomeLinkService Service(FakeHandler h, StatusSampleStore store) =>
        new(NullLogger<HomeLinkService>.Instance, Settings(), h, _dir, null, null, null, store);

    private static int[] SampleCounts(FakeHandler h) =>
        h.Calls.Where(c => c.Path == "/api/samples").Select(c => JsonDocument.Parse(c.Body).RootElement.GetProperty("samples").GetArrayLength()).ToArray();

    [Fact]
    public async Task Upload_SendsBatchesOf500OldestFirst_AndEmptiesTheQueue()
    {
        var store = Store();
        for (var i = 0; i < 1200; i++) store.Append(Line(i));
        var handler = new FakeHandler((n, r) => Route(n, r));
        Assert.True(await Service(handler, store).TickAsync(Settings(), CancellationToken.None));
        Assert.Equal([500, 500, 200], SampleCounts(handler));
        Assert.Equal(0, store.Peek().RawLines);
        var first = JsonDocument.Parse(handler.Calls.First(c => c.Path == "/api/samples").Body).RootElement.GetProperty("samples");
        Assert.Equal(0, first[0].GetProperty("n").GetInt32());
        Assert.Equal(499, first[499].GetProperty("n").GetInt32());
        Assert.Equal("/api/heartbeat", handler.Paths[0]);
    }

    [Fact]
    public async Task Upload_FailureMidway_KeepsTheRest_AndTheNextTickResumes()
    {
        var store = Store();
        for (var i = 0; i < 1200; i++) store.Append(Line(i));
        var fail = true;
        var handler = new FakeHandler((n, r) => Route(n, r, failFrom: fail ? 2 : int.MaxValue));
        var svc = Service(handler, store);
        await svc.TickAsync(Settings(), CancellationToken.None);
        Assert.Equal([500, 500], SampleCounts(handler));   // second call got a 500, no third attempt
        var left = store.Peek(10_000);
        Assert.Equal(700, left.Lines.Count);
        Assert.Equal(500, JsonDocument.Parse(left.Lines[0]).RootElement.GetProperty("n").GetInt32());
        fail = false;
        await svc.TickAsync(Settings(), CancellationToken.None);
        Assert.Equal(0, store.Peek().RawLines);
    }

    [Fact]
    public async Task Upload_NothingQueued_MakesNoSamplesCall()
    {
        var handler = new FakeHandler((n, r) => Route(n, r));
        await Service(handler, Store()).TickAsync(Settings(), CancellationToken.None);
        Assert.Empty(SampleCounts(handler));
    }

    [Fact]
    public async Task Upload_SkipsCorruptLines_ButStillDropsThem()
    {
        var store = Store();
        File.WriteAllText(store.FilePath, Line(0) + "\ngarbage\n" + Line(1) + "\n");
        var handler = new FakeHandler((n, r) => Route(n, r));
        await Service(handler, store).TickAsync(Settings(), CancellationToken.None);
        Assert.Equal([2], SampleCounts(handler));
        Assert.Equal(0, store.Peek().RawLines);
    }

    [Fact]
    public async Task Upload_AfterAHeartbeatThatGotAnHttpError_StillTriesTheQueue_AndHomeOkTurnsFalse()
    {
        var store = Store();
        store.Append(Line(0));
        var handler = new FakeHandler((n, r) => r.RequestUri!.AbsolutePath == "/api/heartbeat" ? Json("{}", HttpStatusCode.InternalServerError) : Route(n, r));
        Assert.False(await Service(handler, store).TickAsync(Settings(), CancellationToken.None));
        Assert.Equal([1], SampleCounts(handler));
        Assert.Equal(0, store.Peek().RawLines);
    }

    [Fact]
    public async Task Upload_WhenTheServerIsUnreachable_KeepsEverything()
    {
        var store = Store();
        store.Append(Line(0));
        var handler = new ThrowingHandler();
        Assert.False(await Service2(handler, store).TickAsync(Settings(), CancellationToken.None));
        Assert.Single(store.Peek().Lines);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("down");
    }

    private HomeLinkService Service2(HttpMessageHandler h, StatusSampleStore store) =>
        new(NullLogger<HomeLinkService>.Instance, Settings(), h, _dir, null, null, null, store);

    [Fact]
    public void Samples_NeverCarryTheLinkTokenOrCertHash()
    {
        var st = new ServiceStatus();
        st.SetLink("https://0.0.0.0:8777", null);
        st.LinkProvider = () => new HeartbeatLink(["10.0.0.4"], 8777, "deadbeefcertsha", "TOKEN-VALUE-123");
        var store = Store();
        store.Append(StatusSample.Build(st, T0, 0));
        var text = File.ReadAllText(store.FilePath) + Encoding.UTF8.GetString(StatusSampleStore.BuildBody(store.Peek().Lines));
        Assert.DoesNotContain("TOKEN-VALUE-123", text);
        Assert.DoesNotContain("deadbeefcertsha", text);
    }

    // ---- link server counters ----

    private sealed class Stt : ISpeechToText { public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct) => Task.FromResult("שלום"); }

    private sealed class Tts : ITextToSpeech
    {
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(string text, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new byte[640];
        }
    }

    [Fact]
    public async Task Link_ListenHello_CountsOpenAndClose_AndRecordsThePhone()
    {
        var pipe = new TurnPipeline(new Stt(), new EchoReplyModel(), new Tts(), NullLogger.Instance);
        await using var kit = new LinkKit(pipe);
        await kit.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var ws = await kit.ConnectAsync(cts.Token);
        await kit.SendTokenAsync(ws, """{"type":"hello","mode":"listen","device":"test"}""", cts.Token);
        for (var i = 0; i < 100 && pipe.Notifications.ListenerCount == 0; i++) await Task.Delay(20);
        var open = kit.Status.TakeSampleCounters();
        Assert.Equal(1, open.ListenOpens);
        Assert.Equal(1, open.Listeners);
        Assert.Equal(0, open.ListenCloses);
        Assert.NotNull(open.LastPhoneAt);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
        var closes = 0;
        for (var i = 0; i < 100 && closes == 0; i++) { await Task.Delay(20); closes += kit.Status.TakeSampleCounters().ListenCloses; }
        Assert.Equal(1, closes);
        Assert.Equal(0, kit.Status.TakeSampleCounters().Listeners);
    }

    [Fact]
    public async Task Link_TurnHello_IsCounted_AndBadTokensToo()
    {
        await using var kit = new LinkKit();
        await kit.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using (var ws = await kit.ConnectAsync(cts.Token))
        {
            await kit.SendTokenAsync(ws, """{"type":"hello","sampleRate":16000}""", cts.Token);
            await kit.SendTokenAsync(ws, """{"type":"end"}""", cts.Token);
            var buf = new byte[1 << 16];
            try { while ((await ws.ReceiveAsync(buf, cts.Token)).MessageType != WebSocketMessageType.Close) { } } catch (WebSocketException) { }
        }
        using (var bad = await kit.ConnectAsync(cts.Token))
        {
            await LinkKit.SendAsync(bad, LinkKit.WithToken("""{"type":"hello"}""", "wrong"), cts.Token);
            var buf = new byte[4096];
            await bad.ReceiveAsync(buf, cts.Token);
        }
        var c = kit.Status.TakeSampleCounters();
        Assert.Equal(1, c.TurnHellos);
        Assert.Equal(1, c.BadTokens);
        Assert.Equal(0, c.ListenOpens);
        Assert.NotNull(c.LastPhoneAt);
    }
}
