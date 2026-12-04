# Performance and tuning

What a query, a build and a progressive scan cost, which knobs change that, and how to measure it on your own
machine.

## Test machine and data

Unless a section says otherwise, the numbers come from one machine:

- Intel Core i7-10750H (x64 laptop CPU), Ubuntu 26.04, .NET 11.0.0, default JIT settings (tiered compilation with
  dynamic PGO).
- One process pinned to one logical CPU (`taskset -c 5`), so the numbers show single-thread cost.
- The synthetic file-name corpus of the profiling harness (`--seed 2026`): camera images, source files, documents,
  libraries, hashes, logs and 12% non-Latin names. Every entry carries the facets `size`, `modified` and `attrs`.

Other machines differ by a roughly constant factor; the ratios between query kinds stay similar.
[Reproducing the numbers](#reproducing-the-numbers) lists the commands.

## Query latency

Median latency of one `Find` call on a snapshot that already exists, including the result list. Hits are the
number of returned ids.

`SearchTokenization.Default` (token-level search; 100,000 names give 39,000 unique tokens, 1 million give
304,000):

| Query | Method | Hits at 10^5 | Time at 10^5 | Hits at 10^6 | Time at 10^6 |
|---|---|---:|---:|---:|---:|
| `zzzqqq` (no match) | Exact | 0 | 1.4 µs | 0 | 8.6 µs |
| `final` | Exact | 1,291 | 21 µs | 13,505 | 165 µs |
| `jpg` (10% of all names) | Exact | 10,555 | 64 µs | 105,458 | 633 µs |
| `report AND pdf` | Exact, operators | 29 | 25 µs | 228 | 75 µs |
| `jpg OR png` | Exact, operators | 15,831 | 91 µs | 157,960 | 737 µs |
| `(jpg OR png) AND NOT img` | Exact, operators | 15,831 | 96 µs | 157,960 | 734 µs |
| `q` (one character) | Within | 3,175 | 362 µs | 32,634 | 3.3 ms |
| `re` | Within | 14,371 | 148 µs | 143,487 | 1.5 ms |
| `rep` | Within | 1,350 | 92 µs | 13,262 | 669 µs |
| `report` | Within | 1,300 | 122 µs | 12,837 | 828 µs |
| `rep AND pdf` | Within, operators | 42 | 98 µs | 305 | 564 µs |
| `rep*` | glob | 943 | 180 µs | 9,313 | 1.7 ms |
| `*ing` | glob | 903 | 284 µs | 9,030 | 2.7 ms |
| `*port*` | glob | 2,594 | 502 µs | 25,755 | 4.6 ms |
| `dsc?????` | glob | 3,955 | 201 µs | 40,043 | 1.5 ms |
| `^rep.*t$` | Regex | 733 | 5.7 ms | 7,321 | 15 ms |
| `\d{4}` | Regex | 35,635 | 10.7 ms | 356,181 | 38 ms |
| `pdf` + size ≥ 100 MiB | Exact, filter | 0 | 39 µs | 2 | 213 µs |
| `report` + modified in the last 30 days | Within, filter | 179 | 160 µs | 1,609 | 941 µs |
| empty + size ≥ 1 GiB | filter only | 1 | 192 µs | 1 | 1.4 ms |
| empty + "not a directory" (every name) | filter only | 100,000 | 464 µs | 1,000,000 | 4.4 ms |
| `jpg`, natural sort | Exact | 10,555 | 4.3 ms | 105,458 | 65 ms |
| `report`, natural sort | Within | 1,300 | 670 µs | 12,837 | 9.2 ms |

The `rep*` row was measured before a glob with a literal prefix visited only the matching tokens; see
[Per query](#per-query) for the change. The `img_*` and `dsc?????.jpg` rows of the next table too.

`SearchTokenization.FileMask` (the whole name is one token, so the vocabulary is the set of distinct names: 78,000
at 10^5 and 659,000 at 10^6). Every query also applies the facet filter "not a directory", as a file search
dialog would. The 10^6 column is the median of three runs:

| Query | Method | Hits at 10^5 | Time at 10^5 | Hits at 10^6 | Time at 10^6 |
|---|---|---:|---:|---:|---:|
| `package.json` | Exact | 1,319 | 47 µs | 13,308 | 0.13 ms |
| `img_*` | glob | 4,037 | 498 µs | 40,244 | 5.5 ms |
| `dsc?????.jpg` | glob | 3,955 | 338 µs | 40,043 | 3.1 ms |
| `*.pdf` | glob | 4,869 | 730 µs | 47,842 | 7.8 ms |
| `*.log` + size ≥ 1 MiB | glob, filter | 59 | 647 µs | 565 | 7.2 ms |
| `*report*` | glob | 1,300 | 1.1 ms | 12,837 | 10.9 ms |
| `*.jpg OR *.png` | glob, operators | 15,831 | 1.3 ms | 157,960 | 14.6 ms |
| `*.cs AND NOT *tests*` | glob, operators | 3,790 | 1.7 ms | 38,508 | 17.2 ms |
| `*` | glob | 100,000 | 585 µs | 1,000,000 | 6.3 ms |
| `*` + modified in the last 30 days | glob, filter | 12,716 | 591 µs | 126,335 | 5.8 ms |
| `report` | Within | 1,300 | 338 µs | 12,837 | 4.7 ms |
| `\.(jpg\|png)$` | Regex | 15,831 | 26 ms | 157,960 | 64 to 228 ms |

The regex time at 10^6 varied between runs by a factor of 3.5 (the JIT optimizes the regex loop differently from
run to run); the other rows varied by less than 15%.

What the tables show:

- Exact terms and boolean operators on exact terms cost microseconds to a millisecond. Their cost grows with the
  number of hits, not with the size of the index.
- Globs, regexes and one-character `Within` terms read the whole vocabulary. With `FileMask` the vocabulary is
  every distinct name, so these queries cost about 1 ms per 100,000 names for globs and much more for regexes.
- A regex is the slowest way to express a query. Use a glob when one can express it.
- The result list costs 4 bytes per hit; queries allocate little else.

## Cost model

### Building and updating

| Operation | Cost | Measured at 10^5 | Measured at 10^6 |
|---|---|---:|---:|
| Full build, `Default` | linear in the number of tokens | 0.21 s | 2.0 s |
| Full build, `FileMask` | linear in the number of names | 0.19 s | 2.1 s |
| `RebuildFrom` | one full build | same | same |
| `AddEntry`, `RemoveEntry`, `RefreshEntry`, `AddOrUpdateEntries`, `RemoveEntries` | a build of one small segment from the entries changed; a merge of segments runs later, on a background thread | see below | see below |

### Keeping an index current

The index of an `IndexUpdater` is a list of immutable segments. `RebuildFrom` builds one segment from all entries. A
change builds one more segment from the entries it adds or replaces, marks the documents it removes or replaces as
removed in the segments that hold them (a bitmap per segment, copied in 512-byte chunks), and publishes the new list.
Its cost therefore follows the size of the change, not the size of the index; the one lookup that finds the old copy
of an id probes the id table of each segment.

Many small segments would slow every query down, so a background thread merges neighbouring segments of similar
size. A merge decodes the posting lists of its segments, drops the removed documents, renumbers the rest and packs the lists again (about 10% longer than with plain int lists: 0.30 s against 0.28 s for four segments of 10^6 documents in all),
without tokenizing any text again. A merge reads only immutable segments and replaces them with its result in one
publish, so neither queries nor changes wait for it; a document that a change removes while its segment is being
merged is marked removed in the merged segment when the merge completes. Segments of similar size merge when at
least four of them are adjacent, so sizes grow by a factor of about four per merge and a document is rewritten
about once per size class (7 to 11 times over 20,000 changes into an index of 10^6, see below). The index has
typically 5 to 15 segments, and more while a writer outruns the merges. A segment in which 30% of the documents are
removed is rewritten without them. If a writer outruns the merges and the list passes 64 segments, the change
merges the newest small segments itself before it returns (a few milliseconds).

Measured on a 4-vCPU Xeon VM (2.1 GHz, AVX2) with 10^6 names, one thread making 20,000 changes, no query running.
"Before" is the previous layout (a base, a delta rebuilt from every change since the last merge, and a full build
every 1,000 to 2,000 changes); "after" is the segment layout, same machine, same corpus, same process settings:

| Changes | | Throughput | Latency p50 | p99 | p99.9 | Slowest call | Calls over 1 s |
|---|---|---:|---:|---:|---:|---:|---:|
| 20,000 `AddEntry`, as fast as possible | before | 661/s | 622 µs | 2.4 ms | 204 ms | 1.97 s | 9 |
| | after | 18,350/s | 49 µs | 0.19 ms | 0.36 ms | 16 ms | 0 |
| 1,000/s, 60% add, 30% replace, 10% remove | before | 551/s | 523 µs | 1.9 ms | 333 ms | 2.10 s | 12 |
| | after | 1,000/s | 17 µs | 0.07 ms | 0.17 ms | 19 ms | 0 |

The slowest call of the "after" rows is the one garbage collection of the run, which the 10^6-entry heap makes long
(16 to 18 ms); no call rebuilds anything. The "before" rows spend 7.7 to 10.7 s of 30 to 36 s in garbage collections
(a full build allocates about 590 MB at this size, see [Memory](#memory)); the "after" rows spend about 20 ms. With a
query thread running on the same index, which allocates a result list of up to 158,000 ids per query, both layouts
see long gen-2 pauses; the slowest write was then 22 to 125 ms after the change and 2.3 s before.

A merge costs time on a background thread in proportion to the documents it writes: over runs of 12,000 to 20,000
changes the merges wrote 7.5 to 11 documents per document changed (the write amplification) in 0.2 to 0.4 s in all.
A change that arrives in a batch (`AddOrUpdateEntries`, `RemoveEntries`) builds one segment, so a large batch costs
about what a build of that many entries costs, and is no longer a full build of the index.

Every query visits every segment: it looks a token up in each one, and clears the removed documents of each from
its result once. Single-segment indexes (after `RebuildFrom` or once the merges caught up with a small index) answer
as before: on the same machine, three runs each, the queries of the [table above](#query-latency) at 10^6 names ran
at 0.66 to 1.24 times their earlier time, in both directions, which is the noise of the measurement. Each extra
segment adds one dictionary lookup per token a query resolves, and a pass over its removed documents.

### Memory

Measured after one full build with facets (one process per size):

| | `Default` 10^5 | `FileMask` 10^5 | `Default` 10^6 | `FileMask` 10^6 |
|---|---:|---:|---:|---:|
| Snapshot, bytes per entry | 131 | 175 | 122 | 160 |
| Allocated during the build | 62 MB | 45 MB | 588 MB | 383 MB |
| Peak process memory (RSS) | 107 MB | 120 MB | 642 MB | 771 MB |

The updater no longer keeps a copy of the entries: it keeps the segments only, plus an id table of 8 bytes per
document. Managed memory after a build of 10^6 names without facets fell from 140 MB to 70 MB. Plan for about
130 to 170 bytes per indexed name with three facets and about 0.8 KB per name of peak memory while a build runs,
because the old snapshot stays alive until the new one is published. The "allocated" and "peak" rows were measured
before the updater dropped its copy, so they are upper bounds. Each facet adds 8 bytes per entry to the snapshot. The bigram index for `Within` and the natural sort
permutation are extra and exist only after their first use (see below).

### Where the memory goes

The size of every object that one snapshot reaches, after `RebuildFrom` of 10^6 names of the profiling corpus with
`Default` and no facets (`Profiling memory --n 1000000`). "Before" is the commit that has compressed posting lists but
still a `Dictionary<string, WordPostings>` and a `string[]` of sort texts; the 57.7 MiB of name strings that the
sort texts of that version shared with the caller are not counted in its column. "After" copies the sort texts into
the index (they are counted):

| Structure | Before | After | Bytes per entry after |
|---|---:|---:|---:|
| Posting lists (3,067,184 postings in 303,806 tokens) | 4.22 MiB | 4.22 MiB | 4.4 |
| Token lookup (`ExactPostings`; before: key strings 14.71, entries 7.43, buckets 1.24; after: one table of 2^20 slots of 8 bytes) | 23.38 MiB | 8.00 MiB | 8.4 |
| Id table (8.00 MiB) and record ids (3.81 MiB) | 11.81 MiB | 11.81 MiB | 12.4 |
| Sort texts (before: an array of references, 7.63 MiB; after: 18.67 MiB of characters and 3.81 MiB of offsets) | 7.63 MiB | 22.49 MiB | 23.6 |
| Token characters | 5.20 MiB | 5.20 MiB | 5.5 |
| Offsets, counts, lengths and ends of the tokens (4 arrays of 1.16 MiB) | 4.65 MiB | 4.65 MiB | 4.9 |
| Total | 56.9 MiB | 56.4 MiB | 59.1 |

The totals are alike because two things cancel: the token dictionary lost 15.4 MiB (no string per token, and a table
of 8 bytes per slot instead of entries and buckets), and the index now holds the characters of its sort texts, which it
used to share with the caller. Counting the name strings that the "before" index kept alive (57.7 MiB, with their
object headers) the index is 58 MiB smaller than before, and it is about 1,000 heap objects instead of 1.26 million
(see [Garbage collection](#garbage-collection)).

Posting lists were 18% of the index and are now 7.5%. A list is stored in one of three forms, chosen for each token when
the segment is packed (the layout is described in `PostingList`): a token in one document stores its ordinal in the
token's offset slot, with no payload; any other list stores the gaps between its ordinals in blocks of 64, each block
with the bit width of its largest gap; a token that is in at least 3% of the documents stores a bitmap when that is at
most 4 times the size of the packed blocks, which makes adding it to a result a word-wise OR. At 10^6 names, 271,611
tokens are inline, 12 tokens are bitmaps (1.43 MiB) and the rest are packed (2.79 MiB): 1.4 bytes per posting instead
of 4. The managed heap after a build (`ThreeWayBenchmark`, `managed_heap_delta_mb`, three runs each) fell from 70.3 MB to
62.8 MB. `Profiling scale --n 1000000 --facets` reports 97.7 to 89.9 bytes per entry for `Default` and 135.9 to
132.8 for `FileMask`, whose tokens are mostly single-document.

### Work deferred to the first query

Three structures are built on first use. Concurrent first callers wait for one build; every later query reuses it.
They belong to a segment, so a change keeps those of every segment it does not touch: their cost comes back only
for a segment that a `RebuildFrom` or a merge creates. A small segment has small ones, built by the first query that
needs them. A natural sort places the documents of the smaller segments in the permutation of the largest one; that
placement is built once per published snapshot, by the first natural sort on it.

| Structure | Built by | Measured at 10^5 | Measured at 10^6 |
|---|---|---:|---:|
| Bigram index | the first `Within` query with a term of two or more characters | 18 ms (109,000 tokens) to 90 ms (78,000 whole names) | 0.12 s (1 million tokens) to 0.46 s (659,000 whole names) |
| Text order of the tokens (4 bytes per token) | the first glob query with a literal prefix (`rep*`, `dsc?????`) on a segment of 256 or more tokens | not measured | 0.10 s warm, 0.3 s in a new process (304,000 tokens) |
| Natural sort permutation | the first `NaturalSortAscending` query whose result holds more than 80% of the documents | 0.18 s | 2.2 s |

The text order was measured on a 4-vCPU Xeon VM, as the median of nine builds after one warm-up; a build also takes
8 bytes per token of temporary memory. The permutation was measured on `SyntheticPathFeed` paths (6 to 7 tokens per sort text); the bigram index on both
corpora. `Exact`, glob and regex queries never build the bigram index.

### Warming ahead of the first query

`IndexUpdaterOptions.WarmUp` builds the three structures on a background thread after the updater publishes a
large segment (default: at least 100,000 documents; off unless set), and `IndexSnapshot.WarmUp` builds them on the
calling thread. The first query of each kind after a `RebuildFrom` then costs what it costs later. Writers and
readers are never blocked; a query that arrives during the warm-up waits for the build in progress. Warming a segment
that a change has replaced is skipped, and the sort permutation is built only for the largest segment.

Measured with `WarmUpFirstQueryBenchmark` and `WarmUpCostBenchmark` at 10^6 `SyntheticPathFeed` paths (about one
distinct token per document, the largest the structures get), 5 iterations each, on a shared 4-vCPU VM:

| First query after `RebuildFrom` | Not warmed | Warmed | Warm-up time alone |
|---|---:|---:|---:|
| `Within` `r17` (bigram index) | 122 ms | 1.6 ms | 116 ms |
| Prefix glob `file12*` (text order) | 295 ms | 0.4 ms | 258 ms |
| `NaturalSortAscending`, first 100 of 90% of the documents (permutation) | 1.58 s | 2.5 ms | 1.31 s |
| All three | | | 1.84 s, 286 MB allocated |

At 10^5 documents the warm-up takes 10 ms, 20 ms and 76 ms (116 ms for all). The cost is the CPU time of one
background thread and the garbage of the builds (the permutation allocates about 160 MB at 10^6 documents), which
competes with the writers and queries for the cores while it runs. The order of the documents outside the largest
segment is rebuilt for every snapshot and is not warmed in the background.

### Per query

The thresholds below come from committed benchmarks (`NaturalSortLimitBenchmark`, `PrefixRangeSegmentSizeBenchmark`,
`PrefixRangeShareBenchmark`; shared 4-vCPU VM, 5 to 10 iterations). Selecting the first `limit` hits and walking the
permutation cost the same at 150 to 670 hits for limits of 10 and 100 at 10^5 and 10^6 documents, that is at
`hits^2 * 256 = limit * documents` (measured 224 to 436; the former 12 chose selection far too often). The glob
text order beats a scan at every segment size from 64 tokens (0.15 against 0.30 µs) to 4,096 (1.5 against 13.4 µs),
so 256 tokens stays as a judgment: the saving is under 0.5 µs below 128 tokens, and the build repays in 3 to 6 queries.
Visiting a prefix run costs the same as the scan at 14% of 10^6 tokens (37% of 10^5), so a run of an eighth or more
is scanned (it was a fifth).

- An exact term that is the whole expression (also with `enableOperators: true`), with `SnapshotOrder`, reads the
  term's posting list directly, and a facet filter is checked only on those postings. Any other query evaluates
  into a bitset with one bit per document, so it pays at least a pass over N/64 words.
- Posting lists are read in their compressed form and never copied. A bitmap list is ORed into the result word by
  word, which takes about 4 µs for any of the 12 densest tokens at 10^6 documents (a decoded list of 48,000 postings
  took 31 µs as ints and 62 µs packed); a packed list is decoded at about 1.2 ns per posting against 0.7 ns for ints,
  and a block of adjacent documents is set with a word fill. Counts are stored, so `CountMatches` of one term stays O(1).
  On a 4-vCPU Xeon VM at 10^6 names (`ThreeWayBenchmark`, medians of three interleaved runs, the machine shared with
  other jobs, as built): `report AND pdf` counts in 27 µs instead of 58 µs, `jpg OR png` in 21 µs instead of 150 µs,
  `(jpg OR png) AND NOT img` in 42 µs instead of 174 µs; the ids of `jpg` (105,458 hits) take 0.51 ms instead of 0.41 ms,
  since a bitmap is read bit by bit; `final`, `rep*`, `*ing`, `dsc?????` and the others are within the noise.
- `Within` looks up candidate tokens by the first two characters of the term and searches each candidate with a
  vectorized `IndexOf`. A one-character term scans the vocabulary.
- A glob term with literal characters before its first `*` or `?` (`rep*`, `dsc?????`, `img_*`) binary-searches the
  tokens of each segment, sorted by text, and tests only those that start with them. The answer is the same as
  that of a scan, because a match must start with those characters. A pattern that starts with a wildcard (`*ing`,
  `*port*`) scans the vocabulary, as does a segment of fewer than 256 tokens and a prefix that an eighth or more of the
  tokens start with; tokens shorter than the pattern's minimum length are skipped. Patterns of the shapes `abc*`,
  `*abc`, `*abc*` and `ab*cd` (no `?`) use vectorized string search. On a 4-vCPU Xeon VM at 10^6 names (the
  `ThreeWayBenchmark`, medians of three interleaved runs, the machine shared with other jobs), `rep*` fell from 1.4 ms
  to 0.03 ms for the count, from 1.6 ms to 0.2 ms for the ids, and the `dsc?????` count from 1.8 ms to 1.3 ms: most of
  its time goes into adding 40,043 hits.
- A regex runs `Regex.IsMatch` on every token of the vocabulary.
- A facet filter checks only the hits when they are at most 75% of the documents, otherwise it scans the facet
  columns. A filter-only query always scans the columns and is then sorted like any other result.
- `NaturalSortAscending` with one hit costs nothing extra. While the snapshot has no permutation yet, a result of
  up to 80% of the documents builds the sort keys of its hits and sorts them (65 ms for 105,000 hits at 10^6), and
  a larger result builds the permutation and walks it. Once the permutation exists, every result of more than 0.5%
  of the documents walks it, and only smaller results sort their hits.

- `Find` with `maxResults` stops once it has the ids. A single term in `SnapshotOrder` reads only the first
  postings, and any other query in `SnapshotOrder` copies only the first set bits of its bitset. `NaturalSortAscending`
  with the permutation built walks it to the Nth hit, which reads about `maxResults * N / hits` documents, unless
  the hits number `sqrt(maxResults * N / 256)` or fewer. In that case, and whenever the permutation is not built and the
  result is up to 80% of the documents, it keeps the best `maxResults` hits in a heap instead of sorting all of them, one sort key per hit and no allocation for a hit that
  does not enter the heap. A limit never builds the permutation by itself; the rule above for results of more than
  80% of the documents still applies. The query still evaluates into the bitset, so a limit saves nothing on a
  query whose evaluation dominates (`*port*`).

  Measured at 10^6 names, `maxResults` 10, median of 3 interleaved runs (the ThreeWay benchmark, `Top10`, as built):
  `jpg` (105,458 hits) 391 to 0.1 µs, `final` (13,505) 25 to 0.4 µs, `jpg OR png` (157,960) 860 to 150 µs,
  `(jpg OR png) AND NOT img` 1,110 to 171 µs, `prefix` 1,483 to 1,314 µs, `*ing` and `*port*` unchanged. Natural sort,
  first 10 of `jpg`: 57.5 ms to 16.4 ms with the permutation not built (8.5 MB to 6 KB allocated per call) and 2.0 ms
  to 0.18 ms with it built (422 KB to 288 B); first 10 of `jpg OR png`: 105 ms to 30 ms and 2.1 ms to 0.25 ms.

When you re-run a query after every publish and sort it naturally, each run pays the sort of its hits until
some query builds the permutation, and a dense result pays that build once per full build of the index.

## Scaling

An index of tens of millions of documents works, and the limits are stated here. All numbers come from
`--mode scale` of [benchmarks/SearchEngine.ThreeWayBenchmark](../benchmarks/SearchEngine.ThreeWayBenchmark/README.md): the
synthetic file-name corpus (seed 2026, 19.6 characters per name, no facets), generated one name at a time, one process per
size, on a shared 4-vCPU VM with 15 GB (other jobs ran at the same time, so times vary by 10 to 30% between runs and
peak memory by about 15%). Nothing above 2 million documents was run on that machine; the rows above 2 million are
estimates.

### Limits

| Limit | Value | What happens above it |
|---|---:|---|
| Documents in one segment (`RebuildFrom`, a merged segment) | 536,870,912 (2^29, the id table has at most 2^30 slots) | `InvalidOperationException` "More than 536,870,912 documents per index"; a merge never builds a segment that large |
| Ordinals of one snapshot, dead documents and the unused ones before each multiple of 64 included | 2,147,483,584 | `InvalidOperationException` before a change is applied; the index stays as it was |
| Postings of one segment (one per distinct token and document) | 2,147,483,591 (`Array.MaxLength`) | `InvalidOperationException` naming the postings; at 6 tokens per name that is about 358 million names |
| Characters of all distinct tokens of one segment | 2,147,483,591 | the same |

Memory is the limit that comes first. A posting takes 4 bytes (about 6 per name here), the id table about 10 bytes per
document (2^k slots of 4 bytes at a load below one half) and the record id 4; the rest of the 134 bytes per document
that the tables below measure is the token vocabulary and the name strings, which the index keeps as sort texts.

### Measured

One process per row; `builder` is `IndexSnapshotBuilder.Build` over a stream (no copy of the entries), `dict` is
`RebuildFrom(Dictionary<int, string>)` and `async` is `RebuildFromAsync` over a stream. Heap is the managed heap after a
full GC, name strings included. Peak RSS is the high-water mark of the process during the build.

| n | Build time (`builder`) | Peak RSS `builder` | Peak RSS `dict` | Peak RSS `async` | Heap after GC | Bytes per document | Distinct tokens |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 100,000 | 0.5 s | 98 MB | 117 MB | 102 MB | 14 MB | 150 | 39,354 |
| 500,000 | 1.9 s | 213 MB | 269 MB | 304 MB | 67 MB | 141 | 165,016 |
| 1,000,000 | 3.0 s | 364 MB | 423 MB | 459 MB | 131 MB | 137 | 303,806 |
| 2,000,000 | 5.6 s | 573 MB | 660 MB | 777 MB | 259 MB | 136 | 567,334 |

The build times include generating the names (0.7 to 1 s per million names). At 1 and 2 million names the process keeps about 2 times the
managed heap as resident memory after the build, because the runtime does not return freed memory at once.
`RebuildFromAsync` holds the entries in a dictionary that it grows without a known capacity, which is why it peaks
highest. The vocabulary grows with the corpus because a share of the names are hashes; a corpus of real names has fewer
distinct tokens per name than this one.

Queries on the index of 2,000,000 names (`builder`, median of repeated calls, one thread; the `all` column returns every
id):

| Query | Hits | Count | Top 10 | All ids |
|---|---:|---:|---:|---:|
| `zzzqqq` | 0 | 0.2 µs | 0.2 µs | 0.2 µs |
| `jpg` | 210,048 | 0.1 µs | 0.2 µs | 0.6 ms |
| `report AND pdf` | 423 | 118 µs | 109 µs | 138 µs |
| `jpg OR png` | 315,040 | 326 µs | 307 µs | 1.9 ms |
| `(jpg OR png) AND NOT img` | 315,040 | 398 µs | 384 µs | 1.8 ms |
| `rep*` | 18,743 | 87 µs | 76 µs | 484 µs |
| `*ing` | 18,038 | 6.7 ms | 6.8 ms | 7.4 ms |
| `*port*` | 51,557 | 11.0 ms | 11.3 ms | 12.5 ms |
| `dsc?????` | 79,941 | 3.6 ms | 2.8 ms | 4.5 ms |

Work deferred to the first query, and single-document changes, at 2,000,000 names (`builder`):

| What | Time | Memory |
|---|---:|---:|
| Bigram index (first `Within` query) | 0.2 to 0.3 s | +36 MB |
| Text order of the tokens (first `rep*`) | 0.3 to 0.5 s | +2 MB |
| Natural sort permutation (first natural sort of every document) | 2.8 s | +40 MB kept, about 200 MB of garbage while it builds |
| `AddEntry`, 2,000 calls | p50 32 µs, p99 122 µs, slowest 10 ms | |
| `RefreshEntry`, 500 calls | p50 22 µs, p99 180 µs, slowest 4.2 ms | |
| `RemoveEntry`, 500 calls | p50 8.5 µs, p99 34 µs, slowest 0.4 ms | |

The merges that follow 2,000 adds write about 14,000 documents in 0.05 s and leave 8 segments.

### Estimate for 10, 25 and 50 million documents

A straight line through the measurements at 1 and 2 million (the natural sort permutation grows as n log n, the query
times as n). It is a projection: nothing above 2 million was measured here, and the runtime's behaviour with a heap of
several gigabytes (collections of the oldest generation, which mark the whole heap, and the fragmentation of the large
object heap) is the part that a line cannot show. Read the memory as 80 to 130% of the figure and the times as a lower
bound.

| n | Build time `builder` | Peak RSS `builder` | Peak RSS `dict` | Peak RSS `async` | Heap after GC | Bigram index | Natural sort permutation |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 10,000,000 | 0.4 min | 2.2 GB | 2.6 GB | 3.3 GB | 1.3 GB | 1 to 1.6 s, +0.2 GB | 16 s, +0.2 GB kept, +1.0 GB while building |
| 25,000,000 | 1.1 min | 5.4 GB | 6.1 GB | 8.1 GB | 3.2 GB | 2.5 to 4 s, +0.45 GB | 42 s, +0.5 GB kept, +2.5 GB while building |
| 50,000,000 | 2.2 min | 10.3 GB | 11.8 GB | 15.7 GB | 6.4 GB | 5 to 8 s, +0.9 GB | 87 s, +1.0 GB kept, +5.1 GB while building |

On a machine with 15 GB, 50 million documents therefore fit when built with `IndexSnapshotBuilder.Build` or
`RebuildFrom` from a dictionary, with about 4 GB to spare for queries and changes, and do not fit through
`RebuildFromAsync`. The first natural sort of every document at 50 million builds its keys for all documents at once
(about 100 bytes per document), which on top of the index leaves little room; sort only the hits (a natural sort
whose hits are fewer than 80% of the documents needs no permutation) or build the permutation first, before the other
queries run. A merge that rewrites the largest segment (when 30% of its documents are removed, or after new segments have
grown to its size) holds the old and the new segment at once, so it needs about twice the heap of that segment.

A query on a snapshot of 50 million documents combines bitsets of 6.25 MB each (one bit per ordinal). They come from
`ArrayPool<ulong>.Shared`, which handed back the same array on every rent for sets of up to 2 billion bits in a check,
so a query allocates none of them once the pool holds a set (rented arrays are rounded up to a power of two: 8 MB). Clearing and combining them is the 8 ms of
`jpg OR png` in the estimate. Every removal or replacement copies one pointer array of 12,000 entries (98 KB) per
segment that holds the document, which is above the 85,000-byte threshold of the large object heap from about 43
million documents, so removals at that size allocate large objects.

### Reproducing

```bash
cd benchmarks/SearchEngine.ThreeWayBenchmark
SIZES="100000 500000 1000000 2000000" BUILDS="builder dict async" scripts/run-scale.sh results/scale
python3 scripts/report_scale.py results/scale > results/scale/report.md
```

See the benchmark README for the 10, 25 and 50 million runs.

## Garbage collection

A live index is a large, long-lived heap that changes a little at a time. What the collector costs you depends on two
things: how many objects the index keeps alive, because every full (gen-2) collection marks the heap object by object
and pauses all threads while it does, and how much each change allocates, because that sets how often the young
generation is collected.

### What the index keeps on the heap

A segment holds a few dozen arrays and no object per document or per token: the sort texts of its documents are
packed into one `char[]`, and a token is found by hashing its text and comparing it with a slice of the array that
holds all tokens, so no string is kept per token. An index of 10^6 names (`SearchTokenization.Default`, 304,000
distinct tokens) is about 1,000 objects. Before, it was 1.26 million (one string per document and one per token), and
a blocking gen-2 collection with the index in the heap took 45 to 59 ms.

Measured with `SearchEngine.WriteLatencyBenchmark --census` on the 4-vCPU Xeon VM of
[Keeping an index current](#keeping-an-index-current) (10^6 names, medians of three runs, one process each):

| | Objects of the index | Managed heap | Blocking gen-2 collection |
|---|---:|---:|---:|
| Before, caller keeps its names | 1,261,457 | 180 MiB | 59 ms |
| After, caller keeps its names | 973 | 198 MiB | 37 ms |
| Before, caller drops its names | 1,261,457 | 150 MiB | 49 ms |
| After, caller drops its names | 973 | 107 MiB | 0.6 ms |

The index copies the sort texts (2 bytes per character, 4 bytes per document for the offsets) and no longer keeps the
strings you passed to it alive. If you keep your own copy of every name, as the first and second rows do, the heap
grows by the copy (about 48 MB for 10^6 names of 24 characters, less the token strings that are gone) and the
collection still marks your 10^6 strings: its 37 ms is yours. If you let your strings go after indexing, the heap
shrinks and the index stops being a cost to the collector at all.

### What a change allocates

Over 20,000 changes into an index of 10^6 names (60% add, 30% replace, 10% remove) one operation allocates 5.5 KiB
where it allocated 8.6 KiB (`WriteLatencyBenchmark`, all threads, medians of three runs). The two causes were a
`Dictionary<string, List<int>>` per merge, with a list per token, and a copy of the segment arrays and of a list of
dead documents per segment on every change; a merge now collects tokens in one table over the slices of its inputs, and
rents its scratch arrays up to 256 K elements.

### Before and after

`WriteLatencyBenchmark --n 1000000 --ops 20000 --mix mixed --rate 1000`, medians of three runs interleaved with the
runs of the commit before (`f73d841`), on the shared 4-vCPU VM (other jobs ran on it, so absolute pauses vary
from run to run by tens of percent). "Names dropped" is `--drop-corpus`: the caller lets go of its strings after the
build. A reader thread (`--readers 1`) runs queries of up to 158,000 ids in a loop, so it allocates large result
lists that trigger gen-2 collections.

| Scenario | Version | Longest pause | Total pause | Collections (gen0 / gen2) | Write p99.9 | Write max | Allocated per change |
|---|---|---:|---:|---:|---:|---:|---:|
| No reader, names kept | before | 18 ms | 18 ms | 1 / 0 | 0.18 ms | 8.1 ms | 8.6 KiB |
| | after | none | none | 0 / 0 | 0.24 ms | 10.5 ms | 5.5 KiB |
| One reader, names kept | before | 224 ms | 5,476 ms | 0 / 52 | 2.4 ms | 146 ms | 242 KiB |
| | after | 80 ms | 3,097 ms | 0 / 56 | 0.59 ms | 74 ms | 422 KiB |
| One reader, names dropped | before | 121 ms | 4,833 ms | 0 / 74 | 1.6 ms | 91 ms | 319 KiB |
| | after | 17 ms | 235 ms | 0 / 58 | 0.42 ms | 13.6 ms | 510 KiB |
| 100,000 changes at 5,000/s, names dropped | before | 77 ms | 257 ms | 5 / 0 (one gen-1) | 0.29 ms | 77 ms | 9.0 KiB |
| | after | 2.8 ms | 5.5 ms | 4 / 0 | 0.12 ms | 14 ms | 5.6 KiB |

How to read it:

- The long pauses were collections that had to mark the index object by object. With no object per token and per
  document the longest pause fell by a factor of 7 with the names dropped (121 to 17 ms), and the gen-0 pause of the
  paced run from 77 to 2.8 ms.
- With the names kept the reader runs show the pauses of your own heap. The collector still marks 10^6 caller strings
  at each gen-2 collection, so the longest pause is 80 ms.
- "Allocated per change" in the reader rows is dominated by the reader's result lists. The reader finished 37,000 to
  45,000 queries in the "after" rows and 21,000 to 28,000 in the "before" rows, because the threads wait less. More
  queries means more large allocations, which is why the number of gen-2 collections does not fall although each one
  is far cheaper.
- The write max of 8 to 14 ms in every row is not a collection: the "after" runs without a reader have none. It is
  the first calls of the run (JIT) and scheduling on the shared machine.
- Peak resident memory of the measured process was higher after: 765 MB against 558 MB with a reader and the names
  dropped, and 649 MB against 492 MB without a reader (no collection ran during the changes, so their garbage was
  still there at the end). The live heap is smaller; the difference is garbage that waits for a collection. The
  settings in the next table that collect sooner trade it back.

Queries did not change: the `ThreeWayBenchmark` (`--engine sharp --n 1000000 --builds 1`, medians of three
interleaved runs) gave ratios of 0.9 to 1.03 for every count and for every `all ids` query except `infix`, which
varies from 4.4 to 6.9 ms between runs of both versions. A full build of 10^6 names took 2.0 s before and 1.7 s after.

### With compressed posting lists

The two changes were developed apart and merged: the compressed posting lists ([Memory](#memory)) and the
object-free segment above. The merge of segments decodes each input list, drops the dead documents, renumbers and
encodes the result again, so a merged segment has the same forms as a built one. Measured on the merged code against
the commit with compressed lists but the old token dictionary and sort texts (`e855192`), 10^6 names, medians of three
interleaved runs on the shared VM (`--n 1000000 --ops 20000 --mix mixed --rate 1000 --drop-corpus`):

| Scenario | Version | Longest pause | Total pause | Gen-2 collections | Write p99.9 | Write max | Allocated per change |
|---|---|---:|---:|---:|---:|---:|---:|
| One reader | before | 99.5 ms | 5,534 ms | 92 | 0.73 ms | 95 ms | 388 KiB |
| | after | 22.7 ms | 233 ms | 67 | 0.33 ms | 11.2 ms | 527 KiB |
| No reader | before | 13.7 ms (1 gen-0) | 13.7 ms | 0 | 0.17 ms | 13.9 ms | 8.5 KiB |
| | after | none | none | 0 | 0.11 ms | 12.1 ms | 5.5 KiB |

The heap of the index is 974 objects (98.9 MiB, `--census`) against 1,261,467 objects (136.0 MiB), and a blocking gen-2
collection with it resident takes 39 ms against 57 ms with the corpus kept. Merging four segments of 10^6 documents in
all with 2% dead documents takes 0.25 s against 0.32 s: the merge no longer builds a list per token, and a list of one
document needs no decode buffer. A full build takes 1.77 s against 1.89 s. Queries are within the noise of the shared
machine (`ThreeWayBenchmark`, three interleaved runs: `report AND pdf` 27 µs, `jpg OR png` 21 µs, `(jpg OR png) AND NOT img`
42 µs, in both versions, as built); `infix` varies between 4.0 and 5.7 ms in both.

### GC settings

The library sets none of these. They are the standard .NET settings (`runtimeconfig.json`, `DOTNET_` environment
variables, or `GCSettings`). The table is the same harness on the version after, `--readers 1 --drop-corpus --rate
1000` for the reader columns (3 runs), 100,000 changes at 5,000/s for the gen-0 pause (2 runs) and 100,000 changes as
fast as possible for the throughput (2 runs); the test machine has four shared vCPUs, so treat differences below
20% as noise.

| Setting | Longest pause with a reader | Total pause | Queries the reader finished | Peak RSS | Longest gen-0 pause | Changes per second, writer alone |
|---|---:|---:|---:|---:|---:|---:|
| Workstation, non-concurrent (the benchmarks' setting) | 21 ms | 152 ms | 36,400 | 1,190 MB | 4.0 ms | 60,800 |
| Workstation, concurrent (`System.GC.Concurrent=true`, the runtime default) | 21 ms, 20 ms single stop | 93 ms | 33,500 | 1,112 MB | 4.1 ms | 49,700 |
| Concurrent and `GCSettings.LatencyMode = SustainedLowLatency` | 13 ms, 9 ms single stop | 93 ms | 33,900 | 1,110 MB | 9.9 ms | 60,400 |
| Server (`System.GC.Server=true`, 4 heaps) | 88 ms | 1,390 ms | 30,500 | 584 MB | 7.4 ms | 56,000 |
| `GCConserveMemory=7` | 19 ms | 787 ms | 34,700 | 574 MB | 2.6 ms | 57,600 |
| `GCgen0MaxBudget=0x2000000` | 21 ms | 151 ms | 35,100 | 1,188 MB | 3.1 ms | 50,300 |

What the table says for an index of this shape:

- With the index no longer made of millions of objects, the default workstation setting already has short
  pauses. Do not switch to server GC for the pauses: on a shared four-core machine it was the worst row, with 16
  gen-0 and 75 gen-2 collections in a 20 s run and the longest pause 4 times longer. Its use is throughput on
  many cores that you own.
- Concurrent GC moves the marking of a gen-2 collection to a background thread. The pauses that remain are
  the short stops at its start and end (the "single stop" figures); the total fell from 152 to 93 ms. In exchange
  there were twice as many collections, 8% fewer reader queries and 18% fewer changes per second for a writer
  alone. `SustainedLowLatency` needs it, and shortened the longest stop to 9 ms. If your longest pause matters
  more than throughput, use these two.
- `GCConserveMemory` (0 to 9) trades pauses and CPU for memory: peak RSS fell by half and the number of gen-2
  collections rose from 20 to 143, which made the total pause five times larger. Use it only when the memory limit is
  what you are fighting.
- `GCgen0MaxBudget` changed nothing here: the number of gen-0 collections stayed 4 in 100,000 changes. Collecting the
  young generation sooner is not what shortens a pause of a heap this size.
- The settings are for the process, not the index: a process that holds other large object graphs will see
  their marking cost first. Count your own objects before blaming the index (`--census` of the benchmark does it
  for the index).

To set the first two in a project file:

```xml
<PropertyGroup>
  <ServerGarbageCollector>false</ServerGarbageCollector>
  <ConcurrentGarbageCollection>true</ConcurrentGarbageCollection>
</PropertyGroup>
```

## Restart from a snapshot

An application that keeps its index between runs can write the snapshot to a file and load it on the next start
([Saving and loading a snapshot](serialization.md)) instead of building the index from its source data. This section
measures that against `RebuildFrom` over the same names; it does not include producing the names (scanning a
directory, reading a database), which a rebuild also needs and a load does not.

These numbers come from a 4-vCPU Intel Xeon VM at 2.1 GHz that other jobs shared, not from the machine of the sections
above, and the processes were not pinned. Each action ran in its own process (`Profiling snapshot --action
save|load|rebuild`), the loads and rebuilds interleaved five times, and the table shows medians. The file was in the
operating system's file cache; a cold disk adds the time to read the file (the size below at the disk's throughput).
Times are wall-clock, from a fresh process, so the first call of each code path includes its JIT compilation. The
corpus is the profiling corpus (`--seed 2026`); `FileMask` runs have the three facets of every entry.

| | `FileMask` + facets 10^5 | `FileMask` + facets 10^6 | `Default` 10^5 | `Default` 10^6 |
|---|---:|---:|---:|---:|
| File size | 10.7 MB (112 bytes per document) | 102.1 MB (107) | 6.4 MB (67) | 61.9 MB (65) |
| Save (`WriteTo` to a file) | 15 ms | 128 ms | 10 ms | 76 ms |
| Load (`ReadFrom` from a file) | 61 ms | 263 ms | 60 ms | 164 ms |
| Full build (`RebuildFrom`) | 257 ms | 2,311 ms | 259 ms | 1,704 ms |
| Load, then the first query (`*.pdf`) | 76 ms | 288 ms | 73 ms | 175 ms |
| Build, then the same query | 274 ms | 2,335 ms | 271 ms | 1,715 ms |
| Memory held after the load (managed heap) | 14.6 MB | 131.5 MB | 9.0 MB | 80.5 MB |
| Peak process memory (RSS) after the load, above the empty process (24 MB) | 20 MB | 137 MB | 15 MB | 86 MB |
| Peak process memory (RSS) of the rebuild, names held | 165 MB | 960 MB | 126 MB | 608 MB |

At a million names a restart takes 0.26 s instead of 2.3 s with facets, and 0.16 s instead of 1.7 s without, which is
9 and 10 times faster. At 10^5 names the load is 4 times faster, and about 40 ms of its 60 are start-up cost that does
not grow with the index (the JIT compilation of the load path, in a fresh process). The time of a load is linear in
the file: of the 263 ms at 10^6 names with facets, about 105 ms read the arrays (16 ms reading the file from the
cache, 15 ms for the checksum, which runs at about 7 GB/s, and 53 ms copying into the newly allocated arrays), 20 ms
check the posting lists, 80 ms build the token lookup table (the same table a build makes, over 659,000 tokens), and
40 ms build and check the id table, which the updater needs anyway. `IndexUpdater.FromSnapshot` then takes 1.6 ms,
because the loaded segments already have their id tables.

The load allocates each array once at its final size and reads through one 256 KiB buffer, so the peak is the snapshot
plus about 6 MB: 137 MB above the empty process against 131.5 MB of heap afterwards. The rebuild needs the names (395
MB of the 960 MB at 10^6) and the dictionaries of the build, about 6 times the memory of the load. A stream that
cannot tell its length makes an array larger than 1 MiB grow by doubling while it is read, which can briefly hold up
to twice that array.

The first queries cost what they cost after a build, because the structures derived from the file are built on first
use ([Work deferred to the first query](#work-deferred-to-the-first-query)): at 10^6 names `FileMask` the first
`report*` query (the text order of the tokens) takes 420 ms after a load and 393 ms after a build, and the first
`Within` query (the bigram index) 381 ms and 350 ms. A restart that serves such queries at once pays them in both
cases. A snapshot that has segments and dead documents is saved as it is. After 50,000 single changes to 10^6 names
with facets (replacements and removals in batches of 100, merged in the background) the file took 113 MB and loaded in
310 to 365 ms, against 263 ms for the index that was built in one piece. `Compact()` of that snapshot took 0.47 s, and
its file took 106 MB and loaded in 247 ms. Saving runs at about 800 MB/s to the file cache (127 ms for 102 MB).

Reproducing (replace `FILE` and `N`):

```bash
P="dotnet benchmarks/SearchEngine.Sharp.Profiling/bin/Release/net11.0/SearchEngine.Sharp.Profiling.dll"
$P snapshot --action save --n 1000000 --preset FileMask --facets --file FILE
$P snapshot --action load --file FILE
$P snapshot --action rebuild --n 1000000 --preset FileMask --facets
# After changes: --changes 50000 --compact
```

## Index or plain scan

Building an index pays off only when the same names are queried many times. The measurement below searches a
synthetic tree on disk (ext4, warm cache) for `*.pdf` (one process per run, one core):

| Tree | Plain scan with `NameMatcher` | Scan into a progressive index, query after every publish |
|---|---|---|
| 100,000 files | 0.12 s, 2.6 MB allocated, first hit after 16 ms | 1.4 s, 190 MB allocated, first hit after 95 ms |
| 1,000,000 files | 1.15 s, 27 MB allocated, first hit after 16 ms | 13 to 15 s, 1.7 to 1.9 GB allocated, 1.1 GB peak memory, 14 publishes, first hit after 112 ms |

Both variants read each directory entry once with `FileSystemEnumerable`, as in the recipes of the
[file search guide](file-search-guide.md#index-or-plain-scan). A kept index answers a query over 1 million names
in 0.1 to 17 ms (a regex up to 230 ms) instead of a 1.15 s rescan. Building it from disk costs about as much as
5 to 9 rescans, so it pays off after about 5 to 9 queries on a tree that does not change in between. A change to
the kept index builds one small segment of the changed entries (tens of microseconds at 10^6) and never builds
the whole index again.

## Tuning progressive ingestion

`ProgressiveIndexIngestion` buffers the entries of a scan and publishes them through
`IIndexUpdater.AddOrUpdateEntries`. A publish builds one segment from its batch (see
[Keeping an index current](#keeping-an-index-current)), so its cost follows the batch size and the total cost
follows the number of entries; the number of publishes decides how many segments the background merges have to
combine, and the time between publishes decides how stale the index is.

### Policies

The policy is a case of `IngestPublishPolicy`, set in `IngestPublishOptions.Policy`. Each case has only the
settings it uses (the full list with defaults is in [the API reference](api.md#ingestpublishpolicy)).

| Policy | Publishes when | Use it for |
|---|---|---|
| `Adaptive` (default) | the buffer reaches the batch cap; or `max(MinInterval, PublishMultiplier × last publish duration)` has passed and at least `MinTimerPublishBatch` entries wait; or the oldest entry has waited `MaxStaleness`. A timer drives the time-based publishes | scans of any speed and size |
| `TimeDebounce` | `MinInterval` has passed since the last publish and the buffer is not empty; or the oldest entry has waited `MaxStaleness`. A timer drives both. The number of buffered entries never starts a publish | scans where you want a fixed refresh rate |
| `FixedBatch` | the buffer reaches `BatchSize`; or an entry arrives while the oldest buffered entry has waited `MaxStaleness`. No timer, so an idle scanner leaves entries unpublished | tests and benchmarks |
| `PerEntry` | after every entry | a baseline only: every publish builds a one-entry segment, which the background merges then combine |

100,000 synthetic paths fed as fast as possible (`--ingestion-policy` benchmark, same machine):

Measured on the 4-vCPU VM of [Keeping an index current](#keeping-an-index-current). The "before" columns are the
previous layout on the same machine:

| Policy | Publishes | Total publish time, before | after | Publish time relative to one build, after | Longest observed staleness, after |
|---|---:|---:|---:|---:|---:|
| `Adaptive` (defaults) | 7 | 1.13 s | 0.62 s | 2.7 times | 0.47 s |
| `Adaptive` with `GrowthAwareBatchCap = false` | 50 | 8.92 s | 0.40 s | 1.6 times | 0.15 s |
| `TimeDebounce`, 100 ms | 3 | 0.92 s | 0.38 s | 0.9 times | 0.55 s |
| `FixedBatch`, 2,000 | 50 | 9.07 s | 1.03 s | 2.3 times | 0.29 s |

### Options

These are the settings of `Adaptive`, except where noted.

- `GrowthAwareBatchCap` (default `true`) raises the batch cap after each publish to the number of
  indexed documents. A fast scan then publishes at 2k, 4k, 8k, 16k and so on, which keeps the number of segments
  low. With segments a publish costs its batch and not the index, so the option no longer decides the total cost
  (50 publishes of 2,000 take 0.40 s against 0.62 s for 7 growing ones in the table above); it still decides how
  many merges follow. Turn it off if you want publishes of a constant size and a constant staleness.
- `BatchCap` (default 2,000) is the first batch cap. `FixedBatch.BatchSize` (default 2,000) is the size of every
  batch under `FixedBatch`. Smaller values show the first results sooner and cost more rebuilds.
- `MinInterval` (default 100 ms) is the shortest time between timer publishes. `TimeDebounce` has the same
  setting.
- `PublishMultiplier` (`k`, default 2) spaces timer publishes by `k` times the duration of the last publish, so
  while the timer drives the publishes about `1 / (1 + k)` of the time goes into publishing. Raise it to spend less
  CPU on publishing; lower it for fresher results.
- `MinTimerPublishBatch` (default 200) keeps a slow scan from publishing for a handful of new entries. Staleness
  overrides it.
- `IngestPublishOptions.ChannelCapacity` (default 10,000, any policy) bounds the queue between scanner and
  publisher. When it is full the scanner waits.
- `IngestPublishOptions.FlushOnCancellation` (default `true`, any policy) publishes everything accepted when the
  scan is cancelled.

### `MaxStaleness` and the worst case

`MaxStaleness` (default 1 s) is the longest an accepted entry should wait before the publish that contains it
starts. That publish's own duration comes on top, as does time spent in `Published` and `onPublished` handlers.
`Adaptive` and `TimeDebounce` enforce it with a timer, so it holds while the scanner is idle. `FixedBatch`
publishes for staleness only when the next entry arrives, never from a timer: an idle scanner leaves a stale
buffer unpublished until it hands over another entry or ends. `PerEntry` has no `MaxStaleness`, because it
publishes every entry as soon as it arrives.

Under `Adaptive`, a staleness publish also waits until `k × R` has passed since the previous publish ended,
where `R` is the duration of that publish and `k` is `PublishMultiplier`. An entry that arrives just as a publish
starts therefore waits for that publish and the gap after it:

```
worst staleness = max(MaxStaleness, (1 + k) × R)
```

While `R < MaxStaleness / (1 + k)` (333 ms with the defaults, roughly 150,000 to 200,000 names on the test
machine) the bound is `MaxStaleness`. Beyond that it grows with the index: a 400 ms publish gives 1.2 s, a 2 s
publish at 1 million names gives 6 s. In exchange the number of publishes grows slowly with the scan size:
14 publishes for 1 million files in the table above.

`StrictMaxStaleness = true` publishes as soon as the oldest entry exceeds `MaxStaleness`, even right after a
publish. The bound is then `max(MaxStaleness, R)`. But once a publish takes longer than `MaxStaleness`, every
batch is already stale when the previous publish ends, the publisher rebuilds back to back, and the total work
grows with the square of the scan size: a 1 million file scan then takes 57 to 74 full rebuilds, about 2 minutes
of CPU and 30 GB of allocations. Use it only for small indexes that need a hard staleness bound.

Debounce user keystrokes separately (150 to 300 ms) from ingestion; the two delays are independent.

## Reproducing the numbers

The profiling harness is not part of the solution build. See [benchmarks/README.md](../benchmarks/README.md) for
every benchmark project.

```bash
dotnet build benchmarks/SearchEngine.Sharp.Profiling -c Release
P="dotnet benchmarks/SearchEngine.Sharp.Profiling/bin/Release/net11.0/SearchEngine.Sharp.Profiling.dll"

# Query latency tables
taskset -c 5 $P querypaths --sizes 100000,1000000

# Build time, memory per entry, cost of one mutation (one process per size and preset)
taskset -c 5 $P scale --n 1000000 --preset FileMask --facets

# Index or plain scan: generate a tree, then scan it both ways
$P gen-tree --root /tmp/tree1m --count 1000000 --seed 2026
taskset -c 5 $P find --variant scan --root /tmp/tree1m --query '*.pdf'
taskset -c 5 $P find --variant commander-single-pass --root /tmp/tree1m --query '*.pdf' --instrument

# Garbage collection: per-collection pauses, heap census, allocation by type
dotnet run -c Release --project benchmarks/SearchEngine.WriteLatencyBenchmark -- --n 1000000 --ops 20000 --mix mixed --rate 1000 --readers 1 --drop-corpus --census
DOTNET_gcServer=1 dotnet run -c Release --project benchmarks/SearchEngine.WriteLatencyBenchmark -- --readers 1 --latency-mode SustainedLowLatency

# Publish policies
taskset -c 5 dotnet run -c Release --project benchmarks/SearchEngine.Sharp.Benchmarks -- --ingestion-policy --ingestion-count 100000

# Restart from a snapshot file (see the section on it for the actions)
$P snapshot --action save --n 1000000 --preset FileMask --facets --file /tmp/index.snap
```

On Windows and macOS drop `taskset`; the numbers then include scheduling noise from other cores.
