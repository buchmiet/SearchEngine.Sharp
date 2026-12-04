using SearchEngine.Snapshots;
using SearchEngine.Sorting;

namespace SearchEngine.Sharp.Tests;

// The sort texts of a segment, packed into one array (PackedTexts), and the natural order that reads them.
public class PackedTextsTests
{
    private static readonly string[] Texts =
    [
        "file10.txt", "", "File2.txt", "żółć 7", "日本語 12", "😀 2", "a", "A", "file02.txt", new string('x', 5000), "b_2", "b 2",
    ];

    [Test]
    public async Task The_exact_builder_returns_each_text_at_its_position()
    {
        var builder = new PackedTexts.Builder(Texts.Length, Texts.Sum(t => t.Length));
        foreach (string text in Texts)
            builder.Add(text);

        var packed = builder.Build();

        await Assert.That(packed.Count).IsEqualTo(Texts.Length);
        for (int i = 0; i < Texts.Length; i++)
            await Assert.That(packed[i].ToString()).IsEqualTo(Texts[i]);
    }

    [Test]
    public async Task The_growing_builder_returns_each_text_at_its_position_whatever_the_hint()
    {
        foreach (int hint in new[] { 0, 1, 3, 12, 1000 })
        {
            var builder = new PackedTexts.Builder(hint);
            // Many more texts than any hint, and one far longer than the first array.
            var expected = new List<string>();
            for (int round = 0; round < 40; round++)
                expected.AddRange(Texts);

            foreach (string text in expected)
                builder.Add(text);

            var packed = builder.Build();

            await Assert.That(packed.Count).IsEqualTo(expected.Count);
            for (int i = 0; i < expected.Count; i++)
                await Assert.That(packed[i].ToString()).IsEqualTo(expected[i]);
        }
    }

    [Test]
    public async Task No_texts_give_an_empty_collection()
    {
        await Assert.That(new PackedTexts.Builder(0).Build().Count).IsEqualTo(0);
        await Assert.That(PackedTexts.Empty.Count).IsEqualTo(0);
    }

    [Test]
    public async Task An_exact_builder_that_is_not_filled_exactly_refuses_to_build()
    {
        var builder = new PackedTexts.Builder(2, 10);
        builder.Add("abc");

        await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task The_key_of_a_span_is_the_key_of_the_string()
    {
        foreach (string text in Texts)
            await Assert.That(NaturalSortKeyBuilder.BuildKey(text.AsSpan())).IsEqualTo(NaturalSortKeyBuilder.Build(text));
    }

    [Test]
    public async Task A_segment_keeps_the_sort_text_of_every_document_through_merges_and_removals()
    {
        var (_, updater, provider) = TestIndex.Create(null, new MergePolicy { Background = false });
        var entries = new Dictionary<int, IndexedEntry>();
        for (int id = 0; id < 300; id++)
            entries[id] = new IndexedEntry("doc " + id, Texts[id % Texts.Length] + id);

        updater.RebuildFrom(entries);
        for (int id = 300; id < 340; id++)
        {
            entries[id] = new IndexedEntry("doc " + id, Texts[id % Texts.Length] + id);
            updater.AddEntry(id, entries[id]);
        }

        for (int id = 0; id < 340; id += 5)
        {
            entries.Remove(id);
            updater.RemoveEntry(id);
        }

        updater.MergeNow();

        var snapshot = provider.Current;
        int checkedDocuments = 0;
        for (int s = 0; s < snapshot.Segments.Length; s++)
        {
            var segment = snapshot.Segments[s];
            for (int local = 0; local < segment.DocumentCount; local++)
            {
                if (snapshot.Dead[s]?.Contains(local) == true)
                    continue;

                await Assert.That(segment.SortTexts[local].ToString()).IsEqualTo(entries[segment.RecordIds[local]].SortText);
                checkedDocuments++;
            }
        }

        await Assert.That(checkedDocuments).IsEqualTo(entries.Count);
    }

    // Documents with equal natural keys (case, separators and leading zeros do not count) come out by id, whichever
    // segment they sit in.
    [Test]
    public async Task Natural_order_breaks_ties_by_id_across_segments_and_merges()
    {
        string[] equalKeys = ["file 2", "FILE_2", "file-02", "File2"];
        var (engine, updater, _) = TestIndex.Create(null, new MergePolicy { Background = false });
        var shuffled = Enumerable.Range(0, 40).OrderBy(id => id * 7919 % 41).ToList();
        foreach (int id in shuffled)
            updater.AddEntry(id, new IndexedEntry("tie", equalKeys[id % equalKeys.Length]));

        var before = engine.Find("tie", WordMatchMethod.Exact, false, SearchSortMode.NaturalSortAscending);
        updater.MergeNow();
        var after = engine.Find("tie", WordMatchMethod.Exact, false, SearchSortMode.NaturalSortAscending);

        await Assert.That(before).IsEquivalentTo(Enumerable.Range(0, 40), CollectionOrdering.Matching);
        await Assert.That(after).IsEquivalentTo(Enumerable.Range(0, 40), CollectionOrdering.Matching);
    }
}
