using Microsoft.Extensions.DependencyInjection;
using SearchEngine.DependencyInjection;
using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.Tests;

// Warm-up (IndexUpdaterOptions.WarmUp, IndexSnapshot.WarmUp): the lookup structures of a large segment are built on a
// background thread after it is published, through the paths a query takes (SnapshotLazyStructureTests has those),
// so each structure is built once, never twice, and off unless asked for.
public class WarmUpTests
{
    private const int Documents = 3_000;
    private const int Callers = 8;

    private static Dictionary<int, string> Entries(int count, int seed = 0)
    {
        var entries = new Dictionary<int, string>(count);
        for (int id = 0; id < count; id++)
            entries[id] = $"report-{(id * 7919 + seed) % count}-ab{id % 97}.pdf";
        return entries;
    }

    private static (SearchEngineSharp Engine, IndexUpdater Updater, IndexSnapshotProvider Provider) Create(
        WarmUpStructures warmUp, int minimum = 1_000, MergePolicy? policy = null)
    {
        var provider = new IndexSnapshotProvider();
        var updater = new IndexUpdater(
            provider,
            SearchTokenization.FileMask,
            policy ?? MergePolicy.Default,
            new IndexUpdaterOptions { WarmUp = warmUp, WarmUpMinimumDocuments = minimum });
        return (new SearchEngineSharp(provider), updater, provider);
    }

    private static (int Bigram, int Text, int Sort) Builds(IndexSegment segment)
        => (segment.BigramBuildCount, segment.WordsByTextBuildCount, segment.SortedPermutationBuildCount);

    [Test]
    public async Task Nothing_is_warmed_by_default()
    {
        var provider = new IndexSnapshotProvider();
        var updater = new IndexUpdater(provider, SearchTokenization.FileMask);
        updater.RebuildFrom(Entries(Documents));
        updater.WaitForWarmUp();

        await Assert.That(Builds(provider.Current.Segments[0])).IsEqualTo((0, 0, 0));

        var (_, withNone, provider2) = Create(WarmUpStructures.None, minimum: 1);
        withNone.RebuildFrom(Entries(Documents));
        withNone.WaitForWarmUp();

        await Assert.That(Builds(provider2.Current.Segments[0])).IsEqualTo((0, 0, 0));
    }

    [Test]
    public async Task RebuildFrom_builds_every_chosen_structure_once()
    {
        var (engine, updater, provider) = Create(WarmUpStructures.All);
        updater.RebuildFrom(Entries(Documents));
        updater.WaitForWarmUp();
        var segment = provider.Current.Segments[0];

        await Assert.That(Builds(segment)).IsEqualTo((1, 1, 1));

        // Queries after the warm-up use what it built.
        engine.Find("ab", WordMatchMethod.Within);
        engine.Find("report-12?-*", WordMatchMethod.Exact);
        engine.Find("*", WordMatchMethod.Exact, enableOperators: false, SearchSortMode.NaturalSortAscending);

        await Assert.That(Builds(segment)).IsEqualTo((1, 1, 1));
    }

    [Test]
    [Arguments(WarmUpStructures.WithinIndex, 1, 0, 0)]
    [Arguments(WarmUpStructures.PrefixOrder, 0, 1, 0)]
    [Arguments(WarmUpStructures.NaturalSort, 0, 0, 1)]
    [Arguments(WarmUpStructures.WithinIndex | WarmUpStructures.NaturalSort, 1, 0, 1)]
    public async Task Only_the_chosen_structures_are_built(WarmUpStructures chosen, int bigram, int text, int sort)
    {
        var (_, updater, provider) = Create(chosen);
        updater.RebuildFrom(Entries(Documents));
        updater.WaitForWarmUp();

        await Assert.That(Builds(provider.Current.Segments[0])).IsEqualTo((bigram, text, sort));
    }

