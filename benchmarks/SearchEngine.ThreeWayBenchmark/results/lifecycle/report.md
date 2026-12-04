# Index lifecycle: additions, updates and deletions in SearchEngine.Sharp, Lucene.NET, TantivyDotNet

Every run starts from an index of n documents (ids 0..n-1, the file-name corpus of the other three-way runs, seed 2026) and applies one long stream of single-document operations. Each call returns only when the change is visible to a query; every call is timed. One engine per process; the three engines receive the same stream of operations (same seed), so the ids touched are identical.

## Method

- **Scenario.** An index of n documents (ids 0..n-1) receives one long stream of single-document operations: additions of new ids (n, n+1, ...),
  updates of a live id and deletions of a live id, in a configurable mix (`--mix add:30,update:50,delete:20`). Every call returns only
  when the change is visible to a query, with the guarantee of the other scenarios: Sharp publishes a snapshot synchronously
  (`AddEntry`, `RefreshEntry`, `RemoveEntry`); Lucene.NET `AddDocument` / `UpdateDocument(term)` / `DeleteDocuments(term)` followed by
  `SearcherManager.MaybeRefreshBlocking` (near real time, no commit); TantivyDotNet `AddDocument` / `UpdateDocument(term)` / `DeleteTerm`
  followed by `Commit` and `SearcherManager.Refresh`. All three are in-memory indexes, durability is not part of this scenario.
- **Which documents are updated and deleted.** With probability `--old-share` an update or deletion hits an original document that no operation
  has touched yet (so it lives in the large first segment and leaves dead documents there); otherwise a live document among the last
  `--recent-window` writes (it lives in the small, young segments). That is how the run exercises dead documents in the largest segment, merges of
  segments that contain deletions and, once enough original documents are dead, the rewrite of the largest segment (SearchEngine.Sharp rewrites a
  segment when 30% of its documents are dead, `MergePolicy.DeadRatio`; Lucene.NET's `TieredMergePolicy` and Tantivy's `LogMergePolicy` have their own
  rules for reclaiming deletions, left at their defaults). The sequence of operations depends only on the seed and the mix, not on the engine.
- **Document text.** Original documents are `<corpus name> lcdoc`. An addition is `<corpus name> lcdoc freshdoc lcver zqv<k>x`. An update replaces the
  extension of the name with another one (`jpg`, `png`, `pdf`, `txt`, `docx` or `cs`, so a stale posting would show up in the extension queries) and
  appends ` lcver zqv<k>x`, where k is the number of the operation: every version of every document has a token of its own. `lcdoc` is a token every live
  document has; `lcver` marks documents that were added or updated; `freshdoc` the added ones.
- **Timing.** The timed region is one `Apply` call (the change, the refresh that makes it visible and one count query for the probe token); the layout read, the model update and
  all validation are outside it. The probe is the document's version token: exactly one hit after an addition or update, none after a deletion (a
  deletion of an untouched original document has no token of its own, its probe counts a token that no document has, so every operation type
  ends with the same one-term count query).
- **Layout over time.** After every call the engine's segment layout is read (untimed): number of segments, physical documents per segment, dead
  documents. Sharp: `IndexSnapshot.Segments` and `IndexSnapshot.Dead` (`DeadSet.Count`) through reflection; Lucene.NET: `MaxDoc` and
  `NumDeletedDocs` of the leaf readers; Tantivy: `IndexStats.Segments` (`DocumentCount + DeletedDocumentCount`, `DeletedDocumentCount`). The largest segment is
  identified by reference (Sharp), segment name (Lucene) or segment id (Tantivy); every call after which another segment is the largest is recorded as an
  event with the sizes before and after and the latency of that call and of its neighbours. A merge in the background becomes visible in the first call
  after it published, so for Sharp and Tantivy the latency attached to an event is not the merge duration (the report says so where it matters); for Lucene
  the merge scheduler hook gives the duration of every merge.
- **Merges, memory, reader.** As in the sustained benchmark: merge counts, documents written and time (Sharp's statistics through reflection, Lucene's scheduler hook,
  Tantivy as falls of the segment count), peak RSS sampled every 20 ms, managed allocations and GC pauses from the runtime. The optional paced reader
  (`--reader 1 --rate R`) cycles three queries 1 ms apart and tags each one with "a merge was running" and "overlapped a write call over 10 ms".
- **Schema change against the other reports.** To replace and delete by id, Lucene.NET indexes the id as a `StringField` (not analysed, not stored) next to
  the stored id, and Tantivy's `id` field is now indexed (it was stored and fast only). The base build of every scenario of this benchmark therefore indexes one more
  field in these two engines than in the earlier sustained report, which makes the base build slightly more expensive and the segments slightly larger. Sharp
  needs no change (ids are the keys of the index). The lifecycle documents also carry the extra token `lcdoc`.
- **Tantivy.** Same writer as in the sustained benchmark: a bulk writer for the build, then a 50 MB heap one-thread writer for the operations; merge policy default. One
  commit per visible change costs 4 to 5 ms even into a RAM index, so the Tantivy runs use fewer operations (the report states how many); its stream is a prefix of
  the others'.

## Validation

- **Model.** The harness keeps the expected index in flat arrays (version, swapped extension, live flag per id) and derives each document's text from them. After every call
  (untimed) the changed id is checked: after an addition or update the version token finds exactly that id and the superseded version token finds nothing; after a deletion
  a query that ANDs the document's own tokens loses exactly one hit and its version token finds nothing.
- **Periodic and final checks.** Every `--check-every` operations the live count (`lcdoc`), the added count (`freshdoc`) and a sample of latest, superseded and deleted version
  tokens are compared with the model. At the end the sorted id lists of `lcdoc` (every live document), `lcver`, `freshdoc`, `jpg`, `final`, `report AND pdf` and `rep*` are compared with
  the id sets the model computes from its own texts with an independent tokenizer, and 300 latest, up to 200 superseded and up to 200 deleted version tokens are probed again. A
  *mismatch* is a missing or an extra id in a set, or a token that finds the wrong id. The tables show the sums; all must be 0. The sha256 of every id list is stored, so
  runs of different engines that applied the same number of operations can be compared byte for byte.
- **Not checked.** Tokens of deleted original documents that were never updated: such a document has no token of its own, it is covered by the id sets (it must be absent from `lcdoc`
  and from every query set) and by the AND-count after its deletion. Ranking is not checked.

## Caveats

- One 4-vCPU VM, not pinned; the engines' background threads share the cores with the harness. Compare shapes and ratios, not absolute values from another machine.
- Merge policies are the engines' defaults and differ in how they treat deletions, so *when* the largest segment is rewritten differs between engines; the plots show when each one does it.
- The layout is read after every call, so a replacement of the largest segment is dated to the call after which it was first seen. Sharp's updater does not publish single merges, so a Sharp
  merge has no duration of its own, only a count and a total.
- The untimed work between calls (model update, probes, layout read) keeps the engines' caches and threads busier than a bare write loop would; it is the same for all three engines.
- Tantivy runs fewer operations (a prefix of the same stream), so its dead-document share of the largest segment is lower at the end than the others' unless a smaller n is used.
- A single writer thread; one run per cell.

## Configuration `big`: n = 1,000,000, mix `add:20,update:60,delete:20`, 90% of updates and deletions on original documents

Operations executed (SearchEngine.Sharp: 60,000 operations, Lucene.NET 4.8: 60,000 operations, TantivyDotNet 1.0.0-rc.2: 20,000 operations). Updates and deletions target an original document that no operation has touched yet (the large first segment) with probability 0.90, otherwise a live document among the last 2,000 writes. Writer as fast as it goes. Where engines ran different numbers of operations the shorter run is a prefix of the longer one (same seed).

### Latency by operation type

| Engine | Operation | Count | Mean | p50 | p95 | p99 | p99.9 | Max | Total time |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | add | 12,019 | 22 µs | 8.9 µs | 50 µs | 76 µs | 155 µs | 57.26 ms | 0.26 s |
| SearchEngine.Sharp | update | 35,938 | 25 µs | 9.7 µs | 52 µs | 80 µs | 151 µs | 82.58 ms | 0.90 s |
| SearchEngine.Sharp | delete | 12,043 | 16 µs | 14 µs | 30 µs | 50 µs | 82 µs | 445 µs | 0.19 s |
| **SearchEngine.Sharp** | **all** | 60,000 | 23 µs | 11 µs | 49 µs | 75 µs | 147 µs | 82.58 ms | 46.7 s elapsed |
| Lucene.NET 4.8 | add | 12,019 | 613 µs | 489 µs | 1.20 ms | 2.26 ms | 7.09 ms | 47.53 ms | 7.37 s |
| Lucene.NET 4.8 | update | 35,938 | 942 µs | 673 µs | 1.45 ms | 4.78 ms | 92.12 ms | 279 ms | 33.86 s |
| Lucene.NET 4.8 | delete | 12,043 | 459 µs | 291 µs | 514 µs | 720 µs | 98.69 ms | 121 ms | 5.53 s |
| **Lucene.NET 4.8** | **all** | 60,000 | 779 µs | 576 µs | 1.32 ms | 3.87 ms | 53.31 ms | 279 ms | 77.5 s elapsed |
| TantivyDotNet 1.0.0-rc.2 | add | 4,014 | 5.72 ms | 4.74 ms | 6.46 ms | 18.94 ms | 107 ms | 110 ms | 22.94 s |
| TantivyDotNet 1.0.0-rc.2 | update | 12,043 | 6.11 ms | 4.97 ms | 6.64 ms | 34.92 ms | 108 ms | 115 ms | 73.61 s |
| TantivyDotNet 1.0.0-rc.2 | delete | 3,943 | 2.18 ms | 1.13 ms | 1.49 ms | 100 ms | 102 ms | 102 ms | 8.59 s |
| **TantivyDotNet 1.0.0-rc.2** | **all** | 20,000 | 5.26 ms | 4.65 ms | 6.42 ms | 32.51 ms | 107 ms | 115 ms | 116.8 s elapsed |

