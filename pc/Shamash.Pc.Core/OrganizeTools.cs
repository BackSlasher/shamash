using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shamash.Pc;

public sealed record DupGroup(string Keeper, IReadOnlyList<string> Duplicates, string Kind, double Similarity);

public sealed class OrganizePlan(string id, string folder, IReadOnlyList<DupGroup> groups)
{
    public string Id { get; } = id;
    public string Folder { get; } = folder;
    public IReadOnlyList<DupGroup> Groups { get; } = groups;
    public bool Applied { get; set; }
    public bool Undone { get; set; }
    public int DuplicateCount => Groups.Sum(g => g.Duplicates.Count);
}

/// <summary>Plans, the move journal and the plan-file opener, shared by the three organise tools.</summary>
public sealed class OrganizeStore(string journalPath, Action<string>? openFile = null, Func<string, CancellationToken, bool>? bringToFront = null)
{
    public const string DuplicatesFolder = "כפולים";

    /// <summary>The store the running service uses: process-wide plans, journal under LocalAppData.</summary>
    public static OrganizeStore Default { get; } = new(DefaultJournalPath(), DefaultOpen, DefaultBringToFront);

    private readonly object _lock = new();
    private readonly Dictionary<string, OrganizePlan> _plans = new();
    private int _counter;
    public string JournalPath { get; } = journalPath;
    public Action<string>? OpenFile { get; } = openFile;

    /// <summary>After OpenFile: finds the window of the plan file and brings it to the front; true when it did. Null where there is no window to find.</summary>
    public Func<string, CancellationToken, bool>? BringToFront { get; } = bringToFront;

    public const int FrontWaitSeconds = 5;

    /// <summary>Tries <paramref name="attempt"/> every <paramref name="interval"/> until it returns true or <paramref name="total"/> has passed.</summary>
    public static bool Poll(Func<bool> attempt, TimeSpan total, TimeSpan interval, Action<TimeSpan> sleep, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; ; waited += interval)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt()) return true;
            if (waited + interval > total) return false;
            sleep(interval);
        }
    }

    /// <summary>Waits up to 5 s for a window titled with the plan file's name (Notepad) and takes the foreground with the same workaround as focus_document.</summary>
    private static bool DefaultBringToFront(string planFile, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return false;
#pragma warning disable CA1416
        var name = Path.GetFileNameWithoutExtension(planFile);
        return Poll(() =>
        {
            var w = WindowNative.VisibleWindows().FirstOrDefault(x => x.Title.Contains(name, StringComparison.OrdinalIgnoreCase));
            return w is not null && WindowNative.BringToFront(w.Handle) is not null;
        }, TimeSpan.FromSeconds(FrontWaitSeconds), TimeSpan.FromMilliseconds(250), Thread.Sleep, ct);
#pragma warning restore CA1416
    }

    public OrganizePlan Add(string folder, IReadOnlyList<DupGroup> groups)
    {
        lock (_lock)
        {
            var plan = new OrganizePlan("p" + (++_counter).ToString(CultureInfo.InvariantCulture), folder, groups);
            _plans[plan.Id] = plan;
            return plan;
        }
    }

    /// <summary>The newest plan created in this process that has not been applied yet.</summary>
    public OrganizePlan? LastUnapplied()
    {
        lock (_lock) return _plans.Values.Where(p => !p.Applied).MaxBy(p => int.Parse(p.Id[1..], CultureInfo.InvariantCulture));
    }

    public OrganizePlan? Get(string id) { lock (_lock) return _plans.GetValueOrDefault(id.Trim()); }

    public static string DefaultJournalPath()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(string.IsNullOrEmpty(local) ? "." : local, "Shamash", "moves.log");
    }

    private static void DefaultOpen(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        ChildProcess.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }

    public static IReadOnlyList<IAgentTool> CreateTools(IReadOnlyList<string> roots, OrganizeStore? store = null, int maxFiles = ShamashSettings.DefaultMaxOrganizeFiles)
    {
        store ??= Default;
        return [new FindDuplicatesTool(roots, store, maxFiles), new ApplyPlanTool(store), new UndoPlanTool(store)];
    }
}

