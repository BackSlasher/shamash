using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Shamash.Pc.Tests;

public class DisplayProbeTests
{
    private sealed class FakeReg : IDisplayRegistry
    {
        public readonly Dictionary<string, object> Vals = new(StringComparer.OrdinalIgnoreCase);   // "H|view|path|name"
        public readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase);
        private static string K(bool h, int v, string p, string n) => $"{(h ? "LM" : "CU")}|{v}|{p}|{n}";
        public void Set(bool h, int v, string p, string n, object val) => Vals[K(h, v, p, n)] = val;
        public object? GetValue(bool h, int v, string p, string n) => Vals.GetValueOrDefault(K(h, v, p, n));
        public IReadOnlyList<string> SubKeyNames(bool h, int v, string p)
        {
            var pre = $"{(h ? "LM" : "CU")}|{v}|{p}\\";
            return Vals.Keys.Where(k => k.StartsWith(pre, StringComparison.OrdinalIgnoreCase)).Select(k => k[pre.Length..].Split('|')[0].Split('\\')[0]).Distinct().ToList();
        }
        public IReadOnlyList<(string, object)> Values(bool h, int v, string p)
        {
            var pre = $"{(h ? "LM" : "CU")}|{v}|{p}|";
            return Vals.Where(kv => kv.Key.StartsWith(pre, StringComparison.OrdinalIgnoreCase)).Select(kv => (kv.Key[pre.Length..], kv.Value)).ToList();
        }
        public string? FileVersion(string exe) => Files.GetValueOrDefault(exe);
    }

    private const string C2R = @"SOFTWARE\Microsoft\Office\ClickToRun\Configuration";
    private const string Gen = @"Software\Microsoft\Office\16.0\Outlook\Options\General";

    [Fact]
    public void Absent_EverythingNullOrOmitted_NeverThrows()
    {
        var j = new DisplayProbe(new FakeReg()).Probe()!;
        var o = j["office"]!;
        foreach (var n in new[] { "c2rProducts", "c2rVersion", "c2rChannel", "platform", "outlookExeVersion", "uiTheme", "outlookGeneral" }) Assert.Null(o[n]);
        Assert.False(o["msiOffice"]!.GetValue<bool>());
        Assert.Null(j["reader"]);
        Assert.Null(new DisplayProbe(new Throwing()).Probe()?["reader"]);
    }

    private sealed class Throwing : IDisplayRegistry
    {
        public object? GetValue(bool h, int v, string p, string n) => throw new InvalidOperationException();
        public IReadOnlyList<string> SubKeyNames(bool h, int v, string p) => throw new InvalidOperationException();
        public IReadOnlyList<(string, object)> Values(bool h, int v, string p) => throw new InvalidOperationException();
        public string? FileVersion(string e) => throw new InvalidOperationException();
    }

    [Fact]
    public void Present_ProducesTheDocumentedShape()
    {
        var r = new FakeReg();
        r.Set(true, 64, C2R, "ProductReleaseIds", "O365ProPlusRetail");
        r.Set(true, 64, C2R, "VersionToReport", "16.0.17928.20156");
        r.Set(true, 64, C2R, "UpdateChannel", "http://officecdn.microsoft.com/pr/492350f6-3a01-4f97-b9c0-c7c6ddf67d60");
        r.Set(true, 64, C2R, "Platform", "x64");
        r.Set(true, 64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE", "", @"C:\Office\OUTLOOK.EXE");
        r.Files[@"C:\Office\OUTLOOK.EXE"] = "16.0.17928.20156";
        r.Set(true, 32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{90160000-0011-0000-0000-0000000FF1CE}", "DisplayName", "x");
        r.Set(false, 64, @"Software\Microsoft\Office\16.0\Common", "UI Theme", 4);
        r.Set(false, 64, Gen, "ReadingPane", 1);
        r.Set(false, 64, Gen, "Blob", new byte[] { 1, 2, 3 });
        r.Set(false, 64, Gen, "Long", new string('x', 300));
        const string rd = @"Software\Adobe\Acrobat Reader\DC";
        r.Set(false, 64, rd + @"\Originals", "iAccessColorPolicy", 2);
        r.Set(false, 64, rd + @"\Originals", "bAccessOverrideDocColors", 0);
        r.Set(false, 64, rd + @"\Originals", "other", 7);
        r.Set(false, 64, rd + @"\Originals\cAccessTextColor", "iAccessRed", 255);
        r.Set(false, 64, rd + @"\Access", "bOverrideLineArtColors", 1);
        r.Set(true, 32, @"SOFTWARE\WOW6432Node\Adobe\Acrobat Reader\DC\InstallPath", "", @"C:\Adobe\Reader");
        r.Files[Path.Combine(@"C:\Adobe\Reader", "AcroRd32.exe")] = "25.1.20467.0";

        var j = new DisplayProbe(r).Probe()!;
        var o = j["office"]!;
        Assert.Equal("O365ProPlusRetail", (string)o["c2rProducts"]!);
        Assert.Equal("16.0.17928.20156", (string)o["c2rVersion"]!);
        Assert.Equal("492350f6-3a01-4f97-b9c0-c7c6ddf67d60", (string)o["c2rChannel"]!);
        Assert.Equal("x64", (string)o["platform"]!);
        Assert.Equal("16.0.17928.20156", (string)o["outlookExeVersion"]!);
        Assert.True(o["msiOffice"]!.GetValue<bool>());
        Assert.Equal(4, (int)o["uiTheme"]!);
        var g = o["outlookGeneral"]!;
        Assert.Equal(1, (int)g["ReadingPane"]!);
        Assert.Equal(3, (int)g["Blob"]!["binaryLength"]!);
        Assert.Equal(100, ((string)g["Long"]!).Length);

        var inst = j["reader"]!["installs"]!.AsArray();
        Assert.Equal("DC", (string)inst[0]!["key"]!);
        Assert.Equal("25.1.20467.0", (string)inst[0]!["exeVersion"]!);
        var dc = j["reader"]!["prefs"]!["DC"]!;
        Assert.Equal(2, (int)dc["originals"]!["iAccessColorPolicy"]!);
        Assert.Null(dc["originals"]!["other"]);
        Assert.Equal(255, (int)dc["originals"]!["cAccessTextColor"]!["iAccessRed"]!);
        Assert.Equal(1, (int)dc["access"]!["bOverrideLineArtColors"]!);
        Assert.DoesNotContain("C:", j.ToJsonString());
    }

    [Fact]
    public void General_IsCappedAt60Values()
    {
        var r = new FakeReg();
        for (var i = 0; i < 100; i++) r.Set(false, 64, Gen, "v" + i.ToString("D3"), i);
        Assert.Equal(60, new DisplayProbe(r).Probe()!["office"]!["outlookGeneral"]!.AsObject().Count);
    }

    [Fact]
    public void Cache_ProbesOncePerSixHours_AndHandsOutCopies()
    {
        var now = DateTimeOffset.Parse("2026-12-20T10:00:00Z");
        var n = 0;
        var c = new DisplayProbeCache(() => new JsonObject { ["n"] = ++n }, () => now);
        var a = c.Get(); c.Get();
        Assert.Equal(1, n);
        now = now.AddHours(5.9); c.Get(); Assert.Equal(1, n);
        now = now.AddHours(0.2); Assert.Equal(2, (int)c.Get()!["n"]!);
        Assert.NotSame(c.Get(), c.Get());
        Assert.Equal(1, (int)a!["n"]!);
    }

    [Fact]
    public void Heartbeat_MachineOmitsDisplayWhenNotWindows_AndSerializesWhenSet()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var m = new HeartbeatMachine("pc", "os", true, null, new JsonObject { ["office"] = new JsonObject { ["uiTheme"] = 4 } });
        var e = JsonSerializer.SerializeToElement(m, web);
        Assert.Equal(4, e.GetProperty("display").GetProperty("office").GetProperty("uiTheme").GetInt32());
        Assert.False(JsonSerializer.SerializeToElement(m with { Display = null }, web).TryGetProperty("display", out _));
    }
}
