using System.Text;
using SearchEngine.Filters;
using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.Tests;

// Corpora, queries and streams shared by the tests of snapshot files (SnapshotSerializationTests,
// SnapshotCorruptionTests).
internal static class SnapshotTestSupport
{
    private static readonly string[] Words =
    [
        "a", "b", "ab", "ba", "abc", "cab", "bca", "a1", "a2", "b10", "aab", "abab", "report", "Report", "invoice", "pdf",
        "straße", "Café", "café", "ÉCOLE", "naïve", "日本語", "ΣΊΣΥΦΟΣ", "ǅ", "é", "😀", "file01", "file2", "file10",
    ];

    private static readonly string[] Joiners = [" ", "-", ".", "_", "/"];

    internal static readonly string[] Queries =
    [
        "a", "b", "ab", "ba", "abc", "cab", "a1", "b10", "zz", "report", "cafe", "école", "strasse", "straße", "σίσυφοσ",
        "*", "a*", "*b", "*a*", "a?", "?b*", "a*c", "ab*", "*.ab", "re*", "*.pdf", "file*", "caf?", "*é*", "????",
        "ab ba", "ab OR ba", "NOT ab", "ab NOT a1", "a1 OR b10 OR cab", "(ab OR ba) AND NOT a1", "report pdf", "",
    ];

    internal static readonly string[] Regexes = ["^a", "b$", "^[ab]+$", "1", "rep.*t", "^file\\d+", "caf."];

    internal static readonly FacetFilter[] FacetFilters =
    [
        FacetFilter.Range("size", 1, 3),
        FacetFilter.Range("size", 0, 0),
        FacetFilter.Mask("flag", 1),
        FacetFilter.Mask("flag", 0, 2),
        FacetFilter.Range("rare", 1, 10),
        FacetFilter.Combine(FacetFilter.Range("size", 0, 4), FacetFilter.Mask("flag", 0, 1)),
        FacetFilter.Range("missing", 0, 0),
    ];