### Throughput and slow calls

*Timed* counts only the measured calls (change + visibility + probe). *Elapsed* also holds the untimed validation after every call (model update, probes of the latest and superseded versions, a layout read), which is heavier than the change itself for SearchEngine.Sharp, so the elapsed rate understates every engine and Sharp most. Paced runs are limited by their rate.

| Engine | Operations | Timed | Operations/s, timed | Elapsed | Operations/s, elapsed | Calls >10 ms / >100 ms / >1 s | Slowest 1% of calls, share of timed |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 60,000 | 1.35 s | 44,363 | 46.7 s | 1,285 | 5 / 0 / 0 | 28% |
| Lucene.NET 4.8 | 60,000 | 46.77 s | 1,283 | 77.5 s | 774 | 71 / 37 / 0 | 20% |
| TantivyDotNet 1.0.0-rc.2 | 20,000 | 105.14 s | 190 | 116.8 s | 171 | 347 / 191 / 0 | 19% |

![latency of every call, coloured by operation](lifecycle-big-latency.png)

Every call, by operation number, on a log scale: green additions, amber updates, red deletions. Vertical lines mark the moments when a different segment became the largest one (the original segment merged or rewritten).

### Layout, dead documents and the largest segment

Document counts are physical (dead documents included). *Dead* are documents deleted or replaced but still stored until a merge drops them; *largest* is the biggest segment.

| Engine | Segments start → end → settled | Dead documents at the end | Dead in the largest segment (end) | Peak dead in the largest segment | Largest segment: start → end | Times the largest segment was replaced |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 1 → 16 → 16 | 43,791 | 43,161 (4.3%) | 4.3% | 1,000,000 → 1,000,000 | 0 |
| Lucene.NET 4.8 | 1 → 20 → 20 | 43,176 | 43,161 (4.3%) | 4.3% | 1,000,000 → 1,000,000 | 0 |
| TantivyDotNet 1.0.0-rc.2 | 1 → 14 → 7 | 14,427 | 14,425 (1.4%) | 1.4% | 1,000,000 → 1,000,000 | 0 |

![segments and dead documents over the run](lifecycle-big-layout.png)

Top of each panel: dead documents in the whole index (line) and in the largest segment (dashed), and the segment count (grey, right axis). Bottom: the share of dead documents in the largest segment, with the 30% line at which SearchEngine.Sharp rewrites a segment (`MergePolicy.DeadRatio`). Red vertical lines: the largest segment was replaced.

### Merges

| Engine | How measured | Merges | Per 1,000 operations | Documents written by merges | Write amplification (per operation) | Merge time, total | Mean per merge | One merge: p50 / p95 / max | Note |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| SearchEngine.Sharp | exact | 15,978 | 266 | 308,123 | 5.1× | 0.58 s | 36 µs | not exposed | 15978 background, 0 inside the write call |
| Lucene.NET 4.8 | exact (merge scheduler hook) | 5,325 | 89 | 10,602,473 | 176.7× | 68.33 s | 12.83 ms | 1.18 ms / 77.19 ms / 432 ms | background merge threads |
| TantivyDotNet 1.0.0-rc.2 | inferred | 2,188 | 109 | 0 | – | – | – | not exposed | Tantivy exposes no merge hook: this counts the samples at which the segment count fell, a lower bound |

![merges over the run](lifecycle-big-merges.png)

Cumulative merges by operation number (Sharp and Lucene exact, Tantivy only as falls of the segment count, a lower bound).

### Memory and GC

| Engine | RSS before | Peak RSS (growth) | Managed allocations | GC pauses | gen0 / gen2 | Allocations per operation |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 600 MiB | 610 MiB (+10) | 827 MiB | 369 ms | 6 / 0 | 14.1 KiB |
| Lucene.NET 4.8 | 541 MiB | 554 MiB (+13) | 118,862 MiB | 10399 ms | 928 / 63 | 2028.6 KiB |
| TantivyDotNet 1.0.0-rc.2 | 481 MiB | 549 MiB (+68) | 221 MiB | 4 ms | 1 / 0 | 11.3 KiB |

### Verification against the model

| Engine | Visibility errors | Id errors | Mismatches vs the model | Live documents (model / engine) | Latest-version tokens | Superseded tokens | Deleted tokens | Periodic checks |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 0 | 0 | **0** | 999,976 / 999,976 | 285 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |
| Lucene.NET 4.8 | 0 | 0 | **0** | 999,976 / 999,976 | 285 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |
| TantivyDotNet 1.0.0-rc.2 | 0 | 0 | **0** | 1,000,071 / 1,000,071 | 83 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |

Id sets compared with the model at the end of the run (missing + extra ids; all must be 0):

| Engine | lcver | freshdoc | term_common | term_final | report_and_pdf | prefix_rep |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 43,137 / 43,137 | 11,690 / 11,690 | 107,462 / 107,462 | 13,489 / 13,489 | 271 / 271 | 9,318 / 9,318 |
| Lucene.NET 4.8 | 43,137 / 43,137 | 11,690 / 11,690 | 107,462 / 107,462 | 13,489 / 13,489 | 271 / 271 | 9,318 / 9,318 |
| TantivyDotNet 1.0.0-rc.2 | 14,496 / 14,496 | 3,909 / 3,909 | 106,070 / 106,070 | 13,508 / 13,508 | 244 / 244 | 9,329 / 9,329 |

After 60,000 operations the sorted id lists of the 6 result sets hash identically in SearchEngine.Sharp, Lucene.NET 4.8: **yes**.

## Configuration `main`: n = 200,000, mix `add:20,update:60,delete:20`, 90% of updates and deletions on original documents

Operations executed (SearchEngine.Sharp: 120,000 operations, Lucene.NET 4.8: 120,000 operations, TantivyDotNet 1.0.0-rc.2: 40,000 operations). Updates and deletions target an original document that no operation has touched yet (the large first segment) with probability 0.90, otherwise a live document among the last 2,000 writes. Writer as fast as it goes. Where engines ran different numbers of operations the shorter run is a prefix of the longer one (same seed).

### Latency by operation type

| Engine | Operation | Count | Mean | p50 | p95 | p99 | p99.9 | Max | Total time |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | add | 24,015 | 15 µs | 8.1 µs | 35 µs | 60 µs | 130 µs | 48.21 ms | 0.37 s |
| SearchEngine.Sharp | update | 71,920 | 20 µs | 8.5 µs | 36 µs | 61 µs | 127 µs | 136 ms | 1.43 s |
| SearchEngine.Sharp | delete | 24,065 | 8.3 µs | 6.6 µs | 16 µs | 30 µs | 64 µs | 2.47 ms | 0.20 s |
| **SearchEngine.Sharp** | **all** | 120,000 | 17 µs | 7.9 µs | 34 µs | 57 µs | 118 µs | 136 ms | 21.8 s elapsed |
| Lucene.NET 4.8 | add | 24,015 | 689 µs | 520 µs | 1.25 ms | 4.57 ms | 10.48 ms | 110 ms | 16.54 s |
| Lucene.NET 4.8 | update | 71,920 | 828 µs | 636 µs | 1.44 ms | 5.78 ms | 10.79 ms | 111 ms | 59.53 s |
| Lucene.NET 4.8 | delete | 24,065 | 295 µs | 233 µs | 466 µs | 878 µs | 8.16 ms | 54.97 ms | 7.09 s |
| **Lucene.NET 4.8** | **all** | 120,000 | 693 µs | 558 µs | 1.33 ms | 5.02 ms | 10.40 ms | 111 ms | 114.7 s elapsed |
| TantivyDotNet 1.0.0-rc.2 | add | 8,075 | 6.01 ms | 4.95 ms | 6.66 ms | 16.44 ms | 107 ms | 155 ms | 48.49 s |
| TantivyDotNet 1.0.0-rc.2 | update | 23,928 | 6.11 ms | 5.11 ms | 6.80 ms | 15.79 ms | 108 ms | 148 ms | 146.24 s |
| TantivyDotNet 1.0.0-rc.2 | delete | 7,997 | 2.33 ms | 1.06 ms | 1.50 ms | 101 ms | 102 ms | 104 ms | 18.64 s |
| **TantivyDotNet 1.0.0-rc.2** | **all** | 40,000 | 5.33 ms | 4.81 ms | 6.57 ms | 18.30 ms | 107 ms | 155 ms | 232.2 s elapsed |

### Throughput and slow calls

*Timed* counts only the measured calls (change + visibility + probe). *Elapsed* also holds the untimed validation after every call (model update, probes of the latest and superseded versions, a layout read), which is heavier than the change itself for SearchEngine.Sharp, so the elapsed rate understates every engine and Sharp most. Paced runs are limited by their rate.

