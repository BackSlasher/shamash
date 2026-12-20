using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>The PC's identity toward the home server: an ECDSA P-256 key, PKCS#8 PEM on disk (docs/home-protocol.md).</summary>
public sealed class HomeKey
{
    private readonly ECDsa _key;
    private HomeKey(ECDsa key) => _key = key;

    public static string DefaultDir()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(baseDir) ? Path.Combine(AppContext.BaseDirectory, "data") : Path.Combine(baseDir, "Shamash");
    }

    /// <summary>Loads home-key.pem from <paramref name="dir"/>, creating it (user-only access) when missing.</summary>
    public static HomeKey LoadOrCreate(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "home-key.pem");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(path))
        {
            key.ImportFromPem(File.ReadAllText(path));
            return new HomeKey(key);
        }
        var pem = key.ExportPkcs8PrivateKeyPem();
        // Create the file empty and restrict it first, then write the secret into it.
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(path, opts))
        {
            RestrictToCurrentUser(path);
            fs.Write(Encoding.ASCII.GetBytes(pem));
        }
        return new HomeKey(key);
    }

    /// <summary>On Windows: drop inherited ACEs and grant only the current user. Elsewhere the 0600 create mode already did it.</summary>
    internal static void RestrictToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var fi = new FileInfo(path);
            var sec = fi.GetAccessControl();
            sec.SetAccessRuleProtection(true, false);
            foreach (System.Security.AccessControl.FileSystemAccessRule r in sec.GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier)))
                sec.RemoveAccessRule(r);
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me,
                System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            fi.SetAccessControl(sec);
        }
        catch
        {
            // Best effort: the default ACL of %LocalAppData% already limits the file to the user, SYSTEM and administrators.
        }
    }

    /// <summary>Writes (or overwrites) a secret file that only the current user can read.</summary>
    internal static void WriteRestricted(string path, byte[] data)
    {
        var opts = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var fs = new FileStream(path, opts);
        RestrictToCurrentUser(path);
        fs.Write(data);
    }

    /// <summary>SubjectPublicKeyInfo PEM, as sent at registration.</summary>
    public string PublicKeyPem() => _key.ExportSubjectPublicKeyInfoPem();

    /// <summary>The message is "{unixSeconds}\n{sha256hex(body)}"; the signature is DER ECDSA-SHA256, base64.</summary>
    public (string Timestamp, string Signature) Sign(byte[] body, DateTimeOffset now)
    {
        var ts = now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sig = _key.SignData(Message(ts, body), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return (ts, Convert.ToBase64String(sig));
    }

    public static byte[] Message(string timestamp, byte[] body) =>
        Encoding.UTF8.GetBytes($"{timestamp}\n{Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant()}");

    public Dictionary<string, string> SignHeaders(string clientId, byte[] body, DateTimeOffset now)
    {
        var (ts, sig) = Sign(body, now);
        return new()
        {
            ["X-Shamash-Client"] = clientId,
            ["X-Shamash-Timestamp"] = ts,
            ["X-Shamash-Signature"] = sig,
        };
    }
}

public sealed record HomeCommand(string Id, string Type, JsonElement? Args);

public sealed record HeartbeatReply(string? DesiredVersion, bool Hold, IReadOnlyList<HomeCommand> Commands);

public sealed record HeartbeatUsage(int Calls, long Input, long CacheWrite, long CacheRead, long Output);
public sealed record HeartbeatError(DateTime At, string Stage, string Message);
public sealed record HeartbeatMachine(string Name, string Os, bool OfficeInstalled, bool? IndexOk,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] System.Text.Json.Nodes.JsonObject? Display = null,
    string? AnthropicKeyHint = null);

/// <summary>The heartbeat's <c>phone</c> object: when the phone last reported and what it said.</summary>
public sealed record HeartbeatPhone(DateTime LastSeenAt, int BatteryLevel, bool Charging);

public sealed record HeartbeatBody(
    string Version, long UptimeSeconds, string Health, DateTime? LastTurnAt, int TurnsToday,
    HeartbeatUsage? UsageToday, HeartbeatError? LastError, object? Phone, HeartbeatMachine? Machine,
    string Update, string? PendingUpdate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HeartbeatLink? Link = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Test = null);

