using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>Phone-link server: Kestrel, HTTPS only (self-signed certificate from <see cref="LinkIdentity"/>), WebSocket at "/", token on the first message.</summary>
public sealed class LinkServer(ILoggerFactory loggerFactory, int port, string outDir, LinkIdentity identity, TurnPipeline? pipeline = null) : IAsyncDisposable
{
    public const int DefaultPort = 8777;
    public const int MaxMessageBytes = 1 << 20;

    private readonly ILogger _log = loggerFactory.CreateLogger<LinkServer>();

    /// <summary>Where connection counters go; tests give their own so parallel tests do not share counts.</summary>
    public ServiceStatus Status { get; init; } = ServiceStatus.Instance;

    private WebApplication? _app;
    private readonly Lazy<TurnPipeline> _pipeline = new(() => pipeline ?? TurnPipeline.Create(
        ShamashSettings.LoadDefault(loggerFactory.CreateLogger<ShamashSettings>()), SharedHttp.Client, loggerFactory));

    public static int PortFromEnvironment() =>
        int.TryParse(Environment.GetEnvironmentVariable("SHAMASH_LINK_PORT"), out var p) && p is > 0 and < 65536 ? p : DefaultPort;

    public static string DefaultOutDir()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(baseDir) ? Path.GetFullPath("pclink") : Path.Combine(baseDir, "Shamash", "pclink");
    }

    /// <summary>First bound address after start (useful when listening on port 0).</summary>
    public string? BoundUrl { get; private set; }

    /// <summary>The port actually bound (differs from the requested one when that was 0).</summary>
    public int BoundPort { get; private set; }

    public async Task StartAsync(CancellationToken ct = default)
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        b.Logging.ClearProviders();
        b.Services.AddSingleton(loggerFactory);
        b.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Any, port, l =>
        {
            l.Protocols = HttpProtocols.Http1;
            l.UseHttps(identity.Certificate);
        }));
        var app = b.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.Map("/", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("WebSocket endpoint", ctx.RequestAborted);
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var peer = $"{ctx.Connection.RemoteIpAddress}:{ctx.Connection.RemotePort}";
            await HandleAsync(ws, peer, ctx.RequestAborted);
        });
        await app.StartAsync(ct);
        _app = app;
        BoundUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        BoundPort = BoundUrl is not null && Uri.TryCreate(BoundUrl, UriKind.Absolute, out var bu) ? bu.Port : port;
        _log.LogInformation("link: listening on https://0.0.0.0:{Port} (certificate {Sha})", BoundPort, identity.CertSha256);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_app is { } a) await a.StopAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is { } a) await a.DisposeAsync();
    }

    private async Task HandleAsync(WebSocket ws, string peer, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var rate = 16000;
        var pcm = new MemoryStream();
        var stats = new LinkSessionStats();
        var buf = new byte[64 * 1024];
        var conversation = false;
        var authed = false;
        string? helloText = null;
        var helloNoTts = false;
        var stamp = DateTime.Now;
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<TurnResult>? turn = null;
        TurnResult? turnResult = null;
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var msg = new MemoryStream();
                ValueWebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf.AsMemory(), loopCts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) goto done;
                    msg.Write(buf, 0, r.Count);
                    if (msg.Length > MaxMessageBytes)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "too big", CancellationToken.None);
                        goto done;
                    }
                } while (!r.EndOfMessage);

                if (r.MessageType == WebSocketMessageType.Text)
                {
                    if (!TryParseJson(msg.GetBuffer().AsSpan(0, (int)msg.Length), out var type, out var root)) continue;
                    using (root)
                    {
                        if (!authed)
                        {
                            var presented = root!.RootElement.ValueKind == JsonValueKind.Object && root.RootElement.TryGetProperty("token", out var tk)
                                && tk.ValueKind == JsonValueKind.String ? tk.GetString() : null;
                            if (!identity.TokenMatches(presented))
                            {
                                Status.BadToken();
                                _log.LogWarning("link: bad token from {Peer}; closing", peer);
                                await RejectAsync(ws);
                                return;
                            }
                            authed = true;
                        }
                        if (type == "hello" && root!.RootElement.TryGetProperty("mode", out var lm) && lm.ValueKind == JsonValueKind.String && lm.GetString() == "listen")
                        {
                            _log.LogInformation("link: listen hello from {Peer}", peer);
                            Status.ListenOpened(DateTimeOffset.UtcNow);
                            try { await HandleListenAsync(ws, peer, buf, loopCts.Token); }
                            finally { Status.ListenClosed(); }
                            return;
                        }
                        if (type == "hello")
                        {
                            if (root!.RootElement.TryGetProperty("sampleRate", out var sr) && sr.TryGetInt32(out var v) && v > 0) rate = v;
                            Status.TurnHello(DateTimeOffset.UtcNow);
                            var wasConversation = conversation;
                            conversation = root.RootElement.TryGetProperty("mode", out var mode)
                                && mode.ValueKind == JsonValueKind.String && mode.GetString() == "conversation";
                            helloText = root.RootElement.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() : null;
                            helloNoTts = root.RootElement.TryGetProperty("noTts", out var nt) && nt.ValueKind == JsonValueKind.True;
                            if (PhoneBattery.FromHello(root.RootElement, DateTime.Now) is { } battery && ServiceStatus.Instance.PhoneReported(battery))
                                _log.LogInformation("phone: {Battery}", battery.Describe());
                            if (conversation && !wasConversation) ServiceStatus.Instance.TurnStarted();
                            _log.LogInformation("link: hello from {Peer}: {Hello}", peer, WithoutToken(root.RootElement));
                        }
                        else if (type == "tool")
                        {
                            await HandleToolAsync(ws, root!.RootElement, peer, ct);
                            return;
                        }
                        else if (type == "reset")
                        {
                            await HandleResetAsync(ws, peer);
                            return;
                        }
                        else if (type == "cancel" && conversation)
                        {
                            turnCts.Cancel();
                            if (turn is null) goto done;
                        }
                        else if (type == "end")
                        {
                            if (!conversation) goto done;
                            if (turn is null)
                            {
                                var sender = new WebSocketSender(ws);
                                var audio = pcm.ToArray();
                                SaveWav(audio, rate, stamp);
                                turn = RunTurnAsync(audio, rate, sender, turnCts.Token, ws, loopCts, helloText, helloNoTts);
                            }
                        }
                    }
                    continue;
                }

                if (conversation)
                {
                    // Conversation mode: no acks. Audio after `end` is ignored.
                    if (turn is null && LinkFrame.TryParse(msg.GetBuffer().AsMemory(0, (int)msg.Length), out var cf))
                    {
                        stats.Add(cf.Seq, cf.Pcm.Length, sw.Elapsed.TotalMilliseconds);
                        pcm.Write(cf.Pcm.Span);
                    }
                    continue;
                }

                if (!authed) continue;
                var now = sw.Elapsed.TotalMilliseconds;
                if (!LinkFrame.TryParse(msg.GetBuffer().AsMemory(0, (int)msg.Length), out var f)) continue;
                stats.Add(f.Seq, f.Pcm.Length, now);
                pcm.Write(f.Pcm.Span);
                var ack = string.Create(CultureInfo.InvariantCulture,
                    $"{{\"type\":\"ack\",\"seq\":{f.Seq},\"tPhone\":{f.TPhoneMs},\"tServerMs\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}}}");
                await ws.SendAsync(Encoding.UTF8.GetBytes(ack), WebSocketMessageType.Text, true, ct);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
        done:

        if (conversation)
        {
            // Socket closed or cancelled: stop the pipeline and wait for it to unwind.
            if (ws.State is not (WebSocketState.Open or WebSocketState.CloseSent)) turnCts.Cancel();
            else if (turn is null) turnCts.Cancel();
            if (turn is not null)
            {
                try { turnResult = await turn; } catch (Exception e) { _log.LogWarning(e, "turn: pipeline faulted"); }
            }
            else
            {
                // Closed before `end`: nothing was run; keep whatever audio arrived.
                SaveWav(pcm.ToArray(), rate, stamp);
            }
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
            if (turnResult is not null) SaveTurnJson(turnResult, stamp);
            ServiceStatus.Instance.TurnEnded(turnResult);
            _log.LogInformation("link: conversation peer={Peer} frames={Frames} bytes={Bytes} audio={Audio}s wall={Wall}s",
                peer, stats.Frames, stats.Bytes, stats.AudioSeconds(rate).ToString("F2", CultureInfo.InvariantCulture),
                sw.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture));
            return;
        }

        var secs = stats.AudioSeconds(rate);
        try
        {
            var summary = string.Create(CultureInfo.InvariantCulture,
                $"{{\"type\":\"summary\",\"frames\":{stats.Frames},\"bytes\":{stats.Bytes},\"seconds\":{Math.Round(secs, 3):0.###},\"gaps\":{stats.Gaps}}}");
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await ws.SendAsync(Encoding.UTF8.GetBytes(summary), WebSocketMessageType.Text, true, CancellationToken.None);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }

        if (pcm.Length > 0)
        {
            try
            {
                Directory.CreateDirectory(outDir);
                var path = Path.Combine(outDir, $"pclink-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
                await using var fs = File.Create(path);
                WavWriter.Write(fs, pcm.GetBuffer().AsSpan(0, (int)pcm.Length), rate);
            }
            catch (Exception e) { _log.LogWarning(e, "link: could not write WAV to {Dir}", outDir); }
        }

        var jit = stats.InterArrival() is { } j
            ? string.Create(CultureInfo.InvariantCulture, $"{j.Min:F1}/{j.Median:F1}/{j.Max:F1}")
            : "n/a";
        _log.LogInformation("link: peer={Peer} frames={Frames} bytes={Bytes} audio={Audio}s wall={Wall}s gaps={Gaps} interarrival_ms(min/med/max)={Jit}",
            peer, stats.Frames, stats.Bytes, secs.ToString("F2", CultureInfo.InvariantCulture),
            sw.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture), stats.Gaps, jit);
    }

    /// <summary>
    /// Listen mode (docs/link-protocol.md, "Notify"): a long-lived socket the phone keeps while it is idle. The PC pushes
    /// every pending notify on it and the phone answers {"type":"notify_ack","id":N}. Ends when the phone closes it.
    /// </summary>
    private async Task HandleListenAsync(WebSocket ws, string peer, byte[] buf, CancellationToken ct)
    {
        var hub = _pipeline.Value.Notifications;
        using var sub = hub.Subscribe(new SerializedSender(new WebSocketSender(ws)));
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var msg = new MemoryStream();
                ValueWebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf.AsMemory(), ct);
                    if (r.MessageType == WebSocketMessageType.Close) goto closed;
                    msg.Write(buf, 0, r.Count);
                    if (msg.Length > MaxMessageBytes) goto closed;
                } while (!r.EndOfMessage);
                if (r.MessageType != WebSocketMessageType.Text) continue;
                if (!TryParseJson(msg.GetBuffer().AsSpan(0, (int)msg.Length), out var type, out var root)) continue;
                using (root)
                {
                    if (type == "notify_ack" && root!.RootElement.TryGetProperty("id", out var idp) && idp.TryGetInt32(out var id))
                        hub.Ack(id);
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
        closed:
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
        _log.LogInformation("link: listen peer={Peer} closed", peer);
    }

    private static async Task RejectAsync(WebSocket ws)
    {
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(TurnJson.Message("error", ("stage", "auth"), ("message", "bad token"))), WebSocketMessageType.Text, true, CancellationToken.None);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "bad token", cts.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
    }

    /// <summary>The message as compact JSON without its "token" (the token never reaches a log).</summary>
    private static string WithoutToken(JsonElement msg)
    {
        if (msg.ValueKind != JsonValueKind.Object) return "";
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var p in msg.EnumerateObject())
                if (p.Name != "token") p.WriteTo(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Test aid: clear the conversation history, reply reset_ok, close. Needs allowTextTurns.</summary>
    private async Task HandleResetAsync(WebSocket ws, string peer)
    {
        var pipe = _pipeline.Value;
        string reply;
        if (!pipe.AllowTextTurns)
        {
            reply = JsonSerializer.Serialize(new { type = "reset_error", error = "reset is disabled (allowTextTurns is off)" });
            _log.LogInformation("link: reset from {Peer}: refused", peer);
        }
        else
        {
            pipe.ResetHistory();
            pipe.Notifications.Clear();
            reply = """{"type":"reset_ok"}""";
            _log.LogInformation("link: reset from {Peer}: history cleared", peer);
        }
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, CancellationToken.None);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
    }

    public static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(25);

    /// <summary>Test aid: run one named tool directly (no model, STT or TTS), reply tool_result, close. Needs allowTextTurns.</summary>
    private async Task HandleToolAsync(WebSocket ws, JsonElement msg, string peer, CancellationToken ct)
    {
        var name = msg.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
        string reply;
        var sw = Stopwatch.StartNew();
        var outcome = "ok";
        var pipe = _pipeline.Value;
        if (!pipe.AllowTextTurns)
        {
            outcome = "refused";
            reply = JsonSerializer.Serialize(new { type = "tool_result", name, error = "direct tool calls are disabled (allowTextTurns is off)" });
        }
        else if (pipe.Tools.FirstOrDefault(t => t.Name == name) is not { } tool)
        {
            outcome = "unknown";
            reply = JsonSerializer.Serialize(new { type = "tool_result", error = $"unknown tool {name}" });
        }
        else
        {
            try
            {
                var input = msg.TryGetProperty("input", out var i) ? i.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(ToolTimeout);
                var result = await tool.RunAsync(input, cts.Token);
                reply = JsonSerializer.Serialize(new { type = "tool_result", name, ms = sw.ElapsedMilliseconds, result });
            }
            catch (Exception e)
            {
                outcome = "error";
                reply = JsonSerializer.Serialize(new { type = "tool_result", name, ms = sw.ElapsedMilliseconds, error = e.Message });
            }
        }
        _log.LogInformation("link: tool {Name} from {Peer}: {Outcome} in {Ms} ms", name, peer, outcome, sw.ElapsedMilliseconds);
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, CancellationToken.None);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
    }

    private async Task<TurnResult> RunTurnAsync(byte[] pcm, int rate, ITurnSender sender, CancellationToken ct, WebSocket ws, CancellationTokenSource loopCts, string? text = null, bool noTts = false)
    {
        TurnResult r;
        try { r = await _pipeline.Value.RunAsync(pcm, rate, sender, ct, text, noTts); }
        catch (Exception e)
        {
            _log.LogError(e, "turn: internal failure");
            r = new TurnResult { ErrorStage = "internal", ErrorMessage = e.Message };
            try { await sender.SendTextAsync(TurnJson.Message("error", ("stage", "internal"), ("message", e.Message)), CancellationToken.None); }
            catch (Exception) { }
        }
        // Send our close frame; the receive loop ends when the phone answers (or after a grace period).
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
        loopCts.CancelAfter(TimeSpan.FromSeconds(5));
        return r;
    }

    private string TurnBaseName(DateTime stamp) => Path.Combine(outDir, $"pclink-{stamp:yyyyMMdd-HHmmss}");

    private void SaveWav(byte[] pcm, int rate, DateTime stamp)
    {
        if (pcm.Length == 0) return;
        try
        {
            Directory.CreateDirectory(outDir);
            using var fs = File.Create(TurnBaseName(stamp) + ".wav");
            WavWriter.Write(fs, pcm, rate);
        }
        catch (Exception e) { _log.LogWarning(e, "link: could not write WAV to {Dir}", outDir); }
    }

    private void SaveTurnJson(TurnResult r, DateTime stamp)
    {
        var json = r.ToJson();
        try
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(TurnBaseName(stamp) + ".json", json, new UTF8Encoding(false));
        }
        catch (Exception e) { _log.LogWarning(e, "link: could not write turn JSON to {Dir}", outDir); }
        HomeUploadQueue.Instance.Enqueue(new HomeTurn(Path.GetFileName(TurnBaseName(stamp)), new DateTimeOffset(stamp).ToUniversalTime(), json));
    }

    private static bool TryParseJson(ReadOnlySpan<byte> utf8, out string? type, out JsonDocument? doc)
    {
        type = null; doc = null;
        try
        {
            doc = JsonDocument.Parse(utf8.ToArray());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var t))
                type = t.GetString();
            return true;
        }
        catch (JsonException) { doc?.Dispose(); doc = null; return false; }
    }
}

