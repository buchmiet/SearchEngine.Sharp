// Write-path latency of IndexUpdater: how long one AddEntry / RefreshEntry / RemoveEntry call takes while the index
// grows, how much of the total time the slowest calls take, and what a reader sees while a writer runs.
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime;
using SearchEngine;
using SearchEngine.Profiling;

int n = 1_000_000, ops = 20_000, seed = 2026, readers = 1; string mix = "add"; int rate = 0; int fanout = 4; double ratio = 2.0;
bool census = false, noMerge = false; string latencyMode = ""; bool verbose = false, dropCorpus = false;
for (int i = 0; i < args.Length; i++)
    switch (args[i]) { case "--census": census = true; break; case "--no-merge": noMerge = true; break; case "--drop-corpus": dropCorpus = true; break; case "--latency-mode": latencyMode = args[++i]; break; case "--verbose": verbose = true; break; case "--n": n = int.Parse(args[++i]); break; case "--ops": ops = int.Parse(args[++i]); break; case "--mix": mix = args[++i]; break; case "--readers": readers = int.Parse(args[++i]); break; case "--rate": rate = int.Parse(args[++i]); break; case "--fanout": fanout = int.Parse(args[++i]); break; case "--ratio": ratio = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break; }

using var gcLog = new GcLog();
Console.WriteLine($"environment: {string.Join(" ", Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("DOTNET_gc", StringComparison.OrdinalIgnoreCase) || k.StartsWith("DOTNET_GC")).Select(k => k + "=" + Environment.GetEnvironmentVariable(k)))}");
Console.WriteLine($"GC settings: server={GCSettings.IsServerGC} latency={GCSettings.LatencyMode} (concurrent: DOTNET_gcConcurrent={Environment.GetEnvironmentVariable("DOTNET_gcConcurrent") ?? "csproj default 0"})");
// The operations are planned before the index is built, so that --drop-corpus can let the caller's names go: the index
// then holds the only copy of the sort texts, as it does when an application indexes names it does not keep.
var provider = new IndexSnapshotProvider();
var updater = new IndexUpdater(provider, null, new MergePolicy { FanOut = fanout, SimilarFactor = ratio, Background = !noMerge, MaxSegments = noMerge ? int.MaxValue : 64 });
var engine = new SearchEngineSharp(provider);
var sw = Stopwatch.StartNew();
// A separate method: its locals (the corpus, the dictionary handed to RebuildFrom) are dead when it returns, which
// they are not in this unoptimized top-level code.
var (plan, keepAlive) = Planner.BuildInto(updater, n, ops, seed, mix, dropCorpus);

Console.WriteLine($"initial build of {n:N0}: {sw.Elapsed.TotalSeconds:F2}s");
engine.Find("final", WordMatchMethod.Exact); engine.Find("rep", WordMatchMethod.Within);
GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); // the index just built sits in a young generation; collect it as a long-lived server would have

if (census) Census.Run(provider, n, dropCorpus);
if (latencyMode.Length > 0) GCSettings.LatencyMode = Enum.Parse<GCLatencyMode>(latencyMode, true);
gcLog.Clear();

// Reader threads: query latency while the writer works.
var stop = false; var readerSamples = new List<double>[readers];
var threads = new Thread[readers];
for (int r = 0; r < readers; r++)
{
    int idx = r; readerSamples[idx] = new();
    threads[idx] = new Thread(() =>
    {
        string[] qs = ["final", "report AND pdf", "jpg OR png"];
        int k = 0;
        while (!Volatile.Read(ref stop))
        {
            long a = Stopwatch.GetTimestamp();
            engine.Find(qs[k++ % qs.Length], WordMatchMethod.Exact, true);
            readerSamples[idx].Add((Stopwatch.GetTimestamp() - a) * 1e6 / Stopwatch.Frequency);
            Thread.Sleep(0);
        }
    }) { IsBackground = true };
}
foreach (var t in threads) t.Start();

long segSum = 0; int segSamples = 0;
var lat = new double[ops];
var gcAtOp = new (int Gen0, int Gen2)[ops];
long pause0 = (long)GC.GetTotalPauseDuration().TotalMilliseconds;
long alloc0 = GC.GetTotalAllocatedBytes(false);
int nextId = n;
long t0 = Stopwatch.GetTimestamp();
for (int i = 0; i < ops; i++)
{
    if (rate > 0) { long due = t0 + (long)(i * (double)Stopwatch.Frequency / rate); while (Stopwatch.GetTimestamp() < due) Thread.Sleep(0); }
    long a = Stopwatch.GetTimestamp();
    var (kind, id, text) = plan[i];
    switch (kind)
    {
        case 0: updater.AddEntry(id, text!); nextId++; break;
        case 1: updater.RefreshEntry(id, text!); break;
        default: updater.RemoveEntry(id); break;
    }
    lat[i] = (Stopwatch.GetTimestamp() - a) * 1e6 / Stopwatch.Frequency;
    gcAtOp[i] = (GC.CollectionCount(0), GC.CollectionCount(2));
    if (i % 50 == 0) { segSum += updater.SegmentCount; segSamples++; }
}
long allocated = GC.GetTotalAllocatedBytes(false) - alloc0;
double total = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
Volatile.Write(ref stop, true); foreach (var t in threads) t.Join();

