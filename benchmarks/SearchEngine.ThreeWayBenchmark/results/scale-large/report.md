# SearchEngine.Sharp scale benchmark

```
date: 2026-11-28T18:56:40Z
commit: 651f06b
vcpu: 4
MemTotal:       16473316 kB
MemAvailable:   14634492 kB
```

Build paths: `dict` = `Dictionary<int,string>` + `IndexUpdater.RebuildFrom`; `async` = `RebuildFromAsync` over a stream; `builder` = `IndexSnapshotBuilder.Build` over a stream, seeded into the updater. Peak RSS is the process high-water mark (VmHWM) at the end of the build; memory per document is the managed heap after a full GC divided by n.

## Build and memory

| Build path | n | Build time | of it, generating names | Docs/s | Peak RSS in build | Peak heap in build | Heap after GC | Bytes/doc (heap) | RSS after GC | Gen2 GCs in build | GC pause in build | Tokens |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| builder | 1,000,000 | 2.1 s | 0.5 s | 482,298 | 375 MB | 290 MB | 83 MB | 87 | 322 MB | 6 | 0.3 s | 303,806 |
| builder | 5,000,000 | 8.9 s | 2.4 s | 560,100 | 1,347 MB | 1,319 MB | 409 MB | 86 | 1,296 MB | 8 | 1.8 s | 1,195,112 |
| builder | 10,000,000 | 18.8 s | 5.7 s | 531,338 | 2,779 MB | 2,951 MB | 772 MB | 81 | 2,755 MB | 9 | 4.3 s | 2,075,340 |

## Queries

Median of repeated single calls, one thread; `top10` is `Find(..., maxResults: 10)`; `all` returns every id.

Index built by `builder`:

| Query | hits / count / top10 / all at 1,000,000 | hits / count / top10 / all at 5,000,000 | hits / count / top10 / all at 10,000,000 |
|---|---|---|---|
| term, no hit: zzzqqq | 0 / 0.14 µs / 0.18 µs / 0.18 µs | 0 / 0.16 µs / 0.20 µs / 0.20 µs | 0 / 0.14 µs / 0.18 µs / 0.17 µs |
| term: final | 13,505 / 0.15 µs / 0.38 µs / 29 µs | 66,853 / 0.19 µs / 0.46 µs / 449 µs | 134,080 / 0.15 µs / 0.35 µs / 728 µs |
| term: jpg (very common) | 105,458 / 0.31 µs / 0.53 µs / 339 µs | 525,011 / 0.11 µs / 0.17 µs / 2.7 ms | 1,048,719 / 0.11 µs / 0.17 µs / 4.7 ms |
| report AND pdf | 228 / 27 µs / 22 µs / 38 µs | 999 / 148 µs / 113 µs / 196 µs | 1,997 / 475 µs / 364 µs / 544 µs |
| jpg OR png | 157,960 / 21 µs / 16 µs / 722 µs | 787,750 / 125 µs / 80 µs / 4.4 ms | 1,574,345 / 383 µs / 295 µs / 9.5 ms |
| (jpg OR png) AND NOT img | 157,960 / 42 µs / 37 µs / 683 µs | 787,750 / 342 µs / 301 µs / 3.8 ms | 1,574,345 / 860 µs / 1.0 ms / 10.1 ms |
| prefix: rep* | 9,313 / 27 µs / 27 µs / 139 µs | 46,871 / 376 µs / 350 µs / 1.2 ms | 93,378 / 784 µs / 743 µs / 2.5 ms |
| suffix: *ing | 9,030 / 2.0 ms / 2.0 ms / 2.1 ms | 45,058 / 8.0 ms / 6.0 ms / 6.8 ms | 90,113 / 27.6 ms / 23.6 ms / 30.6 ms |
| infix: *port* | 25,755 / 4.0 ms / 3.0 ms / 3.6 ms | 128,698 / 12.6 ms / 16.2 ms / 17.9 ms | 256,636 / 38.5 ms / 36.3 ms / 46.7 ms |
| pattern: dsc????? | 40,043 / 1.4 ms / 1.3 ms / 1.6 ms | 200,249 / 4.5 ms / 4.4 ms / 6.5 ms | 399,858 / 5.9 ms / 5.9 ms / 10.4 ms |

## Structures built on first use

First call minus the next call, so a number is the build; heap is the change of the managed heap after a full GC.

| Build path | n | Bigram index (`rep` Within) | Text order (`rep*`) | Natural sort permutation (`*`, first query) | Permutation heap | Permutation transient heap / RSS | Natural sort of 10% hits, top 10 (first / warm) |
|---|---:|---:|---:|---:|---:|---:|---:|
| builder | 1,000,000 | 97 ms (+19 MB) | 139 ms (+1 MB) | 908 ms | 20 MB | 102 MB / 16 MB | 39 ms / 32 ms |
| builder | 5,000,000 | 473 ms (+82 MB) | 615 ms (+5 MB) | 4828 ms | 146 MB | 554 MB / 288 MB | 203 ms / 147 ms |
| builder | 10,000,000 | 835 ms (+150 MB) | 883 ms (+8 MB) | 11.5 s | 294 MB | 1,110 MB / 325 MB | 210 ms / 113 ms |

