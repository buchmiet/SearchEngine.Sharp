using SearchEngine.Filters;
using SearchEngine.Index;
using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.Tests;

// The posting lists of a segment are stored as a single ordinal, varint gaps or a bitmap (PostingList, PostingEncoder).
// The forms must decode to exactly the ordinals that were packed, whatever the density, and a query must not tell
// them apart. Three layers check this:
//   1. the encoder and the reader on hand-picked and random lists, each form forced;
//   2. whole segments packed from random inverted indexes, compared token by token with the source lists;
//   3. whole queries: the same snapshot re-encoded with every form (SegmentMerger.Merge of one segment keeps the
//      ordinals) must answer every query like the snapshot as built, and a brute-force reference checks the term
//      queries, so a bug shared by all forms still shows.
public class PostingCompressionTests
{
    // ── Layer 1: the encoder and the reader ──

    private static PostingList Encode(int[] ordinals, PostingEncoding encoding)
    {
        var plan = PostingEncoder.PlanList(ordinals, encoding, 0, 0);
        var bytes = new byte[plan.Bytes + PostingEncoder.Padding];
        var words = new ulong[plan.Words];
        PostingEncoder.Write(ordinals, plan.Start, bytes, words);
        return new PostingList(bytes, words, plan.Start, ordinals.Length);
    }

    private static int[] Enumerate(PostingList list)
    {
        var all = new List<int>();
        foreach (int ordinal in list)
            all.Add(ordinal);
        return [.. all];
    }

    private static int[] SetBits(FastBitSet set)
    {
        var bits = new List<int>();
        foreach (int ordinal in set.EnumerateSetBits())
            bits.Add(ordinal);
        return [.. bits];
    }

    private static int[] Range(int start, int count) => [.. Enumerable.Range(start, count)];

    private static int[] RandomSubset(Random random, int universe, double density)
    {
        var picked = new List<int>();
        for (int i = 0; i < universe; i++)
        {
            if (random.NextDouble() < density)
                picked.Add(i);
        }

        return [.. picked];
    }

    private static readonly Dictionary<string, int[]> Lists = new()
    {
            ["one at 0"] = [0],
            ["one at 63"] = [63],
            ["one far"] = [1_234_567],
            ["two adjacent"] = [0, 1],
            ["two in one word"] = [3, 60],
            ["across a word boundary"] = [63, 64],
            ["last bit of a word"] = [0, 63],
            ["first bit of the next word"] = [64, 127, 128],
            ["all of 1"] = Range(0, 1),
            ["all of 63"] = Range(0, 63),
            ["all of 64"] = Range(0, 64),
            ["all of 65"] = Range(0, 65),
            ["all of 10000"] = Range(0, 10_000),
            ["tail only"] = Range(9_000, 1_000),
            ["gaps at the block width limits"] = [0, 128, 128 + 129, 128 + 129 + 16_385, 128 + 129 + 16_385 + 2_097_153],
            ["every 127th"] = [.. Enumerable.Range(0, 200).Select(i => i * 128)],
    };

    public static IEnumerable<string> HandPicked() => Lists.Keys;

    [Test]
    [MethodDataSource(nameof(HandPicked))]
    public async Task Every_form_reads_back_the_ordinals_that_were_written(string name)
    {
        int[] ordinals = Lists[name];
        foreach (var encoding in new[] { PostingEncoding.Auto, PostingEncoding.Packed, PostingEncoding.Bitmap })
        {
            var list = Encode(ordinals, encoding);

            await Assert.That(list.Count).IsEqualTo(ordinals.Length);
            await Assert.That(Enumerate(list)).IsEquivalentTo(ordinals, CollectionOrdering.Matching);
        }
    }

