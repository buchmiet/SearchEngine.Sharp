using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SearchEngine;
using SearchEngine.Profiling;
using SearchEngine.Snapshots;

namespace ThreeWay;

/// <summary>
/// The scale benchmark (SearchEngine.Sharp only): builds an index of n generated names, then measures build time, peak
/// memory, memory per document, the queries of the three-way set, the structures that are built on first use, and the
/// latency of single-document changes. One process per n. Names are generated one at a time (<see cref="Corpus.StreamNames"/>),
/// so the generator holds no memory beyond a few megabytes and the numbers are those of the index.
/// </summary>
public static class Scale
{
    private sealed record Options(
        int N, int Seed, string Build, int Adds, int Refreshes, int Removes, int QueryMs, long RssLimitMb, string? Out, string Label, bool Queries);

    private static readonly Dictionary<string, object?> Result = new();
    private static string _phase = "start";
    private static Options _opt = null!;
    private static readonly Stopwatch Wall = Stopwatch.StartNew();
    private static readonly object FailLock = new();

    public static int Run(string[] args)
    {
        _opt = Parse(args);
        Console.Error.WriteLine($"# scale  n={_opt.N:N0}  build={_opt.Build}  seed={_opt.Seed}  cpu-threads={Environment.ProcessorCount}  .NET {Environment.Version}  gc={(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")}  rss-limit={(_opt.RssLimitMb > 0 ? _opt.RssLimitMb + " MB" : "none")}");
        Result["mode"] = "scale";
        Result["label"] = _opt.Label;
        Result["n"] = _opt.N;
        Result["seed"] = _opt.Seed;
        Result["build_mode"] = _opt.Build;
        Result["environment"] = new Dictionary<string, object?>
        {
            ["cpu_threads"] = Environment.ProcessorCount,
            ["dotnet"] = Environment.Version.ToString(),
            ["total_memory_mb"] = TotalMemoryMb(),
            ["server_gc"] = System.Runtime.GCSettings.IsServerGC,
            ["hard_limit_bytes"] = Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit"),
        };