| Engine | Operations | Timed | Operations/s, timed | Elapsed | Operations/s, elapsed | Calls >10 ms / >100 ms / >1 s | Slowest 1% of calls, share of timed |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 120,000 | 2.00 s | 60,016 | 21.8 s | 5,508 | 6 / 1 / 0 | 30% |
| Lucene.NET 4.8 | 120,000 | 83.17 s | 1,443 | 114.7 s | 1,046 | 160 / 6 / 0 | 13% |
| TantivyDotNet 1.0.0-rc.2 | 40,000 | 213.37 s | 187 | 232.2 s | 172 | 622 / 383 / 0 | 19% |

![latency of every call, coloured by operation](lifecycle-main-latency.png)

Every call, by operation number, on a log scale: green additions, amber updates, red deletions. Vertical lines mark the moments when a different segment became the largest one (the original segment merged or rewritten).

### Layout, dead documents and the largest segment

Document counts are physical (dead documents included). *Dead* are documents deleted or replaced but still stored until a merge drops them; *largest* is the biggest segment.

| Engine | Segments start → end → settled | Dead documents at the end | Dead in the largest segment (end) | Peak dead in the largest segment | Largest segment: start → end | Times the largest segment was replaced |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 1 → 16 → 16 | 26,880 | 26,320 (18.8%) | 30.1% | 200,000 → 140,000 | 1 |
| Lucene.NET 4.8 | 1 → 17 → 17 | 1,065 | 1,051 (0.5%) | 0.9% | 200,000 → 199,934 | 141 |
| TantivyDotNet 1.0.0-rc.2 | 1 → 10 → 10 | 28,942 | 28,781 (14.4%) | 14.4% | 200,000 → 200,000 | 0 |

![segments and dead documents over the run](lifecycle-main-layout.png)

Top of each panel: dead documents in the whole index (line) and in the largest segment (dashed), and the segment count (grey, right axis). Bottom: the share of dead documents in the largest segment, with the 30% line at which SearchEngine.Sharp rewrites a segment (`MergePolicy.DeadRatio`). Red vertical lines: the largest segment was replaced.

#### When the largest segment was replaced

The call during which the change was first observed (the layout is read after every call). For Sharp and Tantivy merges run in the background, so the call in which a replacement shows up is usually not slow; the "around" column is the slowest call among the three before and after it. Lucene merges are also in the background; its merge durations are in the merges table.

| Engine | Operation # | Seconds into the run | Largest segment before → after (documents) | Dead in it before → after | Segments before → after | That call | Slowest call within ±3 |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 83,809 | 15.6 | 200,000 → 140,000 | 60,181 → 182 | 11 → 11 | 7.8 µs | 14 µs |
| Lucene.NET 4.8 | 859 | 1.6 | 200,000 → 199,999 | 613 → 612 | 15 → 6 | 18.49 ms | 18.49 ms |
| Lucene.NET 4.8 | 1,507 | 2.8 | 199,999 → 199,992 | 1,081 → 499 | 21 → 12 | 1.61 ms | 2.31 ms |
| Lucene.NET 4.8 | 2,129 | 4.2 | 199,992 → 200,001 | 973 → 487 | 20 → 2 | 19.28 ms | 19.28 ms |
| Lucene.NET 4.8 | 2,761 | 5.2 | 200,001 → 200,003 | 967 → 490 | 15 → 6 | 1.42 ms | 1.42 ms |
| Lucene.NET 4.8 | 3,455 | 5.9 | 200,003 → 200,019 | 1,023 → 544 | 18 → 10 | 1.90 ms | 1.90 ms |
| Lucene.NET 4.8 | 4,136 | 6.5 | 200,019 → 200,028 | 1,064 → 536 | 22 → 14 | 1.48 ms | 7.02 ms |
| Lucene.NET 4.8 | 4,902 | 7.1 | 200,028 → 200,012 | 1,129 → 606 | 20 → 12 | 2.07 ms | 2.56 ms |
| Lucene.NET 4.8 | 5,660 | 7.8 | 200,012 → 199,996 | 1,182 → 587 | 19 → 13 | 2.12 ms | 2.12 ms |
| Lucene.NET 4.8 | 6,510 | 8.4 | 199,996 → 200,001 | 1,223 → 649 | 22 → 13 | 787 µs | 1.13 ms |
| Lucene.NET 4.8 | 7,316 | 9.1 | 200,001 → 200,031 | 1,254 → 623 | 16 → 8 | 1.30 ms | 1.30 ms |
| Lucene.NET 4.8 | 8,118 | 9.9 | 200,031 → 200,026 | 1,212 → 611 | 19 → 12 | 1.18 ms | 1.35 ms |
| Lucene.NET 4.8 | 8,866 | 10.5 | 200,026 → 200,044 | 1,173 → 580 | 25 → 9 | 1.57 ms | 1.57 ms |
| Lucene.NET 4.8 | 9,816 | 11.3 | 200,044 → 200,046 | 1,316 → 767 | 23 → 15 | 1.91 ms | 1.91 ms |
| Lucene.NET 4.8 | 10,808 | 12.0 | 200,046 → 200,031 | 1,507 → 765 | 26 → 9 | 1.52 ms | 1.52 ms |
| Lucene.NET 4.8 | 11,569 | 12.7 | 200,031 → 200,010 | 1,346 → 605 | 21 → 13 | 1.38 ms | 1.38 ms |
| Lucene.NET 4.8 | 12,342 | 13.5 | 200,010 → 200,004 | 1,197 → 611 | 19 → 12 | 1.56 ms | 1.56 ms |
| Lucene.NET 4.8 | 13,087 | 14.1 | 200,004 → 199,986 | 1,174 → 580 | 25 → 17 | 1.19 ms | 1.19 ms |
| Lucene.NET 4.8 | 13,952 | 14.9 | 199,986 → 199,996 | 1,230 → 667 | 16 → 7 | 479 µs | 1.67 ms |
| Lucene.NET 4.8 | 14,597 | 15.5 | 199,996 → 200,030 | 1,175 → 518 | 17 → 8 | 878 µs | 1.16 ms |
| Lucene.NET 4.8 | 15,256 | 16.2 | 200,030 → 200,006 | 1,011 → 500 | 18 → 10 | 2.04 ms | 2.04 ms |
| Lucene.NET 4.8 | 15,958 | 16.8 | 200,006 → 200,022 | 1,028 → 534 | 25 → 8 | 1.33 ms | 1.33 ms |
| Lucene.NET 4.8 | 16,949 | 17.7 | 200,022 → 200,052 | 1,266 → 755 | 21 → 4 | 4.97 ms | 4.97 ms |
| Lucene.NET 4.8 | 17,580 | 18.3 | 200,052 → 200,084 | 1,236 → 498 | 22 → 14 | 1.45 ms | 1.45 ms |
| Lucene.NET 4.8 | 18,236 | 19.0 | 200,084 → 200,079 | 1,004 → 516 | 20 → 11 | 705 µs | 5.10 ms |
| Lucene.NET 4.8 | 19,092 | 19.8 | 200,079 → 200,073 | 1,166 → 662 | 26 → 9 | 1.92 ms | 1.92 ms |
| Lucene.NET 4.8 | 19,913 | 20.4 | 200,073 → 200,095 | 1,305 → 661 | 24 → 7 | 857 µs | 1.72 ms |
| Lucene.NET 4.8 | 20,822 | 21.2 | 200,095 → 200,077 | 1,338 → 711 | 18 → 11 | 1.02 ms | 1.02 ms |
| Lucene.NET 4.8 | 21,454 | 21.8 | 200,077 → 200,056 | 1,199 → 509 | 14 → 6 | 1.82 ms | 1.82 ms |
| Lucene.NET 4.8 | 22,175 | 22.5 | 200,056 → 200,039 | 1,055 → 555 | 25 → 8 | 1.77 ms | 1.77 ms |
| Lucene.NET 4.8 | 23,062 | 23.3 | 200,039 → 200,051 | 1,216 → 689 | 25 → 8 | 879 µs | 8.83 ms |
| Lucene.NET 4.8 | 23,838 | 24.1 | 200,051 → 200,065 | 1,273 → 607 | 24 → 7 | 1.05 ms | 1.98 ms |
| Lucene.NET 4.8 | 24,554 | 24.8 | 200,065 → 200,062 | 1,164 → 575 | 12 → 4 | 867 µs | 2.06 ms |
| Lucene.NET 4.8 | 25,601 | 25.9 | 200,062 → 200,055 | 1,355 → 809 | 19 → 11 | 2.76 ms | 2.76 ms |
| Lucene.NET 4.8 | 26,595 | 27.0 | 200,055 → 200,065 | 1,552 → 781 | 19 → 12 | 2.52 ms | 2.52 ms |
| Lucene.NET 4.8 | 27,333 | 27.7 | 200,065 → 200,056 | 1,344 → 582 | 19 → 11 | 1.45 ms | 1.45 ms |
| Lucene.NET 4.8 | 27,949 | 28.4 | 200,056 → 200,057 | 1,033 → 471 | 14 → 6 | 914 µs | 914 µs |
| Lucene.NET 4.8 | 28,526 | 29.0 | 200,057 → 200,074 | 944 → 482 | 15 → 6 | 592 µs | 2.14 ms |
| Lucene.NET 4.8 | 29,300 | 29.9 | 200,074 → 200,025 | 1,063 → 592 | 23 → 15 | 2.02 ms | 2.02 ms |
| Lucene.NET 4.8 | 30,240 | 30.8 | 200,025 → 200,051 | 1,302 → 732 | 17 → 8 | 1.88 ms | 1.88 ms |
| Lucene.NET 4.8 | 30,867 | 31.4 | 200,051 → 200,047 | 1,208 → 497 | 15 → 7 | 2.36 ms | 2.36 ms |
| Lucene.NET 4.8 | 31,674 | 32.1 | 200,047 → 200,041 | 1,128 → 641 | 20 → 12 | 777 µs | 1.69 ms |
| Lucene.NET 4.8 | 32,352 | 32.8 | 200,041 → 200,010 | 1,150 → 516 | 21 → 13 | 1.96 ms | 1.96 ms |
| Lucene.NET 4.8 | 33,030 | 33.5 | 200,010 → 200,007 | 1,024 → 517 | 20 → 12 | 2.55 ms | 2.55 ms |
| Lucene.NET 4.8 | 33,695 | 34.3 | 200,007 → 200,006 | 1,035 → 528 | 16 → 9 | 1.52 ms | 1.52 ms |
| Lucene.NET 4.8 | 34,607 | 35.2 | 200,006 → 199,983 | 1,225 → 720 | 18 → 11 | 1.58 ms | 4.59 ms |
| Lucene.NET 4.8 | 35,382 | 35.9 | 199,983 → 199,966 | 1,278 → 591 | 19 → 11 | 2.82 ms | 2.82 ms |
| Lucene.NET 4.8 | 36,213 | 36.7 | 199,966 → 199,986 | 1,221 → 657 | 22 → 13 | 943 µs | 1.11 ms |
| Lucene.NET 4.8 | 37,046 | 37.4 | 199,986 → 199,981 | 1,272 → 633 | 23 → 14 | 824 µs | 824 µs |
| Lucene.NET 4.8 | 37,901 | 38.1 | 199,981 → 200,028 | 1,255 → 642 | 21 → 15 | 1.46 ms | 1.46 ms |
| Lucene.NET 4.8 | 38,732 | 38.9 | 200,028 → 200,067 | 1,277 → 653 | 20 → 12 | 848 µs | 2.34 ms |
| Lucene.NET 4.8 | 39,502 | 39.6 | 200,067 → 200,062 | 1,229 → 589 | 20 → 11 | 560 µs | 1.52 ms |
| Lucene.NET 4.8 | 40,326 | 40.5 | 200,062 → 200,080 | 1,237 → 654 | 22 → 15 | 2.14 ms | 2.14 ms |
| Lucene.NET 4.8 | 41,163 | 41.3 | 200,080 → 200,071 | 1,301 → 658 | 16 → 8 | 1.49 ms | 1.49 ms |
| Lucene.NET 4.8 | 41,810 | 41.9 | 200,071 → 200,065 | 1,143 → 508 | 22 → 14 | 2.20 ms | 2.20 ms |
| Lucene.NET 4.8 | 42,776 | 42.8 | 200,065 → 200,080 | 1,250 → 760 | 22 → 5 | 1.89 ms | 1.89 ms |
| Lucene.NET 4.8 | 43,747 | 43.7 | 200,080 → 200,072 | 1,485 → 743 | 26 → 17 | 1.87 ms | 1.87 ms |
| Lucene.NET 4.8 | 44,565 | 44.5 | 200,072 → 200,102 | 1,351 → 631 | 22 → 5 | 1.79 ms | 1.79 ms |
| Lucene.NET 4.8 | 45,346 | 45.2 | 200,102 → 200,101 | 1,221 → 610 | 16 → 8 | 677 µs | 2.14 ms |
| Lucene.NET 4.8 | 46,278 | 46.0 | 200,101 → 200,103 | 1,301 → 713 | 20 → 12 | 971 µs | 1.94 ms |

