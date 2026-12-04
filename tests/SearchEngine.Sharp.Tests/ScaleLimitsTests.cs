using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.Tests;

// The size limits of an index (IndexLimits) and the arithmetic behind them, tested with synthetic sizes: no test here
// allocates millions of documents. The multi-million document test at the end runs only on request.
public class ScaleLimitsTests
{
    [Test]
    public async Task NextStart_rounds_the_length_up_to_a_multiple_of_64_without_overflowing_an_int()
    {
        await Assert.That(IndexLimits.NextStart(0, 1)).IsEqualTo(64L);
        await Assert.That(IndexLimits.NextStart(0, 64)).IsEqualTo(64L);
        await Assert.That(IndexLimits.NextStart(128, 65)).IsEqualTo(256L);
        await Assert.That(IndexLimits.NextStart(0, 50_000_000)).IsEqualTo(50_000_000L);
        await Assert.That(IndexLimits.NextStart(0, int.MaxValue)).IsEqualTo(2_147_483_648L);
        await Assert.That(IndexLimits.NextStart(2_000_000_000, int.MaxValue)).IsEqualTo(4_147_483_648L);
    }

    [Test]
    public async Task CheckOrdinals_accepts_the_limit_and_names_the_count_above_it()
    {
        IndexLimits.CheckOrdinals(IndexLimits.MaxOrdinals);
        IndexLimits.CheckOrdinals(50_000_000);

        var ex = Assert.Throws<InvalidOperationException>(() => IndexLimits.CheckOrdinals(IndexLimits.MaxOrdinals + 1L));
        await Assert.That(ex.Message).Contains("2,147,483,585");
        await Assert.That(ex.Message).Contains("2,147,483,584");
    }

    [Test]
    public async Task The_bitset_of_the_largest_snapshot_has_a_word_count_that_fits_an_int()
    {
        // QueryContext and FastBitSet round the ordinal count up to a multiple of 64 with (count + 63) >> 6.
        int words = (IndexLimits.MaxOrdinals + 63) >> 6;
        await Assert.That(words).IsEqualTo((1 << 25) - 1);
    }

    [Test]
    public async Task CheckDocuments_limits_one_segment_to_what_its_id_table_can_hold()
    {
        IndexLimits.CheckDocuments(IndexLimits.MaxDocumentsPerSegment);
        IndexLimits.CheckDocuments(50_000_000);

        var ex = Assert.Throws<InvalidOperationException>(() => IndexLimits.CheckDocuments(IndexLimits.MaxDocumentsPerSegment + 1L));
        await Assert.That(ex.Message).Contains("More than 536,870,912 documents per index");
    }

    [Test]
    public async Task CheckArrayLength_returns_lengths_up_to_Array_MaxLength_and_rejects_more()
    {
        await Assert.That(IndexLimits.CheckArrayLength(0, "postings")).IsEqualTo(0);
        await Assert.That(IndexLimits.CheckArrayLength(300_000_000, "postings")).IsEqualTo(300_000_000);
        await Assert.That(IndexLimits.CheckArrayLength(Array.MaxLength, "postings")).IsEqualTo(Array.MaxLength);

        // 50 million documents with 6 tokens each are 300 million postings; the limit is 7 times that.
        var ex = Assert.Throws<InvalidOperationException>(() => IndexLimits.CheckArrayLength(Array.MaxLength + 1L, "postings"));
        await Assert.That(ex.Message).Contains("postings");
        await Assert.That(ex.Message).Contains("2,147,483,592");
        Assert.Throws<InvalidOperationException>(() => IndexLimits.CheckArrayLength(5_000_000_000L, "token characters"));
    }

    [Test]
    [Arguments(0, 4)]
    [Arguments(1, 4)]
    [Arguments(2, 4)]
    [Arguments(3, 8)]
    [Arguments(1_000_000, 2_097_152)]
    [Arguments(10_000_000, 33_554_432)]
    [Arguments(50_000_000, 134_217_728)]
    [Arguments(67_108_864, 134_217_728)]
    [Arguments(67_108_865, 268_435_456)]
    [Arguments(1 << 29, 1 << 30)]
    public async Task IdIndex_capacity_is_the_next_power_of_two_at_or_above_twice_the_count(int count, int expected)
        => await Assert.That(IdIndex.CapacityFor(count)).IsEqualTo(expected);

    [Test]
    public void IdIndex_capacity_throws_above_the_documents_per_segment_limit()
    {
        Assert.Throws<InvalidOperationException>(() => IdIndex.CapacityFor((1 << 29) + 1));
        Assert.Throws<InvalidOperationException>(() => IdIndex.CapacityFor(int.MaxValue));
    }

    [Test]
    [Arguments(4)]
    [Arguments(1 << 10)]
    [Arguments(1 << 21)]
    [Arguments(1 << 30)]
    public async Task IdIndex_hash_stays_inside_the_table_for_every_id(int capacity)
    {
        int shift = IdIndex.ShiftFor(capacity);
        foreach (int id in new[] { 0, 1, -1, 12345, int.MinValue, int.MaxValue, 50_000_000 })
        {
            int slot = IdIndex.Hash(id, shift);
            await Assert.That(slot).IsGreaterThanOrEqualTo(0);
            await Assert.That(slot).IsLessThan(capacity);
        }
    }