## Single-document changes against the big index

Each call timed until it returned (the change is published by then); merges run on a background thread.

| Build path | n | add p50 | add p99 | add max | refresh p50 / p99 / max | remove p50 / p99 / max | Merges (background + in the write call) | Documents merged | Merge time | Segments after |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| builder | 1,000,000 | 40 µs | 84 µs | 10.9 ms | 37 µs / 107 µs / 644 µs | 2.40 µs / 24 µs / 233 µs | 110 + 1317 | 14,737 | 0.10 s | 6 |
| builder | 5,000,000 | 48 µs | 110 µs | 9.9 ms | 50 µs / 106 µs / 745 µs | 3.60 µs / 41 µs / 272 µs | 88 + 1496 | 14,457 | 0.10 s | 7 |
| builder | 10,000,000 | 28 µs | 100 µs | 10.2 ms | 53 µs / 144 µs / 1.0 ms | 5.40 µs / 46 µs / 241 µs | 218 + 1087 | 14,081 | 0.09 s | 5 |

## Extrapolation (an estimate)

A straight line through the two largest measured sizes of each build path (permutation: n log n, query times: linear in n). RAM budget 15 GB. This is a projection, not a measurement; allocator slack, GC behaviour and cache effects change at sizes that were not run.

Build path `builder`, from n = 5,000,000 and 10,000,000:

| n | Build time | Peak RSS in build | Fits in RAM? | Heap after GC | Bytes/doc | RSS after GC | Bigram index | Natural sort permutation (time) | Natural sort permutation (extra managed heap while it builds) |
|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|
| 10,000,000 | 0.3 min | 2,779 MB | yes | 772 MB | 81 | 2,755 MB | 835 ms | 11.5 s | 1,110 MB |
| 25,000,000 | 0.8 min | 7,074 MB | yes | 1,861 MB | 78 | 7,132 MB | 2088 ms | 30.3 s | 2,774 MB |
| 50,000,000 | 1.6 min | 13.9 GB | tight | 3,675 MB | 77 | 14.1 GB | 4176 ms | 63.0 s | 5,548 MB |

Query latency at the same targets, scaled linearly from n = 10,000,000 (queries that are O(1) or O(hits of a rare term) will be faster than this):

| Query | count / top10 / all at 10,000,000 | count / top10 / all at 25,000,000 | count / top10 / all at 50,000,000 |
|---|---|---|---|
| term, no hit: zzzqqq | 0.14 µs / 0.18 µs / 0.17 µs | 0.35 µs / 0.45 µs / 0.41 µs | 0.71 µs / 0.90 µs / 0.83 µs |
| term: final | 0.15 µs / 0.35 µs / 728 µs | 0.38 µs / 0.87 µs / 1.8 ms | 0.76 µs / 1.74 µs / 3.6 ms |
| term: jpg (very common) | 0.11 µs / 0.17 µs / 4.7 ms | 0.28 µs / 0.43 µs / 11.8 ms | 0.55 µs / 0.87 µs / 23.6 ms |
| report AND pdf | 475 µs / 364 µs / 544 µs | 1.2 ms / 911 µs / 1.4 ms | 2.4 ms / 1.8 ms / 2.7 ms |
| jpg OR png | 383 µs / 295 µs / 9.5 ms | 959 µs / 737 µs / 23.7 ms | 1.9 ms / 1.5 ms / 47.4 ms |
| (jpg OR png) AND NOT img | 860 µs / 1.0 ms / 10.1 ms | 2.2 ms / 2.5 ms / 25.2 ms | 4.3 ms / 5.0 ms / 50.5 ms |
| prefix: rep* | 784 µs / 743 µs / 2.5 ms | 2.0 ms / 1.9 ms / 6.2 ms | 3.9 ms / 3.7 ms / 12.4 ms |
| suffix: *ing | 27.6 ms / 23.6 ms / 30.6 ms | 69.0 ms / 59.0 ms / 76.4 ms | 138 ms / 118 ms / 153 ms |
| infix: *port* | 38.5 ms / 36.3 ms / 46.7 ms | 96.3 ms / 90.7 ms / 117 ms | 193 ms / 181 ms / 233 ms |
| pattern: dsc????? | 5.9 ms / 5.9 ms / 10.4 ms | 14.8 ms / 14.8 ms / 26.0 ms | 29.7 ms / 29.5 ms / 52.1 ms |