(first 60 of 142 shown)

### Merges

| Engine | How measured | Merges | Per 1,000 operations | Documents written by merges | Write amplification (per operation) | Merge time, total | Mean per merge | One merge: p50 / p95 / max | Note |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| SearchEngine.Sharp | exact | 31,969 | 266 | 834,892 | 7.0× | 1.50 s | 47 µs | not exposed | 31969 background, 0 inside the write call |
| Lucene.NET 4.8 | exact (merge scheduler hook) | 10,655 | 89 | 32,090,383 | 267.4× | 153.11 s | 14.37 ms | 3.12 ms / 10.86 ms / 1.50 s | background merge threads |
| TantivyDotNet 1.0.0-rc.2 | inferred | 4,406 | 110 | 0 | – | – | – | not exposed | Tantivy exposes no merge hook: this counts the samples at which the segment count fell, a lower bound |

![merges over the run](lifecycle-main-merges.png)

Cumulative merges by operation number (Sharp and Lucene exact, Tantivy only as falls of the segment count, a lower bound).

### Memory and GC

| Engine | RSS before | Peak RSS (growth) | Managed allocations | GC pauses | gen0 / gen2 | Allocations per operation |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 234 MiB | 356 MiB (+122) | 1,509 MiB | 799 ms | 11 / 0 | 12.9 KiB |
| Lucene.NET 4.8 | 297 MiB | 460 MiB (+163) | 224,021 MiB | 12635 ms | 1750 / 13 | 1911.6 KiB |
| TantivyDotNet 1.0.0-rc.2 | 160 MiB | 332 MiB (+172) | 416 MiB | 10 ms | 3 / 0 | 10.6 KiB |

### Verification against the model

| Engine | Visibility errors | Id errors | Mismatches vs the model | Live documents (model / engine) | Latest-version tokens | Superseded tokens | Deleted tokens | Periodic checks |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 0 | 0 | **0** | 199,950 / 199,950 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |
| Lucene.NET 4.8 | 0 | 0 | **0** | 199,950 / 199,950 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |
| TantivyDotNet 1.0.0-rc.2 | 0 | 0 | **0** | 200,078 / 200,078 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |

Id sets compared with the model at the end of the run (missing + extra ids; all must be 0):

| Engine | lcdoc | lcver | freshdoc | term_common | term_final | report_and_pdf | prefix_rep |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 199,950 / 199,950 | 86,270 / 86,270 | 23,352 / 23,352 | 25,109 / 25,109 | 2,682 / 2,682 | 112 / 112 | 1,851 / 1,851 |
| Lucene.NET 4.8 | 199,950 / 199,950 | 86,270 / 86,270 | 23,352 / 23,352 | 25,109 / 25,109 | 2,682 / 2,682 | 112 / 112 | 1,851 / 1,851 |
| TantivyDotNet 1.0.0-rc.2 | 200,078 / 200,078 | 28,859 / 28,859 | 7,860 / 7,860 | 22,447 / 22,447 | 2,644 / 2,644 | 76 / 76 | 1,847 / 1,847 |

After 120,000 operations the sorted id lists of the 7 result sets hash identically in SearchEngine.Sharp, Lucene.NET 4.8: **yes**.

## Configuration `paced`: n = 50,000, mix `add:20,update:60,delete:20`, 90% of updates and deletions on original documents

Operations executed (SearchEngine.Sharp: 30,000 operations, Lucene.NET 4.8: 30,000 operations, TantivyDotNet 1.0.0-rc.2: 30,000 operations). Updates and deletions target an original document that no operation has touched yet (the large first segment) with probability 0.90, otherwise a live document among the last 2,000 writes. Paced at 100 calls per second with one reader thread. Where engines ran different numbers of operations the shorter run is a prefix of the longer one (same seed).

### Latency by operation type

| Engine | Operation | Count | Mean | p50 | p95 | p99 | p99.9 | Max | Total time |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | add | 6,010 | 50 µs | 34 µs | 73 µs | 97 µs | 1.18 ms | 61.60 ms | 0.30 s |
| SearchEngine.Sharp | update | 18,017 | 40 µs | 36 µs | 76 µs | 97 µs | 227 µs | 6.37 ms | 0.72 s |
| SearchEngine.Sharp | delete | 5,973 | 19 µs | 16 µs | 33 µs | 49 µs | 189 µs | 2.90 ms | 0.11 s |
| **SearchEngine.Sharp** | **all** | 30,000 | 38 µs | 30 µs | 72 µs | 94 µs | 314 µs | 61.60 ms | 300.0 s elapsed |
| Lucene.NET 4.8 | add | 6,010 | 849 µs | 691 µs | 1.55 ms | 4.46 ms | 9.38 ms | 13.16 ms | 5.10 s |
| Lucene.NET 4.8 | update | 18,017 | 963 µs | 783 µs | 1.74 ms | 6.13 ms | 9.99 ms | 24.46 ms | 17.35 s |
| Lucene.NET 4.8 | delete | 5,973 | 299 µs | 257 µs | 461 µs | 915 µs | 6.81 ms | 9.40 ms | 1.78 s |
| **Lucene.NET 4.8** | **all** | 30,000 | 808 µs | 702 µs | 1.61 ms | 4.53 ms | 9.59 ms | 24.46 ms | 300.0 s elapsed |
| TantivyDotNet 1.0.0-rc.2 | add | 6,010 | 8.79 ms | 8.43 ms | 12.96 ms | 17.29 ms | 111 ms | 113 ms | 52.83 s |
| TantivyDotNet 1.0.0-rc.2 | update | 18,017 | 9.17 ms | 8.50 ms | 13.39 ms | 21.13 ms | 111 ms | 119 ms | 165.23 s |
| TantivyDotNet 1.0.0-rc.2 | delete | 5,973 | 1.63 ms | 1.03 ms | 1.62 ms | 3.66 ms | 101 ms | 102 ms | 9.71 s |
| **TantivyDotNet 1.0.0-rc.2** | **all** | 30,000 | 7.59 ms | 6.18 ms | 13.03 ms | 19.11 ms | 111 ms | 119 ms | 300.0 s elapsed |

