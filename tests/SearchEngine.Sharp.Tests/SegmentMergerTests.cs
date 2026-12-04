using SearchEngine.Filters;
using SearchEngine.Index;
using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.Tests;

// A merged segment equals the segment that a full build of the same live documents gives (SegmentMerger): the same
// documents in the same order, the same tokens with the same postings, the longest tokens first.
public class SegmentMergerTests
{
    private static readonly SearchTokenization Tokenization = SearchTokenization.Default;

    private static IndexSegment Build(IEnumerable<(int Id, string Text, string Sort, long? Size)> documents)
    {
        var entries = new List<KeyValuePair<int, IndexedEntry>>();
        foreach (var (id, text, sort, size) in documents)
        {
            var facets = size is { } value ? FacetValues.Create("size", value) : null;
            entries.Add(new(id, Tokenization.FoldEntry(new IndexedEntry(text, sort, facets))));
        }

        return IndexSnapshotBuilder.BuildFoldedSegment(entries, Tokenization);
    }

    private static int[] Ordinals(PostingList list)
    {
        var result = new List<int>(list.Count);
        foreach (int ordinal in list)
            result.Add(ordinal);
        return [.. result];
    }

    private static async Task AssertSameSegment(IndexSegment merged, IndexSegment expected)
    {
        await Assert.That(merged.RecordIds).IsEquivalentTo(expected.RecordIds, CollectionOrdering.Matching);
        for (int local = 0; local < expected.DocumentCount; local++)
            await Assert.That(merged.SortTexts[local].ToString()).IsEqualTo(expected.SortTexts[local].ToString());

        await Assert.That(merged.WordCount).IsEqualTo(expected.WordCount);
        for (int i = 1; i < merged.WordCount; i++)
            await Assert.That(merged.WordLengths[i]).IsLessThanOrEqualTo(merged.WordLengths[i - 1]);

        for (int i = 0; i < expected.WordCount; i++)
        {
            string word = expected.WordAt(i).ToString();
            await Assert.That(merged.ExactPostings.ContainsKey(word)).IsTrue();
            await Assert.That(Ordinals(merged.PostingsOf(word))).IsEquivalentTo(Ordinals(expected.PostingsOf(word)), CollectionOrdering.Matching);
        }

        for (int i = 0; i < merged.WordCount; i++)
        {
            string word = merged.WordAt(i).ToString();
            await Assert.That(Ordinals(merged.PostingsAt(i))).IsEquivalentTo(Ordinals(merged.PostingsOf(word)), CollectionOrdering.Matching);
        }

        await Assert.That(merged.FacetColumns.Keys).IsEquivalentTo(expected.FacetColumns.Keys);
        foreach (var (facet, column) in expected.FacetColumns)
            await Assert.That(merged.FacetColumns[facet]).IsEquivalentTo(column, CollectionOrdering.Matching);

        // The id table of the merged segment finds every document.
        for (int local = 0; local < merged.DocumentCount; local++)
        {
            await Assert.That(merged.Ids.TryFind(merged.RecordIds[local], out int found)).IsTrue();
            await Assert.That(found).IsEqualTo(local);
        }
    }

    [Test]
    public async Task Merging_segments_with_dead_documents_equals_a_build_of_the_live_documents()
    {
        var a = new (int, string, string, long?)[]
        {
            (1, "alpha beta gamma", "Alpha 10", 5), (2, "beta only", "beta 2", null), (3, "gamma gamma delta", "G3", 7),
            (4, "dead-only-token alpha", "d", 1), (5, "   ", "blank", 9), (6, "ünïcödé żółć 日本語", "u", null),
        };
        var b = new (int, string, string, long?)[]
        {
            (10, "alpha epsilon", "Alpha 9", 3), (11, "zeta", "z", null), (12, "BETA beta", "b", 4), (13, "epsilon epsilon", "e", null),
        };
        var c = new (int, string, string, long?)[] { (20, "alpha", "Alpha 2", 11), (21, "dead-only-token", "x", 12), (22, "żółć 日本語 😀", "y", null) };
        var segments = new[] { Build(a), Build(b), Build(c) };
        var dead = new DeadSet?[]
        {
            DeadSet.With(null, 6, [3, 4]), // ids 4 and 5; "dead-only-token" occurs in id 4 and id 21, both dead
            null,
            DeadSet.With(null, 3, [1]),
        };

        var merged = SegmentMerger.Merge(segments, dead);

        var expected = Build(a.Where(d => d.Item1 is not (4 or 5)).Concat(b).Concat(c.Where(d => d.Item1 != 21)));

        await AssertSameSegment(merged, expected);
        await Assert.That(merged.ExactPostings.ContainsKey("dead-only-token")).IsFalse();
    }

    [Test]
    public async Task Merging_segments_whose_documents_are_all_dead_gives_the_empty_segment()
    {
        var segment = Build([(1, "a b", "a", null), (2, "c", "c", null)]);

        var merged = SegmentMerger.Merge([segment], [DeadSet.With(null, 2, [0, 1])]);

        await Assert.That(merged).IsSameReferenceAs(IndexSegment.Empty);
    }

    [Test]
    public async Task Merging_documents_without_tokens_keeps_the_documents()
    {
        var first = Build([(1, " ", "one", null), (2, "-", "two", null)]);
        var second = Build([(3, "word", "three", null)]);

        var merged = SegmentMerger.Merge([first, second], [null, null]);

        await Assert.That(merged.DocumentCount).IsEqualTo(3);
        await Assert.That(merged.WordCount).IsEqualTo(1);
        await Assert.That(Ordinals(merged.PostingsOf("word"))).IsEquivalentTo(new[] { 2 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Merging_many_random_segments_equals_a_build_of_the_live_documents()
    {
        var random = new Random(11);
        string[] vocabulary = [.. Enumerable.Range(0, 300).Select(i => "w" + new string((char)('a' + i % 26), 1 + i % 9) + i)];
        var segments = new List<IndexSegment>();
        var dead = new List<DeadSet?>();
        var liveDocuments = new List<(int, string, string, long?)>();
        int nextId = 0;
        for (int s = 0; s < 7; s++)
        {
            var documents = new List<(int, string, string, long?)>();
            int size = random.Next(1, 120);
            for (int d = 0; d < size; d++)
            {
                string text = string.Join(' ', Enumerable.Range(0, random.Next(0, 8)).Select(_ => vocabulary[random.Next(vocabulary.Length)]));
                documents.Add((nextId++, text, "s" + random.Next(1000), random.Next(3) == 0 ? random.Next(100) : null));
            }

            var killed = Enumerable.Range(0, size).Where(_ => random.Next(4) == 0).ToArray();
            segments.Add(Build(documents));
            dead.Add(killed.Length == 0 ? null : DeadSet.With(null, size, killed));
            liveDocuments.AddRange(documents.Where((_, local) => !killed.Contains(local)));
        }

        var merged = SegmentMerger.Merge(segments, dead);

        await AssertSameSegment(merged, Build(liveDocuments));
    }
}