    [Test]
    [MethodDataSource(nameof(HandPicked))]
    public async Task AddTo_sets_exactly_the_ordinals_at_aligned_and_unaligned_offsets(string name)
    {
        int[] ordinals = Lists[name];
        foreach (var encoding in new[] { PostingEncoding.Auto, PostingEncoding.Packed, PostingEncoding.Bitmap })
        {
            var list = Encode(ordinals, encoding);
            foreach (int offset in new[] { 0, 64, 192, 5, 70 })
            {
                var set = new FastBitSet(offset + ordinals[^1] + 1 + 64);
                list.AddTo(set, offset);

                int[] expected = [.. ordinals.Select(o => o + offset)];
                await Assert.That(SetBits(set)).IsEquivalentTo(expected, CollectionOrdering.Matching);
            }
        }
    }

    [Test]
    public async Task AddTo_keeps_the_bits_that_are_already_set()
    {
        foreach (var encoding in new[] { PostingEncoding.Packed, PostingEncoding.Bitmap })
        {
            var list = Encode([5, 70, 71, 500], encoding);
            var set = new FastBitSet(1_000);
            set.Add(6);
            set.Add(999);

            list.AddTo(set, 128);

            await Assert.That(SetBits(set))
                .IsEquivalentTo(new[] { 6, 133, 198, 199, 628, 999 }, CollectionOrdering.Matching);
        }
    }

    [Test]
    [Arguments(1, 0.5)]
    [Arguments(7, 0.001)]
    [Arguments(7, 0.03)]
    [Arguments(7, 0.5)]
    [Arguments(7, 0.97)]
    [Arguments(7, 1.0)]
    [Arguments(11, 0.0001)]
    [Arguments(11, 0.01)]
    [Arguments(11, 0.2)]
    public async Task Random_lists_of_every_density_round_trip_in_every_form(int seed, double density)
    {
        var random = new Random(seed);
        foreach (int universe in new[] { 1, 2, 63, 64, 65, 1_000, 5_000, 70_000 })
        {
            int[] ordinals = RandomSubset(random, universe, density);
            if (ordinals.Length == 0)
                continue;

            foreach (var encoding in new[] { PostingEncoding.Auto, PostingEncoding.Packed, PostingEncoding.Bitmap })
            {
                var list = Encode(ordinals, encoding);
                await Assert.That(list.Count).IsEqualTo(ordinals.Length);
                await Assert.That(Enumerate(list)).IsEquivalentTo(ordinals, CollectionOrdering.Matching);

                var set = new FastBitSet(universe + 128);
                list.AddTo(set, 64);
                await Assert.That(set.GetTrueCount()).IsEqualTo(ordinals.Length);
                foreach (int ordinal in ordinals)
                    await Assert.That(set.Get(ordinal + 64)).IsTrue();
            }
        }
    }