### Throughput and slow calls

*Timed* counts only the measured calls (change + visibility + probe). *Elapsed* also holds the untimed validation after every call (model update, probes of the latest and superseded versions, a layout read), which is heavier than the change itself for SearchEngine.Sharp, so the elapsed rate understates every engine and Sharp most. Paced runs are limited by their rate.

| Engine | Operations | Timed | Operations/s, timed | Elapsed | Operations/s, elapsed | Calls >10 ms / >100 ms / >1 s | Slowest 1% of calls, share of timed |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 30,000 | 1.14 s | 26,376 | 300.0 s | 100 | 1 / 0 / 0 | 12% |
| Lucene.NET 4.8 | 30,000 | 24.24 s | 1,238 | 300.0 s | 100 | 23 / 0 / 0 | 9% |
| TantivyDotNet 1.0.0-rc.2 | 30,000 | 227.77 s | 132 | 300.0 s | 100 | 8638 / 135 / 0 | 9% |

![latency of every call, coloured by operation](lifecycle-paced-latency.png)

Every call, by operation number, on a log scale: green additions, amber updates, red deletions. Vertical lines mark the moments when a different segment became the largest one (the original segment merged or rewritten).

### Layout, dead documents and the largest segment

Document counts are physical (dead documents included). *Dead* are documents deleted or replaced but still stored until a merge drops them; *largest* is the biggest segment.

| Engine | Segments start → end → settled | Dead documents at the end | Dead in the largest segment (end) | Peak dead in the largest segment | Largest segment: start → end | Times the largest segment was replaced |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 1 → 14 → 14 | 6,999 | 6,637 (19.0%) | 30.0% | 50,000 → 35,000 | 1 |
| Lucene.NET 4.8 | 1 → 14 → 14 | 34 | 34 (0.1%) | 0.1% | 50,000 → 50,040 | 1360 |
| TantivyDotNet 1.0.0-rc.2 | 1 → 7 → 7 | 21,742 | 21,637 (43.3%) | 43.2% | 50,000 → 50,000 | 0 |

![segments and dead documents over the run](lifecycle-paced-layout.png)

Top of each panel: dead documents in the whole index (line) and in the largest segment (dashed), and the segment count (grey, right axis). Bottom: the share of dead documents in the largest segment, with the 30% line at which SearchEngine.Sharp rewrites a segment (`MergePolicy.DeadRatio`). Red vertical lines: the largest segment was replaced.

#### When the largest segment was replaced

The call during which the change was first observed (the layout is read after every call). For Sharp and Tantivy merges run in the background, so the call in which a replacement shows up is usually not slow; the "around" column is the slowest call among the three before and after it. Lucene merges are also in the background; its merge durations are in the merges table.

| Engine | Operation # | Seconds into the run | Largest segment before → after (documents) | Dead in it before → after | Segments before → after | That call | Slowest call within ±3 |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 20,798 | 208.0 | 50,000 → 35,000 | 15,001 → 2 | 8 → 8 | 18 µs | 118 µs |
| Lucene.NET 4.8 | 76 | 0.8 | 50,000 → 50,001 | 50 → 47 | 10 → 6 | 18.04 ms | 18.04 ms |
| Lucene.NET 4.8 | 124 | 1.2 | 50,001 → 50,002 | 84 → 36 | 19 → 11 | 1.16 ms | 2.28 ms |
| Lucene.NET 4.8 | 158 | 1.6 | 50,002 → 49,994 | 61 → 28 | 17 → 9 | 1.39 ms | 2.34 ms |
| Lucene.NET 4.8 | 210 | 2.1 | 49,994 → 49,992 | 67 → 41 | 18 → 10 | 2.74 ms | 2.74 ms |
| Lucene.NET 4.8 | 251 | 2.5 | 49,992 → 49,996 | 75 → 35 | 16 → 8 | 1.45 ms | 2.24 ms |
| Lucene.NET 4.8 | 300 | 3.0 | 49,996 → 49,996 | 72 → 37 | 13 → 5 | 1.50 ms | 2.93 ms |
| Lucene.NET 4.8 | 353 | 3.5 | 49,996 → 50,001 | 78 → 38 | 17 → 9 | 1.16 ms | 1.85 ms |
| Lucene.NET 4.8 | 394 | 3.9 | 50,001 → 49,998 | 69 → 31 | 14 → 6 | 1.21 ms | 1.51 ms |
| Lucene.NET 4.8 | 424 | 4.2 | 49,998 → 49,999 | 56 → 23 | 15 → 7 | 1.27 ms | 1.56 ms |
| Lucene.NET 4.8 | 449 | 4.5 | 49,999 → 49,991 | 45 → 19 | 12 → 4 | 856 µs | 2.06 ms |
| Lucene.NET 4.8 | 473 | 4.7 | 49,991 → 49,994 | 38 → 15 | 16 → 7 | 559 µs | 1.95 ms |
| Lucene.NET 4.8 | 492 | 4.9 | 49,994 → 49,996 | 29 → 14 | 18 → 10 | 2.33 ms | 3.04 ms |
| Lucene.NET 4.8 | 509 | 5.1 | 49,996 → 49,991 | 25 → 12 | 14 → 5 | 441 µs | 998 µs |
| Lucene.NET 4.8 | 535 | 5.3 | 49,991 → 49,986 | 34 → 12 | 13 → 5 | 907 µs | 1.03 ms |
| Lucene.NET 4.8 | 560 | 5.6 | 49,986 → 49,986 | 31 → 14 | 17 → 9 | 811 µs | 1.76 ms |
| Lucene.NET 4.8 | 578 | 5.8 | 49,986 → 49,989 | 28 → 14 | 16 → 8 | 1.10 ms | 1.84 ms |
| Lucene.NET 4.8 | 596 | 6.0 | 49,989 → 49,991 | 26 → 10 | 14 → 6 | 804 µs | 808 µs |
| Lucene.NET 4.8 | 615 | 6.1 | 49,991 → 49,992 | 26 → 10 | 20 → 3 | 1.07 ms | 2.18 ms |
| Lucene.NET 4.8 | 637 | 6.4 | 49,992 → 49,994 | 27 → 12 | 13 → 4 | 495 µs | 1.73 ms |
| Lucene.NET 4.8 | 656 | 6.6 | 49,994 → 49,996 | 28 → 12 | 19 → 11 | 736 µs | 1.13 ms |
| Lucene.NET 4.8 | 668 | 6.7 | 49,996 → 49,993 | 21 → 10 | 17 → 9 | 850 µs | 1.48 ms |
| Lucene.NET 4.8 | 686 | 6.9 | 49,993 → 49,990 | 23 → 12 | 15 → 7 | 641 µs | 1.15 ms |
| Lucene.NET 4.8 | 702 | 7.0 | 49,990 → 49,994 | 24 → 10 | 19 → 11 | 10.92 ms | 10.92 ms |
| Lucene.NET 4.8 | 718 | 7.2 | 49,994 → 49,993 | 23 → 14 | 13 → 5 | 723 µs | 723 µs |
| Lucene.NET 4.8 | 738 | 7.4 | 49,993 → 49,995 | 27 → 11 | 20 → 3 | 735 µs | 1.78 ms |
| Lucene.NET 4.8 | 760 | 7.6 | 49,995 → 49,994 | 30 → 12 | 16 → 8 | 996 µs | 1.37 ms |
| Lucene.NET 4.8 | 778 | 7.8 | 49,994 → 49,989 | 27 → 13 | 12 → 4 | 629 µs | 4.07 ms |
| Lucene.NET 4.8 | 800 | 8.0 | 49,989 → 49,987 | 30 → 11 | 13 → 5 | 910 µs | 2.55 ms |
| Lucene.NET 4.8 | 823 | 8.2 | 49,987 → 49,991 | 27 → 14 | 13 → 4 | 338 µs | 658 µs |
| Lucene.NET 4.8 | 849 | 8.5 | 49,991 → 49,989 | 34 → 15 | 14 → 6 | 765 µs | 765 µs |
| Lucene.NET 4.8 | 872 | 8.7 | 49,989 → 49,990 | 30 → 14 | 17 → 9 | 812 µs | 1.29 ms |
| Lucene.NET 4.8 | 891 | 8.9 | 49,990 → 49,993 | 28 → 14 | 17 → 8 | 2.41 ms | 2.41 ms |
| Lucene.NET 4.8 | 911 | 9.1 | 49,993 → 49,995 | 28 → 13 | 17 → 9 | 916 µs | 1.43 ms |
| Lucene.NET 4.8 | 929 | 9.3 | 49,995 → 50,000 | 27 → 14 | 13 → 5 | 616 µs | 1.36 ms |
| Lucene.NET 4.8 | 950 | 9.5 | 50,000 → 49,997 | 30 → 10 | 12 → 4 | 608 µs | 1.46 ms |
| Lucene.NET 4.8 | 971 | 9.7 | 49,997 → 49,998 | 24 → 8 | 20 → 3 | 681 µs | 1.43 ms |
| Lucene.NET 4.8 | 994 | 9.9 | 49,998 → 49,999 | 25 → 9 | 11 → 3 | 593 µs | 1.47 ms |
| Lucene.NET 4.8 | 1,013 | 10.1 | 49,999 → 50,002 | 25 → 11 | 12 → 4 | 687 µs | 2.05 ms |
| Lucene.NET 4.8 | 1,037 | 10.4 | 50,002 → 50,006 | 28 → 15 | 13 → 5 | 640 µs | 1.34 ms |
| Lucene.NET 4.8 | 1,062 | 10.6 | 50,006 → 50,003 | 35 → 14 | 13 → 5 | 499 µs | 1.27 ms |
| Lucene.NET 4.8 | 1,086 | 10.9 | 50,003 → 50,002 | 32 → 14 | 14 → 6 | 684 µs | 761 µs |
| Lucene.NET 4.8 | 1,108 | 11.1 | 50,002 → 50,003 | 30 → 14 | 13 → 4 | 363 µs | 1.45 ms |
| Lucene.NET 4.8 | 1,133 | 11.3 | 50,003 → 49,999 | 36 → 15 | 12 → 4 | 717 µs | 1.33 ms |
| Lucene.NET 4.8 | 1,152 | 11.5 | 49,999 → 49,998 | 30 → 12 | 19 → 11 | 587 µs | 737 µs |
| Lucene.NET 4.8 | 1,164 | 11.6 | 49,998 → 49,996 | 22 → 12 | 18 → 9 | 404 µs | 960 µs |
| Lucene.NET 4.8 | 1,181 | 11.8 | 49,996 → 49,989 | 27 → 12 | 18 → 10 | 1.54 ms | 1.54 ms |
| Lucene.NET 4.8 | 1,194 | 11.9 | 49,989 → 49,986 | 22 → 11 | 13 → 5 | 700 µs | 1.70 ms |
| Lucene.NET 4.8 | 1,214 | 12.1 | 49,986 → 49,989 | 26 → 12 | 12 → 4 | 611 µs | 1.50 ms |
| Lucene.NET 4.8 | 1,235 | 12.3 | 49,989 → 49,988 | 30 → 12 | 12 → 4 | 622 µs | 1.51 ms |
| Lucene.NET 4.8 | 1,256 | 12.6 | 49,988 → 49,989 | 26 → 10 | 12 → 4 | 908 µs | 1.64 ms |
| Lucene.NET 4.8 | 1,275 | 12.7 | 49,989 → 49,991 | 25 → 10 | 12 → 4 | 897 µs | 1.79 ms |
| Lucene.NET 4.8 | 1,295 | 12.9 | 49,991 → 49,996 | 24 → 12 | 12 → 4 | 662 µs | 1.53 ms |
| Lucene.NET 4.8 | 1,315 | 13.1 | 49,996 → 49,996 | 27 → 10 | 12 → 4 | 838 µs | 1.31 ms |
| Lucene.NET 4.8 | 1,336 | 13.4 | 49,996 → 49,999 | 24 → 10 | 19 → 11 | 904 µs | 1.08 ms |
| Lucene.NET 4.8 | 1,349 | 13.5 | 49,999 → 49,999 | 20 → 12 | 19 → 11 | 700 µs | 833 µs |
| Lucene.NET 4.8 | 1,362 | 13.6 | 49,999 → 49,997 | 21 → 11 | 19 → 11 | 1.24 ms | 1.24 ms |
| Lucene.NET 4.8 | 1,375 | 13.7 | 49,997 → 49,996 | 20 → 11 | 20 → 2 | 617 µs | 1.80 ms |
| Lucene.NET 4.8 | 1,396 | 14.0 | 49,996 → 49,997 | 26 → 10 | 18 → 10 | 1.33 ms | 1.33 ms |
| Lucene.NET 4.8 | 1,412 | 14.1 | 49,997 → 49,996 | 22 → 13 | 13 → 5 | 716 µs | 1.79 ms |

