# Changelog

All notable changes to SearchEngine.Sharp. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [0.7.0] - 2026-12-04

Requires .NET 11. No public API was removed: `ISearchEngine` gains a `Find` overload with `maxResults` that has a
default implementation, so existing implementers keep compiling.

### Added

- Snapshot files for fast restarts. `IndexSnapshot.WriteTo(Stream)` / `WriteToAsync` save a snapshot as it is (segments,
  dead documents, tokenization) and `IndexSnapshot.ReadFrom(Stream)` / `ReadFromAsync` load it, so an application does
  not rebuild the index from its source data on start. The file is versioned, little-endian and checksummed (CRC-32C per
  section); a load checks every length, offset and count, decodes every posting list, and throws `InvalidDataException`
  for a cut, damaged, foreign or other-version file (the message of the latter says to rebuild), without allocating what
  a corrupt header declares. It is a point-in-time copy, not a transaction log. `IndexSnapshot.Compact()` merges a
  snapshot into one segment without dead documents, for a smaller file.
  `IndexUpdater.FromSnapshot(provider, snapshot)` and `AddSearchEngineFromSnapshot` / `AddKeyedSearchEngineFromSnapshot` (an `IndexSnapshot` or a factory) continue a loaded snapshot with all its dead documents. Format:
  [docs/serialization.md](docs/serialization.md); costs: [Restart from a snapshot](docs/performance.md#restart-from-a-snapshot).
  The profiling harness has a `snapshot` mode.
- `IndexUpdaterOptions` (`WarmUp`, `WarmUpMinimumDocuments`), `WarmUpStructures`, an `IndexUpdater` constructor that
  takes the options, `IndexSnapshot.WarmUp` and `ConfigureSearchEngine` / `ConfigureKeyedSearchEngine`: opt-in
  background building of the bigram index, the glob text order and the natural sort permutation after a large segment
  is published by `RebuildFrom`, a large batch, a merge or the registered initial entries. Off by default. On a
  4-vCPU VM shared with other jobs, 10^6 paths, the first `Within`, prefix glob and dense natural sort after
  `RebuildFrom` took 122 ms, 295 ms and 1.58 s without warm-up and 1.6 ms, 0.4 ms and 2.5 ms with it; the warm-up
  itself takes 1.84 s of one background thread. See
  [Warming ahead of the first query](docs/performance.md#warming-ahead-of-the-first-query).
- Micro-benchmarks behind the heuristic constants: `NaturalSortLimitBenchmark`, `PrefixRangeSegmentSizeBenchmark`,
  `PrefixRangeShareBenchmark`, `WarmUpFirstQueryBenchmark`, `WarmUpCostBenchmark`.

- `ISearchEngine.Find(expression, method, enableOperators, sortMode, filter, maxResults)` returns the first
  `maxResults` ids of the same `Find` without it, in the same order, and stops looking once it has them: a single
  term and a snapshot-order result read only the first postings or bits, and a natural sort walks the sort permutation
  to the Nth hit or keeps the best N hits in a heap instead of sorting all of them. `ISearchEngine` gives the method
  a default implementation that cuts the unlimited list, so existing implementers keep compiling. Combine it with
  `CountMatches` for "N of M" displays. See [Per query](docs/performance.md#per-query).
- The library builds with [ZeroAlloc.Analyzers](https://github.com/ZeroAlloc-Net/ZeroAlloc.Analyzers) as a development
  dependency (nothing flows to consumers). `src/.editorconfig` raises every rule to a warning.

### Changed

- Two heuristics were retuned from benchmarks: a limited natural sort selects the first `limit` hits only while
  `hits^2 * 256 <= limit * documents` (was 12; the crossover measured 224 to 436), and a glob prefix run of an eighth
  of the tokens or more is scanned (was a fifth; crossover 14% at 10^6 tokens). Results are unchanged. Both rest on
  partial data: the full `NaturalSortLimitBenchmark` grid was cut short (only 10^5 and 10^6 documents at limits 10 and
  100 were usable) and the share benchmark ran one pass; rerun them before relying on the exact values. The 256-token
  minimum for the text order stays: range beats scan at every size from 64 tokens, so no value is singled out.
- Posting lists are compressed. Each token picks a form by its number of documents and their density: one document
  is stored inline, with no payload; other lists store gaps in blocks of 64 with the bit width of the largest gap in
  the block; a token in at least 3% of the documents stores a bitmap when it is at most 4 times the packed size, and
  a query then adds it with a word-wise OR. Results, counts (still O(1)) and order are unchanged. On a 4-vCPU Xeon VM
  shared with other jobs, 10^6 names: posting lists take 4.2 MiB instead of 11.7 MiB (1.4 bytes per posting instead
  of 4), the managed heap after a build 62.8 MB instead of 70.3 MB, and `report AND pdf`, `jpg OR png` and
  `(jpg OR png) AND NOT img` count in 27, 21 and 42 µs instead of 58, 150 and 174 µs. Listing the 105,458 ids of
  `jpg` takes 0.51 ms instead of 0.41 ms; a build takes the same time (medians 2.04 s and 2.09 s), a merge about
  10% longer. See [Memory](docs/performance.md#memory).
- A segment keeps no object per document and no object per token: the sort texts are packed into one array, and the
  lookup of a token by text is a hash table over the array that holds all tokens, instead of a
  `Dictionary<string, WordPostings>` with a string per token. An index of 10^6 names went from 1.26 million heap
  objects to about 1,000, and a blocking gen-2 collection with it resident from 49 ms to 0.6 ms (names the caller no
  longer holds) or from 59 to 37 ms (names it keeps, which are then the whole cost). The index copies the sort texts
  and no longer keeps the caller's strings alive: with the names dropped the managed heap went from 150 to 107 MiB,
  with the names kept it grew from 180 to 198 MiB.
  Over 20,000 changes into 10^6 names with a reader thread (`WriteLatencyBenchmark`, medians of three interleaved runs,
  names dropped), the longest GC pause fell from 121 to 17 ms and the total GC pause from 4.8 s to 0.23 s; with the
  names kept, from 224 to 80 ms and from 5.5 to 3.1 s. Without a reader, the paced run of 100,000 changes had its
  longest pause fall from 77 to 2.8 ms.
- A merge collects the tokens of its inputs in one table, decodes the compressed lists of each token through the block
  reader and writes the merged lists in the encoded forms in two passes (plan, then write), instead of building a list
  per token (merging 10^6 documents in four segments with 2% dead: 0.25 s instead of 0.32 s); scratch arrays up to 256 K elements are rented. A change builds its segment and arrays at their final
  length and skips the bookkeeping for a single entry. One change allocates 5.5 KiB instead of 8.6 KiB at 10^6 names.
  Queries are unchanged, with compressed lists as well (`ThreeWayBenchmark`, 10^6 names, ratios 0.9 to 1.03 for the counts and all-ids queries
  but `infix`, which varies from 4.4 to 6.9 ms between runs of both versions); a full build of 10^6 names takes 1.7 s
  instead of 2.0 s.
  With both changes together (`WriteLatencyBenchmark`, one reader, names dropped) the longest pause is 22.7 ms and the
  total pause 0.23 s, against 99.5 ms and 5.5 s with compressed lists alone; the index is 974 heap objects of 98.9 MiB,
  and the managed memory of the index at 10^6 names of the profiling corpus is 56.4 MiB, sort texts included, with
  4.2 MiB of posting lists.
  All measurements ran on a shared 4-vCPU VM while other jobs ran, so single pauses vary by tens of percent.
- [Garbage collection](docs/performance.md#garbage-collection) in the performance guide documents what the index keeps
  on the heap and measures workstation (concurrent and not), server, `SustainedLowLatency`, `GCConserveMemory` and
  `GCgen0MaxBudget`. The library sets none of them.
- `IndexUpdater` keeps the index as a list of immutable segments instead of one base, one delta and a list of dead
  base ordinals. A change builds one small segment from the entries it adds or replaces, marks the documents it
  removes or replaces as removed where they are (a bitmap per segment, copied in chunks), and publishes; it never
  rebuilds the index. Neighbouring segments of similar size are merged on a background thread, which drops the removed
  documents and replaces the merged segments in one publish, so a merge blocks neither queries nor changes. Reads
  stay lock-free.
  On the same machine, 10^6 names, 20,000 changes: the median `AddEntry` takes 0.5 to 0.6 ms before and 17 to 49 µs
  after, the slowest call 2.0 to 2.1 s before and 16 to 19 ms after, and no call takes over a second (9 to 12
  before). `ProgressiveIndexIngestion` with 2,000-entry batches over 100,000 paths publishes in 1.0 s instead of 9.1 s.
  See [Keeping an index current](docs/performance.md#keeping-an-index-current).
- A glob with literal characters before its first `*` or `?` (`rep*`, `img_*`, `dsc?????`, `rep*t`) tests only the
  tokens that start with them instead of every token. Results are unchanged. Each segment keeps its tokens sorted by
  text, built by the first such query (0.10 s warm for 304,000 tokens, 4 bytes per token, nothing at publish time;
  segments of fewer than 256 tokens and prefixes shared by an eighth or more of the tokens are scanned as before). On a
  4-vCPU Xeon VM at 10^6 names (medians of three interleaved runs of `benchmarks/SearchEngine.ThreeWayBenchmark`, the
  machine shared with other jobs), `rep*` takes 0.03 ms to count and 0.2 ms to return the ids, down from 1.4 ms and
  1.6 ms; `dsc?????` counts in 1.3 ms instead of 1.8 ms, since adding its 40,043 hits dominates. `*ing`, `*port*`
  and every other query are untouched.
- `IndexUpdater` no longer keeps a copy of the entries: managed memory after a build of 10^6 names without facets fell
  from 140 MB to 70 MB. `EntryCount` and `ContainsEntry` read the segments.
- A query visits every segment. An index that `RebuildFrom` built has one, and answers as before.
- `IndexUpdater.MergeThreshold` (internal) and the `2 × √n` rule are gone; the "full build" a change used to run
  every few hundred to few thousand changes no longer exists.

### Fixed

- An index that grows past a size limit fails with an `InvalidOperationException` that names the limit, instead of
  wrapping an `int` (a negative array length, or an endless probe in the id table). The limits are 536,870,912
  documents in one segment, 2,147,483,584 document ordinals in a snapshot (a change that would pass it throws before
  it is applied) and `Array.MaxLength` postings or token characters in one segment; a merge no longer builds a segment
  above the document limit. See [Scaling](docs/performance.md#scaling).
- The id table of a segment (`IdIndex`) hashes with the top bits of the Fibonacci product. Sequential ids clustered
  with the middle bits: at 10 million sequential ids a lookup probed 5.6 slots on average and up to 31, now 1.5 and 4,
  and the table could not spread above 134 million ids.
- A build reserved one dictionary entry per document for the token dictionary, which holds far fewer: 1.4 GB of
  reserved memory at 50 million documents. It starts at 2^20 entries and grows.

## [0.6.1] - 2026-11-27

The first release after 0.5.6: version 0.6.0 was never published to NuGet, so this section lists every change
since 0.5.6.

Requires .NET 11. Code written for 0.5.6 may need changes: the publish durations of the ingestion results are
renamed, the ingestion settings moved into one record per publish policy, one `AddSearchEngine` overload is replaced,
a facet filter on an unknown facet no longer throws, `SnapshotOrder` is unspecified after an entry is replaced, and
most methods now throw `ArgumentNullException` or `ArgumentException` for invalid arguments. Every change to what
shipped in 0.5.6 is listed under Changed.

### Added

- `NameMatcher` evaluates a query against a single name, with the same result as `Find` on an index that holds
  only that name (same tokenization preset, operators, globs, regex and Unicode options). Use it to filter names
  during a one-shot directory scan instead of building an index.
- `UnicodeMatching` and `SearchTokenization.WithUnicodeMatching(...)`: opt-in NFC composition, case folding
  (`ß`→`ss`, `ς`→`σ`, `İ`→`i` and more), accent removal and grapheme-cluster boundaries for `Within` and glob
  matches. The default behaviour is unchanged. `Compose` and `RemoveDiacritics` need Unicode normalization, so
  `WithUnicodeMatching` throws `PlatformNotSupportedException` for them in globalization-invariant mode.
  `RemoveDiacritics` strips only Latin, Greek and Cyrillic accents, and it folds `й` and `ў` into `и` and `у`, so
  it is unsuitable for Russian and Belarusian text. See
  [Unicode matching](docs/query-semantics.md#unicode-matching).
- `FacetValues.Create(params ReadOnlySpan<KeyValuePair<string, long>>)` builds a facet bag without an intermediate
  dictionary. A duplicate or null name throws `ArgumentException`.
- `IngestPublishPolicy.Adaptive.StrictMaxStaleness` (default `false`) brings back the staleness behaviour of 0.5.6
  (see Changed).

### Changed

- Lowercasing (tokens, query terms, `NameMatcher`, natural sort keys) and `UnicodeMatching.CaseFold` use Unicode
  17.0.0 tables built into the library instead of the casing data of the platform, so Windows NLS, every ICU
  version and globalization-invariant mode give the same tokens and the same sort order. Lowercase stays per
  UTF-16 code unit. `İ` (U+0130) now lowercases to `i`, as Unicode defines it (`char.ToLowerInvariant` kept it), so
  `İstanbul` matches `istanbul` without any option. Characters the platform cased differently from Unicode 17
  (for example letters added in recent Unicode versions on an older ICU) now lowercase the same everywhere;
  rebuild indexes that were built with 0.5.6 if they hold such names. The public helpers lowercase the same way:
  `TextNormalizer.ToLowerInvariantFast`, `CreateNormalizedWord`, `GetWordsFromString`, `ForEachUniqueWord` and
  `NameTokenizer.TokenizeName`. Despite its name, `ToLowerInvariantFast` no longer calls `char.ToLowerInvariant`.
- `WordMatchMethod.Regex` takes its case-insensitivity from the same Unicode 17.0.0 tables instead of
  `RegexOptions.IgnoreCase`: the characters of the pattern get the casing of indexed tokens and the pattern runs
  case-sensitively. `İstanbul` now finds `istanbul`, and under `CaseFold` a pattern no longer has to be written
  folded: `Straße`, `σας` and `ﬃ` find `strasse`, `σασ` and `ffi`. See
  [Regular expressions](docs/query-semantics.md#regular-expressions-wordmatchmethodregex).
- `IngestionResult.TotalRebuildCpu` is renamed `TotalPublishDuration`, `IngestionPublishEvent.RebuildDuration` is
  renamed `PublishDuration` and `IngestionResult.WorstCaseStaleness` is renamed `MaxObservedStaleness`. The first
  never measured CPU time: it is the wall-clock time of the updater calls of the publishes, the sum of
  `PublishDuration`. A publish no longer always rebuilds the whole index (see the `IndexUpdater` entry), so the
  durations are named after the publish. `MaxObservedStaleness` is the longest staleness seen during the scan, not
  a bound. No value changed; code written for 0.5.6 must use the new names, and the old names no longer exist.
- The target framework is `net11.0` and the dependency `Microsoft.Extensions.DependencyInjection` is 11.0.0.
  Applications on .NET 10 stay on 0.5.6. Moving to .NET 11 needs no source changes.
- Progressive ingestion with the `Adaptive` policy: a publish triggered by `MaxStaleness` also waits
  `PublishMultiplier` times the last publish duration after that publish. Large scans no longer degrade into
  back-to-back full rebuilds once one publish takes longer than `MaxStaleness` (a 1 million file scan made 57 to
  74 publishes and allocated about 30 GB; it now makes 13 to 18). The worst-case staleness is
  `max(MaxStaleness, (1 + PublishMultiplier) × publish duration)`; nothing changes while a publish takes less
  than `MaxStaleness / (1 + PublishMultiplier)`. `StrictMaxStaleness = true` restores the old schedule.
- `IngestPublishPolicy` is a closed record hierarchy instead of an enum, and each policy carries only its own
  settings: `IngestPublishPolicy.Adaptive`, `TimeDebounce`, `FixedBatch` and `PerEntry`. `IngestPublishOptions`
  keeps `Policy`, `ChannelCapacity` and `FlushOnCancellation`; the other properties moved to the policies.
  `FixedBatchSize` is `Adaptive.BatchCap` or `FixedBatch.BatchSize`, and `AdaptiveMultiplier` is
  `Adaptive.PublishMultiplier`. `TimeDebounce` has no batch size: it never published by size, and setting
  `FixedBatchSize` for it did nothing. `PerEntry` has no settings. `IngestPublishOptions` and the policies are
  records, so `with` works on them and `Equals` and `==` compare their settings instead of their references, and every
  setting is checked when it is set: an invalid value throws `ArgumentOutOfRangeException` naming the property where
  it is set, not when `IngestAsync` starts. A `switch` over the four policies needs no default arm.

  ```csharp
  // 0.5.6
  var options = new IngestPublishOptions
  {
      Policy = IngestPublishPolicy.FixedBatch,
      FixedBatchSize = 400,
      MaxStaleness = TimeSpan.FromSeconds(2),
      ChannelCapacity = 1_000,
  };

  // 0.6.1
  var options = new IngestPublishOptions
  {
      Policy = new IngestPublishPolicy.FixedBatch { BatchSize = 400, MaxStaleness = TimeSpan.FromSeconds(2) },
      ChannelCapacity = 1_000,
  };
  ```

  Configuration binding cannot choose a policy by name. Bound from a 0.5.6 configuration, `"Policy": "FixedBatch"`
  and keys such as `FixedBatchSize` are ignored without an error, and the options keep the default `Adaptive`
  policy. Create the policy in code and bind onto options that already hold it:
  `var options = new IngestPublishOptions { Policy = new IngestPublishPolicy.FixedBatch() }; section.Bind(options);`
  then reads `Policy:BatchSize` and the other settings of that policy. `System.Text.Json` cannot deserialize a
  policy either.
- The bigram index used by `WordMatchMethod.Within` is built on the first `Within` query that needs it instead of
  in every build. Builds are faster, and the first `Within` query after each full build pays the cost (0.1 to 0.5 s
  at 1 million names, depending on the number of distinct tokens); a change that keeps the base of the
  `IndexUpdater` (see the `IndexUpdater` entry) keeps its bigram index. Concurrent first callers share one build.
- `TextNormalizer.ForEachUniqueWord` requires a set that compares ordinally and throws `ArgumentException`
  otherwise. A set made with `StringComparer.OrdinalIgnoreCase`, which 0.5.6 accepted, now throws; pass
  `new HashSet<string>(StringComparer.Ordinal)`.
- `NaturalSortAscending` compares sort texts part by part: text parts with text parts, numbers by value at any
  length, and digits of other scripts with their value. It used to compare a text part with the separator that
  followed a shorter part, so `ab` sorted before `a 2`, `xa` before `x1` and `reports` before `report final`, and
  `a999999999999` sorted after `a1000000000000`. `NaturalSortKeyBuilder.Build` returns keys in a new, shorter
  layout; keys stored by an earlier version do not compare with new ones. The order is described in
  [Result ordering](docs/query-semantics.md#result-ordering).
- `NaturalSortAscending` returns entries with equal sort texts in ascending id order. They used to come in an
  unspecified order when the query matched at most 80% of the documents and in id order otherwise, so the same
  entries could come out in a different order from one query to the next.
- `SearchTokenization.Default` splits queries at a tab too, like indexed text. A query pasted with a tab
  between its words used to be one term that could never match. `FileMask` is unchanged: a tab stays part of the
  mask.
- The `IProgress<float>` of `IndexSnapshotBuilder.Build` and `IIndexUpdater.RebuildFromAsync` is called when the
  value reaches a new whole percent, at most 102 times per build, and the last report is 100. It used to be called
  once per entry and once per distinct token (about 209,000 calls for 100,000 file names), which flooded the UI
  thread when the handler was a `Progress<T>`. The values are cumulative, so nothing is lost between reports.
- Every public entry point throws `ArgumentNullException` naming the parameter when a reference argument that is
  not declared nullable is `null`, at the call. Before, most methods threw `NullReferenceException` from inside the
  library, and some failed later: `FacetFilter.Range(null, ...)` and `Mask(null, ...)` at query time,
  `new IndexedEntry(null, ...)` at the next rebuild, `RebuildFromAsync(null)` and `IngestAsync(null)` through the
  returned task. A `null` element in a collection argument (a `null` text or `IndexedEntry` in the entries) throws
  `ArgumentException` naming the collection, and an updater call that receives one leaves the index unchanged.
  Arguments that used to accept `null` as a synonym for an empty value now throw: the expression of `Find` and
  `CountMatches` (a `null` expression used to match nothing), the separators of `SearchTokenization.Create`, the
  text of `NaturalSortKeyBuilder.Build`, `TextNormalizer.GetWordsFromString` and `ForEachUniqueWord`, and the
  `joinCharacter` of `NameTokenizer.TokenizeName`. Pass an empty string instead. Parameters declared nullable keep
  their meaning. See [Argument checks](docs/api.md#argument-checks).
- `IIndexUpdater.RebuildFromAsync` no longer resumes on the caller's synchronization context after reading the
  stream, so the rebuild does not run on a UI thread.
- `IndexSnapshotBuilder.Build` throws `ArgumentException` naming the id when an id occurs more than once in the
  entries. Such an id used to become two documents, and queries returned it twice. Dictionaries are not checked,
  because their keys are unique. The updater's batch methods are unchanged: when their input repeats an id, the
  last value wins.
- `SyntheticPathFeed.EnumerateAsync` throws `ArgumentOutOfRangeException` naming `count` when the count is
  negative, at the call, like `CreateDictionary`. It used to yield nothing.
- `IngestionProgress.PendingCount` reports the entries accepted but not yet published, `EntriesAccepted` minus
  `EntriesPublished` (it was always 0).
- `AddSearchEngine(Func<IServiceProvider, IndexSnapshot>)` (0.5.6) is replaced by
  `AddSearchEngine(Func<IServiceProvider, IDictionary<int, string>>)` and a variant with a `SearchTokenization`. A
  snapshot keeps neither the search text nor the facet values of its entries, so the updater cannot start from one; the
  factory now returns the entries, and the index and the updater are both built from them. The index with initial
  entries is built when the provider is first resolved instead of when `AddSearchEngine` is called. A factory that built
  its snapshot from `IndexedEntry` values (facets or a separate sort text) has no direct replacement: register with
  `AddSearchEngine()` or `AddSearchEngine(tokenization)` and call `IIndexUpdater.RebuildFrom` with the entries once at
  startup.
- With `enableOperators: true`, parentheses group terms only when both `(` and `)` are query separators of the
  preset. In a preset made by `SearchTokenization.Create` with only one of them, that one splits terms like a space
  and the other is part of its term. Such presets used to throw `ArgumentOutOfRangeException` for `(a) b` or leave
  `NOT` unapplied in `NOT (a b)`. `Default` and `FileMask` are unchanged.
- A glob `?` matches one code point instead of one UTF-16 code unit, so `?.txt` matches a name made of one emoji and
  `.txt`, which used to need `??.txt`. With `UnicodeMatching.GraphemeBoundaries`, `?` matches one grapheme cluster
  (`caf?.txt` matches a decomposed `café.txt`). A `*` and a `Within` match no longer start or end between the two
  halves of a surrogate pair.
- Creating an `IndexUpdater` publishes an empty snapshot with its preset, and the providers registered by
  `AddSearchEngine` and `AddKeyedSearchEngine` start with an empty snapshot of the registered preset. Until the
  first change, `IndexSnapshotProvider.Current` used to be `IndexSnapshot.Empty` with `SearchTokenization.Default`,
  whatever preset the index was configured with. Creating an updater replaces the snapshot the provider holds, so a
  second updater created later on the same provider empties the index.
- `IndexUpdater` publishes a change without rebuilding the whole index. A snapshot of the updater holds a base built
  from all entries, a delta built from the entries added or replaced since then, and the list of base documents
  removed or replaced since then. `AddEntry`, `RemoveEntry`, `RefreshEntry`, `AddOrUpdateEntries` and
  `RemoveEntries` keep the base of the previous snapshot and build only a new delta; when the delta and the removed
  base documents together pass about `2 × √(entry count)` (at least 256, at most 4,096), the change builds the whole
  index instead and the next delta starts empty. `RebuildFrom`, `RebuildFromAsync` and `Clear` always build the whole
  index. The results are the same as those of a full build, apart from `SnapshotOrder` (next entry). See
  [Keeping an index current](docs/performance.md#keeping-an-index-current).
- `SearchSortMode.SnapshotOrder` on an `IndexUpdater` is the order of `RebuildFrom` followed by the order in which
  entries were added only while no entry is removed or replaced. In 0.5.6 replacing an entry kept its place; now
  the order after a removal or a replacement is not specified until the next `RebuildFrom` or `Clear`, and it can
  change with every later change. Use `NaturalSortAscending` when the order matters. Snapshots built by
  `IndexSnapshotBuilder` keep the order of their entries.
- A facet filter on a facet that no entry of the snapshot carries reads the facet as 0, like a facet that only some
  entries carry, instead of throwing `ArgumentException("Unknown facet ...")`. `Range("size", 1, 100)` on an index
  without `size` matches nothing, and `Range("size", 0, 100)` matches every document. A filter used to throw on an
  empty index, after `Clear`, or while no entry with that facet had been published yet. Facet names are not
  checked, so a misspelled name no longer shows up as an exception.

### Removed

- The console demo `demos/ProgressiveIngestion.Demo`. It was never part of the package; `SyntheticPathFeed` stays.

### Fixed

- `Find` and `CountMatches` with `enableOperators: true` threw `ArgumentOutOfRangeException` for expressions
  that start with `NOT AND` or `NOT OR`, and returned nothing for misplaced operators such as `a NOT AND b`,
  `(AND a)`, `(a OR) b` or `a () b`. Such expressions are now corrected by the
  [documented rules](docs/query-semantics.md#query-parsing-default-preset), also inside parentheses.
- A term of several `*` (`**`) missed documents without tokens, which `*` matches; consecutive `*` now behave as
  one, in the index and in `NameMatcher`, as [documented](docs/query-semantics.md#glob-patterns).
- A document whose tokens are equal only after lowercasing (`Straße STRAẞE`, `k` and the Kelvin sign) was
  returned twice by `Find` and counted twice by `CountMatches`. The second of two tokens that differ in lowercase
  but compare equal case-insensitively (`ς σ`, `µ μ`, `β ϐ`) was not indexed. `TextNormalizer.GetWordsFromString`
  and `ForEachUniqueWord` return the same tokens as the index.
- `ProgressiveIndexIngestion.IngestAsync` never completed when the publisher failed (an exception from the
  updater, a `Published` or `onPublished` handler, or the progress callback) while the scanner was blocked on a
  full channel. It now cancels the scanner and faults with the original exception.
- A NaN, infinite or very large `AdaptiveMultiplier` was accepted and made the ingestion fault at its first timer
  publish. The multiplier, now `IngestPublishPolicy.Adaptive.PublishMultiplier`, must be positive and at most
  `MaxPublishMultiplier` (1,000) and throws `ArgumentOutOfRangeException` otherwise.
- A progress report of `ProgressiveIndexIngestion` could count one entry more in `EntriesPublished` than in
  `EntriesAccepted`: the scanner counted an entry after the publisher could already take and publish it. An entry
  is now counted before it enters the channel.
- Progressive ingestion could leave buffered entries unpublished while the scanner was idle. A scan error no
  longer skips the final flush, and a cancelled ingestion with `FlushOnCancellation` also publishes the entries
  still queued between scanner and publisher.
- `IndexUpdater` mutations are atomic: when building the new snapshot throws (for example for an invalid facet
  bag), the entries and the published snapshot stay unchanged. The batch methods read their whole input before
  they change anything, so an input that throws while it is read, even after it called the updater itself, leaves
  the index as it was. `Clear` and removing the last entry keep the updater's tokenization preset and Unicode
  options.
- `FacetValues.FromDictionary` reads the dictionary once, so a dictionary that changes during the call can no
  longer produce a broken bag or `IndexOutOfRangeException`. It rejects null and duplicate names with
  `ArgumentException`, like `FacetValues.Create`.
- `SyntheticPathFeed.CreateDictionary` names `count` in the `ArgumentOutOfRangeException` for a negative count. It
  used to name `capacity`, a parameter of the dictionary it creates.
- Concurrent first `NaturalSortAscending` queries on a new snapshot each built their own sort permutation; they
  now share one build.
- `AddSearchEngine(initialEntries, ...)` and `AddKeyedSearchEngine(key, initialEntries, ...)` published a first
  snapshot, but the registered `IIndexUpdater` did not hold those entries, so the first `AddEntry`, `RemoveEntry`
  or batch update published an index without them. The updater now starts from the same entries and the same
  tokenization as the first snapshot.
- `WordMatchMethod.Within` did not find a term that starts with two U+FFFF characters in a token that also starts
  with them.

### Performance

- A facet filter combined with a text query checks only the text hits when they are up to 75% of the index (it
  was 50% in 0.5.6). Between 50% and 75% such queries filter faster: 18% faster at 65% on 100,000 file names.
  Above 80%, scanning every document is still faster, and those queries keep the scan.
- Counting the hits of a result set is 22-33% faster on ARM64 (Apple M1) and up to 20% faster on x64.
- A change made through `IndexUpdater` costs a build of the entries changed since the last full build instead of a
  full rebuild (see Changed), and keeps the bigram index and the natural sort permutation that earlier queries built
  on the base. A full build runs only when the changes pass the merge limit, about `2 × √(entry count)` changes.
- A filter-only query (an empty expression with a facet filter) sorted with `NaturalSortAscending` is sorted like any
  other result instead of always building the snapshot's sort permutation.
- Natural sort walks the snapshot's sort permutation for every result above 0.5% of the documents once a query has
  built it, instead of sorting the hits up to 80%. On 100,000 names: 1% of the documents 304 us to 146 us, 10%
  3.4 ms to 0.25 ms, 50% 19.1 ms to 0.65 ms.
- At 1 million names on x64: suffix and infix globs 3 to 5 times faster (`*.pdf` on whole file names 35 ms to
  7 ms), `Within` 1.2 to 1.8 times faster for terms of three or more characters and about 4 times for one
  character, snapshot build allocations 812 MB to 343 MB and peak memory 1.3 GB to
  0.8 GB for file names with facets. Measurements and how to reproduce them: [docs/performance.md](docs/performance.md).

## [0.5.6] - 2026-08-16

### Added

- `IngestPublishOptions.GrowthAwareBatchCap` (default `true`): under the `Adaptive` policy the batch cap grows
  after each publish to `max(FixedBatchSize, indexed document count)`. A fast scan of 100,000 files publishes about
  7 times instead of 50. Set it to `false` for fixed batches of `FixedBatchSize`.

### Performance

- A single exact term with a facet filter checks the facet values of the matching documents only, also with
  `enableOperators: true`.
- A facet filter on a sparse result checks only the hits; `NaturalSortAscending` on a result below 80% of the
  documents sorts only the hits instead of building the full sort permutation.
- Results are collected from the result bitset without scanning every document.

## [0.5.5] - 2026-07-03

### Changed

- Breaking: `WordMatchMethod.Regex` uses unanchored `Regex.IsMatch` on indexed tokens; the pattern is compiled as
  written. Add `^...$` when you need a whole-token match (0.5.4 wrapped every pattern in `^(?:...)$`).
- Patterns that `NonBacktracking` does not support (lookarounds, backreferences) run on the backtracking engine
  with the same options and a 1 s match timeout instead of returning no results.
- A `RegexMatchTimeoutException` during matching returns an empty result instead of reaching the caller.

## [0.5.4] - 2026-07-03

### Added

- `WordMatchMethod.Regex`: the whole expression is one .NET regular expression matched against indexed tokens
  (`IgnoreCase | CultureInvariant | NonBacktracking`, 1 s match timeout). Boolean operators and query separators
  do not apply.
- The 8 most recently used regex patterns are cached in compiled form.
- Invalid patterns and constructs that `NonBacktracking` does not support return an empty result instead of
  throwing.

## [0.5.3] - 2026-07-01

### Added

- `SearchTokenization` presets (`Default`, `FileMask`, `Create`), stored per snapshot, with overloads on
  `IndexUpdater`, `IndexSnapshotBuilder` and `AddSearchEngine`.
- `SearchTokenization.FileMask`: a bare term matches the whole name, `*.pdf` is anchored at the end, and query
  terms split on whitespace only.

## [0.5.2] - 2026-07-01

### Added

- Glob terms: query terms with `*` or `?` match whole tokens as globs, also inside boolean expressions.
- Numeric facets on `IndexedEntry` and `FacetFilter` (inclusive ranges and bitmasks, combined with AND), with
  `Find` and `CountMatches` overloads that take a filter.

## [0.5.1] - 2026-07-01

### Added

- `ProgressiveIndexIngestion` indexes a long scan in batches without rebuilding the index for every entry.
- `IngestPublishPolicy` and `IngestPublishOptions`: fixed batch, time debounce and adaptive publish policies
  (default: adaptive, 2,000 entry batches, 1 s staleness cap).
- `SyntheticPathFeed`: synthetic tokenized paths for tests, benchmarks and demos.
- `demos/ProgressiveIngestion.Demo`, a console demo of match counts growing during a scan.

## [0.5.0] - 2026-06-24

### Added

- Initial release: in-memory inverted index with exact and substring token search, boolean operators, natural
  sort, immutable snapshots for concurrent reads, and dependency injection registration.

[Unreleased]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.7.0...HEAD
[0.7.0]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.6.1...v0.7.0
[0.6.1]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.5.6...v0.6.1
[0.5.6]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.5.5...v0.5.6
[0.5.5]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.5.4...v0.5.5
[0.5.4]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.5.3...v0.5.4
[0.5.3]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.5.2...v0.5.3
[0.5.2]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.5.1...v0.5.2
[0.5.1]: https://github.com/buchmiet/SearchEngine.Sharp/compare/v0.5.0...v0.5.1
[0.5.0]: https://github.com/buchmiet/SearchEngine.Sharp/releases/tag/v0.5.0