    [Test]
    public async Task A_segment_below_the_minimum_is_not_warmed()
    {
        var (_, updater, provider) = Create(WarmUpStructures.All, minimum: Documents + 1);
        updater.RebuildFrom(Entries(Documents));
        updater.WaitForWarmUp();

        await Assert.That(Builds(provider.Current.Segments[0])).IsEqualTo((0, 0, 0));
    }

    [Test]
    public async Task A_segment_at_the_minimum_is_warmed()
    {
        var (_, updater, provider) = Create(WarmUpStructures.All, minimum: Documents);
        updater.RebuildFrom(Entries(Documents));
        updater.WaitForWarmUp();

        await Assert.That(Builds(provider.Current.Segments[0])).IsEqualTo((1, 1, 1));
    }

    [Test]
    public async Task The_text_order_is_skipped_for_a_segment_too_small_for_prefix_ranges()
    {
        // 100 distinct tokens: below QueryMatcher.PrefixRangeMinWords, where a scan is used.
        var (_, updater, provider) = Create(WarmUpStructures.All, minimum: 1);
        var entries = new Dictionary<int, string>();
        for (int id = 0; id < 100; id++)
            entries[id] = $"name{id}.txt";
        updater.RebuildFrom(entries);
        updater.WaitForWarmUp();

        await Assert.That(Builds(provider.Current.Segments[0])).IsEqualTo((1, 0, 1));
    }

