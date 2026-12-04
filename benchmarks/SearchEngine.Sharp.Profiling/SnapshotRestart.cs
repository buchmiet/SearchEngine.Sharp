using System.Diagnostics;
using System.Text.Json;
using SearchEngine;
using SearchEngine.Snapshots;

namespace SearchEngine.Profiling;

/// <summary>
/// Restart from a snapshot file against a full build: one action per process, so the peak resident set of each is its
/// own. <c>save</c> builds from the corpus and writes the file; <c>load</c> reads it, runs the first queries and
/// starts an updater on it; <c>rebuild</c> builds from the corpus and runs the same queries.
/// </summary>
static class SnapshotRestart
{
    static readonly string[] Queries = ["*.pdf", "report*", "invoice"];

    public static void Run(Args a)
    {
        string action = a.Str("action");
        long baselineRss = Proc.PeakRss();
        var preset = a.Opt("preset") == "Default" ? SearchTokenization.Default : SearchTokenization.FileMask;
        bool facets = a.Has("facets");
        var result = new Dictionary<string, object?>
        {
            ["mode"] = "snapshot", ["action"] = action, ["label"] = a.Opt("label"),
            ["preset"] = a.Opt("preset") ?? "FileMask", ["facets"] = facets,
        };

        switch (action)
        {
            case "save":
                Save(a, preset, facets, result);
                break;
            case "load":
                Load(a, result);
                break;
            case "rebuild":
                Rebuild(a, preset, facets, result);
                break;
            default:
                throw new ArgumentException("--action save|load|rebuild");
        }

        result["baselineRssMB"] = Math.Round(baselineRss / 1048576.0, 1);
        result["peakRssMB"] = Math.Round(Proc.PeakRss() / 1048576.0, 1);
        Console.WriteLine(JsonSerializer.Serialize(result));
    }