var sorted = (double[])lat.Clone(); Array.Sort(sorted);
double P(double q) => sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))];
double top1pct = sorted.Skip((int)(sorted.Length * 0.99)).Sum() / lat.Sum() * 100;
Console.WriteLine($"rate={(rate == 0 ? "max" : rate + "/s")}  mix={mix}  n={n:N0}  ops={ops:N0}  total {total:F2}s  ({ops / total:N0} ops/s)");
Console.WriteLine($"write latency µs: p50 {P(.5):F0}  p90 {P(.9):F0}  p99 {P(.99):F0}  p99.9 {P(.999):F0}  max {sorted[^1]:F0}   slowest 1% of calls = {top1pct:F0}% of write time");
Console.WriteLine($"calls > 10 ms: {lat.Count(x => x > 10_000)}   > 100 ms: {lat.Count(x => x > 100_000)}   > 1 s: {lat.Count(x => x > 1_000_000)}");
Console.WriteLine($"GC during writes: gen0 {gcAtOp[^1].Gen0 - gcAtOp[0].Gen0}, gen2 {gcAtOp[^1].Gen2 - gcAtOp[0].Gen2}, total pause {(long)GC.GetTotalPauseDuration().TotalMilliseconds - pause0} ms");
Console.WriteLine($"allocated {allocated / (double)ops / 1024:F2} KiB per operation (all threads)");
Thread.Sleep(500);
gcLog.Print(verbose);
foreach (int i in Enumerable.Range(1, ops - 1).Where(i => lat[i] > 10_000).OrderByDescending(i => lat[i]).Take(6))
    Console.WriteLine($"  slow op #{i}: {lat[i] / 1000:F1} ms   gen2 collections during it: {gcAtOp[i].Gen2 - gcAtOp[i - 1].Gen2}, gen0: {gcAtOp[i].Gen0 - gcAtOp[i - 1].Gen0}");
Console.WriteLine($"merges: {updater.Statistics.BackgroundMerges} background, {updater.Statistics.SynchronousMerges} in the write path; {updater.Statistics.DocumentsWritten:N0} documents written by merges for {nextId - n:N0} added ({updater.Statistics.DocumentsWritten / (double)Math.Max(1, nextId - n):F1}x); merge time {updater.Statistics.MergeTime.TotalSeconds:F2}s");
Console.WriteLine($"segments: average {segSum / (double)segSamples:F1} while writing, {updater.SegmentCount} at the end");
updater.WaitForMerges(); GC.KeepAlive(keepAlive);
Console.WriteLine($"segments after the merges settle: {updater.SegmentCount}");
foreach (var rs in readerSamples)
{
    var s = rs.OrderBy(x => x).ToArray();
    if (s.Length > 0) Console.WriteLine($"reader: {s.Length:N0} queries  p50 {s[s.Length / 2]:F0} µs  p99 {s[(int)(s.Length * 0.99)]:F0} µs  max {s[^1]:F0} µs");
}
sw.Restart();
for (int i = 0; i < 200; i++) engine.Find("final", WordMatchMethod.Exact);
{
    var info = GC.GetGCMemoryInfo();
    long peak = 0;
    try { foreach (var line in File.ReadLines("/proc/self/status")) if (line.StartsWith("VmHWM:")) peak = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024; } catch { }
    Console.WriteLine($"memory: peak RSS {peak} MiB, managed heap now {info.HeapSizeBytes / 1048576} MiB, GC count gen0 {GC.CollectionCount(0)} gen1 {GC.CollectionCount(1)} gen2 {GC.CollectionCount(2)} (whole process, build included)");
}
Console.WriteLine($"query 'final' after writes: {sw.Elapsed.TotalMilliseconds * 1000 / 200:F1} µs avg; docs {engine.DocumentCount:N0}");


