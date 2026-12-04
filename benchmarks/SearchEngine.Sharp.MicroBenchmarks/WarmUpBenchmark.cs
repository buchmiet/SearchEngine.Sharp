using BenchmarkDotNet.Attributes;
using SearchEngine.Ingestion;
using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.MicroBenchmarks;

/// <summary>
/// The first query of each kind on an index that <see cref="IIndexUpdater.RebuildFrom(IDictionary{int, string})"/>
/// just built, without and with <see cref="IndexUpdaterOptions.WarmUp"/>. The warmed index is measured after the
/// background warm-up finished (what a query sees some seconds after the rebuild); the cold one pays the build.
/// </summary>
/// <remarks>
/// The names are <see cref="SyntheticPathFeed"/> paths: about one distinct token per document, so the structures
/// are as large as they get for the document count. One call per iteration, each on a new index.
/// </remarks>
[MemoryDiagnoser]
[WarmupCount(1)]
[IterationCount(5)]
[InvocationCount(1)]
public class WarmUpFirstQueryBenchmark
{
    private Dictionary<int, string> _entries = null!;
    private SearchEngineSharp _engine = null!;

    [Params(1_000_000)]
    public int Documents { get; set; }

    [Params(false, true)]
    public bool Warmed { get; set; }

    [GlobalSetup]
    public void Setup() => _entries = SyntheticPathFeed.CreateDictionary(Documents);

    [IterationSetup]
    public void BuildNewIndex()
    {
        var provider = new IndexSnapshotProvider();
        var updater = new IndexUpdater(
            provider,
            SearchTokenization.Default,
            new IndexUpdaterOptions { WarmUp = Warmed ? WarmUpStructures.All : WarmUpStructures.None });
        updater.RebuildFrom(_entries);
        if (Warmed)
            updater.WaitForWarmUp();

        _engine = new SearchEngineSharp(provider);
    }

    [Benchmark(Description = "Within \"r17\": bigram index")]
    public int Within() => _engine.Find("r17", WordMatchMethod.Within).Count;

    [Benchmark(Description = "Prefix glob \"file12*\": text order")]
    public int PrefixGlob() => _engine.Find("file12*", WordMatchMethod.Exact).Count;

    [Benchmark(Description = "Natural sort of 90% of the documents, first 100: sort permutation")]
    public int DenseNaturalSort()
        => _engine.Find("folder1*", WordMatchMethod.Exact, enableOperators: false, SearchSortMode.NaturalSortAscending, null, 100).Count;
}

/// <summary>
/// How long <see cref="IndexSnapshot.WarmUp(WarmUpStructures)"/> takes on a new index, per structure: the work that
/// <see cref="IndexUpdaterOptions.WarmUp"/> moves off the first query.
/// </summary>
[MemoryDiagnoser]
[WarmupCount(1)]
[IterationCount(5)]
[InvocationCount(1)]
public class WarmUpCostBenchmark
{
    private Dictionary<int, string> _entries = null!;
    private IndexSnapshot _snapshot = null!;

    [Params(100_000, 1_000_000)]
    public int Documents { get; set; }

    [Params(WarmUpStructures.WithinIndex, WarmUpStructures.PrefixOrder, WarmUpStructures.NaturalSort, WarmUpStructures.All)]
    public WarmUpStructures Structures { get; set; }

    [GlobalSetup]
    public void Setup() => _entries = SyntheticPathFeed.CreateDictionary(Documents);

    [IterationSetup]
    public void BuildNewIndex()
    {
        var provider = new IndexSnapshotProvider();
        new IndexUpdater(provider).RebuildFrom(_entries);
        _snapshot = provider.Current;
    }

    [Benchmark]
    public void WarmUp() => _snapshot.WarmUp(Structures);
}
