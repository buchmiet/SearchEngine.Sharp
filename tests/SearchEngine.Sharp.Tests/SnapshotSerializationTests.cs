using Microsoft.Extensions.DependencyInjection;
using SearchEngine.DependencyInjection;
using SearchEngine.Snapshots;
using static SearchEngine.Sharp.Tests.SnapshotTestSupport;

namespace SearchEngine.Sharp.Tests;

// A snapshot written to a stream and read back answers every query like the snapshot that was written, and an updater
// that continues it stays consistent (src/Snapshots/Serialization). Damaged files are in SnapshotCorruptionTests.
public class SnapshotSerializationTests
{
    public static IEnumerable<(string Preset, int Seed, string Shape)> Cases()
    {
        foreach (string preset in new[] { "Default", "FileMask", "DefaultCaseFold", "FileMaskCompose", "DefaultAll", "Custom" })
        foreach (int seed in new[] { 1, 2 })
        foreach (string shape in new[] { "single", "segments", "compacted" })
            yield return (preset, seed, shape);
    }

    [Test]
    [MethodDataSource(nameof(Cases))]
    public async Task A_loaded_snapshot_answers_every_query_like_the_written_one(string presetName, int seed, string shape)
    {
        if (NeedsNormalization(presetName) && !TextFolder.IsNormalizationAvailable)
            return;

        var tokenization = Preset(presetName);
        IndexSnapshot snapshot;
        if (shape == "single")
        {
            snapshot = IndexSnapshotBuilder.Build(RandomEntries(new Random(seed), 300), tokenization);
        }
        else
        {
            var (_, provider, _) = ChangedIndex(tokenization, seed, initial: 300, changes: 60);
            snapshot = provider.Current;
            // The shape the test is about: several segments with dead documents.
            await Assert.That(snapshot.Segments.Length).IsGreaterThan(2);
            await Assert.That(snapshot.Dead.Any(d => d is not null)).IsTrue();
            if (shape == "compacted")
                snapshot = snapshot.Compact();
        }

        var loaded = RoundTrip(snapshot);

        await Assert.That(loaded.Segments.Length).IsEqualTo(snapshot.Segments.Length);
        await Assert.That(loaded.DocumentCount).IsEqualTo(snapshot.DocumentCount);
        await Assert.That(loaded.UniqueWordCount).IsEqualTo(snapshot.UniqueWordCount);
        await Assert.That(loaded.Tokenization.IndexSeparators).IsEqualTo(tokenization.IndexSeparators);
        await Assert.That(loaded.Tokenization.QuerySeparators).IsEqualTo(tokenization.QuerySeparators);
        await Assert.That(loaded.Tokenization.UnicodeMatching).IsEqualTo(tokenization.UnicodeMatching);
        await Assert.That(Answers(loaded)).IsEquivalentTo(Answers(snapshot), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Writing_a_loaded_snapshot_gives_the_bytes_that_were_loaded_and_the_same_snapshot_gives_the_same_bytes()
    {
        var (_, provider, _) = ChangedIndex(SearchTokenization.Default, seed: 3, initial: 200, changes: 40);
        byte[] first = Save(provider.Current);
        byte[] second = Save(provider.Current);
        byte[] again = Save(Load(first));

        await Assert.That(second.AsSpan().SequenceEqual(first)).IsTrue();
        await Assert.That(again.AsSpan().SequenceEqual(first)).IsTrue();
    }

    [Test]
    public async Task An_empty_snapshot_round_trips_with_its_tokenization()
    {
        var empty = Load(Save(IndexSnapshot.Empty));
        await Assert.That(ReferenceEquals(empty, IndexSnapshot.Empty)).IsTrue();

        var fileMask = Load(Save(IndexSnapshot.EmptyFor(SearchTokenization.FileMask)));
        await Assert.That(fileMask.DocumentCount).IsEqualTo(0);
        await Assert.That(ReferenceEquals(fileMask.Tokenization, SearchTokenization.FileMask)).IsTrue();

        var custom = Load(Save(IndexSnapshot.EmptyFor(SearchTokenization.Create("-", "+"))));
        await Assert.That(custom.Tokenization.IndexSeparators).IsEqualTo("-");
        await Assert.That(custom.Tokenization.QuerySeparators).IsEqualTo("+");

        var (_, updater, provider) = TestIndex.Create(SearchTokenization.FileMask);
        updater.AddEntry(1, "a.txt");
        updater.RemoveEntry(1);
        var emptied = Load(Save(provider.Current));
        await Assert.That(emptied.DocumentCount).IsEqualTo(0);
        await Assert.That(ReferenceEquals(emptied.Tokenization, SearchTokenization.FileMask)).IsTrue();
    }

    [Test]
    public async Task The_shared_presets_come_back_as_the_shared_instances()
    {
        await Assert.That(ReferenceEquals(Load(Save(IndexSnapshotBuilder.Build(new Dictionary<int, string> { [1] = "a b" }))).Tokenization, SearchTokenization.Default)).IsTrue();
        await Assert.That(ReferenceEquals(Load(Save(IndexSnapshotBuilder.Build(new Dictionary<int, string> { [1] = "a b" }, SearchTokenization.FileMask))).Tokenization, SearchTokenization.FileMask)).IsTrue();
    }

    [Test]
    public async Task Documents_without_tokens_and_without_sort_text_survive()
    {
        var entries = new Dictionary<int, IndexedEntry>
        {
            [5] = new IndexedEntry("", ""),
            [6] = new IndexedEntry("   ", "z"),
            [7] = new IndexedEntry("one", ""),
            [int.MinValue] = new IndexedEntry("one two", "a"),
            [int.MaxValue] = new IndexedEntry("", "b"),
        };
        var snapshot = IndexSnapshotBuilder.Build(entries);

        var loaded = RoundTrip(snapshot);

        await Assert.That(Answers(loaded)).IsEquivalentTo(Answers(snapshot), CollectionOrdering.Matching);
        await Assert.That(loaded.DocumentCount).IsEqualTo(5);
    }

    [Test]
    public async Task A_snapshot_larger_than_one_chunk_round_trips_from_every_kind_of_stream()
    {
        // 150,000 documents: the id array alone is 600 KB, more than two chunks and, for a stream that cannot say how
        // much is left, more than the size at which an array starts growing.
        var snapshot = IndexSnapshotBuilder.Build(RandomEntries(new Random(9), 150_000), SearchTokenization.FileMask);
        byte[] bytes = Save(snapshot);
        var expected = Answers(snapshot);

        await Assert.That(Answers(Load(bytes))).IsEquivalentTo(expected, CollectionOrdering.Matching);

        using var forwardOnly = new ForwardOnlyStream(new MemoryStream(bytes));
        await Assert.That(Answers(IndexSnapshot.ReadFrom(forwardOnly))).IsEquivalentTo(expected, CollectionOrdering.Matching);

        using var trickle = new ForwardOnlyStream(new MemoryStream(bytes), maxRead: 7);
        await Assert.That(Answers(IndexSnapshot.ReadFrom(trickle))).IsEquivalentTo(expected, CollectionOrdering.Matching);

        using var asyncStream = new ForwardOnlyStream(new MemoryStream(bytes), maxRead: 100_000);
        await Assert.That(Answers(await IndexSnapshot.ReadFromAsync(asyncStream))).IsEquivalentTo(expected, CollectionOrdering.Matching);

        var written = new MemoryStream();
        await snapshot.WriteToAsync(new ForwardOnlyStream(written));
        await Assert.That(written.ToArray().AsSpan().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    public async Task The_async_methods_round_trip_and_the_stream_is_left_after_the_file()
    {
        var (_, provider, _) = ChangedIndex(SearchTokenization.Default, seed: 4, initial: 150, changes: 30);
        var first = provider.Current;
        var second = IndexSnapshotBuilder.Build(RandomEntries(new Random(5), 20), SearchTokenization.FileMask);

        var stream = new MemoryStream();
        await first.WriteToAsync(stream);
        await second.WriteToAsync(stream);
        stream.WriteByte(0x42);
        stream.Position = 0;

        var loadedFirst = await IndexSnapshot.ReadFromAsync(stream);
        var loadedSecond = await IndexSnapshot.ReadFromAsync(stream);

        await Assert.That(Answers(loadedFirst)).IsEquivalentTo(Answers(first), CollectionOrdering.Matching);
        await Assert.That(Answers(loadedSecond)).IsEquivalentTo(Answers(second), CollectionOrdering.Matching);
        await Assert.That(stream.ReadByte()).IsEqualTo(0x42);
    }

    [Test]
    public async Task A_cancelled_read_or_write_throws_OperationCanceledException()
    {
        var snapshot = IndexSnapshotBuilder.Build(RandomEntries(new Random(6), 2000));
        byte[] bytes = Save(snapshot);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.That(async () => await IndexSnapshot.ReadFromAsync(new MemoryStream(bytes), cancelled.Token)).Throws<OperationCanceledException>();
        await Assert.That(async () => await snapshot.WriteToAsync(new MemoryStream(), cancelled.Token)).Throws<OperationCanceledException>();

        // Cancelled while the file is being written.
        using var midway = new CancellationTokenSource();
        var cancelling = new CancelAfterWritesStream(midway, writes: 5);
        await Assert.That(async () => await snapshot.WriteToAsync(cancelling, midway.Token)).Throws<OperationCanceledException>();
    }

    private sealed class CancelAfterWritesStream(CancellationTokenSource source, int writes) : MemoryStream
    {
        private int _writes;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_writes == writes)
                source.Cancel();
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [Test]
    public async Task Arguments_are_checked()
    {
        var snapshot = IndexSnapshot.Empty;
        await Assert.That(() => snapshot.WriteTo(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => IndexSnapshot.ReadFrom(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => snapshot.WriteTo(new MemoryStream([], writable: false))).ThrowsExactly<ArgumentException>();
        await Assert.That(() => IndexSnapshot.ReadFrom(new WriteOnlyStream())).ThrowsExactly<ArgumentException>();
        await Assert.That(async () => await snapshot.WriteToAsync(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await IndexSnapshot.ReadFromAsync(null!)).ThrowsExactly<ArgumentNullException>();
    }

    private sealed class WriteOnlyStream : MemoryStream
    {
        public override bool CanRead => false;
    }

    [Test]
    public async Task Compacting_drops_dead_documents_and_merges_segments_without_changing_answers()
    {
        var (_, provider, _) = ChangedIndex(SearchTokenization.Default, seed: 7, initial: 400, changes: 80);
        var snapshot = provider.Current;

        var compact = snapshot.Compact();

        await Assert.That(compact.Segments.Length).IsEqualTo(1);
        await Assert.That(compact.Dead[0]).IsNull();
        await Assert.That(compact.Segments[0].DocumentCount).IsEqualTo(snapshot.DocumentCount);
        await Assert.That(Answers(compact)).IsEquivalentTo(Answers(snapshot), CollectionOrdering.Matching);
        await Assert.That(ReferenceEquals(compact.Compact(), compact)).IsTrue();
        await Assert.That(Save(compact).Length).IsLessThan(Save(snapshot).Length);
        await Assert.That(ReferenceEquals(IndexSnapshot.Empty.Compact(), IndexSnapshot.Empty)).IsTrue();
    }

    // The updater that continues a loaded snapshot answers like a snapshot built from the model after every change.
    [Test]
    [Arguments("Default", 1)]
    [Arguments("FileMask", 2)]
    [Arguments("DefaultCaseFold", 3)]
    public async Task An_updater_started_from_a_loaded_snapshot_stays_consistent(string presetName, int seed)
    {
        var tokenization = Preset(presetName);
        var (_, written, model) = ChangedIndex(tokenization, seed, initial: 300, changes: 50);
        var loaded = RoundTrip(written.Current);

        var provider = new IndexSnapshotProvider();
        var updater = IndexUpdater.FromSnapshot(provider, loaded);
        var engine = new SearchEngineSharp(provider);
        await Assert.That(ReferenceEquals(provider.Current, loaded)).IsTrue();
        await Assert.That(updater.EntryCount).IsEqualTo(model.Count);

        var random = new Random(seed * 31);
        int nextId = 500_000;
        for (int step = 0; step < 300; step++)
        {
            switch (random.Next(5))
            {
                case 0:
                case 1:
                    var added = RandomEntry(random);
                    updater.AddEntry(nextId, added);
                    model[nextId++] = added;
                    break;
                case 2:
                    int replaced = model.Keys.ElementAt(random.Next(model.Count));
                    var entry = RandomEntry(random);
                    await Assert.That(updater.RefreshEntry(replaced, entry)).IsTrue();
                    model[replaced] = entry;
                    break;
                case 3:
                    int removed = model.Keys.ElementAt(random.Next(model.Count));
                    await Assert.That(updater.RemoveEntry(removed)).IsTrue();
                    model.Remove(removed);
                    await Assert.That(updater.ContainsEntry(removed)).IsFalse();
                    break;
                default:
                    await Assert.That(updater.RemoveEntry(-1_000_000)).IsFalse();
                    break;
            }

            if (step % 10 == 0)
                await AssertMatchesModel(engine, model, tokenization);
        }

        updater.WaitForMerges();
        await Assert.That(updater.MergeFault).IsNull();
        await AssertMatchesModel(engine, model, tokenization);

        // A removed or replaced document of the loaded snapshot does not come back through a merge.
        updater.MergeNow();
        await AssertMatchesModel(engine, model, tokenization);
        await Assert.That(updater.EntryCount).IsEqualTo(model.Count);
    }

    private static async Task AssertMatchesModel(SearchEngineSharp engine, Dictionary<int, IndexedEntry> model, SearchTokenization tokenization)
    {
        var reference = new SearchEngineSharp(new FixedSnapshotProvider(IndexSnapshotBuilder.Build(model, tokenization)));
        await Assert.That(engine.DocumentCount).IsEqualTo(reference.DocumentCount);
        await Assert.That(engine.UniqueWordCount).IsEqualTo(reference.UniqueWordCount);
        foreach (string query in Queries)
        foreach (var method in new[] { WordMatchMethod.Exact, WordMatchMethod.Within })
        {
            var got = engine.Find(query, method, true).Order().ToList();
            var want = reference.Find(query, method, true).Order().ToList();
            await Assert.That(got).IsEquivalentTo(want, CollectionOrdering.Matching);
            await Assert.That(engine.CountMatches(query, method, true)).IsEqualTo(want.Count);
        }

        foreach (var filter in FacetFilters)
        {
            await Assert.That(engine.Find("*", WordMatchMethod.Exact, true, SearchSortMode.NaturalSortAscending, filter))
                .IsEquivalentTo(reference.Find("*", WordMatchMethod.Exact, true, SearchSortMode.NaturalSortAscending, filter), CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task An_updater_from_a_snapshot_keeps_the_snapshot_unchanged()
    {
        var snapshot = IndexSnapshotBuilder.Build(RandomEntries(new Random(8), 100));
        var before = Answers(snapshot);
        var provider = new IndexSnapshotProvider();
        var updater = IndexUpdater.FromSnapshot(provider, RoundTrip(snapshot));

        updater.Clear();
        updater.AddEntry(1, "something else");

        await Assert.That(Answers(snapshot)).IsEquivalentTo(before, CollectionOrdering.Matching);
        await Assert.That(() => IndexUpdater.FromSnapshot(null!, snapshot)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(() => IndexUpdater.FromSnapshot(provider, null!)).ThrowsExactly<ArgumentNullException>();
    }

    [Test]
    public async Task The_registered_index_starts_from_the_snapshot_and_the_updater_changes_it()
    {
        var (_, written, model) = ChangedIndex(SearchTokenization.FileMask, seed: 11, initial: 120, changes: 25);
        var loaded = RoundTrip(written.Current);

        foreach (string registration in new[] { "snapshot", "factory", "keyed", "keyed factory" })
        {
            var services = new ServiceCollection();
            _ = registration switch
            {
                "snapshot" => services.AddSearchEngineFromSnapshot(loaded),
                "factory" => services.AddSearchEngineFromSnapshot(_ => loaded),
                "keyed" => services.AddKeyedSearchEngineFromSnapshot("k", loaded),
                _ => services.AddKeyedSearchEngineFromSnapshot("k", _ => loaded),
            };
            using var provider = services.BuildServiceProvider();
            bool keyed = registration.StartsWith("keyed", StringComparison.Ordinal);
            var snapshots = keyed ? provider.GetRequiredKeyedService<IIndexSnapshotProvider>("k") : provider.GetRequiredService<IIndexSnapshotProvider>();
            var updater = keyed ? provider.GetRequiredKeyedService<IIndexUpdater>("k") : provider.GetRequiredService<IIndexUpdater>();
            var engine = keyed ? provider.GetRequiredKeyedService<ISearchEngine>("k") : provider.GetRequiredService<ISearchEngine>();

            await Assert.That(ReferenceEquals(snapshots.Current, loaded)).IsTrue();
            await Assert.That(ReferenceEquals(snapshots.Current.Tokenization, SearchTokenization.FileMask)).IsTrue();
            await Assert.That(engine.DocumentCount).IsEqualTo(model.Count);
            await Assert.That(updater.EntryCount).IsEqualTo(model.Count);

            int victim = model.Keys.First();
            updater.RemoveEntry(victim);
            updater.AddEntry(900_000, "added.after.load");

            await Assert.That(engine.DocumentCount).IsEqualTo(model.Count);
            await Assert.That(engine.Find("*after.load", WordMatchMethod.Exact, true)).IsEquivalentTo([900_000]);
            await Assert.That(updater.ContainsEntry(victim)).IsFalse();
        }
    }

    [Test]
    public async Task A_factory_that_returns_null_or_a_damaged_file_fails_when_the_index_is_resolved()
    {
        using var nullFactory = new ServiceCollection().AddSearchEngineFromSnapshot(_ => null!).BuildServiceProvider();
        await Assert.That(() => nullFactory.GetRequiredService<ISearchEngine>()).ThrowsExactly<InvalidOperationException>();

        using var damaged = new ServiceCollection().AddSearchEngineFromSnapshot(_ => IndexSnapshot.ReadFrom(new MemoryStream([1, 2, 3]))).BuildServiceProvider();
        await Assert.That(() => damaged.GetRequiredService<ISearchEngine>()).ThrowsExactly<InvalidDataException>();
    }
}