(first 60 of 1361 shown)

### Merges

| Engine | How measured | Merges | Per 1,000 operations | Documents written by merges | Write amplification (per operation) | Merge time, total | Mean per merge | One merge: p50 / p95 / max | Note |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| SearchEngine.Sharp | exact | 8,005 | 267 | 187,060 | 6.2× | 0.38 s | 48 µs | not exposed | 8005 background, 0 inside the write call |
| Lucene.NET 4.8 | exact (merge scheduler hook) | 2,667 | 89 | 68,088,037 | 2269.6× | 226.16 s | 84.80 ms | 124 ms / 197 ms / 647 ms | background merge threads |
| TantivyDotNet 1.0.0-rc.2 | inferred | 3,409 | 114 | 0 | – | – | – | not exposed | Tantivy exposes no merge hook: this counts the samples at which the segment count fell, a lower bound |

![merges over the run](lifecycle-paced-merges.png)

Cumulative merges by operation number (Sharp and Lucene exact, Tantivy only as falls of the segment count, a lower bound).

### Memory and GC

| Engine | RSS before | Peak RSS (growth) | Managed allocations | GC pauses | gen0 / gen2 | Allocations per operation |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 94 MiB | 231 MiB (+137) | 587 MiB | 204 ms | 5 / 1 | 20.1 KiB |
| Lucene.NET 4.8 | 170 MiB | 253 MiB (+83) | 233,920 MiB | 11542 ms | 1819 / 0 | 7984.5 KiB |
| TantivyDotNet 1.0.0-rc.2 | 89 MiB | 288 MiB (+199) | 469 MiB | 10 ms | 3 / 0 | 16.0 KiB |

### Search during the lifecycle (paced reader)

One reader thread cycles `final`, `report AND pdf` and `rep*` (counts), 1 ms apart. Each query is tagged when it starts: a background merge running (where observable) and, after the run, whether it overlapped a write call over 10 ms.

| Engine | Writes/s reached | Queries | All: p50 / p99 / max | During a background merge: n, p50 / p99 / max | No merge running: p50 / p99 | Overlapping a write over 10 ms: n, p50 / max | Writer p50 / p99 / max |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 100 | 256,859 | 24 µs / 69 µs / 71.23 ms | 226, 24 µs / 428 µs / 71.23 ms | 24 µs / 69 µs | 53, 22 µs / 44 µs | 30 µs / 94 µs / 61.60 ms |
| Lucene.NET 4.8 | 100 | 229,964 | 103 µs / 377 µs / 14.48 ms | 169,442, 111 µs / 417 µs / 14.48 ms | 83 µs / 238 µs | 123, 148 µs / 9.67 ms | 702 µs / 4.53 ms / 24.46 ms |
| TantivyDotNet 1.0.0-rc.2 | 100 | 220,748 | 83 µs / 813 µs / 12.13 ms | not observable | – | 88,412, 83 µs / 12.13 ms | 6.18 ms / 19.11 ms / 119 ms |

![reader latency over time](lifecycle-paced-reader.png)

Every reader query over time; red points ran while a background merge was running, black crosses overlapped a write call over 10 ms, vertical lines mark the replacement of the largest segment.

### Verification against the model

| Engine | Visibility errors | Id errors | Mismatches vs the model | Live documents (model / engine) | Latest-version tokens | Superseded tokens | Deleted tokens | Periodic checks |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 0 | 0 | **0** | 50,037 / 50,037 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |
| Lucene.NET 4.8 | 0 | 0 | **0** | 50,037 / 50,037 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |
| TantivyDotNet 1.0.0-rc.2 | 0 | 0 | **0** | 50,037 / 50,037 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |

Id sets compared with the model at the end of the run (missing + extra ids; all must be 0):

| Engine | lcdoc | lcver | freshdoc | term_common | term_final | report_and_pdf | prefix_rep |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 50,037 / 50,037 | 21,674 / 21,674 | 5,848 / 5,848 | 6,271 / 6,271 | 666 / 666 | 34 / 34 | 468 / 468 |
| Lucene.NET 4.8 | 50,037 / 50,037 | 21,674 / 21,674 | 5,848 / 5,848 | 6,271 / 6,271 | 666 / 666 | 34 / 34 | 468 / 468 |
| TantivyDotNet 1.0.0-rc.2 | 50,037 / 50,037 | 21,674 / 21,674 | 5,848 / 5,848 | 6,271 / 6,271 | 666 / 666 | 34 / 34 | 468 / 468 |

After 30,000 operations the sorted id lists of the 7 result sets hash identically in SearchEngine.Sharp, Lucene.NET 4.8, TantivyDotNet 1.0.0-rc.2: **yes**.

## Configuration `small`: n = 50,000, mix `add:20,update:60,delete:20`, 90% of updates and deletions on original documents

Operations executed (SearchEngine.Sharp: 60,000 operations, Lucene.NET 4.8: 60,000 operations, TantivyDotNet 1.0.0-rc.2: 60,000 operations). Updates and deletions target an original document that no operation has touched yet (the large first segment) with probability 0.90, otherwise a live document among the last 2,000 writes. Writer as fast as it goes. Where engines ran different numbers of operations the shorter run is a prefix of the longer one (same seed).

### Latency by operation type