/// <summary>
/// Limits of the near-duplicate pass of find_duplicates: how much of each file it reads, which PDFs it skips and how long
/// it may run. Clock and Reader are injectable so tests can force the partial path without waiting.
/// </summary>
public sealed record NearPassBudget(
    int MaxChars = 20_000,
    long MaxPdfBytes = 5L * 1024 * 1024,
    TimeSpan MaxTime = default,
    TimeProvider? Clock = null,
    Func<string, int, string>? Reader = null)
{
    public static readonly TimeSpan DefaultTime = TimeSpan.FromSeconds(20);
    public TimeSpan Time => MaxTime == default ? DefaultTime : MaxTime;
    public TimeProvider ClockOrSystem => Clock ?? TimeProvider.System;
    public string Read(string path) => (Reader ?? DocumentReader.ReadText)(path, MaxChars);
}

public sealed class FindDuplicatesTool(IReadOnlyList<string> roots, OrganizeStore store, int maxFiles = ShamashSettings.DefaultMaxOrganizeFiles, NearPassBudget? nearBudget = null) : IBackgroundTool
{
    public const string PartialLine = "near-duplicate check: partial (time budget)";
    private readonly NearPassBudget _budget = nearBudget ?? new NearPassBudget();

    public const long MaxFileBytes = 50L * 1024 * 1024;
    public const double NearThreshold = 0.8;
    public const double SizeRatio = 0.7;
    public const int MaxGroupsReturned = 30;
    private static readonly string[] NearExtensions = [".docx", ".txt", ".pdf"];
    private static readonly string[] Markers = ["עותק", "copy", "(1)"];

    public string Name => "find_duplicates";
    public string Description =>
        "Scans a folder for exact and near-duplicate files and makes a PLAN to move the extra copies into a subfolder named כפולים. Nothing is moved. " +
        "The plan is also written as a text file in the folder and opened on the screen. Describe the plan to the user and ask for confirmation before apply_plan. " +
        "folder is as search shows it (Desktop/..., Documents/...), a Hebrew root name (מסמכים, שולחן העבודה), or a full path.";
    public string InputSchema => """
        {"type":"object","properties":{"folder":{"type":"string","description":"Folder as search shows it (Desktop/..., Documents/...), a Hebrew root name, or a full path"},"include_subfolders":{"type":"boolean","description":"Default true"}},"required":["folder"]}
        """;

    public Task<string> RunAsync(JsonElement input, CancellationToken ct) => Task.Run(() => Run(input, ct), ct);

    private sealed record Item(string Path, string Rel, long Size, DateTime Modified);