// Every garbage collection of the process: generation, reason, pause (suspension to restart of the runtime) and
// the bytes promoted, from the runtime's GC events.
sealed class GcLog : EventListener
{
    internal sealed class Gc { public int Gen, Type, Reason; public double PauseMs; public long Promoted; public string Marks = ""; }
    private readonly List<Gc> _list = [];
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _alloc = [];
    private readonly List<double> _intervals = [];
    private DateTime _suspend; private Gc? _cur;
    private EventSource? _rt;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime") { _rt = source; EnableEvents(source, Environment.GetEnvironmentVariable("GCLOG_ALLOC") == "1" ? EventLevel.Verbose : EventLevel.Informational, (EventKeywords)0x1); }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        lock (_lock)
        {
            if (Environment.GetEnvironmentVariable("GCLOG_DEBUG") == "1") Console.WriteLine("EV " + e.EventName + " " + string.Join(",", e.PayloadNames ?? []));
            switch (e.EventName)
            {
                case "GCMarkWithType": if (_cur is not null) _cur.Marks += $" {MarkName(Convert.ToInt32(e.Payload![e.PayloadNames!.IndexOf("Type")]))}={Convert.ToInt64(e.Payload[e.PayloadNames.IndexOf("Bytes")]) / 1024}KiB"; break;
                case "GCAllocationTick_V4": { string tn = (string)e.Payload![e.PayloadNames!.IndexOf("TypeName")]!; _alloc[tn] = _alloc.GetValueOrDefault(tn) + 1; break; }
                case "GCStart_V2": _list.Add(_cur = new Gc { Gen = Convert.ToInt32(e.Payload![e.PayloadNames!.IndexOf("Depth")]), Reason = Convert.ToInt32(e.Payload[e.PayloadNames.IndexOf("Reason")]), Type = Convert.ToInt32(e.Payload[e.PayloadNames.IndexOf("Type")]) }); break;
                case "GCSuspendEEBegin_V1": _suspend = e.TimeStamp; break;
                case "GCRestartEEEnd_V1": { double ms = (e.TimeStamp - _suspend).TotalMilliseconds; _intervals.Add(ms); if (_cur is not null) _cur.PauseMs += ms; break; }
                case "GCHeapStats_V2":
                {
                    long promoted = 0;
                    for (int i = 0; i < e.PayloadNames!.Count; i++)
                        if (e.PayloadNames[i].StartsWith("TotalPromotedSize")) promoted += Convert.ToInt64(e.Payload![i]);
                    if (_cur is not null) _cur.Promoted = promoted;
                    break;
                }
            }
        }
    }

    // GC_ROOT_STACK, FQ, HANDLES, OLDER (cards: references from older generations into the condemned ones), SIZEDREF, OVERFLOW, DEPENDENT_HANDLES, NEW_FQ, STEAL, BGC
    private static string MarkName(int t) => t switch { 0 => "stack", 1 => "finalizer", 2 => "handles", 3 => "cards", 4 => "sizedref", 5 => "overflow", _ => "type" + t };

    internal void Clear() { Thread.Sleep(300); lock (_lock) { _list.Clear(); _alloc.Clear(); _intervals.Clear(); } }

    internal void Print(bool verbose)
    {
        Gc[] all; lock (_lock) all = [.. _list];
        lock (_lock)
            foreach (var (name, ticks) in _alloc.OrderByDescending(x => x.Value).Take(14))
                Console.WriteLine($"  allocation sample: {name,-70} ~{ticks * 0.1:F1} MB");
        double[] cuts; lock (_lock) cuts = [.. _intervals];
        Console.WriteLine($"GC events: {all.Length} collections, pause total {all.Sum(g => g.PauseMs):F1} ms, longest collection {(all.Length == 0 ? 0 : all.Max(g => g.PauseMs)):F1} ms, longest single suspension of the threads {(cuts.Length == 0 ? 0 : cuts.Max()):F1} ms ({cuts.Length} suspensions)");
        for (int gen = 0; gen <= 2; gen++)
        {
            var g = all.Where(x => x.Gen == gen).ToArray();
            Console.WriteLine($"  gen{gen}: {g.Length} collections, pause total {g.Sum(x => x.PauseMs):F1} ms, longest {(g.Length == 0 ? 0 : g.Max(x => x.PauseMs)):F1} ms, promoted avg {(g.Length == 0 ? 0 : g.Average(x => x.Promoted)) / 1024:F0} KiB");
        }
        foreach (var g in all.OrderByDescending(x => x.PauseMs).Take(verbose ? 25 : 5))
            Console.WriteLine($"  slowest GC: gen{g.Gen} type {g.Type} reason {g.Reason} pause {g.PauseMs:F1} ms promoted {g.Promoted / 1024:N0} KiB; marked from:{g.Marks}");
    }
}