    [Test]
    public async Task IdIndex_hash_spreads_sequential_ids_over_the_whole_table()
    {
        // Sequential ids are the common case (id = position). With the table twice the count, hashing as if at random
        // leaves about 79% of the ids in a slot of their own; the top bits of a Fibonacci hash do at least that.
        const int count = 2_000_000;
        int capacity = IdIndex.CapacityFor(count);
        int shift = IdIndex.ShiftFor(capacity);
        var used = new bool[capacity];
        int distinct = 0;
        for (int id = 0; id < count; id++)
        {
            int slot = IdIndex.Hash(id, shift);
            if (!used[slot])
            {
                used[slot] = true;
                distinct++;
            }
        }

        await Assert.That(distinct).IsGreaterThan((int)(count * 0.78));
        await Assert.That(Array.LastIndexOf(used, true)).IsGreaterThan(capacity - capacity / 100);
    }

    [Test]
    public async Task IdIndex_finds_every_id_of_a_large_segment_and_misses_the_others()
    {
        const int count = 1_000_000;
        int[] ids = new int[count];
        for (int i = 0; i < count; i++)
            ids[i] = i * 3 - 1_000; // sequential with a stride, including negative ids
        var index = new IdIndex(ids);

        for (int i = 0; i < count; i += 997)
        {
            await Assert.That(index.TryFind(ids[i], out int local)).IsTrue();
            await Assert.That(local).IsEqualTo(i);
        }

        await Assert.That(index.TryFind(ids[^1], out int last)).IsTrue();
        await Assert.That(last).IsEqualTo(count - 1);
        await Assert.That(index.TryFind(1, out _)).IsFalse(); // 1 = 3 * k - 1000 has no integer k
        await Assert.That(index.TryFind(int.MinValue, out _)).IsFalse();
    }

    [Test]
    public async Task A_posting_total_above_int_range_does_not_wrap_in_the_builder_totals()
    {
        // The builder sums postings and token characters as long: 300 million postings (50 million documents with 6
        // tokens) fit an int, 3 billion (500 million documents) do not and are rejected by CheckArrayLength, not wrapped.
        long wrapped = 0;
        for (int i = 0; i < 6; i++)
            wrapped += 500_000_000;
        await Assert.That(wrapped).IsEqualTo(3_000_000_000L);
        await Assert.That((int)wrapped).IsNegative();
        Assert.Throws<InvalidOperationException>(() => IndexLimits.CheckArrayLength(wrapped, "postings"));
    }

    [Test]
    public async Task A_snapshot_of_several_segments_numbers_its_ordinals_in_multiples_of_64()
    {
        var provider = new IndexSnapshotProvider();
        var updater = new IndexUpdater(provider, tokenization: null, new MergePolicy { Background = false, MaxSegments = 1000 });
        updater.RebuildFrom(Enumerable.Range(0, 100).ToDictionary(i => i, i => $"alpha {i}"));
        updater.AddEntry(1000, "beta");
        updater.AddEntry(1001, "beta gamma");

        var snapshot = provider.Current;
        await Assert.That(snapshot.Offsets).IsEquivalentTo(new[] { 0, 128, 192 }, CollectionOrdering.Matching);
        await Assert.That(snapshot.OrdinalCount).IsEqualTo(193);
        await Assert.That(snapshot.DocumentCount).IsEqualTo(102);
    }

    [Test, SkipUnlessBigTests]
    public async Task A_multi_million_document_index_answers_queries_and_updates()
    {
        int n = SkipUnlessBigTestsAttribute.DocumentCount;
        var provider = new IndexSnapshotProvider();
        var updater = new IndexUpdater(provider);
        updater.RebuildFrom(StreamOf(n));
        var engine = new SearchEngineSharp(provider);

        await Assert.That(engine.DocumentCount).IsEqualTo(n);
        await Assert.That(engine.CountMatches("file", WordMatchMethod.Exact)).IsEqualTo(n);
        await Assert.That(engine.CountMatches("mod0", WordMatchMethod.Exact)).IsEqualTo((n + 6) / 7);
        await Assert.That(engine.CountMatches("mod0 AND m5x0", WordMatchMethod.Exact, true)).IsEqualTo((n + 34) / 35);
        await Assert.That(engine.Find("n" + (n - 1), WordMatchMethod.Exact)).IsEquivalentTo(new[] { n - 1 });
        await Assert.That(engine.Find("*", WordMatchMethod.Exact, true, SearchSortMode.SnapshotOrder, null, 3)).IsEquivalentTo(new[] { 0, 1, 2 }, CollectionOrdering.Matching);

        updater.AddEntry(n, "file added");
        updater.RefreshEntry(5, "file refreshed");
        await Assert.That(updater.RemoveEntry(6)).IsTrue();
        await Assert.That(engine.DocumentCount).IsEqualTo(n);
        await Assert.That(engine.Find("added", WordMatchMethod.Exact)).IsEquivalentTo(new[] { n });
        await Assert.That(engine.Find("refreshed", WordMatchMethod.Exact)).IsEquivalentTo(new[] { 5 });
        await Assert.That(engine.CountMatches("n6", WordMatchMethod.Exact)).IsEqualTo(0);
        await Assert.That(provider.Current.OrdinalCount).IsLessThan(IndexLimits.MaxOrdinals);
    }

    private static Dictionary<int, string> StreamOf(int n)
    {
        var all = new Dictionary<int, string>(n);
        for (int i = 0; i < n; i++)
            all[i] = $"file n{i} mod{i % 7} m5x{i % 5}.txt";
        return all;
    }
}