    private string Run(JsonElement input, CancellationToken ct)
    {
        var folderArg = ToolText.GetString(input, "folder");
        if (string.IsNullOrWhiteSpace(folderArg)) return "error: folder is required";
        var recurse = !(input.ValueKind == JsonValueKind.Object && input.TryGetProperty("include_subfolders", out var p) && p.ValueKind == JsonValueKind.False);
        var folder = ResolveFolder(roots, folderArg);
        if (folder is null) return "error: folder not under a document root";
        if (!Directory.Exists(folder)) return "error: folder not found";

        var items = new List<Item>();
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = recurse, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in Directory.EnumerateFiles(folder, "*", opts))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(folder, f);
                if (rel.StartsWith(OrganizeStore.DuplicatesFolder + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
                if (Path.GetFileName(f).StartsWith("תוכנית סידור", StringComparison.Ordinal)) continue;
                if (FileSkip.IsIgnored(f)) continue;
                var fi = new FileInfo(f);
                if (fi.Length > MaxFileBytes) continue;
                if (items.Count >= maxFiles) return $"error: folder has more than {maxFiles} files (limit maxOrganizeFiles); choose a smaller folder";
                items.Add(new Item(f, rel, fi.Length, fi.LastWriteTimeUtc));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"error: could not scan folder ({e.GetType().Name})"; }

        // Exact duplicates: group by size, then SHA-256.
        var clusters = new List<(List<Item> Members, string Kind, double Sim)>();
        var singles = new List<List<Item>>(); // each entry is a cluster of identical files (size >= 1)
        foreach (var sizeGroup in items.GroupBy(i => i.Size))
        {
            ct.ThrowIfCancellationRequested();
            if (sizeGroup.Count() == 1) { singles.Add([sizeGroup.First()]); continue; }
            foreach (var h in sizeGroup.Select(i => (Item: i, Hash: Hash(i.Path))).Where(x => x.Hash is not null).GroupBy(x => x.Hash!))
                singles.Add(h.Select(x => x.Item).ToList());
        }
        var exact = singles.Where(s => s.Count > 1).ToList();
        foreach (var e in exact) clusters.Add((e, "exact", 1.0));

        // Near duplicates among cluster representatives of docx/txt/pdf.
        var reps = singles.Select(s => (Cluster: s, Keeper: PickKeeper(s))).Where(x => NearExtensions.Contains(Path.GetExtension(x.Keeper.Path), StringComparer.OrdinalIgnoreCase)).ToList();
        var clock = _budget.ClockOrSystem;
        var passStart = clock.GetTimestamp();
        bool OutOfTime() => clock.GetElapsedTime(passStart) >= _budget.Time;
        var partial = false;
        var shingles = new List<HashSet<string>?>();
        foreach (var r in reps)
        {
            ct.ThrowIfCancellationRequested();
            if (partial || OutOfTime()) { partial = true; shingles.Add(null); continue; }
            var isPdf = Path.GetExtension(r.Keeper.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
            shingles.Add(isPdf && r.Keeper.Size > _budget.MaxPdfBytes ? null : Shingles(r.Keeper.Path));
        }
        var parent = Enumerable.Range(0, reps.Count).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        var minSim = new Dictionary<int, double>();
        for (var i = 0; i < reps.Count; i++)
        {
            if (shingles[i] is null) continue;
            if (OutOfTime()) { partial = true; break; }
            for (var j = i + 1; j < reps.Count; j++)
            {
                if (shingles[j] is null) continue;
                long a = reps[i].Keeper.Size, b = reps[j].Keeper.Size;
                if (Math.Min(a, b) < SizeRatio * Math.Max(a, b)) continue;
                var sim = Jaccard(shingles[i]!, shingles[j]!);
                if (sim < NearThreshold) continue;
                int ri = Find(i), rj = Find(j);
                var cur = Math.Min(sim, Math.Min(minSim.GetValueOrDefault(ri, 1.0), minSim.GetValueOrDefault(rj, 1.0)));
                if (ri != rj) parent[rj] = ri;
                minSim[Find(i)] = cur;
            }
        }
        var inNear = new HashSet<int>();
        foreach (var grp in Enumerable.Range(0, reps.Count).GroupBy(Find).Where(g => g.Count() > 1))
        {
            var members = grp.SelectMany(ix => reps[ix].Cluster).ToList();
            foreach (var ix in grp) inNear.Add(ix);
            clusters.Add((members, "near", minSim.GetValueOrDefault(grp.Key, NearThreshold)));
            // the exact clusters swallowed by this near group are no longer separate groups
            foreach (var ix in grp) clusters.RemoveAll(c => c.Kind == "exact" && ReferenceEquals(c.Members, reps[ix].Cluster));
        }

        var groups = new List<DupGroup>();
        foreach (var c in clusters.OrderBy(c => PickKeeper(c.Members).Rel, StringComparer.Ordinal))
        {
            var keeper = PickKeeper(c.Members);
            var dups = c.Members.Where(m => m != keeper).OrderBy(m => m.Rel, StringComparer.Ordinal).Select(m => m.Path).ToList();
            groups.Add(new DupGroup(keeper.Path, dups, c.Kind, Math.Round(c.Sim, 2)));
        }

        var plan = store.Add(folder, groups);
        var bytes = groups.Sum(g => g.Duplicates.Sum(d => new FileInfo(d).Length));
        var planFile = WritePlanFile(plan, folder);
        var front = "";
        if (planFile is not null)
        {
            var opened = false;
            try { store.OpenFile?.Invoke(planFile); opened = store.OpenFile is not null; } catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
            if (opened && store.BringToFront is { } bring)
            {
                var ok = false;
                try { ok = bring(planFile, ct); } catch (Exception e) when (e is not OperationCanceledException) { }
                front = ok ? "; plan opened in front" : "; plan opened (could not bring to front)";
            }
        }

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"plan_id: {plan.Id}\nfolder: {Path.GetFileName(folder)}\nscanned: {items.Count} files\ngroups: {groups.Count}\nduplicate files: {plan.DuplicateCount}\nbytes: {bytes}\n");
        sb.Append(planFile is null ? "plan file: not written\n" : "plan file: written and opened on screen" + front + "\n");
        if (partial) sb.Append(PartialLine).Append('\n');
        var n = 0;
        foreach (var g in groups.Take(MaxGroupsReturned))
        {
            n++;
            sb.Append(CultureInfo.InvariantCulture, $"{n}. {g.Kind} {g.Similarity:0.00} | keep: {Path.GetRelativePath(folder, g.Keeper)} | extra: {string.Join("; ", g.Duplicates.Select(d => Path.GetRelativePath(folder, d)))}\n");
        }
        if (groups.Count > MaxGroupsReturned) sb.Append(CultureInfo.InvariantCulture, $"[truncated: showing {MaxGroupsReturned} of {groups.Count} groups; the plan file has all of them]\n");
        if (groups.Count == 0) sb.Append("no duplicates found\n");
        return sb.ToString().TrimEnd();
    }

