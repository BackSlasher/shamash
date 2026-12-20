#pragma warning disable CA1416 // every registry call sits behind OperatingSystem.IsWindows()
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Shamash.Pc;

/// <summary>Read-only registry/file access behind <see cref="DisplayProbe"/>, so tests can fake the PC. Every method returns empty/null for anything absent.</summary>
public interface IDisplayRegistry
{
    /// <summary>The value (int, long, string, byte[], string[]) or null if the key or value is absent. <paramref name="name"/> "" is the default value.</summary>
    object? GetValue(bool hklm, int view, string path, string name);
    IReadOnlyList<string> SubKeyNames(bool hklm, int view, string path);
    IReadOnlyList<(string Name, object Value)> Values(bool hklm, int view, string path);
    /// <summary>File version (e.g. "16.0.17928.20156") of an executable, or null.</summary>
    string? FileVersion(string exePath);
}

/// <summary>The real registry; Windows only (everything else answers "absent").</summary>
public sealed class WindowsDisplayRegistry : IDisplayRegistry
{
    private static Microsoft.Win32.RegistryKey? Open(bool hklm, int view, string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var bv = view == 32 ? Microsoft.Win32.RegistryView.Registry32 : Microsoft.Win32.RegistryView.Registry64;
            using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hklm ? Microsoft.Win32.RegistryHive.LocalMachine : Microsoft.Win32.RegistryHive.CurrentUser, bv);
            return root.OpenSubKey(path, writable: false);
        }
        catch { return null; }
    }

    public object? GetValue(bool hklm, int view, string path, string name)
    {
        try { using var k = Open(hklm, view, path); return k?.GetValue(name); } catch { return null; }
    }

    public IReadOnlyList<string> SubKeyNames(bool hklm, int view, string path)
    {
        try { using var k = Open(hklm, view, path); return k?.GetSubKeyNames() ?? []; } catch { return []; }
    }

    public IReadOnlyList<(string Name, object Value)> Values(bool hklm, int view, string path)
    {
        try
        {
            using var k = Open(hklm, view, path);
            if (k is null) return [];
            var r = new List<(string, object)>();
            foreach (var n in k.GetValueNames())
                if (k.GetValue(n) is { } v) r.Add((n, v));
            return r;
        }
        catch { return []; }
    }

    public string? FileVersion(string exePath)
    {
        try { return File.Exists(exePath) ? FileVersionInfo.GetVersionInfo(exePath).FileVersion : null; } catch { return null; }
    }
}

/// <summary>
/// A read-only probe of display-related settings (Office Click-to-Run, Outlook options, Adobe Reader accessibility colours),
/// reported as the heartbeat's <c>machine.display</c> (docs/home-protocol.md) so fixes can be designed remotely.
/// Never throws; anything absent is null/omitted; strings are cut to 100 chars; no paths other than exe versions leave the PC.
/// </summary>
public sealed class DisplayProbe(IDisplayRegistry reg)
{
    public const int MaxString = 100;
    public const int MaxValues = 60;
    private const string C2R = @"SOFTWARE\Microsoft\Office\ClickToRun\Configuration";

    public JsonObject? Probe()
    {
        try
        {
            return new JsonObject
            {
                ["office"] = Safe(Office),
                ["reader"] = Safe(Reader),
            };
        }
        catch { return null; }
    }

    private static JsonNode? Safe(Func<JsonNode?> f) { try { return f(); } catch { return null; } }

    private string? C2rString(string name) =>
        Text(reg.GetValue(true, 64, C2R, name)) ?? Text(reg.GetValue(true, 32, C2R, name));

    private static string? Text(object? v) => v is string s && s.Length > 0 ? Cut(s) : null;
    private static string Cut(string s) => s.Length > MaxString ? s[..MaxString] : s;

    private static string? LastSegment(string? url)
    {
        if (url is null) return null;
        var seg = url.TrimEnd('/', '\\').Split('/', '\\').LastOrDefault();
        return string.IsNullOrEmpty(seg) ? null : Cut(seg);
    }

    private JsonNode? Office()
    {
        var channel = LastSegment(C2rString("UpdateChannel")) ?? LastSegment(C2rString("CDNBaseUrl"));
        return new JsonObject
        {
            ["c2rProducts"] = C2rString("ProductReleaseIds"),
            ["c2rVersion"] = C2rString("VersionToReport"),
            ["c2rChannel"] = channel,
            ["platform"] = C2rString("Platform"),
            ["outlookExeVersion"] = Safe(OutlookVersion) is JsonValue v ? v : null,
            ["msiOffice"] = MsiOffice(),
            ["uiTheme"] = reg.GetValue(false, 64, @"Software\Microsoft\Office\16.0\Common", "UI Theme") is int t ? t : null,
            ["outlookGeneral"] = Dump(reg.Values(false, 64, @"Software\Microsoft\Office\16.0\Outlook\Options\General")),
        };
    }