// What a built index costs the garbage collector: the objects it keeps alive (counted by walking its object graph
// from the provider's snapshot), the managed heap size, and how long a blocking collection of each generation takes
// with the index in the oldest generation.
static class Census
{
    internal static void Run(IndexSnapshotProvider provider, int n, bool corpusDropped)
    {
        GC.Collect(); GC.Collect();
        long heap = GC.GetTotalMemory(true);
        var counts = new Dictionary<Type, (long Objects, long Bytes)>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<object>();
        // The caller's own strings (the corpus) are not part of the index unless the index keeps them: start from the snapshot.
        stack.Push(provider.Current); seen.Add(provider.Current);
        long strings = 0, stringChars = 0, total = 0;
        while (stack.Count > 0)
        {
            var o = stack.Pop(); var t = o.GetType(); total++;
            if (o is string str) { strings++; stringChars += str.Length; counts[t] = counts.GetValueOrDefault(t) is var c ? (c.Objects + 1, c.Bytes + 22 + 2L * str.Length) : default; continue; }
            if (t.IsArray)
            {
                var et = t.GetElementType()!; var arr = (Array)o;
                long b = 24 + (et.IsValueType ? (long)arr.Length * (et == typeof(char) || et == typeof(short) ? 2 : et == typeof(int) || et == typeof(uint) || et == typeof(float) ? 4 : et == typeof(long) || et == typeof(ulong) || et == typeof(double) ? 8 : et == typeof(byte) || et == typeof(bool) ? 1 : 16) : (long)arr.Length * 8);
                counts[t] = counts.GetValueOrDefault(t) is var c2 ? (c2.Objects + 1, c2.Bytes + b) : default;
                if (!et.IsValueType) foreach (var el in arr) { if (el is not null && seen.Add(el)) stack.Push(el); }
                else if (!et.IsPrimitive) foreach (var el in arr) Walk(el, stack, seen);
                continue;
            }
            counts[t] = counts.GetValueOrDefault(t) is var c3 ? (c3.Objects + 1, c3.Bytes + 24) : default;
            Walk(o, stack, seen);
        }

        Console.WriteLine($"census: managed heap after full GC {heap / 1048576.0:F1} MiB ({(corpusDropped ? "caller strings dropped, so the index holds the only copy" : "includes the corpus the caller keeps")}); index graph {total:N0} objects, {counts.Values.Sum(v => v.Bytes) / 1048576.0:F1} MiB, {strings:N0} strings ({stringChars:N0} chars)");
        foreach (var (type, v) in counts.OrderByDescending(x => x.Value.Objects).Take(6))
            Console.WriteLine($"  {type.Name,-40} {v.Objects,10:N0} objects  {v.Bytes / 1048576.0,8:F1} MiB");
        foreach (int gen in new[] { 1, 2 })
        {
            var ms = new List<double>();
            for (int i = 0; i < 7; i++)
            {
                if (gen == 1) { var junk = new byte[1000]; GC.KeepAlive(junk); }
                long a = Stopwatch.GetTimestamp(); GC.Collect(gen, GCCollectionMode.Forced, blocking: true); ms.Add((Stopwatch.GetTimestamp() - a) * 1000.0 / Stopwatch.Frequency);
            }
            ms.Sort();
            Console.WriteLine($"census: blocking gen{gen} collection with the index resident: median {ms[ms.Count / 2]:F1} ms (min {ms[0]:F1}, max {ms[^1]:F1}); note a gen1 collection ends up marking only young objects, a gen2 one marks all");
        }
    }

    private static void Walk(object o, Stack<object> stack, HashSet<object> seen)
    {
        for (var t = o.GetType(); t is not null && t != typeof(object); t = t.BaseType)
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                var ft = f.FieldType;
                if (ft.IsPointer || (ft.IsValueType && ft.IsPrimitive) || ft.IsEnum) continue;
                var v = f.GetValue(o);
                if (v is null) continue;
                if (ft.IsValueType) { Walk(v, stack, seen); continue; }
                if (v is Pointer || v is Type || v is Delegate) continue;
                if (seen.Add(v)) stack.Push(v);
            }
    }
}

static class Planner
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static ((int Kind, int Id, string? Text)[] Plan, object? KeepAlive) BuildInto(IndexUpdater updater, int n, int ops, int seed, string mix, bool dropCorpus)
{
    var (_, files) = Corpus.Generate(n + ops, seed);
    var initial = new Dictionary<int, string>(n);
    for (int i = 0; i < n; i++) initial[i] = files[i].Name;
    var rng = new Random(7);
    var plan = new (int, int, string?)[ops];
    int nextId = n;
    for (int i = 0; i < ops; i++)
    {
        int kind = mix == "add" ? 0 : rng.Next(10) switch { < 6 => 0, < 9 => 1, _ => 2 };
        switch (kind)
        {
            case 0: plan[i] = (0, nextId, files[nextId].Name); nextId++; break;
            case 1: { int id = rng.Next(n); plan[i] = (1, id, files[id].Name + "_v2"); break; }
            default: plan[i] = (2, rng.Next(n), null); break;
        }
    }

    updater.RebuildFrom(initial);
    return (plan, dropCorpus ? null : files);
}
}