    internal static string? ResolveFolder(IReadOnlyList<string> roots, string path) => PathResolver.ResolveFolder(path, roots);

    internal static string? Hash(string path)
    {
        try { using var s = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(s)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private HashSet<string>? Shingles(string path)
    {
        string text;
        try { text = _budget.Read(path); } catch (Exception) { return null; }
        return ShinglesOf(text);
    }

    internal static HashSet<string>? ShinglesOf(string text)
    {
        var words = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 3) return null;
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 2 < words.Length; i++) set.Add(words[i] + " " + words[i + 1] + " " + words[i + 2]);
        return set;
    }

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        var (small, big) = a.Count <= b.Count ? (a, b) : (b, a);
        var inter = small.Count(big.Contains);
        return (double)inter / (a.Count + b.Count - inter);
    }

    private static bool HasMarker(string path)
    {
        var n = Path.GetFileNameWithoutExtension(path);
        return Markers.Any(m => n.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static Item PickKeeper(List<Item> members) =>
        members.OrderByDescending(m => m.Modified)
            .ThenBy(m => HasMarker(m.Path))
            .ThenBy(m => Path.GetFileName(m.Path).Length)
            .ThenBy(m => m.Path, StringComparer.Ordinal).First();

    private static string? WritePlanFile(OrganizePlan plan, string folder)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"תוכנית סידור {plan.Id}: {plan.Groups.Count} קבוצות, {plan.DuplicateCount} קבצים כפולים\n");
            sb.Append("שום דבר עוד לא הועבר. הקבצים לא יימחקו, רק יועברו.\n\n");
            var i = 0;
            foreach (var g in plan.Groups)
            {
                i++;
                sb.Append(CultureInfo.InvariantCulture, $"קבוצה {i} ({(g.Kind == "exact" ? "זהים" : "דומים מאוד " + g.Similarity.ToString("0.00", CultureInfo.InvariantCulture))})\n");
                sb.Append("  נשאר: ").Append(Path.GetRelativePath(folder, g.Keeper)).Append('\n');
                foreach (var d in g.Duplicates)
                {
                    var rel = Path.GetRelativePath(folder, d);
                    sb.Append("  ").Append(rel).Append("  → יועבר אל: ").Append(OrganizeStore.DuplicatesFolder).Append('\\').Append(rel).Append('\n');
                }
                sb.Append('\n');
            }
            var path = Path.Combine(folder, "תוכנית סידור " + DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture) + ".txt");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