    private JsonNode? OutlookVersion()
    {
        const string ap = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE";
        var raw = Text2(reg.GetValue(true, 64, ap, "")) ?? Text2(reg.GetValue(true, 32, ap, ""));
        if (raw is null) return null;
        var p = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
        var v = reg.FileVersion(p);
        return v is null ? null : JsonValue.Create(Cut(v));
    }

    private static string? Text2(object? v) => v is string s && s.Length > 0 ? s : null;   // uncut: a path, only used locally

    private bool MsiOffice()
    {
        foreach (var view in new[] { 64, 32 })
            foreach (var n in reg.SubKeyNames(true, view, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                if (n.EndsWith("0FF1CE}", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>name → value: numbers as numbers, strings cut to 100 chars, binary as {"binaryLength":n}; at most 60 values; null if the key is absent.</summary>
    private static JsonObject? Dump(IReadOnlyList<(string Name, object Value)> values)
    {
        if (values.Count == 0) return null;
        var o = new JsonObject();
        foreach (var (n, v) in values.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (o.Count >= MaxValues) break;
            o[Cut(n)] = Convert(v);
        }
        return o;
    }

    private static JsonNode? Convert(object v) => v switch
    {
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        string s => JsonValue.Create(Cut(s)),
        byte[] b => new JsonObject { ["binaryLength"] = b.Length },
        string[] m => JsonValue.Create(Cut(string.Join("|", m))),
        _ => JsonValue.Create(Cut(v.ToString() ?? "")),
    };

    private JsonNode? Reader()
    {
        var installs = new JsonArray();
        var prefs = new JsonObject();
        // (HKCU product key, HKLM product key, exe name, prefix for the result key)
        foreach (var (cu, lm, exe, prefix) in new[]
        {
            (@"Software\Adobe\Acrobat Reader", @"Adobe\Acrobat Reader", "AcroRd32.exe", ""),
            (@"Software\Adobe\Adobe Acrobat", @"Adobe\Adobe Acrobat", "Acrobat.exe", "Acrobat:"),
        })
        {
            foreach (var ver in reg.SubKeyNames(false, 64, cu).Take(20))
            {
                var key = prefix + Cut(ver);
                installs.Add(new JsonObject { ["key"] = key, ["exeVersion"] = ExeVersion(lm, ver, exe) });
                var p = Prefs(cu + "\\" + ver);
                if (p is not null) prefs[key] = p;
            }
        }
        if (installs.Count == 0) return null;
        return new JsonObject { ["installs"] = installs, ["prefs"] = prefs };
    }

    private string? ExeVersion(string lmKey, string ver, string exe)
    {
        foreach (var view in new[] { 32, 64 })
        {
            var dir = Text2(reg.GetValue(true, view, @"SOFTWARE\" + (view == 32 ? @"WOW6432Node\" : "") + lmKey + "\\" + ver + @"\InstallPath", ""));
            if (dir is null) continue;
            var v = reg.FileVersion(Path.Combine(dir.Trim().Trim('"'), exe));
            if (v is not null) return Cut(v);
        }
        return null;
    }

    private JsonObject? Prefs(string verPath)
    {
        var originals = new JsonObject();
        foreach (var (n, v) in reg.Values(false, 64, verPath + @"\Originals").OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (originals.Count >= MaxValues) break;
            if (IsAccess(n)) originals[Cut(n)] = Convert(v);
        }
        foreach (var sub in reg.SubKeyNames(false, 64, verPath + @"\Originals").OrderBy(x => x, StringComparer.Ordinal))
        {
            if (originals.Count >= MaxValues) break;
            if (!sub.StartsWith("cAccess", StringComparison.Ordinal)) continue;
            var d = Dump(reg.Values(false, 64, verPath + @"\Originals\" + sub));
            originals[Cut(sub)] = d ?? new JsonObject();
        }
        var access = Dump(reg.Values(false, 64, verPath + @"\Access"));
        if (originals.Count == 0 && access is null) return null;
        return new JsonObject { ["originals"] = originals, ["access"] = access };
    }

    private static bool IsAccess(string n) =>
        n.StartsWith("iAccess", StringComparison.Ordinal) || n.StartsWith("bAccess", StringComparison.Ordinal) || n.StartsWith("cAccess", StringComparison.Ordinal);
}

/// <summary>Holds the probe result for <see cref="Interval"/> (it only changes when the owner changes settings).</summary>
public sealed class DisplayProbeCache(Func<JsonObject?> probe, Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private static readonly Lazy<DisplayProbeCache> DefaultCache = new(() =>
        new(() => OperatingSystem.IsWindows() ? new DisplayProbe(new WindowsDisplayRegistry()).Probe() : null, () => DateTimeOffset.UtcNow));
    public static DisplayProbeCache Default => DefaultCache.Value;

    private readonly object _lock = new();
    private JsonObject? _value;
    private DateTimeOffset? _at;

    public JsonObject? Get()
    {
        lock (_lock)
        {
            var now = clock();
            if (_at is null || now - _at >= Interval)
            {
                try { _value = probe(); } catch { _value = null; }
                _at = now;
            }
            return _value?.DeepClone() as JsonObject;   // a JsonNode has one parent; hand out a copy
        }
    }
}