        using var watchdog = new Timer(_ => Watch(), null, 100, 100);
        try
        {
            Measure();
            Result["status"] = "ok";
            Result["peak_rss_mb"] = Mb(Proc.PeakRssBytes());
            Result["wall_sec"] = Wall.Elapsed.TotalSeconds;
            Write();
            Console.Error.WriteLine($"done: peak rss {Mb(Proc.PeakRssBytes()):F0} MB, {Wall.Elapsed.TotalSeconds:F0} s");
            return 0;
        }
        catch (Exception e) when (e is OutOfMemoryException or InsufficientMemoryException)
        {
            return Fail("OutOfMemory", $"{e.GetType().Name} while {_phase}: the process needed more memory than the runtime could get.");
        }
    }

    // ---------------------------------------------------------------- phases

    private static void Measure()
    {
        int n = _opt.N;
        int seed = _opt.Seed;

        // The streaming generator must give the names of Corpus.Generate.
        _phase = "corpus check";
        int check = Math.Min(n, 50_000);
        var (_, files) = Corpus.Generate(check, seed);
        int at = 0;
        foreach (string name in Corpus.StreamNames(check, seed))
        {
            if (name != files[at].Name)
                throw new InvalidOperationException($"Corpus.StreamNames differs from Corpus.Generate at name {at}.");
            at++;
        }

        files = null!;

        _phase = "generator speed";
        int sample = Math.Min(n, 500_000);
        long chars = 0;
        var sw = Stopwatch.StartNew();
        foreach (string name in Corpus.StreamNames(sample, seed))
            chars += name.Length;
        double genPerMillion = sw.Elapsed.TotalSeconds / sample * 1_000_000;
        Result["corpus"] = new Dictionary<string, object?>
        {
            ["names_checked_against_generate"] = check,
            ["avg_name_chars"] = (double)chars / sample,
            ["generate_sec_per_million"] = genPerMillion,
        };
        Console.Error.WriteLine($"generator: {genPerMillion:F2} s per million names, {(double)chars / sample:F1} chars per name");

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long heap0 = GC.GetTotalMemory(true);
        long rss0 = Proc.RssBytes();
        Result["baseline"] = new Dictionary<string, object?> { ["heap_mb"] = Mb(heap0), ["rss_mb"] = Mb(rss0) };

        var provider = new IndexSnapshotProvider();
        IndexUpdater updater = null!;
        bool peakReset = Proc.ResetPeak();
        Result["peak_reset_supported"] = peakReset;
        ResetHeapPeak();
        var gc0 = GcNow();
        _phase = "build";
        sw.Restart();
        switch (_opt.Build)
        {
            case "dict":
            {
                // The names go into the dictionary RebuildFrom takes; the generation is outside the timed build.
                _phase = "build: filling the dictionary";
                var dict = new Dictionary<int, string>(n);
                int id = 0;
                foreach (string name in Corpus.StreamNames(n, seed))
                {
                    dict[id++] = name;
                    Progress(id, n, "filling the dictionary");
                }

                double fill = sw.Elapsed.TotalSeconds;
                Result["dictionary_fill_sec"] = fill;
                Console.Error.WriteLine($"dictionary filled in {fill:F1} s, rss {Mb(Proc.RssBytes()):F0} MB");
                updater = new IndexUpdater(provider);
                _phase = "build: RebuildFrom";
                sw.Restart();
                updater.RebuildFrom(dict);
                dict = null;
                break;
            }

            case "async":
            {
                updater = new IndexUpdater(provider);
                var progress = Percent("RebuildFromAsync");
                updater.RebuildFromAsync(StreamAsync(n, seed), progress).GetAwaiter().GetResult();
                break;
            }

            case "builder":
            {
                // IndexSnapshotBuilder reads the entries once and keeps no copy of them; the updater is seeded with the result
                // (what dependency injection does). The lowest peak of the three.
                var progress = Percent("IndexSnapshotBuilder");
                var snapshot = IndexSnapshotBuilder.Build(Stream(n, seed), SearchTokenization.Default, progress);
                provider = new IndexSnapshotProvider(snapshot);
                updater = new IndexUpdater(provider, SearchTokenization.Default, snapshot);
                break;
            }

            default:
                throw new ArgumentException($"--build must be dict, async or builder, not {_opt.Build}");
        }

        double buildSec = sw.Elapsed.TotalSeconds;
        var gc1 = GcNow();
        long peakAfterBuild = Proc.PeakRssBytes();
        bool inlineGeneration = _opt.Build != "dict";
        Result["build"] = new Dictionary<string, object?>
        {
            ["sec"] = buildSec,
            ["sec_without_generation"] = inlineGeneration ? Math.Max(0, buildSec - genPerMillion * n / 1_000_000) : buildSec,
            ["generation_is_inside_sec"] = inlineGeneration,
            ["docs_per_sec"] = n / buildSec,
            ["peak_rss_mb"] = Mb(peakAfterBuild),
            ["peak_heap_mb"] = Mb(Volatile.Read(ref _heapPeak) - heap0),
            ["allocated_mb"] = Mb(gc1.Allocated - gc0.Allocated),
            ["gc0"] = gc1.G0 - gc0.G0,
            ["gc1"] = gc1.G1 - gc0.G1,
            ["gc2"] = gc1.G2 - gc0.G2,
            ["gc_pause_sec"] = (gc1.Pause - gc0.Pause).TotalSeconds,
        };
        Console.Error.WriteLine($"build ({_opt.Build}): {buildSec:F1} s ({n / buildSec:N0} docs/s), peak rss {Mb(peakAfterBuild):F0} MB, peak heap {Mb(Volatile.Read(ref _heapPeak) - heap0):F0} MB, {gc1.G2 - gc0.G2} gen2 GCs, {(gc1.Pause - gc0.Pause).TotalSeconds:F1} s paused");

        _phase = "memory after build";
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long heap1 = GC.GetTotalMemory(true);
        long rss1 = Proc.RssBytes();
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var engine = new SearchEngineSharp(provider);
        var snap = provider.Current;
        Result["memory"] = new Dictionary<string, object?>
        {
            ["managed_heap_after_gc_mb"] = Mb(heap1 - heap0),
            ["rss_after_gc_mb"] = Mb(rss1),
            ["bytes_per_doc_heap"] = (double)(heap1 - heap0) / n,
            ["bytes_per_doc_rss"] = (double)(rss1 - rss0) / n,
            ["loh_mb"] = Mb(info.GenerationInfo[3].SizeAfterBytes),
            ["unique_tokens"] = snap.UniqueWordCount,
            ["documents"] = snap.DocumentCount,
            ["segments"] = snap.Segments.Length,
        };
        Console.Error.WriteLine($"after GC: heap {Mb(heap1 - heap0):F0} MB = {(double)(heap1 - heap0) / n:F0} B/doc, rss {Mb(rss1):F0} MB, {snap.UniqueWordCount:N0} unique tokens");
        if (snap.DocumentCount != n)
            throw new InvalidOperationException($"The index holds {snap.DocumentCount:N0} documents, expected {n:N0}.");

        // The structures built on first use are timed before the queries, which would otherwise build the text order.
        var structures = new Dictionary<string, object?>();
        Result["structures"] = structures;
        _phase = "structures";
        structures["bigram_index"] = FirstUse(engine, "rep", WordMatchMethod.Within, false, null);
        structures["text_order_prefix_glob"] = FirstUse(engine, "rep*", WordMatchMethod.Exact, false, null);

        if (_opt.Queries)
            RunQueries(engine);

        NaturalSort(engine, structures);
        Changes(updater, engine, snap.DocumentCount);
    }

    private static void RunQueries(SearchEngineSharp engine)
    {
        _phase = "queries";
        var rows = new List<Dictionary<string, object?>>();
        long rssBefore = Proc.RssBytes();
        Proc.ResetPeak();
        foreach (var q in Queries.All)
        {
            if (q.Sharp is not { } s)
                continue;

            long hits = engine.CountMatches(s.Expr, s.Method, s.Ops);
            var count = Timing.Measure(() => engine.CountMatches(s.Expr, s.Method, s.Ops), budgetMs: _opt.QueryMs);
            var top = Timing.Measure(() => Top10(engine, s), budgetMs: _opt.QueryMs);
            bool big = hits > 100_000;
            var all = Timing.Measure(() => All(engine, s), budgetMs: big ? _opt.QueryMs * 2 : _opt.QueryMs, minSamples: big ? 5 : 15);
            rows.Add(new()
            {
                ["id"] = q.Id, ["desc"] = q.Description, ["hits"] = hits,
                ["count_us"] = count.MedianUs, ["count_p95_us"] = count.P95Us,
                ["top10_us"] = top.MedianUs, ["top10_p95_us"] = top.P95Us,
                ["all_us"] = all.MedianUs, ["all_p95_us"] = all.P95Us,
            });
            Console.Error.WriteLine($"  {q.Id,-12} hits={hits,11:N0}  count {count.MedianUs,10:F1} us  top10 {top.MedianUs,10:F1} us  all {all.MedianUs,12:F1} us");
        }

        Result["queries"] = rows;
        Result["queries_transient_rss_mb"] = Mb(Proc.PeakRssBytes() - rssBefore);
    }

    private static long Top10(SearchEngineSharp engine, (string Expr, WordMatchMethod Method, bool Ops) s)
    {
        var ids = engine.Find(s.Expr, s.Method, s.Ops, SearchSortMode.SnapshotOrder, null, 10);
        long sum = 0;
        foreach (int id in ids)
            sum += id;
        return sum;
    }

    private static long All(SearchEngineSharp engine, (string Expr, WordMatchMethod Method, bool Ops) s)
    {
        var ids = engine.Find(s.Expr, s.Method, s.Ops);
        return ids.Count + (ids.Count > 0 ? ids[^1] : 0);
    }

    // The structures that the first query of a kind builds (IndexSegment): the bigram index (Within), the text order of
    // the tokens (a glob with a literal prefix) and the sort permutation (a natural sort of every document). Each is timed
    // as the first call minus the next call, and its memory is the managed heap before and after.
    private static void NaturalSort(SearchEngineSharp engine, Dictionary<string, object?> structures)
    {
        _phase = "natural sort";
        // Hits well under 80% of the documents: the natural sort sorts the hits and builds nothing lasting.
        structures["natural_sort_of_hits_jpg_top10"] = FirstUse(engine, "jpg", WordMatchMethod.Exact, false, SearchSortMode.NaturalSortAscending);
        // Every document is a hit: the natural sort walks the sort permutation, which the first such query builds.
        structures["natural_sort_permutation_first_query"] = FirstUse(engine, "*", WordMatchMethod.Exact, false, SearchSortMode.NaturalSortAscending);
        var afterPermutation = Timing.Measure(() => engine.Find("jpg", WordMatchMethod.Exact, false, SearchSortMode.NaturalSortAscending, null, 10).Count, budgetMs: _opt.QueryMs);
        structures["natural_sort_jpg_top10_after_permutation_us"] = afterPermutation.MedianUs;
        Result["peak_rss_after_structures_mb"] = Mb(Proc.PeakRssBytes());
    }

    private static Dictionary<string, object?> FirstUse(SearchEngineSharp engine, string expr, WordMatchMethod method, bool ops, SearchSortMode? sort)
    {
        // A natural sort asks for the first ten ids; the other queries count their hits, so the whole query runs.
        int Run() => sort is { } order ? engine.Find(expr, method, ops, order, null, 10).Count : engine.CountMatches(expr, method, ops);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long before = GC.GetTotalMemory(true);
        long rssBefore = Proc.RssBytes();
        Proc.ResetPeak();
        ResetHeapPeak();
        var g0 = GcNow();
        long t0 = Stopwatch.GetTimestamp();
        int hits = Run();
        double first = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long peak = Proc.PeakRssBytes();
        long heapPeak = Volatile.Read(ref _heapPeak);
        var g1 = GcNow();
        t0 = Stopwatch.GetTimestamp();
        Run();
        double second = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long after = GC.GetTotalMemory(true);
        Console.Error.WriteLine($"  first {expr} ({method}, {sort?.ToString() ?? "count"}): {first:F1} ms, next call {second:F2} ms, heap {Mb(after - before):+0.0;-0.0} MB, {g1.G2 - g0.G2} gen2 GCs, rss {Mb(rssBefore):F0} MB -> peak {Mb(peak):F0} MB, heap peak +{Mb(heapPeak - before):F0} MB");
        return new()
        {
            ["expr"] = expr, ["method"] = method.ToString(), ["sort"] = sort?.ToString() ?? "count", ["result"] = hits,
            ["first_ms"] = first, ["second_ms"] = second, ["build_ms_estimate"] = Math.Max(0, first - second),
            ["heap_delta_mb"] = Mb(after - before), ["gc2_during_first"] = g1.G2 - g0.G2,
            ["rss_before_mb"] = Mb(rssBefore), ["peak_rss_mb_during_first"] = Mb(peak), ["transient_rss_mb"] = Mb(peak - rssBefore), ["transient_heap_mb"] = Mb(heapPeak - before),
        };
    }

    // Single-document changes against the large index, each timed until the call returns (the change is published by
    // then), and the merges that follow.
    private static void Changes(IndexUpdater updater, SearchEngineSharp engine, int n)
    {
        _phase = "single-document adds";
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var changes = new Dictionary<string, object?>();

        changes["add"] = Timed("add", _opt.Adds, i =>
        {
            int id = n + i;
            updater.AddEntry(id, $"zqtok{id}x fresh file {i}.txt");
        }, () =>
        {
            // Every added document is visible.
            int found = engine.CountMatches($"zqtok{n + _opt.Adds - 1}x", WordMatchMethod.Exact);
            if (found != 1)
                throw new InvalidOperationException($"The last added document is not visible: {found} hits.");
        });

        _phase = "merges after adds";
        var settle = Stopwatch.StartNew();
        updater.WaitForMerges();
        changes["merges_after_adds"] = MergeInfo(updater, settle.Elapsed.TotalSeconds);
        Console.Error.WriteLine($"  merges settled in {settle.Elapsed.TotalSeconds:F2} s: {((Dictionary<string, object?>)changes["merges_after_adds"]!)["note"]}");

        // Updates and removals mark documents of the big segment dead: the dead set copies a pointer array each time.
        _phase = "refreshes and removals";
        int stride = Math.Max(1, n / Math.Max(1, _opt.Refreshes + _opt.Removes));
        changes["refresh"] = Timed("refresh", _opt.Refreshes, i => updater.RefreshEntry(i * stride, $"refreshed document {i} zqrefresh{i}x.txt"), null);
        changes["remove"] = Timed("remove", _opt.Removes, i => updater.RemoveEntry(_opt.Refreshes * stride + i * stride + 1), null);
        updater.WaitForMerges();
        changes["merges_after_all"] = MergeInfo(updater, 0);
        changes["live_documents_after"] = updater.EntryCount;
        changes["segments_after"] = updater.SegmentCount;
        Result["changes"] = changes;
    }

    private static Dictionary<string, object?> Timed(string name, int count, Action<int> op, Action? verify)
    {
        if (count <= 0)
            return new() { ["count"] = 0 };

        var lat = new double[count];
        var g0 = GcNow();
        long t0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            long a = Stopwatch.GetTimestamp();
            op(i);
            lat[i] = Stopwatch.GetElapsedTime(a).TotalMicroseconds;
        }

        double total = Stopwatch.GetElapsedTime(t0).TotalSeconds;
        var g1 = GcNow();
        verify?.Invoke();
        Array.Sort(lat);
        double P(double q) => lat[Math.Min(count - 1, (int)(count * q))];
        Console.Error.WriteLine($"  {name} x{count}: p50 {P(0.5):F0} us  p99 {P(0.99):F0} us  max {lat[^1] / 1000:F1} ms  ({g1.G2 - g0.G2} gen2 GCs)");
        return new()
        {
            ["count"] = count, ["p50_us"] = P(0.5), ["p90_us"] = P(0.9), ["p99_us"] = P(0.99), ["p999_us"] = P(0.999),
            ["max_us"] = lat[^1], ["mean_us"] = lat.Average(), ["total_sec"] = total,
            ["gc0"] = g1.G0 - g0.G0, ["gc1"] = g1.G1 - g0.G1, ["gc2"] = g1.G2 - g0.G2,
            ["allocated_mb"] = Mb(g1.Allocated - g0.Allocated),
        };
    }

    private static Dictionary<string, object?> MergeInfo(IndexUpdater updater, double settleSec)
    {
        var s = updater.Statistics;
        return new()
        {
            ["background_merges"] = s.BackgroundMerges, ["synchronous_merges"] = s.SynchronousMerges,
            ["documents_written"] = s.DocumentsWritten, ["merge_sec"] = s.MergeTime.TotalSeconds,
            ["segments"] = updater.SegmentCount, ["settle_sec"] = settleSec,
            ["note"] = $"{s.BackgroundMerges} background and {s.SynchronousMerges} synchronous merges wrote {s.DocumentsWritten:N0} documents in {s.MergeTime.TotalSeconds:F2} s; {updater.SegmentCount} segments",
        };
    }

    // ---------------------------------------------------------------- generation

    private static IEnumerable<KeyValuePair<int, string>> Stream(int n, int seed)
    {
        int id = 0;
        foreach (string name in Corpus.StreamNames(n, seed))
        {
            yield return new(id++, name);
            Progress(id, n, "reading names");
        }
    }

    private static async IAsyncEnumerable<KeyValuePair<int, string>> StreamAsync(int n, int seed, [EnumeratorCancellation] CancellationToken ct = default)
    {
        int id = 0;
        foreach (string name in Corpus.StreamNames(n, seed))
        {
            if ((id & 0xFFFF) == 0xFFFF)
                await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new(id++, name);
            Progress(id, n, "reading names");
        }
    }

    // IProgress that reports a build every 10 percent (the library reports at every whole percent).
    private static IProgress<float> Percent(string what)
    {
        int last = -1;
        return new SyncProgress(p =>
        {
            int step = (int)(p / 10);
            if (step == last)
                return;

            last = step;
            Console.Error.WriteLine($"  {what} {p:F0}%  rss {Mb(Proc.RssBytes()):F0} MB  ({Wall.Elapsed.TotalSeconds:F0} s)");
        });
    }

    private sealed class SyncProgress(Action<float> report) : IProgress<float>
    {
        public void Report(float value) => report(value);
    }

    private static int _lastDecile = -1;

    private static void Progress(int done, int total, string what)
    {
        int decile = (int)((long)done * 10 / total);
        if (decile == _lastDecile)
            return;

        _lastDecile = decile;
        Console.Error.WriteLine($"  {what}: {done:N0} / {total:N0}  rss {Mb(Proc.RssBytes()):F0} MB  ({Wall.Elapsed.TotalSeconds:F0} s)");
    }

    // ---------------------------------------------------------------- failure and the watchdog

    // A background check twice a second: the peak memory so far, and the optional limit, which ends the run with a
    // message and the figures so far before the kernel kills the process without one.
    private static long _peakSeen;
    private static long _heapPeak;

    // The managed heap as the GC counts it (garbage that is not collected yet included), highest value seen since the
    // last reset; sampled ten times a second, so it can miss a short spike.
    private static void ResetHeapPeak() => Volatile.Write(ref _heapPeak, GC.GetTotalMemory(false));

    private static void Watch()
    {
        long rss = Proc.RssBytes();
        if (rss > _peakSeen)
            _peakSeen = rss;
        long heap = GC.GetTotalMemory(false);
        if (heap > Volatile.Read(ref _heapPeak))
            Volatile.Write(ref _heapPeak, heap);
        if (_opt.RssLimitMb > 0 && rss > _opt.RssLimitMb * 1048576L)
            Environment.Exit(Fail("RssLimit", $"resident memory reached {Mb(rss):F0} MB, above --rss-limit-mb {_opt.RssLimitMb} (while {_phase})."));
    }

    private static int Fail(string kind, string message)
    {
        lock (FailLock)
        {
            Result["status"] = "failed";
            Result["failure"] = new Dictionary<string, object?>
            {
                ["kind"] = kind, ["phase"] = _phase, ["message"] = message,
                ["peak_rss_mb"] = Mb(Math.Max(_peakSeen, Proc.PeakRssBytes())), ["wall_sec"] = Wall.Elapsed.TotalSeconds,
            };
            Console.Error.WriteLine();
            Console.Error.WriteLine($"FAILED ({kind}) at n={_opt.N:N0}, build={_opt.Build}, phase \"{_phase}\": {message}");
            Console.Error.WriteLine($"peak resident memory {Mb(Math.Max(_peakSeen, Proc.PeakRssBytes())):F0} MB after {Wall.Elapsed.TotalSeconds:F0} s. Try a smaller --n, --build builder (the lowest peak), or a machine with more memory.");
            Write();
            return kind == "OutOfMemory" ? 3 : 4;
        }
    }

    private static void Write()
    {
        if (_opt.Out is null)
            return;

        File.WriteAllText(_opt.Out, JsonSerializer.Serialize(Result, new JsonSerializerOptions { WriteIndented = true }));
    }

    // ---------------------------------------------------------------- helpers

    private readonly record struct GcSnapshot(long Allocated, int G0, int G1, int G2, TimeSpan Pause);

    private static GcSnapshot GcNow()
        => new(GC.GetTotalAllocatedBytes(), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());

    private static double Mb(long bytes) => bytes / 1048576.0;

    private static long TotalMemoryMb()
    {
        try
        {
            foreach (var l in File.ReadLines("/proc/meminfo"))
                if (l.StartsWith("MemTotal:")) return long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024;
        }
        catch (IOException) { }
        return 0;
    }

    private static Options Parse(string[] args)
    {
        int n = 1_000_000, seed = 2026, adds = 2_000, refreshes = 500, removes = 500, queryMs = 400;
        long rssLimit = 0;
        string build = "builder", label = "SearchEngine.Sharp"; string? outPath = null;
        bool queries = true;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--n": n = int.Parse(args[++i].Replace("_", "")); break;
                case "--seed": seed = int.Parse(args[++i]); break;
                case "--build": build = args[++i]; break;
                case "--adds": adds = int.Parse(args[++i]); break;
                case "--refreshes": refreshes = int.Parse(args[++i]); break;
                case "--removes": removes = int.Parse(args[++i]); break;
                case "--query-ms": queryMs = int.Parse(args[++i]); break;
                case "--rss-limit-mb": rssLimit = long.Parse(args[++i]); break;
                case "--queries": queries = args[++i] != "0"; break;
                case "--label": label = args[++i]; break;
                case "--out": outPath = args[++i]; break;
            }
        }

        if (n < 1000)
            throw new ArgumentException("--n must be at least 1000");
        return new(n, seed, build, adds, refreshes, removes, queryMs, rssLimit, outPath, label, queries);
    }
}