public sealed class ApplyPlanTool(OrganizeStore store) : IBackgroundTool
{
    /// <summary>A move run that the turn ending must not cut short: it finishes in the background (journal written either way).</summary>
    public bool MustFinish => true;

    public string Name => "apply_plan";
    public string Description =>
        "Carries out a plan from find_duplicates: moves the extra copies into the כפולים subfolder. Never deletes, never overwrites. " +
        "plan_id is optional: without it the most recently created plan that has not been applied yet is used (plan ids are not remembered between turns, so normally leave it out). " +
        "Call only after the user clearly said yes to that plan in a later turn.";
    public string InputSchema => """{"type":"object","properties":{"plan_id":{"type":"string","description":"Optional. Default: the most recently created plan not yet applied."}}}""";

    public Task<string> RunAsync(JsonElement input, CancellationToken ct) => Task.Run(() => Run(input, ct), ct);

    private string Run(JsonElement input, CancellationToken ct)
    {
        var id = ToolText.GetString(input, "plan_id");
        var plan = string.IsNullOrWhiteSpace(id) ? store.LastUnapplied() : store.Get(id);
        if (plan is null)
        {
            if (string.IsNullOrWhiteSpace(id)) return "error: no plan waiting to be applied; run find_duplicates first";
            var last = store.LastUnapplied();
            return "error: unknown plan" + (last is null ? "" : $"; the plan that would be applied by default is {last.Id}");
        }
        if (plan.Applied) return plan.Undone ? "error: plan was already applied and undone; run find_duplicates again" : "error: plan already applied";
        plan.Applied = true;

        var target = Path.Combine(plan.Folder, OrganizeStore.DuplicatesFolder);
        var moved = new List<(string From, string To)>();
        var skipped = 0;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store.JournalPath)!);
            foreach (var d in plan.Groups.SelectMany(g => g.Duplicates))
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(d)) { skipped++; continue; }
                var dest = FreeName(Path.Combine(target, Path.GetRelativePath(plan.Folder, d)));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(d, dest, overwrite: false);
                moved.Add((d, dest));
                File.AppendAllText(store.JournalPath, string.Join('\t', DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), plan.Id, Clean(d), Clean(dest)) + "\n", new UTF8Encoding(false));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"error: stopped after {moved.Count} moves ({e.GetType().Name}); undo_plan can restore them";
        }
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"applied plan {plan.Id}\nmoved: {moved.Count} files into {OrganizeStore.DuplicatesFolder}\nskipped (missing): {skipped}\n");
        foreach (var (f, t) in moved.Take(5)) sb.Append(Path.GetRelativePath(plan.Folder, f)).Append(" -> ").Append(Path.GetRelativePath(plan.Folder, t)).Append('\n');
        if (moved.Count > 5) sb.Append("...\n");
        sb.Append("undo is possible with undo_plan");
        return sb.ToString();
    }

    private static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ');

    internal static string FreeName(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var c = Path.Combine(dir, $"{name} ({n}){ext}");
            if (!File.Exists(c) && !Directory.Exists(c)) return c;
        }
    }
}

public sealed class UndoPlanTool(OrganizeStore store) : IBackgroundTool
{
    public bool MustFinish => true;

