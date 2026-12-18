using System.Net.Security;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Shamash.Pc.Tests;

/// <summary>Test plumbing for the wss link: a server on a random port with a temp identity, and a client that pins its certificate.</summary>
internal sealed class LinkKit : IAsyncDisposable
{
    public const string Token = "test-token-0123456789abcdef";
    public readonly string Dir = Path.Combine(Path.GetTempPath(), "shamash-link-" + Guid.NewGuid().ToString("N"));
    public readonly string IdentityDir;
    public LinkIdentity Identity { get; }
    public LinkServer Server { get; }
    /// <summary>The server's own counters, so tests running in parallel do not share them.</summary>
    public ServiceStatus Status { get; } = new();

    public LinkKit(TurnPipeline? pipeline = null, ILoggerFactory? logs = null)
    {
        IdentityDir = Path.Combine(Dir, "id");
        Identity = LinkIdentity.LoadOrCreate(IdentityDir, Token);
        Server = new LinkServer(logs ?? NullLoggerFactory.Instance, 0, Dir, Identity, pipeline) { Status = Status };
    }

    public Task StartAsync() => Server.StartAsync();

    public Uri Uri => new($"wss://127.0.0.1:{Server.BoundPort}/");

    /// <summary>A client that accepts only the server's pinned certificate.</summary>
    public async Task<ClientWebSocket> ConnectAsync(CancellationToken ct, string? pin = null)
    {
        var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            cert is not null && string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cert.GetRawCertData())).ToLowerInvariant(), pin ?? Identity.CertSha256, StringComparison.Ordinal);
        await ws.ConnectAsync(Uri, ct);
        return ws;
    }

    /// <summary>Inserts the token as the first field of a JSON object message.</summary>
    public static string WithToken(string json, string token = Token) => "{\"token\":\"" + token + "\"," + json.TrimStart()[1..];

    public static Task SendAsync(WebSocket ws, string json, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);

    public Task SendTokenAsync(WebSocket ws, string json, CancellationToken ct) => SendAsync(ws, WithToken(json), ct);

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

internal sealed class ListLoggerFactory : ILoggerFactory
{
    public readonly List<string> Lines = [];
    public void AddProvider(ILoggerProvider p) { }
    public void Dispose() { }
    public ILogger CreateLogger(string name) => new L(Lines);
    private sealed class L(List<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel l) => true;
        public void Log<TState>(LogLevel l, EventId e, TState s, Exception? x, Func<TState, Exception?, string> f) { lock (lines) lines.Add(f(s, x)); }
    }
}