/// <summary>The heartbeat's <c>link</c> object (docs/home-protocol.md): where the phone can reach this PC's link server.</summary>
public sealed record HeartbeatLink(IReadOnlyList<string> Addresses, int Port, string CertSha256, string Token);

/// <summary>A one-time pairing code from the home server.</summary>
public sealed record PairingCode(string Code, DateTimeOffset ExpiresAt);

/// <summary>What the pairing dialog shows: the code plus the two ids the QR payload needs.</summary>
public sealed record PairingOffer(string HomeUrl, string ClientId, PairingCode Code);

public sealed class HomeAuthException(string message) : Exception(message);

/// <summary>The server still rejects the timestamp after the clock offset was applied; not a registration problem.</summary>
public sealed class HomeClockException(string message) : Exception(message);

/// <summary>HTTP client for the home server. Does not retry; <see cref="HomeLinkService"/> owns the schedule.</summary>
public sealed class HomeClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    private readonly HttpClient _http;
    private readonly HomeKey _key;
    private readonly string _clientFile;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger? _log;

    public HomeClient(HttpClient http, Uri baseUri, string dir, HomeKey key, Func<DateTimeOffset>? clock = null, ILogger? log = null)
    {
        _log = log;
        _http = http;
        _key = key;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        BaseUri = baseUri;
        _clientFile = Path.Combine(dir, "home-client.json");
        ClientId = ReadClientId();
    }

    public Uri BaseUri { get; }
    public string? ClientId { get; private set; }

    /// <summary>Server unix time minus local unix time, applied to every signature so a wrong PC clock cannot break the link.</summary>
    public long ClockOffsetSeconds { get; private set; }

    private string? ReadClientId()
    {
        try
        {
            if (!File.Exists(_clientFile)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(_clientFile));
            return doc.RootElement.TryGetProperty("clientId", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } id ? id : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Forgets the stored registration (the server said 401).</summary>
    public void ForgetRegistration()
    {
        ClientId = null;
        try { File.Delete(_clientFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Registers with the enrolment token and stores home-client.json. Throws on 403 and other failures.</summary>
    public async Task RegisterAsync(string enrolToken, string name, string version, CancellationToken ct, bool test = false)
    {
        var fields = new Dictionary<string, object> { ["enrolToken"] = enrolToken, ["publicKeyPem"] = _key.PublicKeyPem(), ["name"] = name, ["version"] = version };
        if (test) fields["test"] = true;  // omitted for the real PC
        var body = JsonSerializer.SerializeToUtf8Bytes(fields, Json);
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, "api/register")) { Content = JsonBody(body) };
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Forbidden) throw new HomeAuthException("registration refused (403, wrong enrolment token?)");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
        var id = doc.RootElement.TryGetProperty("clientId", out var p) ? p.GetString() : null;
        if (string.IsNullOrEmpty(id)) throw new InvalidDataException("register reply has no clientId");
        ClientId = id;
        File.WriteAllText(_clientFile, JsonSerializer.Serialize(new { clientId = id, registeredAt = _clock().UtcDateTime.ToString("o") }));
    }

    /// <summary>Signed heartbeat; see <see cref="PostSignedAsync"/> for the 401 handling.</summary>
    public async Task<HeartbeatReply> HeartbeatAsync(HeartbeatBody hb, CancellationToken ct) =>
        ParseReply(await PostSignedAsync("heartbeat", JsonSerializer.SerializeToUtf8Bytes(hb, Json), ct));

    /// <summary>Signed <c>POST /api/pairing</c>: a fresh pairing code (replaces any outstanding one).</summary>
    public async Task<PairingCode> RequestPairingAsync(CancellationToken ct)
    {
        var bytes = await PostSignedAsync("pairing", "{}"u8.ToArray(), ct);
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (string.IsNullOrEmpty(code)) throw new InvalidDataException("pairing reply has no code");
        if (!root.TryGetProperty("expiresAt", out var e) || e.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(e.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var exp))
            throw new InvalidDataException("pairing reply has no expiresAt");
        return new PairingCode(code, exp);
    }

    /// <summary>Signed <c>POST /api/turns</c>; returns on 200, throws otherwise.</summary>
    public Task UploadTurnsAsync(IReadOnlyList<HomeTurn> turns, CancellationToken ct) =>
        PostSignedAsync("turns", HomeUploadQueue.BuildBody(turns), ct);

    /// <summary>Signed <c>POST /api/samples</c> with the given sample lines (at most 500); returns on 200, throws otherwise.</summary>
    public Task UploadSamplesAsync(IReadOnlyList<string> lines, CancellationToken ct) =>
        PostSignedAsync("samples", StatusSampleStore.BuildBody(lines), ct);

    /// <summary>Signed <c>POST /api/logs</c>; returns on 200, throws otherwise.</summary>
    public Task UploadLogsAsync(IReadOnlyList<LogLine> lines, CancellationToken ct) =>
        PostSignedAsync("logs", HomeLogUpload.BuildBody(lines), ct);

    /// <summary>
    /// Signed POST to api/<paramref name="endpoint"/>, returns the reply body. A 401 carrying serverUnix (stale timestamp)
    /// sets the clock offset and is retried once at once; any other 401 (unknown, revoked or bad signature) throws
    /// <see cref="HomeAuthException"/>.
    /// </summary>
    private async Task<byte[]> PostSignedAsync(string endpoint, byte[] body, CancellationToken ct)
    {
        if (ClientId is null) throw new InvalidOperationException("not registered");
        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, "api/" + endpoint)) { Content = JsonBody(body) };
            foreach (var (k, v) in _key.SignHeaders(ClientId, body, _clock().AddSeconds(ClockOffsetSeconds))) req.Headers.TryAddWithoutValidation(k, v);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                var serverUnix = ReadServerUnix(await resp.Content.ReadAsByteArrayAsync(ct));
                if (serverUnix is null) throw new HomeAuthException($"{endpoint} refused (401)");
                if (attempt > 0) throw new HomeClockException($"{endpoint} refused (401) even with the server clock applied");
                ClockOffsetSeconds = serverUnix.Value - _clock().ToUnixTimeSeconds();
                _log?.LogInformation("home: clock offset {Offset} s (server time used for signing)", ClockOffsetSeconds);
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync(ct);
        }
    }

    private static long? ReadServerUnix(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("serverUnix", out var p)
                && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;
        }
        catch (JsonException) { return null; }
    }

    private HeartbeatReply ParseReply(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.TryGetProperty("serverTime", out var st) && st.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(st.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var server))
        {
            var local = _clock().ToUnixTimeSeconds();
            var diff = server.ToUnixTimeSeconds() - (local + ClockOffsetSeconds);
            if (Math.Abs(diff) > 60) ClockOffsetSeconds = server.ToUnixTimeSeconds() - local;
        }
        string? desired = root.TryGetProperty("desiredVersion", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        var hold = root.TryGetProperty("hold", out var h) && h.ValueKind == JsonValueKind.True;
        var cmds = new List<HomeCommand>();
        if (root.TryGetProperty("commands", out var c) && c.ValueKind == JsonValueKind.Array)
            foreach (var e in c.EnumerateArray())
                cmds.Add(new HomeCommand(
                    e.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "",
                    e.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "",
                    e.TryGetProperty("args", out var a) ? a.Clone() : null));
        return new HeartbeatReply(desired, hold, cmds);
    }

    private static ByteArrayContent JsonBody(byte[] body)
    {
        var c = new ByteArrayContent(body);
        c.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return c;
    }
}