    static void Save(Args a, SearchTokenization preset, bool facets, Dictionary<string, object?> result)
    {
        int n = a.Int("n", 100_000);
        string file = a.Str("file");
        var entries = Bench.Entries(n, a.Int("seed", 2026), facets);
        var provider = new IndexSnapshotProvider();
        var updater = new IndexUpdater(provider, preset);
        var sw = Stopwatch.StartNew();
        updater.RebuildFrom(entries);
        double buildMs = sw.Elapsed.TotalMilliseconds;
        int changes = a.Int("changes", 0);
        if (changes > 0)
        {
            // Replace and remove documents in batches of 100, so that the snapshot has segments and dead documents.
            var rng = new Random(11);
            var fresh = Bench.Entries(changes, a.Int("seed", 2026) + 1, facets);
            var batch = new List<KeyValuePair<int, IndexedEntry>>(100);
            foreach (var (id, entry) in fresh)
            {
                batch.Add(new(rng.Next(n), entry));
                if (batch.Count == 100)
                {
                    updater.AddOrUpdateEntries(batch.GroupBy(p => p.Key).Select(g => g.Last()).ToList());
                    updater.RemoveEntries(Enumerable.Range(0, 20).Select(_ => rng.Next(n)).ToList());
                    batch.Clear();
                }
            }

            Thread.Sleep(3000); // background merges settle
            result["changes"] = changes;
        }

        var snapshot = provider.Current;
        if (a.Has("compact"))
        {
            long asIs = WriteLength(snapshot);
            sw.Restart();
            snapshot = snapshot.Compact();
            result["compactMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
            result["fileBytesBeforeCompact"] = asIs;
        }

        double[] saves = new double[a.Int("reps", 3)];
        for (int i = 0; i < saves.Length; i++)
        {
            sw.Restart();
            using (var stream = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                snapshot.WriteTo(stream);
            saves[i] = sw.Elapsed.TotalMilliseconds;
        }

        Array.Sort(saves);
        result["n"] = n;
        result["buildMs"] = Math.Round(buildMs, 1);
        result["saveMs"] = Math.Round(saves[saves.Length / 2], 1);
        result["saveMsAll"] = saves.Select(s => Math.Round(s, 1)).ToArray();
        result["fileBytes"] = new FileInfo(file).Length;
        result["fileBytesPerDocument"] = Math.Round(new FileInfo(file).Length / (double)n, 1);
        result["words"] = snapshot.UniqueWordCount;
    }

    static long WriteLength(IndexSnapshot snapshot)
    {
        using var counting = new MemoryStream();
        snapshot.WriteTo(counting);
        return counting.Length;
    }

    static void Load(Args a, Dictionary<string, object?> result)
    {
        string file = a.Str("file");
        GC.Collect();
        long heap0 = GC.GetTotalMemory(true);
        var g0 = Proc.GcNow();
        var sw = Stopwatch.StartNew();
        IndexSnapshot snapshot;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            snapshot = IndexSnapshot.ReadFrom(stream);
        double loadMs = sw.Elapsed.TotalMilliseconds;
        var g1 = Proc.GcNow();
        long peakAfterLoad = Proc.PeakRss();
        long heapAfterLoad = GC.GetTotalMemory(true) - heap0;

        var provider = new IndexSnapshotProvider();
        sw.Restart();
        var updater = IndexUpdater.FromSnapshot(provider, snapshot);
        double updaterMs = sw.Elapsed.TotalMilliseconds;
        var engine = new SearchEngineSharp(provider);
        var first = new Dictionary<string, double>();
        foreach (string q in Queries)
        {
            sw.Restart();
            int hits = engine.CountMatches(q, WordMatchMethod.Exact, true);
            first[q] = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
            result["hits " + q] = hits;
        }

        sw.Restart();
        int within = engine.CountMatches("report", WordMatchMethod.Within, false);
        first["within report"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
        result["hits within report"] = within;

        long heapAfter = GC.GetTotalMemory(true) - heap0;
        result["n"] = snapshot.DocumentCount;
        result["loadMs"] = Math.Round(loadMs, 1);
        result["loadAllocMB"] = Math.Round((g1.Alloc - g0.Alloc) / 1048576.0, 1);
        result["loadGc0"] = g1.G0 - g0.G0;
        result["loadGc1"] = g1.G1 - g0.G1;
        result["loadGc2"] = g1.G2 - g0.G2;
        result["peakRssAfterLoadMB"] = Math.Round(peakAfterLoad / 1048576.0, 1);
        result["heapAfterLoadMB"] = Math.Round(heapAfterLoad / 1048576.0, 1);
        result["updaterStartMs"] = Math.Round(updaterMs, 1);
        result["firstQueryMs"] = first;
        result["loadPlusFirstQueryMs"] = Math.Round(loadMs + first[Queries[0]], 1);
        result["heapAfterQueriesMB"] = Math.Round(heapAfter / 1048576.0, 1);
        result["words"] = snapshot.UniqueWordCount;
        GC.KeepAlive(updater);
    }

    static void Rebuild(Args a, SearchTokenization preset, bool facets, Dictionary<string, object?> result)
    {
        int n = a.Int("n", 100_000);
        var entries = Bench.Entries(n, a.Int("seed", 2026), facets);
        long rssWithEntries = Proc.PeakRss();
        var provider = new IndexSnapshotProvider();
        var updater = new IndexUpdater(provider, preset);
        var g0 = Proc.GcNow();
        var sw = Stopwatch.StartNew();
        updater.RebuildFrom(entries);
        double buildMs = sw.Elapsed.TotalMilliseconds;
        var g1 = Proc.GcNow();
        var engine = new SearchEngineSharp(provider);
        var first = new Dictionary<string, double>();
        foreach (string q in Queries)
        {
            sw.Restart();
            engine.CountMatches(q, WordMatchMethod.Exact, true);
            first[q] = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
        }

        sw.Restart();
        engine.CountMatches("report", WordMatchMethod.Within, false);
        first["within report"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

        result["n"] = n;
        result["rebuildMs"] = Math.Round(buildMs, 1);
        result["rebuildAllocMB"] = Math.Round((g1.Alloc - g0.Alloc) / 1048576.0, 1);
        result["peakRssWithEntriesBeforeBuildMB"] = Math.Round(rssWithEntries / 1048576.0, 1);
        result["firstQueryMs"] = first;
        result["rebuildPlusFirstQueryMs"] = Math.Round(buildMs + first[Queries[0]], 1);
        GC.KeepAlive(updater);
    }
}