    public string Name => "undo_plan";
    public string Description => "Reverts a whole deduplication plan applied with apply_plan (all its moves at once). Use this when the user wants the folder back as it was after organising. Not for sorting sittings. Moves the files back using the move journal; never overwrites. " +
        "plan_id is optional: without it the most recently applied plan that has not been undone is reverted (plan ids are not remembered between turns, so normally leave it out). The result names the plan that was undone.";
    public string InputSchema => """{"type":"object","properties":{"plan_id":{"type":"string","description":"Optional. Default: the most recently applied plan not yet undone."}}}""";

    public Task<string> RunAsync(JsonElement input, CancellationToken ct) => Task.Run(() => Run(input, ct), ct);

    private static readonly System.Text.RegularExpressions.Regex PlanTag = new(@"^p\d+$");

    private string Run(JsonElement input, CancellationToken ct)
    {
        var id = ToolText.GetString(input, "plan_id")?.Trim();
        if (!File.Exists(store.JournalPath))
            return string.IsNullOrEmpty(id) ? "error: no applied plan to undo" : "error: unknown plan " + id + "; no applied plan to undo";

        // Live lines per plan tag: journal lines minus those cancelled by "undo:<tag>" lines (oldest cancelled first).
        var lines = new List<(string Tag, string From, string To)>();
        var cancelled = new Dictionary<string, int>();
        foreach (var line in File.ReadAllLines(store.JournalPath, Encoding.UTF8))
        {
            var p = line.Split('\t');
            if (p.Length != 4) continue;
            if (p[1].StartsWith("undo:", StringComparison.Ordinal)) cancelled[p[1][5..]] = cancelled.GetValueOrDefault(p[1][5..]) + 1;
            else if (PlanTag.IsMatch(p[1])) lines.Add((p[1], p[2], p[3]));
        }
        var live = new List<(string Tag, string From, string To)>();
        foreach (var l in lines)
        {
            if (cancelled.GetValueOrDefault(l.Tag) > 0) { cancelled[l.Tag]--; continue; }
            live.Add(l);
        }
        var defaultTag = live.Count > 0 ? live[^1].Tag : null;

        string tag;
        if (string.IsNullOrEmpty(id)) tag = defaultTag ?? "";
        else
        {
            tag = id;
            if (!live.Any(l => l.Tag == tag))
            {
                var plan0 = store.Get(id);
                var why = plan0 is null ? "unknown plan " + id : !plan0.Applied ? "plan " + id + " was never applied" : "plan " + id + " already undone";
                return "error: " + why + (defaultTag is null ? "; no applied plan to undo" : $"; the plan that would be undone by default is {defaultTag}");
            }
        }
        if (tag.Length == 0) return "error: no applied plan to undo";

        var entries = live.Where(l => l.Tag == tag).Select(l => (l.From, l.To)).ToList();
        var restored = 0;
        var problems = new List<string>();
        var alreadyBack = 0;
        try
        {
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                var (from, to) = entries[i];
                if (File.Exists(from) && !File.Exists(to)) alreadyBack++;
                else if (File.Exists(from)) problems.Add($"{Path.GetFileName(from)}: original place is taken");
                else if (!File.Exists(to)) problems.Add($"{Path.GetFileName(to)}: not found in {OrganizeStore.DuplicatesFolder}");
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(from)!);
                    File.Move(to, from, overwrite: false);
                    restored++;
                }
                File.AppendAllText(store.JournalPath, string.Join('\t', DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), "undo:" + tag, Clean(to), Clean(from)) + "\n", new UTF8Encoding(false));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"error: stopped after {restored} restores ({e.GetType().Name})";
        }
        var plan = store.Get(tag);
        if (plan is not null) plan.Undone = true;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"undone plan {tag}: {restored} files went back\nrestored: {restored} files\nnot restored: {problems.Count}\n");
        if (alreadyBack > 0) sb.Append(CultureInfo.InvariantCulture, $"already in place: {alreadyBack} files\n");
        foreach (var pr in problems.Take(5)) sb.Append(pr).Append('\n');
        return sb.ToString().TrimEnd();
    }

    private static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ');
}