/// <summary>
/// Dials home: registers lazily, then heartbeats at startup and every HomeHeartbeatMinutes. Nothing here can
/// block or fail a turn; every exception is caught and logged at warning, one line per state change.
/// </summary>
public sealed class HomeLinkService : BackgroundService
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);
    private readonly ILogger<HomeLinkService> _log;
    private readonly ShamashSettings? _settings;
    private readonly HttpMessageHandler? _handler;
    private readonly string? _dir;
    /// <summary>A turn is uploaded this long after it finishes (or at the next heartbeat, whichever comes first).</summary>
    private static readonly TimeSpan TurnUploadDelay = TimeSpan.FromSeconds(10);
    private readonly HomeUploadQueue _queue;
    private readonly MemoryLogSink _logSink;
    private readonly UpdateControl _control;
    private readonly StatusSampleStore _samples;
    private readonly string? _configPath;
    private readonly Func<string, string?> _getEnv;
    private bool _stopAfterTick;
    private HomeClient? _client;
    private bool? _lastOk;
    private bool? _lastUploadOk;
    private DateTimeOffset _logsUploadedUntil = DateTimeOffset.MinValue;
    /// <summary>One tick or flush at a time, so the log cursor and the queue are not raced.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    public HomeLinkService(ILogger<HomeLinkService> log)
    {
        _log = log; _queue = HomeUploadQueue.Instance; _logSink = MemoryLogSink.Instance; _control = UpdateControl.Instance;
        _samples = StatusSampleStore.Default;
        _getEnv = Environment.GetEnvironmentVariable;
    }

    /// <summary>Asks the host to stop (clean exit); set by the app. The scheduled-task watchdog starts it again.</summary>
    public Action? StopHost { get; set; }

    /// <summary>Tests: own queue, log sink and update control unless given, so nothing is shared between tests.</summary>
    public HomeLinkService(ILogger<HomeLinkService> log, ShamashSettings settings, HttpMessageHandler? handler, string dir,
        HomeUploadQueue? queue = null, MemoryLogSink? logSink = null, UpdateControl? control = null, StatusSampleStore? samples = null,
        string? configPath = null, Func<string, string?>? getEnv = null)
    {
        _configPath = configPath; _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        _log = log; _settings = settings; _handler = handler; _dir = dir;
        _queue = queue ?? new HomeUploadQueue(); _logSink = logSink ?? new MemoryLogSink(); _control = control ?? new UpdateControl();
        _samples = samples ?? new StatusSampleStore(Path.Combine(dir, "samples.jsonl"));
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            var settings = _settings ?? ShamashSettings.LoadDefault();
            if (string.IsNullOrEmpty(settings.HomeUrl)) { _log.LogInformation("home: homeUrl not set, home link disabled"); return; }
            var interval = TimeSpan.FromMinutes(Math.Max(1, settings.HomeHeartbeatMinutes));
            var failures = 0;
            while (!ct.IsCancellationRequested)
            {
                var ok = await TickAsync(settings, ct);
                failures = ok ? 0 : failures + 1;
                var delay = ok ? interval : TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, 30 * Math.Pow(2, Math.Min(failures - 1, 10))));
                try { await WaitForNextTickAsync(delay, ok, ct); } catch (OperationCanceledException) { return; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { _log.LogWarning("home: link stopped: {Error}", e.GetType().Name + ": " + e.Message); }
    }

    /// <summary>Sleeps until the next heartbeat; a finished turn uploads its batch ~10 s later instead of waiting for it.</summary>
    private async Task WaitForNextTickAsync(TimeSpan delay, bool linkOk, CancellationToken ct)
    {
        var until = DateTime.UtcNow + delay;
        while (DateTime.UtcNow < until)
        {
            if (!await _queue.WaitAsync(until - DateTime.UtcNow, ct)) return;
            if (!linkOk) continue;  // the retry after backoff drains the queue
            var pause = TimeSpan.FromTicks(Math.Min(TurnUploadDelay.Ticks, Math.Max(0, (until - DateTime.UtcNow).Ticks)));
            await Task.Delay(pause, ct);
            await UploadTurnsAsync(ct);
        }
    }

    /// <summary>
    /// Ships what is pending right now (a heartbeat, queued turns, new log lines) and returns when done or after
    /// <paramref name="timeout"/>, whichever is first. For callers about to end the process (the update restart).
    /// Never throws; returns at once when the home link is not configured.
    /// </summary>
    public async Task FlushAsync(TimeSpan timeout)
    {
        try
        {
            var settings = _settings ?? ShamashSettings.LoadDefault();
            if (string.IsNullOrEmpty(settings.HomeUrl)) return;
            using var cts = new CancellationTokenSource(timeout);
            var work = TickAsync(settings, cts.Token);
            // TickAsync honours the token, but a hung handler must not hold the caller either.
            await Task.WhenAny(work, Task.Delay(timeout + TimeSpan.FromMilliseconds(200)));
        }
        catch (Exception e) { _log.LogWarning("home: flush failed: {Error}", e.GetType().Name + ": " + e.Message); }
    }

    /// <summary>One registration-if-needed plus heartbeat. Never throws; returns success.</summary>
    public async Task<bool> TickAsync(ShamashSettings settings, CancellationToken ct)
    {
        try { await _gate.WaitAsync(ct); }
        catch (OperationCanceledException) { return false; }
        try { return await TickLockedAsync(settings, ct); }
        finally { _gate.Release(); }
    }

    private async Task<bool> TickLockedAsync(ShamashSettings settings, CancellationToken ct)
    {
        try
        {
            _client ??= CreateClient(settings);
            if (_client.ClientId is null) await RegisterAsync(settings, ct);
            HeartbeatReply reply;
            try { reply = await _client.HeartbeatAsync(BuildBody(settings.HomeTest, KeyHint(settings)), ct); }
            catch (HomeAuthException)
            {
                // Revoked or lost on the server: register again once, then retry the heartbeat once.
                _log.LogWarning("home: heartbeat refused with 401, registering again");
                _client.ForgetRegistration();
                await RegisterAsync(settings, ct);
                reply = await _client.HeartbeatAsync(BuildBody(settings.HomeTest, KeyHint(settings)), ct);
            }
            ServiceStatus.Instance.HomeOk = true;
            ServiceStatus.Instance.HomeReply(reply.DesiredVersion, reply.Hold);
            Changed(true, "home: heartbeat ok (desired {0}, hold {1})", reply.DesiredVersion ?? "-", reply.Hold);
            await SteerAsync(reply, settings, ct);
            await UploadAsync(ct);
            if (_stopAfterTick) { _stopAfterTick = false; StopHost?.Invoke(); }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception e)
        {
            ServiceStatus.Instance.HomeOk = false;
            Changed(false, "home: link failed: {0}", e.GetType().Name + ": " + Scrub(e.Message, settings));
            // Any HTTP answer (even an error status) means the server is reachable: queued samples may go.
            if (e is HttpRequestException { StatusCode: not null } or HomeAuthException or HomeClockException) await UploadSamplesAsync(ct);
            return false;
        }
        finally
        {
            if (_client is { } c) ServiceStatus.Instance.HomeClockOffsetSeconds = c.ClockOffsetSeconds;
        }
    }

    /// <summary>Applies the reply: hold flag, then the one-shot commands (the server sends each once).</summary>
    private async Task SteerAsync(HeartbeatReply reply, ShamashSettings settings, CancellationToken ct)
    {
        _control.Hold = reply.Hold;
        foreach (var cmd in reply.Commands)
        {
            switch (cmd.Type)
            {
                case "check_update":
                    _log.LogInformation("home: command check_update");
                    _control.TriggerCheck();
                    break;
                case "restart":
                    // Velopack only restarts as part of applying an update; there is no plain restart path to call.
                    _log.LogWarning("home: restart requested; not supported");
                    break;
                case "set_anthropic_key":
                    await SetAnthropicKeyAsync(cmd, settings, ct);
                    break;
                default:
                    _log.LogInformation("home: ignoring unknown command {Type}", cmd.Type);
                    break;
            }
        }
    }

    /// <summary>Last 4 characters of the configured key, or null. The only part of a key that is ever logged or sent.</summary>
    public static string? KeyHint(ShamashSettings s) =>
        s.AnthropicApiKey is { Length: >= 8 } k ? k[^4..] : null;

    /// <summary>
    /// Validates the new key with Anthropic, writes it into config.json and asks the host to stop. Settings and the
    /// Claude model objects are built once at startup (tools hold the key too), so a live swap is not cheap: the
    /// app exits cleanly and the scheduled-task watchdog relaunches it within 5 minutes.
    /// </summary>
    private async Task SetAnthropicKeyAsync(HomeCommand cmd, ShamashSettings settings, CancellationToken ct)
    {
        var key = cmd.Args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String
            ? k.GetString()!.Trim() : "";
        if (!key.StartsWith("sk-ant-", StringComparison.Ordinal) || key.Length < 12 || key.Any(char.IsWhiteSpace))
        {
            _log.LogWarning("home: set_anthropic_key ignored: the value is not an Anthropic key");
            return;
        }
        var tail = key[^4..];
        try
        {
            using var http = _handler is null ? null : new HttpClient(_handler, disposeHandler: false);
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/models");
            req.Headers.Add("x-api-key", key);
            req.Headers.Add("anthropic-version", "2023-06-01");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var resp = await (http ?? SharedHttp.Client).SendAsync(req, cts.Token);
            var code = (int)resp.StatusCode;
            if (code is 401 or 403)
            {
                _log.LogWarning("home: new Anthropic key rejected by Anthropic (HTTP {Status}); kept the current key", code);
                return;
            }
            if (!resp.IsSuccessStatusCode)
                _log.LogWarning("home: could not verify the new Anthropic key (HTTP {Status}); saving it anyway", code);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception e)
        {
            _log.LogWarning("home: could not verify the new Anthropic key ({Error}); saving it anyway", e.GetType().Name);
        }
        try { SaveKey(key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.LogWarning("home: could not save the new Anthropic key ({Error}); kept the current key", e.GetType().Name);
            return;
        }
        if (!string.IsNullOrWhiteSpace(_getEnv("ANTHROPIC_API_KEY")))
        {
            _log.LogWarning("home: Anthropic key saved (ends ...{Tail}), but the ANTHROPIC_API_KEY environment variable overrides config.json; remove the variable for it to apply", tail);
            return;
        }
        _log.LogInformation("home: Anthropic key updated (ends ...{Tail}); restarting to apply", tail);
        _stopAfterTick = true;
    }

    /// <summary>Sets <c>anthropicApiKey</c> in the first existing config file (else the per-user one), keeping every other field; temp file, then atomic replace.</summary>
    private void SaveKey(string key)
    {
        var candidates = ShamashSettings.DefaultConfigCandidates();
        var path = _configPath ?? candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        System.Text.Json.Nodes.JsonObject root = new();
        if (File.Exists(path))
            root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(path),
                documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as System.Text.Json.Nodes.JsonObject
                ?? throw new JsonException("config.json is not an object");
        root["anthropicApiKey"] = key;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
    }

    /// <summary>Right after a heartbeat: queued turns, then new log lines. Never throws; failures keep the data for the next try.</summary>
    private async Task UploadAsync(CancellationToken ct)
    {
        await UploadTurnsAsync(ct);
        await UploadLogsAsync(ct);
        await UploadSamplesAsync(ct);
    }

    /// <summary>Sends the queued status samples oldest first in batches of up to 500; a batch leaves the file only after its 200. Stops at the first failure.</summary>
    private async Task UploadSamplesAsync(CancellationToken ct)
    {
        if (_client?.ClientId is null) return;
        try
        {
            while (true)
            {
                var batch = _samples.Peek();
                if (batch.RawLines == 0) break;
                if (batch.Lines.Count > 0) await _client.UploadSamplesAsync(batch.Lines, ct);
                _samples.Remove(batch);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            ServiceStatus.Instance.HomeOk = false;
            UploadChanged(false, "home: sample upload failed ({0})", e.GetType().Name + ": " + e.Message);
        }
    }

    private async Task UploadTurnsAsync(CancellationToken ct)
    {
        if (_client?.ClientId is null) return;
        var sent = false;
        try
        {
            // Turns are queued in memory only: a restart loses the unsent ones, which is acceptable (the files stay on disk).
            while (_queue.Peek() is { Count: > 0 } batch)
            {
                await _client.UploadTurnsAsync(batch, ct);
                _queue.Remove(batch);
                sent = true;
            }
            UploadChanged(true, "home: turn upload ok");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { UploadChanged(false, "home: turn upload failed ({0}), {1} queued", e.GetType().Name + ": " + e.Message, _queue.Count); }
        ServiceStatus.Instance.HomeUpload(_queue.Count, sent);
    }

    private async Task UploadLogsAsync(CancellationToken ct)
    {
        if (_client?.ClientId is null) return;
        try
        {
            while (true)
            {
                var lines = _logSink.Since(_logsUploadedUntil, HomeLogUpload.MaxLines);
                if (lines.Length == 0) break;
                var wanted = lines.Where(l => HomeLogUpload.Wants(l.Level, l.Message)).ToList();
                if (wanted.Count > 0) await _client.UploadLogsAsync(wanted, ct);
                _logsUploadedUntil = lines[^1].Time;
                if (lines.Length < HomeLogUpload.MaxLines) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { UploadChanged(false, "home: log upload failed ({0})", e.GetType().Name + ": " + e.Message); }
    }

    private void UploadChanged(bool ok, string format, params object[] args)
    {
        if (_lastUploadOk == ok) return;
        _lastUploadOk = ok;
        var msg = string.Format(format, args);
        if (ok) _log.LogInformation("{Message}", msg); else _log.LogWarning("{Message}", msg);
    }

    /// <summary>Asks the home server for a pairing code. Throws InvalidOperationException (message for the owner) when home is not set up.</summary>
    public async Task<PairingOffer> RequestPairingAsync(CancellationToken ct)
    {
        var settings = _settings ?? ShamashSettings.LoadDefault();
        if (string.IsNullOrEmpty(settings.HomeUrl)) throw new InvalidOperationException("homeUrl is not configured, so there is no home server to pair through.");
        if (_client?.ClientId is not { } id) throw new InvalidOperationException("This PC is not registered with the home server yet. Wait for the first heartbeat and try again.");
        var code = await _client.RequestPairingAsync(ct);
        return new PairingOffer(settings.HomeUrl.TrimEnd('/'), id, code);
    }

    private async Task RegisterAsync(ShamashSettings settings, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(settings.HomeEnrolToken)) throw new InvalidOperationException("not registered and homeEnrolToken is not set");
        await _client!.RegisterAsync(settings.HomeEnrolToken, Environment.MachineName, HeartbeatService.AppVersion, ct, settings.HomeTest);
        _log.LogInformation("home: registered as {ClientId}", _client.ClientId);
    }

    private HomeClient CreateClient(ShamashSettings settings)
    {
        var dir = _dir ?? HomeKey.DefaultDir();
        var key = HomeKey.LoadOrCreate(dir);
        var http = _handler is null ? SharedHttp.Client : new HttpClient(_handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
        var url = settings.HomeUrl!.TrimEnd('/') + "/";
        return new HomeClient(http, new Uri(url), dir, key, null, _log);
    }

    // One log line per change between ok and failed (failure text changes do not repeat the line).
    private void Changed(bool ok, string format, params object[] args)
    {
        if (_lastOk == ok) return;
        _lastOk = ok;
        var msg = string.Format(format, args);
        if (ok) _log.LogInformation("{Message}", msg); else _log.LogWarning("{Message}", msg);
    }

    private static string Scrub(string message, ShamashSettings s) =>
        string.IsNullOrEmpty(s.HomeEnrolToken) ? message : message.Replace(s.HomeEnrolToken, "***");

    public static HeartbeatBody BuildBody(bool test = false, string? keyHint = null)
    {
        var st = ServiceStatus.Instance;
        var u = st.UsageToday;
        return new HeartbeatBody(
            st.Version,
            (long)(DateTime.Now - st.StartedAt).TotalSeconds,
            st.Overall.ToString().ToLowerInvariant(),
            st.LastTurnAt?.ToUniversalTime(),
            st.TurnsToday,
            u.Calls > 0 ? new HeartbeatUsage(u.Calls, u.Input, u.CacheWrite, u.CacheRead, u.Output) : null,
            st.LastError is { } e ? new HeartbeatError(e.At.ToUniversalTime(), e.Stage, e.Message) : null,
            st.PhoneBattery is { } pb ? new HeartbeatPhone(pb.SeenAt.ToUniversalTime(), pb.Level, pb.Charging) : null,
            new HeartbeatMachine(Environment.MachineName, RuntimeInformation.OSDescription, OfficeInstalled(), st.IndexOk, DisplayProbeCache.Default.Get(), keyHint),
            st.UpdateState, st.PendingUpdateVersion,
            st.CurrentLink(),
            test ? true : null);
    }

    private static bool OfficeInstalled()
    {
        try { return OperatingSystem.IsWindows() && Type.GetTypeFromProgID("Word.Application") is not null; }
        catch { return false; }
    }
}