| Engine | Operation | Count | Mean | p50 | p95 | p99 | p99.9 | Max | Total time |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | add | 12,019 | 28 µs | 19 µs | 56 µs | 90 µs | 201 µs | 48.88 ms | 0.33 s |
| SearchEngine.Sharp | update | 35,938 | 26 µs | 19 µs | 58 µs | 92 µs | 237 µs | 77.91 ms | 0.94 s |
| SearchEngine.Sharp | delete | 12,043 | 10 µs | 7.5 µs | 20 µs | 48 µs | 178 µs | 2.46 ms | 0.12 s |
| **SearchEngine.Sharp** | **all** | 60,000 | 23 µs | 16 µs | 53 µs | 88 µs | 231 µs | 77.91 ms | 5.0 s elapsed |
| Lucene.NET 4.8 | add | 12,019 | 685 µs | 518 µs | 1.29 ms | 6.13 ms | 9.43 ms | 20.26 ms | 8.23 s |
| Lucene.NET 4.8 | update | 35,938 | 796 µs | 615 µs | 1.48 ms | 6.33 ms | 10.72 ms | 43.31 ms | 28.60 s |
| Lucene.NET 4.8 | delete | 12,043 | 258 µs | 202 µs | 462 µs | 919 µs | 7.91 ms | 9.90 ms | 3.11 s |
| **Lucene.NET 4.8** | **all** | 60,000 | 666 µs | 538 µs | 1.36 ms | 5.15 ms | 10.20 ms | 43.31 ms | 51.6 s elapsed |
| TantivyDotNet 1.0.0-rc.2 | add | 12,019 | 8.62 ms | 8.59 ms | 12.21 ms | 17.06 ms | 111 ms | 141 ms | 103.65 s |
| TantivyDotNet 1.0.0-rc.2 | update | 35,938 | 9.00 ms | 8.80 ms | 12.65 ms | 20.19 ms | 111 ms | 119 ms | 323.27 s |
| TantivyDotNet 1.0.0-rc.2 | delete | 12,043 | 2.02 ms | 1.06 ms | 1.62 ms | 5.21 ms | 102 ms | 103 ms | 24.33 s |
| **TantivyDotNet 1.0.0-rc.2** | **all** | 60,000 | 7.52 ms | 8.02 ms | 12.18 ms | 19.13 ms | 111 ms | 141 ms | 478.0 s elapsed |

### Throughput and slow calls

*Timed* counts only the measured calls (change + visibility + probe). *Elapsed* also holds the untimed validation after every call (model update, probes of the latest and superseded versions, a layout read), which is heavier than the change itself for SearchEngine.Sharp, so the elapsed rate understates every engine and Sharp most. Paced runs are limited by their rate.

| Engine | Operations | Timed | Operations/s, timed | Elapsed | Operations/s, elapsed | Calls >10 ms / >100 ms / >1 s | Slowest 1% of calls, share of timed |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 60,000 | 1.40 s | 42,969 | 5.0 s | 11,916 | 2 / 0 / 0 | 17% |
| Lucene.NET 4.8 | 60,000 | 39.94 s | 1,502 | 51.6 s | 1,162 | 71 / 0 / 0 | 12% |
| TantivyDotNet 1.0.0-rc.2 | 60,000 | 451.26 s | 133 | 478.0 s | 126 | 11609 / 447 / 0 | 11% |

![latency of every call, coloured by operation](lifecycle-small-latency.png)

Every call, by operation number, on a log scale: green additions, amber updates, red deletions. Vertical lines mark the moments when a different segment became the largest one (the original segment merged or rewritten).

### Layout, dead documents and the largest segment

Document counts are physical (dead documents included). *Dead* are documents deleted or replaced but still stored until a merge drops them; *largest* is the biggest segment.

| Engine | Segments start → end → settled | Dead documents at the end | Dead in the largest segment (end) | Peak dead in the largest segment | Largest segment: start → end | Times the largest segment was replaced |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 1 → 16 → 16 | 2,184 | 88 (0.6%) | 30.1% | 50,000 → 14,879 | 4 |
| Lucene.NET 4.8 | 1 → 18 → 18 | 522 | 513 (1.0%) | 1.3% | 50,000 → 49,984 | 225 |
| TantivyDotNet 1.0.0-rc.2 | 1 → 11 → 4 | 10,074 | 10,074 (20.1%) | 66.2% | 50,000 → 50,111 | 1 |

![segments and dead documents over the run](lifecycle-small-layout.png)

Top of each panel: dead documents in the whole index (line) and in the largest segment (dashed), and the segment count (grey, right axis). Bottom: the share of dead documents in the largest segment, with the 30% line at which SearchEngine.Sharp rewrites a segment (`MergePolicy.DeadRatio`). Red vertical lines: the largest segment was replaced.

#### When the largest segment was replaced

The call during which the change was first observed (the layout is read after every call). For Sharp and Tantivy merges run in the background, so the call in which a replacement shows up is usually not slow; the "around" column is the slowest call among the three before and after it. Lucene merges are also in the background; its merge durations are in the merges table.