    internal static SearchTokenization Preset(string name) => name switch
    {
        "Default" => SearchTokenization.Default,
        "FileMask" => SearchTokenization.FileMask,
        "DefaultCaseFold" => SearchTokenization.Default.WithUnicodeMatching(UnicodeMatching.CaseFold),
        "FileMaskCompose" => SearchTokenization.FileMask.WithUnicodeMatching(UnicodeMatching.Compose | UnicodeMatching.CaseFold),
        "DefaultAll" => SearchTokenization.Default.WithUnicodeMatching(
            UnicodeMatching.Compose | UnicodeMatching.CaseFold | UnicodeMatching.RemoveDiacritics | UnicodeMatching.GraphemeBoundaries),
        "Custom" => SearchTokenization.Create("_ ", " |"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    internal static bool NeedsNormalization(string presetName) => presetName is "FileMaskCompose" or "DefaultAll";

    internal static IndexedEntry RandomEntry(Random random, bool facets = true)
    {
        var text = new StringBuilder(Words[random.Next(Words.Length)]);
        int extra = random.Next(4);
        for (int i = 0; i < extra; i++)
            text.Append(Joiners[random.Next(Joiners.Length)]).Append(Words[random.Next(Words.Length)]);

        var values = new List<KeyValuePair<string, long>>();
        if (facets)
        {
            if (random.Next(2) == 0)
                values.Add(new("size", random.Next(6)));
            if (random.Next(10) < 3)
                values.Add(new("flag", random.Next(4)));
            if (random.Next(40) == 0)
                values.Add(new("rare", random.Next(1, 4)));
        }

        string name = text.ToString();
        return new IndexedEntry(name, name + random.Next(3), values.Count == 0 ? null : FacetValues.Create([.. values]));
    }

    internal static Dictionary<int, IndexedEntry> RandomEntries(Random random, int count, int firstId = 0, bool facets = true)
    {
        var entries = new Dictionary<int, IndexedEntry>(count);
        for (int i = 0; i < count; i++)
            entries[firstId + i * 3 - 7] = RandomEntry(random, facets); // ids that are neither dense nor non-negative
        return entries;
    }

    // An updater with merges that run only when the test says so, loaded with entries and then changed so that the
    // snapshot has several segments and dead documents.
    internal static (IndexUpdater Updater, IndexSnapshotProvider Provider, Dictionary<int, IndexedEntry> Model) ChangedIndex(
        SearchTokenization tokenization, int seed, int initial, int changes)
    {
        var random = new Random(seed);
        var (_, updater, provider) = TestIndex.Create(tokenization, new MergePolicy { FanOut = 4, MaxSegments = 64, Background = false });
        var model = RandomEntries(random, initial);
        updater.RebuildFrom(model);
        int nextId = 100_000;
        for (int i = 0; i < changes; i++)
        {
            int roll = random.Next(10);
            if (roll < 4 || model.Count == 0)
            {
                var entry = RandomEntry(random);
                updater.AddEntry(nextId, entry);
                model[nextId++] = entry;
            }
            else if (roll < 6)
            {
                int id = model.Keys.ElementAt(random.Next(model.Count));
                var entry = RandomEntry(random);
                updater.RefreshEntry(id, entry);
                model[id] = entry;
            }
            else if (roll < 8)
            {
                int id = model.Keys.ElementAt(random.Next(model.Count));
                updater.RemoveEntry(id);
                model.Remove(id);
            }
            else
            {
                var batch = new List<KeyValuePair<int, IndexedEntry>>();
                for (int b = random.Next(1, 8); b > 0; b--)
                {
                    bool replace = model.Count > 0 && random.Next(2) == 0;
                    int id = replace ? model.Keys.ElementAt(random.Next(model.Count)) : nextId++;
                    batch.Add(new(id, RandomEntry(random)));
                }

                var distinct = batch.GroupBy(p => p.Key).Select(g => g.Last()).ToList();
                updater.AddOrUpdateEntries(distinct);
                foreach (var (id, entry) in distinct)
                    model[id] = entry;
            }
        }

        return (updater, provider, model);
    }

    internal static byte[] Save(IndexSnapshot snapshot)
    {
        using var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        return stream.ToArray();
    }

    internal static IndexSnapshot Load(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return IndexSnapshot.ReadFrom(stream);
    }

    internal static IndexSnapshot RoundTrip(IndexSnapshot snapshot) => Load(Save(snapshot));

    // Every answer of every query kind on the snapshot, as text, so two snapshots are compared by one string compare
    // that names the first query that differs.
    internal static List<string> Answers(IndexSnapshot snapshot)
    {
        var engine = new SearchEngineSharp(new FixedSnapshotProvider(snapshot));
        var answers = new List<string>
        {
            $"documents {engine.DocumentCount}",
            $"words {engine.UniqueWordCount}",
        };

        foreach (string query in Queries)
        foreach (var method in new[] { WordMatchMethod.Exact, WordMatchMethod.Within })
        foreach (bool operators in new[] { false, true })
        {
            string what = $"'{query}' {method} operators={operators}";
            answers.Add($"{what} snapshot {Run(() => engine.Find(query, method, operators, SearchSortMode.SnapshotOrder))}");
            answers.Add($"{what} natural {Run(() => engine.Find(query, method, operators, SearchSortMode.NaturalSortAscending))}");
            answers.Add($"{what} count {engine.CountMatches(query, method, operators)}");
            answers.Add($"{what} limit {Run(() => engine.Find(query, method, operators, SearchSortMode.NaturalSortAscending, null, 3))}");
            answers.Add($"{what} limit-snapshot {Run(() => engine.Find(query, method, operators, SearchSortMode.SnapshotOrder, null, 5))}");
        }

        foreach (string regex in Regexes)
        {
            answers.Add($"regex {regex} {Run(() => engine.Find(regex, WordMatchMethod.Regex, false, SearchSortMode.SnapshotOrder))}");
            answers.Add($"regex {regex} natural {Run(() => engine.Find(regex, WordMatchMethod.Regex, false, SearchSortMode.NaturalSortAscending))}");
        }

        for (int f = 0; f < FacetFilters.Length; f++)
        {
            var filter = FacetFilters[f];
            answers.Add($"filter {f} {Run(() => engine.Find("", WordMatchMethod.Exact, false, SearchSortMode.SnapshotOrder, filter))}");
            answers.Add($"filter {f} natural {Run(() => engine.Find("*", WordMatchMethod.Exact, true, SearchSortMode.NaturalSortAscending, filter))}");
            answers.Add($"filter {f} a {Run(() => engine.Find("a OR b", WordMatchMethod.Exact, true, SearchSortMode.SnapshotOrder, filter))}");
            answers.Add($"filter {f} count {engine.CountMatches("*", WordMatchMethod.Exact, true, filter)}");
        }

        return answers;
    }

    private static string Run(Func<List<int>> query)
    {
        try
        {
            return "[" + string.Join(",", query()) + "]";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    // A stream that does not report its length or position and returns at most maxRead bytes per read, as a socket or
    // a decompressor does.
    internal sealed class ForwardOnlyStream(Stream inner, int maxRead = int.MaxValue) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, maxRead));
        public override int Read(Span<byte> buffer) => inner.Read(buffer[..Math.Min(buffer.Length, maxRead)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer[..Math.Min(buffer.Length, maxRead)], cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    }
}
