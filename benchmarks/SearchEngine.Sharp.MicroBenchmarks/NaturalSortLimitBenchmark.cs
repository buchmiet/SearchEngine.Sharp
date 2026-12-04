using BenchmarkDotNet.Attributes;
using SearchEngine.Index;
using SearchEngine.Query;
using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.MicroBenchmarks;

/// <summary>
/// The two natural sort strategies of <see cref="ResultMaterializer"/> for a limited query on a snapshot whose sort
/// permutation is built: walk the permutation until <c>limit</c> hits are found, or select the first <c>limit</c> of
/// the hits by their sort keys. This is the rule <see cref="SelectivityThresholds.NaturalSortSelectCostRatio"/> sets:
/// the walk takes about <c>limit * documents / hits</c> steps, the selection one key per hit, so the strategies cost
/// the same where <c>hits^2 * ratio = limit * documents</c>.
/// </summary>
/// <remarks>
/// The hits are scattered uniformly (<see cref="HitSets.Random"/>), as the matches of a text query are. The cases
/// cover hit counts from 100 to 12,800, which brackets the crossover for every ratio from 12 to 400 at each document
/// count and limit (sqrt(limit * documents / ratio)). Read the crossover per (documents, limit) from the two rows: the
/// hit count at which the walk becomes faster than the selection; ratio = limit * documents / hits^2 there.
/// </remarks>
[MemoryDiagnoser]
[WarmupCount(2)]
[IterationCount(10)]
public class NaturalSortLimitBenchmark
{
    private IndexSnapshot _snapshot = null!;
    private readonly Dictionary<int, FastBitSet> _hitSets = [];

    [Params(100_000, 1_000_000)]
    public int Documents { get; set; }

    /// <summary>One limit and hit count ("limit/hits"); the benchmarks use only cases with more hits than the limit.</summary>
    public readonly record struct LimitCase(int Limit, int Hits)
    {
        public override string ToString() => $"{Limit}/{Hits}";
    }

    public static IEnumerable<LimitCase> Cases()
    {
        foreach (int limit in new[] { 10, 100, 1_000 })
        {
            foreach (int hits in new[] { 100, 200, 400, 800, 1_600, 3_200, 6_400, 12_800 })
            {
                if (hits > limit)
                    yield return new(limit, hits);
            }
        }
    }

    [ParamsSource(nameof(Cases))]
    public LimitCase Case { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var provider = new IndexSnapshotProvider();
        new IndexUpdater(provider).RebuildFrom(SelectivityCorpus.Create(Documents).Entries);
        _snapshot = provider.Current;
        _ = _snapshot.Segments[0].GetSortedPermutation();
        foreach (int hits in Cases().Select(static c => c.Hits).Distinct())
            _hitSets[hits] = HitSets.Random(Documents, hits, seed: 1);
    }

    [Benchmark(Baseline = true, Description = "Walk the permutation until limit hits")]
    public int Walk()
        => ResultMaterializer.MaterializeNaturalSortFullPermutation(_snapshot, _hitSets[Case.Hits], Case.Hits, Case.Limit).Count;

    [Benchmark(Description = "Select the first limit hits by key")]
    public int Select()
        => ResultMaterializer.MaterializeNaturalSortKOnly(_snapshot, _hitSets[Case.Hits], Case.Hits, Case.Limit).Count;
}