    [Test]
    public async Task Queries_during_the_warm_up_are_correct_and_share_the_builds()
    {
        var (reference, referenceUpdater, _) = TestIndex.Create(SearchTokenization.FileMask);
        referenceUpdater.RebuildFrom(Entries(Documents));
        var expectedWithin = reference.Find("ab1", WordMatchMethod.Within).Order().ToArray();
        var expectedGlob = reference.Find("report-12?-*", WordMatchMethod.Exact).Order().ToArray();
        var expectedSorted = reference.Find("*", WordMatchMethod.Exact, enableOperators: false, SearchSortMode.NaturalSortAscending);

        for (int round = 0; round < 5; round++)
        {
            var (engine, updater, provider) = Create(WarmUpStructures.All);
            using var start = new Barrier(Callers + 1);
            var callers = new Task<bool>[Callers];
            for (int i = 0; i < Callers; i++)
            {
                callers[i] = Task.Factory.StartNew(() =>
                {
                    start.SignalAndWait();
                    SpinWait.SpinUntil(() => provider.Current.DocumentCount > 0);
                    return engine.Find("ab1", WordMatchMethod.Within).Order().SequenceEqual(expectedWithin)
                           && engine.Find("report-12?-*", WordMatchMethod.Exact).Order().SequenceEqual(expectedGlob)
                           && engine.Find("*", WordMatchMethod.Exact, enableOperators: false, SearchSortMode.NaturalSortAscending)
                               .SequenceEqual(expectedSorted);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            // The callers start with the rebuild and query as soon as its snapshot is published, while the warm-up runs.
            start.SignalAndWait();
            updater.RebuildFrom(Entries(Documents));
            bool[] results = await Task.WhenAll(callers);
            updater.WaitForWarmUp();

            await Assert.That(provider.Current.Segments[0].BigramBuildCount).IsEqualTo(1);
            await Assert.That(provider.Current.Segments[0].WordsByTextBuildCount).IsEqualTo(1);
            await Assert.That(provider.Current.Segments[0].SortedPermutationBuildCount).IsEqualTo(1);
            await Assert.That(results.All(static ok => ok)).IsTrue();
        }
    }

    [Test]
    public async Task Queries_that_start_after_a_publish_see_the_correct_results_while_the_warm_up_runs()
    {
        var (reference, referenceUpdater, _) = TestIndex.Create(SearchTokenization.FileMask);
        referenceUpdater.RebuildFrom(Entries(Documents));
        var expectedWithin = reference.Find("ab1", WordMatchMethod.Within).Order().ToArray();
        var expectedSorted = reference.Find("*", WordMatchMethod.Exact, enableOperators: false, SearchSortMode.NaturalSortAscending);

        var (engine, updater, provider) = Create(WarmUpStructures.All);
        using var gate = new ManualResetEventSlim();
        updater.OnWarmUpDequeued = gate.Wait; // the worker waits, so the queries below build the structures themselves
        updater.RebuildFrom(Entries(Documents));

        await Assert.That(engine.Find("ab1", WordMatchMethod.Within).Order().ToArray()).IsEquivalentTo(expectedWithin);
        await Assert.That(engine.Find("*", WordMatchMethod.Exact, enableOperators: false, SearchSortMode.NaturalSortAscending))
            .IsEquivalentTo(expectedSorted);

        gate.Set();
        updater.WaitForWarmUp();

        // The query built each structure; the warm-up found it built.
        await Assert.That(Builds(provider.Current.Segments[0])).IsEqualTo((1, 1, 1));
    }

    [Test]
    public async Task A_replaced_segment_is_not_warmed()
    {
        var (_, updater, provider) = Create(WarmUpStructures.All);
        using var reached = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        updater.OnWarmUpDequeued = () =>
        {
            reached.Release();
            release.Wait();
        };

        updater.RebuildFrom(Entries(Documents));
        var first = provider.Current.Segments[0];
        await reached.WaitAsync(TimeSpan.FromSeconds(30)); // the worker holds the first segment
        updater.RebuildFrom(Entries(Documents, seed: 1));
        var second = provider.Current.Segments[0];
        release.Set();
        updater.WaitForWarmUp();

        await Assert.That(Builds(first)).IsEqualTo((0, 0, 0));
        await Assert.That(Builds(second)).IsEqualTo((1, 1, 1));
    }

    [Test]
    public async Task A_queued_segment_that_was_replaced_is_dropped_from_the_queue()
    {
        var (_, updater, provider) = Create(WarmUpStructures.All);
        using var reached = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        updater.OnWarmUpDequeued = () =>
        {
            reached.Release();
            release.Wait();
        };

        updater.RebuildFrom(Entries(Documents));
        await reached.WaitAsync(TimeSpan.FromSeconds(30));
        updater.RebuildFrom(Entries(Documents, seed: 1));
        var queued = provider.Current.Segments[0];
        updater.RebuildFrom(Entries(Documents, seed: 2));
        var last = provider.Current.Segments[0];
        release.Set();
        updater.WaitForWarmUp();

        await Assert.That(Builds(queued)).IsEqualTo((0, 0, 0));
        await Assert.That(Builds(last)).IsEqualTo((1, 1, 1));
    }

    [Test]
    public async Task A_large_batch_that_is_added_is_warmed_and_small_ones_are_not()
    {
        var (_, updater, provider) = Create(WarmUpStructures.All);
        updater.AddEntry(-1, "tiny.txt");
        updater.AddOrUpdateEntries(Entries(Documents).Select(static p => KeyValuePair.Create(p.Key + 10, p.Value)));
        updater.WaitForWarmUp();

        var segments = provider.Current.Segments;
        await Assert.That(segments.Length).IsEqualTo(2);
        await Assert.That(Builds(segments[0])).IsEqualTo((0, 0, 0));
        await Assert.That(Builds(segments[1])).IsEqualTo((1, 1, 1));
    }

    [Test]
    public async Task The_result_of_a_merge_is_warmed_when_it_is_large()
    {
        var (_, updater, provider) = Create(WarmUpStructures.All, minimum: 30, new MergePolicy { Background = false });
        for (int batch = 0; batch < 8; batch++)
        {
            updater.AddOrUpdateEntries(Enumerable.Range(batch * 10, 10)
                .Select(static id => KeyValuePair.Create(id, $"file-{id}-x{id % 7}.txt")));
        }

        await Assert.That(provider.Current.Segments.Length).IsEqualTo(8);
        updater.MergeNow();
        updater.WaitForWarmUp();

        var merged = provider.Current.Segments;
        await Assert.That(merged.Length).IsLessThan(8);
        foreach (var segment in merged)
        {
            int expected = segment.DocumentCount >= 30 ? 1 : 0;
            await Assert.That(segment.BigramBuildCount).IsEqualTo(expected);
        }

        await Assert.That(merged.Any(static s => s.DocumentCount >= 30)).IsTrue();
    }

    [Test]
    public async Task The_snapshot_warms_every_segment_and_the_order_of_the_others()
    {
        var (engine, updater, provider) = TestIndex.Create(SearchTokenization.FileMask);
        updater.RebuildFrom(Entries(Documents));
        updater.AddEntry(-5, "report-0-zz.pdf");
        var snapshot = provider.Current;
        await Assert.That(snapshot.Segments.Length).IsEqualTo(2);

        snapshot.WarmUp(WarmUpStructures.All);
        snapshot.WarmUp(WarmUpStructures.All);

        foreach (var segment in snapshot.Segments)
            await Assert.That(segment.BigramBuildCount).IsEqualTo(1);
        await Assert.That(snapshot.Segments[snapshot.PrimaryIndex].SortedPermutationBuildCount).IsEqualTo(1);
        await Assert.That(snapshot.Segments[1 - snapshot.PrimaryIndex].SortedPermutationBuildCount).IsEqualTo(0);
        await Assert.That(snapshot.OtherOrder).IsNotNull();
        await Assert.That(engine.Find("*", WordMatchMethod.Exact, enableOperators: false, SearchSortMode.NaturalSortAscending).Count)
            .IsEqualTo(Documents + 1);
        await Assert.That(snapshot.Segments[snapshot.PrimaryIndex].SortedPermutationBuildCount).IsEqualTo(1);
    }

    [Test]
    public async Task The_registered_index_is_warmed_when_it_is_resolved_with_initial_entries()
    {
        using var services = new ServiceCollection()
            .AddSearchEngine(Entries(Documents), SearchTokenization.FileMask)
            .ConfigureSearchEngine(new IndexUpdaterOptions { WarmUp = WarmUpStructures.All, WarmUpMinimumDocuments = 1_000 })
            .BuildServiceProvider();

        var updater = (IndexUpdater)services.GetRequiredService<IIndexUpdater>();
        updater.WaitForWarmUp();

        await Assert.That(Builds(services.GetRequiredService<IndexSnapshotProvider>().Current.Segments[0])).IsEqualTo((1, 1, 1));
    }

    [Test]
    public async Task A_keyed_index_takes_the_options_of_its_key_only()
    {
        using var services = new ServiceCollection()
            .AddKeyedSearchEngine("a", Entries(Documents), SearchTokenization.FileMask)
            .AddKeyedSearchEngine("b", Entries(Documents), SearchTokenization.FileMask)
            .ConfigureKeyedSearchEngine("a", new IndexUpdaterOptions { WarmUp = WarmUpStructures.WithinIndex, WarmUpMinimumDocuments = 1_000 })
            .BuildServiceProvider();

        ((IndexUpdater)services.GetRequiredKeyedService<IIndexUpdater>("a")).WaitForWarmUp();
        ((IndexUpdater)services.GetRequiredKeyedService<IIndexUpdater>("b")).WaitForWarmUp();

        await Assert.That(Builds(services.GetRequiredKeyedService<IndexSnapshotProvider>("a").Current.Segments[0])).IsEqualTo((1, 0, 0));
        await Assert.That(Builds(services.GetRequiredKeyedService<IndexSnapshotProvider>("b").Current.Segments[0])).IsEqualTo((0, 0, 0));
    }

    [Test]
    public async Task A_minimum_below_one_throws()
        => await Assert.That(() => new IndexUpdaterOptions { WarmUpMinimumDocuments = 0 }).Throws<ArgumentOutOfRangeException>();

    [Test]
    public async Task The_defaults_warm_nothing_and_set_the_minimum_to_100_000()
    {
        var options = new IndexUpdaterOptions();

        await Assert.That(options.WarmUp).IsEqualTo(WarmUpStructures.None);
        await Assert.That(options.WarmUpMinimumDocuments).IsEqualTo(100_000);
    }
}