/// <summary>Runs <see cref="LinkServer"/> inside the Generic Host.</summary>
/// <remarks><paramref name="desktop"/> comes from the Windows host (screen capture, UI Automation); null leaves those tools out.</remarks>
public sealed class LinkHostedService(ILoggerFactory loggerFactory, DesktopServices? desktop = null) : IHostedService
{
    private LinkServer? _server;

    public async Task StartAsync(CancellationToken ct)
    {
        var log = loggerFactory.CreateLogger<ShamashSettings>();
        var settings = ShamashSettings.LoadDefault(log);
        settings.LogPresence(log);
        log.LogInformation("config: documentRoots={Count}", settings.DocumentRoots.Count);
        ServiceStatus.Instance.SetConfig(settings.Describe());
        var pipeline = TurnPipeline.Create(settings, SharedHttp.Client, loggerFactory, desktop);
        _server = null;
        try
        {
            var identity = LinkIdentity.LoadOrCreate(HomeKey.DefaultDir(), settings.LinkToken, loggerFactory.CreateLogger<LinkIdentity>());
            var server = new LinkServer(loggerFactory, LinkServer.PortFromEnvironment(), LinkServer.DefaultOutDir(), identity, pipeline);
            _server = server;
            await server.StartAsync(ct);
            var homeHost = Uri.TryCreate(settings.HomeUrl, UriKind.Absolute, out var hu) ? hu.Host : null;
            var cache = new CachedLink(() => LinkAddresses.Discover(homeHost));
            ServiceStatus.Instance.LinkProvider = () => new HeartbeatLink(cache.Get(), server.BoundPort, identity.CertSha256, identity.Token);
            ServiceStatus.Instance.SetLink($"https://0.0.0.0:{server.BoundPort}", null);
        }
        catch (Exception e)
        {
            // A busy port must not take down updates and heartbeat.
            loggerFactory.CreateLogger<LinkHostedService>().LogError(e, "link: failed to start");
            ServiceStatus.Instance.LinkProvider = null;
            ServiceStatus.Instance.SetLink(null, e.Message);
            if (_server is { } failed) await failed.DisposeAsync();
            _server = null;
        }
    }

    /// <summary>Address discovery costs a few system calls; the status window asks every second.</summary>
    private sealed class CachedLink(Func<IReadOnlyList<string>> discover)
    {
        private readonly object _lock = new();
        private IReadOnlyList<string> _value = [];
        private DateTime _at = DateTime.MinValue;
        public IReadOnlyList<string> Get()
        {
            lock (_lock)
            {
                if (DateTime.UtcNow - _at > TimeSpan.FromSeconds(30)) { _value = discover(); _at = DateTime.UtcNow; }
                return _value;
            }
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        ServiceStatus.Instance.LinkProvider = null;
        if (_server is { } s) { await s.StopAsync(ct); await s.DisposeAsync(); }
    }
}

/// <summary>One HttpClient for the life of the process (timeouts are per call).</summary>
public static class SharedHttp
{
    public static readonly HttpClient Client = new() { Timeout = Timeout.InfiniteTimeSpan };
}

/// <summary>Sends pipeline output over the phone's WebSocket.</summary>
public sealed class WebSocketSender(WebSocket ws) : ITurnSender
{
    public Task SendTextAsync(string json, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);

    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
        ws.SendAsync(data, WebSocketMessageType.Binary, true, ct).AsTask();
}
