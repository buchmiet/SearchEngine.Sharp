using BenchmarkDotNet.Attributes;
using SearchEngine.Pooling;
using SearchEngine.Query;
using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.MicroBenchmarks;

/// <summary>
/// Tokens of random lowercase letters and digits, one document per token, with a share of them starting with a
/// chosen prefix, for the benchmarks of the prefix range of a glob (<see cref="QueryMatcher.MatchGlob"/>).
/// </summary>
internal static class PrefixRangeCorpus
{
    /// <summary>The letter that starts the tokens of the run. The other tokens start with a letter below it.</summary>
    internal const char RunLetter = 'q';

    /// <summary>
    /// Creates a snapshot of <paramref name="tokens"/> distinct tokens of 5 to 12 characters, of which
    /// <paramref name="share"/> start with <see cref="RunLetter"/>. The tokens end in 'z' with a probability of 1/36,
    /// so <c>q*z</c> matches few of the run and <c>q*</c> matches all of it.
    /// </summary>
    internal static IndexSnapshot Create(int tokens, double share, int seed = 7)
    {
        var random = new Random(seed);
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var entries = new Dictionary<int, string>(tokens);
        var seen = new HashSet<string>(tokens);
        int runTokens = (int)Math.Round(tokens * share);
        for (int i = 0; entries.Count < tokens; i++)
        {
            int length = random.Next(5, 13);
            var chars = new char[length];
            for (int c = 0; c < length; c++)
                chars[c] = alphabet[random.Next(alphabet.Length)];

            chars[0] = entries.Count < runTokens ? RunLetter : (char)('a' + random.Next(RunLetter - 'a'));
            string token = new(chars);
            if (seen.Add(token))
                entries[entries.Count] = token;
        }

        var provider = new IndexSnapshotProvider();
        new IndexUpdater(provider).RebuildFrom(entries);
        return provider.Current;
    }
}

/// <summary>
/// A glob with a literal prefix on segments of 64 to 4,096 tokens: the scan of every token, the visit of the run of
/// the prefix once the text order exists, and the cost of building that order. This is the rule behind
/// <see cref="QueryMatcher.PrefixRangeMinWords"/>: below it the scan is used and the order is never built. The run
/// is about 4% of the tokens, so the range is the cheaper strategy at every size (the share rule is
/// <see cref="PrefixRangeShareBenchmark"/>).
/// </summary>
/// <remarks>
/// The first prefix glob on a segment costs the build plus one range visit; every later one costs a range visit
/// instead of a scan. The build pays for itself after <c>Build / (Scan - Range)</c> queries.
/// </remarks>
[MemoryDiagnoser]
[WarmupCount(3)]
[IterationCount(10)]
public class PrefixRangeSegmentSizeBenchmark
{
    private const string Pattern = "q*";

    private IndexSnapshot _scanned = null!;
    private IndexSnapshot _ranged = null!;
    private IndexSegment _template = null!;

    [Params(64, 128, 192, 256, 384, 512, 1_024, 2_048, 4_096)]
    public int Tokens { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _scanned = PrefixRangeCorpus.Create(Tokens, share: 0.04);
        _ranged = PrefixRangeCorpus.Create(Tokens, share: 0.04);
        _template = _ranged.Segments[0];
        _ = _template.WordsByText;
    }

    [Benchmark(Baseline = true, Description = "Scan every token")]
    public int Scan() => Match(_scanned, useTextOrder: false);

    [Benchmark(Description = "Visit the run (order built)")]
    public int Range() => Match(_ranged, useTextOrder: true);

    // A copy of the segment shares its arrays and has no text order, so each call builds one. The constructor also
    // builds the token lookup (WordLookup); "Copy the segment" measures that alone, so the text order costs the
    // difference between the two.
    [Benchmark(Description = "Build the text order")]
    public int Build() => Copy().WordsByText.Length;

    [Benchmark(Description = "Copy the segment (token lookup only)")]
    public int CopyOnly() => Copy().WordCount;

    private IndexSegment Copy()
        => new(
            _template.RecordIds,
            _template.WordsArray,
            _template.PostingBytes,
            _template.PostingBitmaps,
            _template.PostingOffsets,
            _template.WordEnds,
            _template.WordLengths,
            _template.PostingCounts,
            _template.SortTexts,
            _template.FacetColumns);

    private static int Match(IndexSnapshot snapshot, bool useTextOrder)
    {
        using var context = new QueryContext(snapshot.OrdinalCount);
        // minWords 0: the range is used at every size, to measure it below the constant too.
        return QueryMatcher.MatchGlob(Pattern, context, snapshot, useTextOrder, minWords: 0).GetTrueCount();
    }
}

/// <summary>
/// A glob with a literal prefix whose run is a growing share of the tokens: the scan of every token against the visit
/// of the run through the text order (already built), forced for every share. The shares are those around
/// <see cref="QueryMatcher.PrefixRangeMaxShare"/> (a run of 1 / 5 of the tokens or more is scanned). The pattern
/// <c>q*</c> matches every token of the run, <c>q*z</c> few of them.
/// </summary>
/// <remarks>
/// The crossover is the share at which Range becomes slower than Scan. The text order visits the run through an index
/// array, so its tokens are read in random order, which costs more as the segment outgrows the CPU cache.
/// </remarks>
[MemoryDiagnoser]
[WarmupCount(3)]
[IterationCount(10)]
public class PrefixRangeShareBenchmark
{
    private IndexSnapshot _snapshot = null!;

    [Params(100_000, 1_000_000)]
    public int Tokens { get; set; }

    [Params(0.02, 0.05, 0.10, 0.125, 0.15, 0.175, 0.20, 0.25, 0.30, 0.40, 0.50)]
    public double Share { get; set; }

    [Params("q*", "q*z")]
    public string Pattern { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        _snapshot = PrefixRangeCorpus.Create(Tokens, Share);
        _ = _snapshot.Segments[0].WordsByText;
    }

    [Benchmark(Baseline = true, Description = "Scan every token")]
    public int Scan() => Match(useTextOrder: false, maxShare: QueryMatcher.PrefixRangeMaxShare);

    // maxShare 1: the run is never "too long", so the range strategy runs at every share.
    [Benchmark(Description = "Visit the run")]
    public int Range() => Match(useTextOrder: true, maxShare: 1);

    private int Match(bool useTextOrder, int maxShare)
    {
        using var context = new QueryContext(_snapshot.OrdinalCount);
        return QueryMatcher.MatchGlob(Pattern, context, _snapshot, useTextOrder, maxShare: maxShare).GetTrueCount();
    }
}
