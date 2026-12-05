using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>Where <see cref="UpdateSeenStore"/> keeps its JSON text; null from Read means nothing stored.</summary>
public interface ISeenBacking
{
    string? Read();
    void Write(string json);
}

/// <summary>File backing (update-seen.json next to config.json). Never throws; logs the first failure only.</summary>
public sealed class FileSeenBacking(string path, ILogger? log = null) : ISeenBacking
{
    private bool _logged;

    public string? Read()
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) { Fail(ex); return null; }
    }

    public void Write(string json)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception ex)
    {
        if (_logged) return;
        _logged = true;
        log?.LogWarning(ex, "update-seen.json unusable ({Path}); first-seen times may be lost", path);
    }
}

/// <summary>Remembers when each update version was first seen, across restarts (version to ISO-8601 UTC).</summary>
public sealed class UpdateSeenStore(ISeenBacking backing)
{
    /// <summary>The stored first-seen time of <paramref name="version"/>, or <paramref name="now"/> (recorded) when new.
    /// Versions other than this one and <paramref name="runningVersion"/> are dropped.</summary>
    public DateTime FirstSeen(string version, DateTime now, string? runningVersion = null)
    {
        var map = Load();
        var changed = map.RemoveWhere(k => k != version && k != runningVersion);
        DateTime result;
        if (map.TryGetValue(version, out var s) &&
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
            result = t;
        else
        {
            result = now.ToUniversalTime();
            map[version] = result.ToString("O", CultureInfo.InvariantCulture);
            changed = true;
        }
        if (changed) backing.Write(JsonSerializer.Serialize(map));
        return result;
    }

    private Dictionary<string, string> Load()
    {
        try
        {
            var json = backing.Read();
            if (!string.IsNullOrWhiteSpace(json))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        }
        catch (Exception) { /* corrupt: start over */ }
        return [];
    }
}

internal static class DictExt
{
    public static bool RemoveWhere(this Dictionary<string, string> d, Func<string, bool> pred)
    {
        var dead = d.Keys.Where(pred).ToList();
        foreach (var k in dead) d.Remove(k);
        return dead.Count > 0;
    }
}