| Engine | Operation # | Seconds into the run | Largest segment before → after (documents) | Dead in it before → after | Segments before → after | That call | Slowest call within ±3 |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 20,935 | 2.3 | 50,000 → 34,999 | 15,108 → 108 | 44 → 26 | 12 µs | 25 µs |
| SearchEngine.Sharp | 35,548 | 3.5 | 34,999 → 24,499 | 10,603 → 104 | 33 → 24 | 7.9 µs | 73 µs |
| SearchEngine.Sharp | 45,739 | 4.2 | 24,499 → 17,146 | 7,397 → 44 | 13 → 13 | 16 µs | 21 µs |
| SearchEngine.Sharp | 52,899 | 4.6 | 17,146 → 14,879 | 5,185 → 88 | 11 → 11 | 5.4 µs | 38 µs |
| Lucene.NET 4.8 | 328 | 0.7 | 50,000 → 50,001 | 234 → 232 | 17 → 6 | 1.89 ms | 43.31 ms |
| Lucene.NET 4.8 | 526 | 1.1 | 50,001 → 49,997 | 380 → 157 | 15 → 6 | 614 µs | 1.35 ms |
| Lucene.NET 4.8 | 801 | 1.6 | 49,997 → 49,987 | 360 → 212 | 23 → 15 | 1.90 ms | 1.90 ms |
| Lucene.NET 4.8 | 1,096 | 2.2 | 49,987 → 49,991 | 434 → 224 | 23 → 5 | 752 µs | 8.43 ms |
| Lucene.NET 4.8 | 1,340 | 2.6 | 49,991 → 50,003 | 415 → 195 | 12 → 4 | 2.01 ms | 2.01 ms |
| Lucene.NET 4.8 | 1,581 | 3.2 | 50,003 → 49,997 | 375 → 179 | 19 → 11 | 1.76 ms | 1.76 ms |
| Lucene.NET 4.8 | 1,899 | 3.8 | 49,997 → 50,007 | 429 → 256 | 18 → 10 | 3.11 ms | 3.11 ms |
| Lucene.NET 4.8 | 2,113 | 4.4 | 50,007 → 50,010 | 428 → 175 | 17 → 9 | 22.27 ms | 22.27 ms |
| Lucene.NET 4.8 | 2,261 | 4.6 | 50,010 → 50,004 | 289 → 115 | 14 → 6 | 1.78 ms | 1.78 ms |
| Lucene.NET 4.8 | 2,457 | 4.8 | 50,004 → 50,010 | 268 → 149 | 15 → 7 | 675 µs | 1.21 ms |
| Lucene.NET 4.8 | 2,681 | 5.0 | 50,010 → 50,013 | 323 → 174 | 21 → 4 | 1.13 ms | 1.23 ms |
| Lucene.NET 4.8 | 2,864 | 5.2 | 50,013 → 50,019 | 322 → 143 | 15 → 6 | 380 µs | 815 µs |
| Lucene.NET 4.8 | 3,067 | 5.4 | 50,019 → 50,015 | 306 → 159 | 17 → 8 | 475 µs | 1.29 ms |
| Lucene.NET 4.8 | 3,231 | 5.5 | 50,015 → 50,017 | 289 → 130 | 18 → 10 | 1.91 ms | 1.91 ms |
| Lucene.NET 4.8 | 3,437 | 5.7 | 50,017 → 50,022 | 289 → 159 | 21 → 4 | 1.06 ms | 1.53 ms |
| Lucene.NET 4.8 | 3,706 | 6.0 | 50,022 → 50,027 | 371 → 207 | 13 → 6 | 898 µs | 898 µs |
| Lucene.NET 4.8 | 3,953 | 6.1 | 50,027 → 50,020 | 409 → 198 | 14 → 5 | 438 µs | 737 µs |
| Lucene.NET 4.8 | 4,184 | 6.3 | 50,020 → 50,008 | 368 → 172 | 18 → 9 | 504 µs | 807 µs |
| Lucene.NET 4.8 | 4,379 | 6.5 | 50,008 → 50,014 | 332 → 160 | 13 → 5 | 1.27 ms | 1.27 ms |
| Lucene.NET 4.8 | 4,597 | 6.7 | 50,014 → 50,012 | 319 → 159 | 19 → 2 | 417 µs | 8.66 ms |
| Lucene.NET 4.8 | 4,839 | 6.9 | 50,012 → 50,021 | 360 → 197 | 19 → 11 | 1.00 ms | 1.00 ms |
| Lucene.NET 4.8 | 5,024 | 7.0 | 50,021 → 50,003 | 343 → 148 | 22 → 5 | 1.04 ms | 1.17 ms |
| Lucene.NET 4.8 | 5,231 | 7.2 | 50,003 → 50,003 | 308 → 157 | 18 → 10 | 1.22 ms | 1.22 ms |
| Lucene.NET 4.8 | 5,455 | 7.4 | 50,003 → 50,008 | 335 → 180 | 21 → 13 | 849 µs | 1.08 ms |
| Lucene.NET 4.8 | 5,677 | 7.5 | 50,008 → 50,006 | 355 → 174 | 14 → 6 | 1.74 ms | 1.74 ms |
| Lucene.NET 4.8 | 5,962 | 7.7 | 50,006 → 49,997 | 392 → 217 | 20 → 13 | 632 µs | 770 µs |
| Lucene.NET 4.8 | 6,195 | 7.9 | 49,997 → 50,007 | 404 → 186 | 20 → 12 | 798 µs | 945 µs |
| Lucene.NET 4.8 | 6,489 | 8.1 | 50,007 → 50,012 | 406 → 216 | 16 → 7 | 279 µs | 555 µs |
| Lucene.NET 4.8 | 6,727 | 8.2 | 50,012 → 50,034 | 408 → 193 | 17 → 9 | 581 µs | 820 µs |
| Lucene.NET 4.8 | 7,033 | 8.4 | 50,034 → 50,021 | 429 → 237 | 15 → 7 | 734 µs | 867 µs |
| Lucene.NET 4.8 | 7,364 | 8.6 | 50,021 → 50,021 | 492 → 254 | 20 → 12 | 948 µs | 1.20 ms |
| Lucene.NET 4.8 | 7,677 | 8.9 | 50,021 → 50,031 | 488 → 230 | 21 → 13 | 945 µs | 1.18 ms |
| Lucene.NET 4.8 | 7,886 | 9.1 | 50,031 → 50,049 | 391 → 162 | 15 → 7 | 493 µs | 1.00 ms |
| Lucene.NET 4.8 | 8,055 | 9.2 | 50,049 → 50,046 | 292 → 128 | 15 → 7 | 921 µs | 921 µs |
| Lucene.NET 4.8 | 8,216 | 9.4 | 50,046 → 50,040 | 251 → 120 | 19 → 11 | 1.12 ms | 1.12 ms |
| Lucene.NET 4.8 | 8,377 | 9.5 | 50,040 → 50,046 | 241 → 123 | 13 → 4 | 387 µs | 1.34 ms |
| Lucene.NET 4.8 | 8,591 | 9.8 | 50,046 → 50,049 | 296 → 166 | 20 → 12 | 883 µs | 1.82 ms |
| Lucene.NET 4.8 | 8,831 | 10.0 | 50,049 → 50,054 | 359 → 187 | 15 → 7 | 1.12 ms | 1.12 ms |
| Lucene.NET 4.8 | 9,064 | 10.2 | 50,054 → 50,045 | 361 → 175 | 20 → 12 | 756 µs | 1.42 ms |
| Lucene.NET 4.8 | 9,299 | 10.4 | 50,045 → 50,059 | 364 → 184 | 18 → 10 | 1.15 ms | 1.15 ms |
| Lucene.NET 4.8 | 9,506 | 10.6 | 50,059 → 50,054 | 354 → 172 | 23 → 6 | 1.20 ms | 1.20 ms |
| Lucene.NET 4.8 | 9,769 | 10.8 | 50,054 → 50,050 | 395 → 224 | 18 → 9 | 261 µs | 863 µs |
| Lucene.NET 4.8 | 9,988 | 10.9 | 50,050 → 50,031 | 404 → 180 | 22 → 4 | 407 µs | 1.34 ms |
| Lucene.NET 4.8 | 10,187 | 11.1 | 50,031 → 50,020 | 334 → 146 | 16 → 8 | 973 µs | 1.03 ms |
| Lucene.NET 4.8 | 10,393 | 11.3 | 50,020 → 50,023 | 289 → 145 | 16 → 8 | 234 µs | 749 µs |
| Lucene.NET 4.8 | 10,637 | 11.4 | 50,023 → 50,039 | 343 → 201 | 17 → 9 | 759 µs | 1.05 ms |
| Lucene.NET 4.8 | 10,869 | 11.6 | 50,039 → 50,016 | 394 → 193 | 19 → 11 | 1.07 ms | 1.07 ms |
| Lucene.NET 4.8 | 11,023 | 11.7 | 50,016 → 50,002 | 308 → 117 | 13 → 5 | 962 µs | 962 µs |
| Lucene.NET 4.8 | 11,180 | 11.9 | 50,002 → 50,013 | 246 → 126 | 15 → 7 | 1.71 ms | 4.46 ms |
| Lucene.NET 4.8 | 11,314 | 12.0 | 50,013 → 50,011 | 227 → 101 | 15 → 7 | 986 µs | 1.04 ms |
| Lucene.NET 4.8 | 11,581 | 12.2 | 50,011 → 50,014 | 315 → 212 | 21 → 13 | 813 µs | 1.01 ms |
| Lucene.NET 4.8 | 11,840 | 12.4 | 50,014 → 50,004 | 417 → 204 | 23 → 14 | 606 µs | 606 µs |
| Lucene.NET 4.8 | 12,127 | 12.6 | 50,004 → 50,003 | 431 → 229 | 22 → 14 | 920 µs | 920 µs |
| Lucene.NET 4.8 | 12,381 | 12.8 | 50,003 → 49,992 | 431 → 201 | 16 → 8 | 920 µs | 920 µs |
| Lucene.NET 4.8 | 12,593 | 12.9 | 49,992 → 49,985 | 366 → 166 | 17 → 8 | 396 µs | 881 µs |
| Lucene.NET 4.8 | 12,769 | 13.1 | 49,985 → 49,988 | 308 → 141 | 18 → 10 | 3.57 ms | 3.57 ms |

(first 60 of 230 shown)

### Merges

| Engine | How measured | Merges | Per 1,000 operations | Documents written by merges | Write amplification (per operation) | Merge time, total | Mean per merge | One merge: p50 / p95 / max | Note |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| SearchEngine.Sharp | exact | 15,976 | 266 | 404,877 | 6.7× | 1.09 s | 68 µs | not exposed | 15909 background, 67 inside the write call |
| Lucene.NET 4.8 | exact (merge scheduler hook) | 5,325 | 89 | 11,880,899 | 198.0× | 61.01 s | 11.46 ms | 1.59 ms / 11.18 ms / 653 ms | background merge threads |
| TantivyDotNet 1.0.0-rc.2 | inferred | 6,747 | 112 | 0 | – | – | – | not exposed | Tantivy exposes no merge hook: this counts the samples at which the segment count fell, a lower bound |

![merges over the run](lifecycle-small-merges.png)

Cumulative merges by operation number (Sharp and Lucene exact, Tantivy only as falls of the segment count, a lower bound).

### Memory and GC

| Engine | RSS before | Peak RSS (growth) | Managed allocations | GC pauses | gen0 / gen2 | Allocations per operation |
|---|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 107 MiB | 252 MiB (+146) | 731 MiB | 352 ms | 6 / 1 | 12.5 KiB |
| Lucene.NET 4.8 | 200 MiB | 260 MiB (+60) | 99,142 MiB | 5359 ms | 789 / 0 | 1692.0 KiB |
| TantivyDotNet 1.0.0-rc.2 | 96 MiB | 304 MiB (+208) | 662 MiB | 20 ms | 5 / 0 | 11.3 KiB |

### Verification against the model

| Engine | Visibility errors | Id errors | Mismatches vs the model | Live documents (model / engine) | Latest-version tokens | Superseded tokens | Deleted tokens | Periodic checks |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 0 | 0 | **0** | 49,976 / 49,976 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |
| Lucene.NET 4.8 | 0 | 0 | **0** | 49,976 / 49,976 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |
| TantivyDotNet 1.0.0-rc.2 | 0 | 0 | **0** | 49,976 / 49,976 | 300 checked, 0 bad | 200 checked, 0 bad | 200 checked, 0 bad | 4 (0 mismatches) |

Id sets compared with the model at the end of the run (missing + extra ids; all must be 0):

| Engine | lcdoc | lcver | freshdoc | term_common | term_final | report_and_pdf | prefix_rep |
|---|---:|---:|---:|---:|---:|---:|---:|
| SearchEngine.Sharp | 49,976 / 49,976 | 43,137 / 43,137 | 11,690 / 11,690 | 7,214 / 7,214 | 640 / 640 | 41 / 41 | 465 / 465 |
| Lucene.NET 4.8 | 49,976 / 49,976 | 43,137 / 43,137 | 11,690 / 11,690 | 7,214 / 7,214 | 640 / 640 | 41 / 41 | 465 / 465 |
| TantivyDotNet 1.0.0-rc.2 | 49,976 / 49,976 | 43,137 / 43,137 | 11,690 / 11,690 | 7,214 / 7,214 | 640 / 640 | 41 / 41 | 465 / 465 |

After 60,000 operations the sorted id lists of the 7 result sets hash identically in SearchEngine.Sharp, Lucene.NET 4.8, TantivyDotNet 1.0.0-rc.2: **yes**.
