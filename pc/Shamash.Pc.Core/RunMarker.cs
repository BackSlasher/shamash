using System.Text.Json;

namespace Shamash.Pc;

/// <summary>
/// <c>running.json</c> in the data dir: written at start, deleted on graceful shutdown. One left behind means the previous
/// run was killed or crashed (or the PC lost power); the next start reports it.
/// </summary>
public static class RunMarker
{
    public const string FileName = "running.json";

    /// <summary>Writes the marker and returns the warning text for a previous unclean run, or null.</summary>
    public static string? Begin(string dir, string version, DateTimeOffset now, StatusSampleStore? samples = null, int? pid = null)
    {
        var path = Path.Combine(dir, FileName);
        string? warning = null;
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var r = doc.RootElement;
                string Str(string k) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty(k, out var v) ? v.ToString() : "?";
                warning = $"service: previous run (version {Str("version")}, started {Str("startedAt")}) did not shut down cleanly; last status sample at {LastSampleAt(samples) ?? "none"}";
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            warning = "service: previous run did not shut down cleanly (marker unreadable); last status sample at " + (LastSampleAt(samples) ?? "none");
        }
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                pid = pid ?? Environment.ProcessId,
                version,
                startedAt = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* best effort */ }
        return warning;
    }

    public static void End(string dir)
    {
        try { File.Delete(Path.Combine(dir, FileName)); } catch { /* best effort */ }
    }

    /// <summary>The <c>at</c> of the last sample line in the store, or null.</summary>
    public static string? LastSampleAt(StatusSampleStore? store)
    {
        if (store is null || !File.Exists(store.FilePath)) return null;
        try
        {
            foreach (var line in File.ReadAllLines(store.FilePath).Reverse())
            {
                if (line.Trim().Length == 0) continue;
                try
                {
                    using var d = JsonDocument.Parse(line);
                    if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("at", out var at)) return at.ToString();
                }
                catch (JsonException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