    // Gaps up to the largest ordinal that fits an int need the fifth varint byte; a bitmap near the top is short
    // because only the words from the first to the last ordinal are stored.
    [Test]
    public async Task Ordinals_near_int_MaxValue_round_trip()
    {
        int[] sparse = [0, 1, 268_435_456 + 1, int.MaxValue - 1, int.MaxValue];
        var varint = Encode(sparse, PostingEncoding.Packed);
        await Assert.That(Enumerate(varint)).IsEquivalentTo(sparse, CollectionOrdering.Matching);

        int[] top = [int.MaxValue - 100, int.MaxValue - 64, int.MaxValue - 1, int.MaxValue];
        foreach (var encoding in new[] { PostingEncoding.Packed, PostingEncoding.Bitmap, PostingEncoding.Auto })
            await Assert.That(Enumerate(Encode(top, encoding))).IsEquivalentTo(top, CollectionOrdering.Matching);

        var single = Encode([int.MaxValue], PostingEncoding.Auto);
        await Assert.That(Enumerate(single)).IsEquivalentTo(new[] { int.MaxValue }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_empty_list_has_no_ordinals_and_adds_nothing()
    {
        var empty = default(PostingList);
        var set = new FastBitSet(100);

        empty.AddTo(set, 0);

        await Assert.That(empty.Count).IsEqualTo(0);
        await Assert.That(Enumerate(empty)).IsEmpty();
        await Assert.That(set.GetTrueCount()).IsEqualTo(0);
    }

    [Test]
    public async Task Auto_picks_inline_packed_or_bitmap()
    {
        // One ordinal: no payload.
        var single = PostingEncoder.PlanList([500], PostingEncoding.Auto, 0, 0);
        await Assert.That(single.Start).IsEqualTo(500);
        await Assert.That(single.Bytes + single.Words).IsEqualTo(0);

        // Two far ordinals: a few bytes against a bitmap of 15,000 words.
        var sparse = PostingEncoder.PlanList([10, 1_000_000], PostingEncoding.Auto, 0, 0);
        await Assert.That(sparse.Start).IsGreaterThanOrEqualTo(0);

        // Every second ordinal of a long range: a bit per two documents packed, a bit per document as a bitmap, which
        // is within BitmapBias, and cheaper to add to a result.
        var dense = PostingEncoder.PlanList([.. Enumerable.Range(0, 5_000).Select(i => i * 2)], PostingEncoding.Auto, 0, 0);
        await Assert.That(dense.Start).IsLessThan(0);
        await Assert.That(dense.Words).IsEqualTo(1 + 157);

        // The same range thinned out to every 50th ordinal: a bitmap would be about 10 times larger.
        var thin = PostingEncoder.PlanList([.. Enumerable.Range(0, 200).Select(i => i * 50)], PostingEncoding.Auto, 0, 0);
        await Assert.That(thin.Start).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Auto_is_at_most_BitmapBias_times_the_smaller_form()
    {
        var random = new Random(3);
        foreach (double density in new[] { 0.0005, 0.005, 0.05, 0.3, 0.5, 0.9 })
        {
            int[] ordinals = RandomSubset(random, 200_000, density);
            if (ordinals.Length < 2)
                continue;

            long Size(PostingEncoding e)
            {
                var plan = PostingEncoder.PlanList(ordinals, e, 0, 0);
                return plan.Bytes + plan.Words * 8L;
            }

            await Assert.That(Size(PostingEncoding.Auto)).IsLessThanOrEqualTo(PostingEncoder.BitmapBias * Math.Min(Size(PostingEncoding.Packed), Size(PostingEncoding.Bitmap)));
        }
    }

    // The two FastBitSet operations that the forms rely on: a run of adjacent documents and a word-wise OR.
    [Test]
    public async Task AddRange_sets_exactly_the_run_across_word_boundaries()
    {
        int[] edges = [0, 1, 62, 63, 64, 65, 127, 128, 129, 190, 191];
        foreach (int start in edges)
        foreach (int count in new[] { 1, 2, 3, 62, 63, 64, 65, 66, 128, 130 })
        {
            if (start + count > 320)
                continue;

            var set = new FastBitSet(320);
            set.Add(319);
            set.AddRange(start, count);

            var expected = Enumerable.Range(start, count).Append(319).Distinct().Order().ToArray();
            await Assert.That(SetBits(set)).IsEquivalentTo(expected, CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task OrWords_adds_the_words_at_the_offset_and_keeps_the_rest()
    {
        var set = new FastBitSet(512);
        set.Add(0);
        set.Add(200);

        set.OrWords(2, [0b101UL, ulong.MaxValue]);

        int[] expected = [0, 128, 130, .. Enumerable.Range(192, 64), 200];
        await Assert.That(SetBits(set)).IsEquivalentTo(expected.Distinct().Order().ToArray(), CollectionOrdering.Matching);
    }

    // ── Layer 2: whole segments ──

    private static readonly PostingEncoding[] Forms = [PostingEncoding.Auto, PostingEncoding.Packed, PostingEncoding.Bitmap];

    private static IndexSegment Pack(Dictionary<string, int[]> lists, int documents, PostingEncoding encoding)
    {
        var inverted = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        int wordsLength = 0;
        foreach (var (word, ordinals) in lists)
        {
            inverted[word] = [.. ordinals];
            wordsLength += word.Length;
        }

        var recordIds = new int[documents];
        var sortTexts = new PackedTexts.Builder(documents);
        for (int i = 0; i < documents; i++)
        {
            recordIds[i] = i * 3 + 1;
            sortTexts.Add(i.ToString());
        }

        return IndexSnapshotBuilder.Pack(inverted, wordsLength, recordIds, sortTexts.Build(), [], encoding);
    }

    public static IEnumerable<(int Seed, int Documents)> SegmentCases()
    {
        foreach (int documents in new[] { 1, 2, 63, 64, 65, 300, 4_096, 20_000 })
        foreach (int seed in new[] { 1, 2 })
            yield return (seed, documents);
    }

    [Test]
    [MethodDataSource(nameof(SegmentCases))]
    public async Task A_packed_segment_returns_every_source_list_in_every_form(int seed, int documents)
    {
        var random = new Random(seed * 1000 + documents);
        var lists = new Dictionary<string, int[]>(StringComparer.Ordinal);
        double[] densities = [1.0, 0.9, 0.5, 0.2, 0.05, 0.01, 0.001];
        for (int d = 0; d < densities.Length; d++)
        {
            for (int copy = 0; copy < 3; copy++)
            {
                int[] ordinals = RandomSubset(random, documents, densities[d]);
                if (ordinals.Length > 0)
                    lists[$"dense{d}x{copy}"] = ordinals;
            }
        }

        for (int single = 0; single < 20; single++)
            lists[$"single{single}"] = [random.Next(documents)];

        lists["last"] = [documents - 1];
        lists["first"] = [0];
        lists["firstandlast"] = documents > 1 ? [0, documents - 1] : [0];

        foreach (var encoding in Forms)
        {
            var segment = Pack(lists, documents, encoding);
            await Assert.That(segment.WordCount).IsEqualTo(lists.Count);

            for (int i = 0; i < segment.WordCount; i++)
            {
                string word = new(segment.WordAt(i));
                var expected = lists[word];
                var byIndex = segment.PostingsAt(i);
                var byText = segment.PostingsOf(word);

                await Assert.That(byIndex.Count).IsEqualTo(expected.Length);
                await Assert.That(segment.PostingCounts[i]).IsEqualTo(expected.Length);
                await Assert.That(byText.Count).IsEqualTo(expected.Length);
                await Assert.That(Enumerate(byIndex)).IsEquivalentTo(expected, CollectionOrdering.Matching);
                await Assert.That(Enumerate(byText)).IsEquivalentTo(expected, CollectionOrdering.Matching);

                var set = new FastBitSet(((documents + 63) / 64 + 2) * 64);
                byIndex.AddTo(set, 128);
                await Assert.That(SetBits(set)).IsEquivalentTo([.. expected.Select(o => o + 128)], CollectionOrdering.Matching);
            }

            await Assert.That(segment.PostingsOf("missing").Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Forced_forms_pack_the_expected_payload()
    {
        var lists = new Dictionary<string, int[]> { ["a"] = Range(0, 500), ["b"] = [3, 40], ["c"] = [7] };

        var varint = Pack(lists, 500, PostingEncoding.Packed);
        var bitmap = Pack(lists, 500, PostingEncoding.Bitmap);

        await Assert.That(varint.PostingBitmaps.Length).IsEqualTo(0);
        await Assert.That(bitmap.PostingBytes.Length).IsEqualTo(0);
        await Assert.That(bitmap.PostingBitmaps.Length).IsGreaterThan(0);
    }

    // ── Layer 3: whole queries ──

    // A corpus whose tokens have densities from one document to every document, so each form occurs. The documents
    // keep their tokens as lists, which is the reference for the term queries.
    private sealed class Corpus
    {
        public readonly string[][] Tokens;
        public readonly Dictionary<int, IndexedEntry> Entries = [];
        public readonly string[] Vocabulary;

        public Corpus(int seed, int documents, int firstId)
        {
            var random = new Random(seed);
            var vocabulary = new List<string> { "all" };
            double[] rates = [0.9, 0.5, 0.3, 0.1, 0.03, 0.01, 0.002];
            for (int r = 0; r < rates.Length; r++)
                vocabulary.Add($"rate{r}");
            for (int u = 0; u < 5; u++)
                vocabulary.Add($"rare{u}");
            vocabulary.Add("ab1");
            vocabulary.Add("b2ab");
            Vocabulary = [.. vocabulary];

            Tokens = new string[documents][];
            for (int d = 0; d < documents; d++)
            {
                var tokens = new List<string> { "all" };
                for (int r = 0; r < rates.Length; r++)
                {
                    if (random.NextDouble() < rates[r])
                        tokens.Add($"rate{r}");
                }

                if (random.Next(documents / 4 + 1) == 0)
                    tokens.Add($"rare{random.Next(5)}");
                if (random.Next(7) == 0)
                    tokens.Add("ab1");
                if (random.Next(11) == 0)
                    tokens.Add("b2ab");
                if (random.Next(3) == 0)
                    tokens.Add($"u{firstId + d}"); // a token of one document

                Tokens[d] = [.. tokens.Distinct()];
                string text = string.Join(' ', Tokens[d]);
                var facets = new List<KeyValuePair<string, long>>();
                if (random.Next(2) == 0)
                    facets.Add(new("size", random.Next(6)));
                if (random.Next(10) < 3)
                    facets.Add(new("flag", random.Next(4)));
                Entries[firstId + d] = new IndexedEntry(text, text, facets.Count == 0 ? null : FacetValues.Create([.. facets]));
            }
        }
    }

    private static readonly string[] Expressions =
    [
        "all", "rate0", "rate3", "rate6", "rare0", "rare4", "nothere", "ab1", "b2ab",
        "rate*", "*0", "r?te1", "*ate*", "*", "u1*", "?", "ra*0", "*b*",
        "rate0 rate1", "rate1 AND rate2", "rate2 OR rate5", "NOT rate1", "all NOT rate0", "(rate0 OR rate3) AND NOT rate1",
        "rate6 OR rare1 OR ab1", "rate0 AND rate1 AND rate2", "NOT all",
    ];

    private static readonly string[] RegexExpressions = ["^rate[0-2]$", "rare", "^u1", "b2$"];

    private static readonly FacetFilter[] Filters =
    [
        FacetFilter.Range("size", 1, 3),
        FacetFilter.Mask("flag", 1),
        FacetFilter.Combine(FacetFilter.Range("size", 0, 4), FacetFilter.Mask("flag", 0, 1)),
    ];

    // The snapshot with every segment packed again in the given form. One input, no dead documents: the merge copies
    // the documents in order, so ordinals, record ids and sort texts stay the same.
    private static IndexSnapshot Reencode(IndexSnapshot snapshot, PostingEncoding encoding)
    {
        var segments = new IndexSegment[snapshot.Segments.Length];
        for (int s = 0; s < segments.Length; s++)
            segments[s] = SegmentMerger.Merge([snapshot.Segments[s]], [null], encoding);
        return new IndexSnapshot(segments, snapshot.Dead, snapshot.Tokenization);
    }

    private static SearchEngineSharp EngineOf(IndexSnapshot snapshot) => new(new FixedSnapshotProvider(snapshot));

    // Empty when both engines agree on every query kind: ids in snapshot order and in natural order, with limits,
    // with and without a facet filter, and counts.
    private static string? Differences(SearchEngineSharp actual, SearchEngineSharp reference)
    {
        foreach (string expression in Expressions)
        foreach (var method in new[] { WordMatchMethod.Exact, WordMatchMethod.Within })
        foreach (bool operators in new[] { false, true })
        {
            if (CompareQuery(actual, reference, expression, method, operators, null) is { } difference)
                return difference;
        }

        foreach (string regex in RegexExpressions)
        {
            if (CompareQuery(actual, reference, regex, WordMatchMethod.Regex, false, null) is { } difference)
                return difference;
        }

        foreach (var filter in Filters)
        {
            if (CompareQuery(actual, reference, "", WordMatchMethod.Exact, false, filter) is { } filterOnly)
                return filterOnly;

            foreach (string expression in new[] { "all", "rate0", "rate4", "rate1 OR rate2", "NOT rate1", "*", "rare1", "u1*" })
            {
                if (CompareQuery(actual, reference, expression, WordMatchMethod.Exact, true, filter) is { } difference)
                    return difference;
            }
        }

        if (actual.DocumentCount != reference.DocumentCount || actual.UniqueWordCount != reference.UniqueWordCount)
            return "DocumentCount or UniqueWordCount differ";

        return null;
    }

    private static string? CompareQuery(SearchEngineSharp actual, SearchEngineSharp reference, string expression, WordMatchMethod method, bool operators, FacetFilter? filter)
    {
        string what = $"'{expression}' {method} operators={operators} filtered={filter is not null}";
        foreach (var sort in new[] { SearchSortMode.SnapshotOrder, SearchSortMode.NaturalSortAscending })
        foreach (int limit in new[] { int.MaxValue, 1, 7, 100 })
        {
            string got = Run(actual, expression, method, operators, sort, filter, limit);
            string want = Run(reference, expression, method, operators, sort, filter, limit);
            if (got != want)
                return $"{what} {sort} limit {limit}: got {got}, expected {want}";
        }

        int actualCount = actual.CountMatches(expression, method, operators, filter);
        int expectedCount = reference.CountMatches(expression, method, operators, filter);
        return actualCount == expectedCount ? null : $"{what} CountMatches: got {actualCount}, expected {expectedCount}";
    }

    private static string Run(SearchEngineSharp engine, string expression, WordMatchMethod method, bool operators, SearchSortMode sort, FacetFilter? filter, int limit)
    {
        try
        {
            var ids = engine.Find(expression, method, operators, sort, filter, limit);
            return $"[{ids.Count}:{string.Join(",", ids.Take(40))}{(ids.Count > 40 ? "..." : "")}:{ids.Sum(i => (long)i)}]";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    public static IEnumerable<(int Seed, int Documents)> QueryCases()
    {
        foreach (int documents in new[] { 1, 40, 64, 65, 1_000, 12_000 })
        foreach (int seed in new[] { 1, 2 })
            yield return (seed, documents);
    }

    [Test]
    [MethodDataSource(nameof(QueryCases))]
    public async Task One_segment_answers_alike_in_every_form(int seed, int documents)
    {
        var corpus = new Corpus(seed, documents, firstId: 1);
        var built = IndexSnapshotBuilder.Build(corpus.Entries);
        var reference = EngineOf(built);

        foreach (var form in new[] { PostingEncoding.Packed, PostingEncoding.Bitmap })
        {
            string? difference = Differences(EngineOf(Reencode(built, form)), reference);
            await Assert.That(difference).IsNull();
        }

        await Assert.That(BruteForceDifference(reference, corpus, 1)).IsNull();
    }

    // The term queries against the token lists the corpus was generated from.
    private static string? BruteForceDifference(SearchEngineSharp engine, Corpus corpus, int firstId)
    {
        bool Has(int d, string t) => Array.IndexOf(corpus.Tokens[d], t) >= 0;
        IEnumerable<int> Ids(Func<int, bool> predicate)
            => Enumerable.Range(0, corpus.Tokens.Length).Where(predicate).Select(d => d + firstId);

        var cases = new (string Expression, Func<int, bool> Predicate)[]
        {
            ("all", d => Has(d, "all")),
            ("rate0", d => Has(d, "rate0")),
            ("rate5", d => Has(d, "rate5")),
            ("rare2", d => Has(d, "rare2")),
            ("nothere", _ => false),
            ("rate1 AND rate2", d => Has(d, "rate1") && Has(d, "rate2")),
            ("rate3 OR rate6", d => Has(d, "rate3") || Has(d, "rate6")),
            ("(rate0 OR rate3) AND NOT rate1", d => (Has(d, "rate0") || Has(d, "rate3")) && !Has(d, "rate1")),
            ("NOT rate2", d => !Has(d, "rate2")),
        };

        foreach (var (expression, predicate) in cases)
        {
            int[] expected = [.. Ids(predicate)];
            int[] actual = [.. engine.Find(expression, WordMatchMethod.Exact, true, SearchSortMode.SnapshotOrder).Order()];
            if (!expected.SequenceEqual(actual))
                return $"'{expression}': got {actual.Length} ids, expected {expected.Length}";

            if (engine.CountMatches(expression, WordMatchMethod.Exact, true) != expected.Length)
                return $"'{expression}': CountMatches differs";

            int[] limited = [.. engine.Find(expression, WordMatchMethod.Exact, true, SearchSortMode.SnapshotOrder, null, 5)];
            if (!limited.SequenceEqual(expected.Take(5)))
                return $"'{expression}': the first 5 ids differ";
        }

        return null;
    }

    // Several segments with dead documents: an updater adds batches, replaces and removes documents, and merges at
    // the points the test chooses, so single-segment, multi-segment and merged layouts are all compared.
    public static IEnumerable<(int Seed, bool Merge)> UpdaterCases()
    {
        foreach (int seed in new[] { 1, 2, 3 })
        foreach (bool merge in new[] { false, true })
            yield return (seed, merge);
    }

    [Test]
    [MethodDataSource(nameof(UpdaterCases))]
    public async Task Segments_with_dead_documents_answer_alike_in_every_form(int seed, bool merge)
    {
        var random = new Random(seed);
        var policy = new MergePolicy { FanOut = 3, MaxSegments = 12, Background = false };
        var (engine, updater, provider) = TestIndex.Create(null, policy);

        var corpus = new Corpus(seed, 4_000, firstId: 0);
        updater.RebuildFrom(corpus.Entries);
        int nextId = 4_000;
        var live = new HashSet<int>(corpus.Entries.Keys);
        for (int round = 0; round < 6; round++)
        {
            var batch = new Corpus(seed * 100 + round, random.Next(1, 700), nextId);
            updater.AddOrUpdateEntries(batch.Entries);
            foreach (int id in batch.Entries.Keys)
                live.Add(id);
            nextId += batch.Entries.Count;

            var victims = live.OrderBy(_ => random.Next()).Take(random.Next(1, 200)).ToArray();
            updater.RemoveEntries(victims);
            live.ExceptWith(victims);

            if (merge && round % 2 == 1)
                updater.MergeNow();

            string? difference = CompareForms(provider.Current, engine);
            await Assert.That(difference).IsNull();
        }

        await Assert.That(updater.SegmentCount).IsGreaterThan(merge ? 0 : 1);
        await Assert.That(provider.Current.Dead.Any(d => d is not null)).IsTrue();
    }

    private static string? CompareForms(IndexSnapshot snapshot, SearchEngineSharp reference)
    {
        foreach (var form in new[] { PostingEncoding.Packed, PostingEncoding.Bitmap })
        {
            if (Differences(EngineOf(Reencode(snapshot, form)), reference) is { } difference)
                return $"{form}: {difference}";
        }

        return null;
    }

    // A merge decodes the lists of its inputs, drops the dead documents and packs the rest again: the result must hold
    // the same lists whichever form the inputs and the result use.
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task A_merge_gives_the_same_lists_whichever_forms_the_inputs_use(int seed)
    {
        var first = IndexSnapshotBuilder.Build(new Corpus(seed, 3_000, 0).Entries).Segments[0];
        var second = IndexSnapshotBuilder.Build(new Corpus(seed + 10, 500, 100_000).Entries).Segments[0];
        var dead = DeadSet.With(null, first.DocumentCount, [0, 1, 2, 500, 2999]);

        var expected = SegmentMerger.Merge([first, second], [dead, null], PostingEncoding.Packed);
        foreach (var inputForm in new[] { PostingEncoding.Packed, PostingEncoding.Bitmap })
        foreach (var outputForm in Forms)
        {
            var a = SegmentMerger.Merge([first], [null], inputForm);
            var b = SegmentMerger.Merge([second], [null], inputForm);
            var merged = SegmentMerger.Merge([a, b], [dead, null], outputForm);

            await Assert.That(merged.WordCount).IsEqualTo(expected.WordCount);
            await Assert.That(merged.DocumentCount).IsEqualTo(expected.DocumentCount);
            for (int i = 0; i < merged.WordCount; i++)
            {
                string word = new(merged.WordAt(i));
                await Assert.That(Enumerate(merged.PostingsAt(i)))
                    .IsEquivalentTo(Enumerate(expected.PostingsOf(word)), CollectionOrdering.Matching);
            }
        }
    }
}
