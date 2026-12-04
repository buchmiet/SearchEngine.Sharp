# SearchEngine.Sharp scale benchmark

```
date: 2026-11-28T16:13:56Z
commit: 3015605
vcpu: 4
MemTotal:       16473316 kB
MemAvailable:   12373352 kB
```

Build paths: `dict` = `Dictionary<int,string>` + `IndexUpdater.RebuildFrom`; `async` = `RebuildFromAsync` over a stream; `builder` = `IndexSnapshotBuilder.Build` over a stream, seeded into the updater. Peak RSS is the process high-water mark (VmHWM) at the end of the build; memory per document is the managed heap after a full GC divided by n.

## Build and memory

| Build path | n | Build time | of it, generating names | Docs/s | Peak RSS in build | Peak heap in build | Heap after GC | Bytes/doc (heap) | RSS after GC | Gen2 GCs in build | GC pause in build | Tokens |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| async | 100,000 | 0.3 s | 0.1 s | 295,456 | 102 MB | 51 MB | 14 MB | 150 | 98 MB | 2 | 0.1 s | 39,354 |
| async | 500,000 | 2.2 s | 0.3 s | 231,987 | 304 MB | 266 MB | 67 MB | 141 | 291 MB | 3 | 0.3 s | 165,016 |
| async | 1,000,000 | 2.8 s | 0.7 s | 356,918 | 459 MB | 363 MB | 131 MB | 137 | 424 MB | 3 | 0.7 s | 303,806 |
| async | 2,000,000 | 6.0 s | 1.4 s | 330,760 | 777 MB | 668 MB | 259 MB | 136 | 758 MB | 5 | 2.0 s | 567,334 |
| builder | 100,000 | 0.5 s | 0.1 s | 200,651 | 98 MB | 37 MB | 14 MB | 150 | 90 MB | 3 | 0.1 s | 39,354 |
| builder | 500,000 | 1.9 s | 0.5 s | 268,823 | 213 MB | 140 MB | 67 MB | 141 | 205 MB | 5 | 0.5 s | 165,016 |
| builder | 1,000,000 | 3.0 s | 0.9 s | 334,598 | 364 MB | 306 MB | 131 MB | 137 | 354 MB | 5 | 0.6 s | 303,806 |
| builder | 2,000,000 | 5.6 s | 1.7 s | 354,580 | 573 MB | 457 MB | 259 MB | 136 | 525 MB | 6 | 1.9 s | 567,334 |
| dict | 100,000 | 0.3 s | - | 327,766 | 117 MB | 47 MB | 14 MB | 150 | 109 MB | 2 | 0.1 s | 39,354 |
| dict | 500,000 | 1.4 s | - | 344,889 | 269 MB | 195 MB | 67 MB | 141 | 248 MB | 2 | 0.5 s | 165,016 |
| dict | 1,000,000 | 2.3 s | - | 429,348 | 423 MB | 360 MB | 131 MB | 137 | 398 MB | 3 | 1.1 s | 303,806 |
| dict | 2,000,000 | 4.7 s | - | 425,120 | 660 MB | 580 MB | 259 MB | 136 | 560 MB | 3 | 2.0 s | 567,334 |

## Queries

Median of repeated single calls, one thread; `top10` is `Find(..., maxResults: 10)`; `all` returns every id.

Index built by `builder`:

| Query | hits / count / top10 / all at 100,000 | hits / count / top10 / all at 500,000 | hits / count / top10 / all at 1,000,000 | hits / count / top10 / all at 2,000,000 |
|---|---|---|---|---|
| term, no hit: zzzqqq | 0 / 0.24 µs / 0.56 µs / 0.26 µs | 0 / 0.23 µs / 0.17 µs / 0.17 µs | 0 / 0.18 µs / 0.20 µs / 0.20 µs | 0 / 0.17 µs / 0.20 µs / 0.20 µs |
| term: final | 1,291 / 0.25 µs / 0.57 µs / 12 µs | 6,689 / 0.18 µs / 0.39 µs / 21 µs | 13,505 / 0.19 µs / 0.42 µs / 31 µs | 26,920 / 0.19 µs / 0.45 µs / 202 µs |
| term: jpg (very common) | 10,555 / 0.44 µs / 0.68 µs / 23 µs | 52,591 / 0.17 µs / 0.38 µs / 223 µs | 105,458 / 0.14 µs / 0.18 µs / 341 µs | 210,048 / 0.11 µs / 0.16 µs / 576 µs |
| report AND pdf | 29 / 29 µs / 31 µs / 16 µs | 116 / 29 µs / 28 µs / 34 µs | 228 / 105 µs / 51 µs / 63 µs | 423 / 118 µs / 109 µs / 138 µs |
| jpg OR png | 15,831 / 27 µs / 25 µs / 63 µs | 78,831 / 75 µs / 74 µs / 426 µs | 157,960 / 133 µs / 128 µs / 845 µs | 315,040 / 326 µs / 307 µs / 1.9 ms |
| (jpg OR png) AND NOT img | 15,831 / 30 µs / 18 µs / 56 µs | 78,831 / 86 µs / 84 µs / 484 µs | 157,960 / 159 µs / 151 µs / 1.0 ms | 315,040 / 398 µs / 384 µs / 1.8 ms |
| prefix: rep* | 943 / 3.28 µs / 2.84 µs / 7.06 µs | 4,615 / 14 µs / 11 µs / 31 µs | 9,313 / 29 µs / 45 µs / 156 µs | 18,743 / 87 µs / 76 µs / 484 µs |
| suffix: *ing | 903 / 222 µs / 202 µs / 209 µs | 4,588 / 923 µs / 912 µs / 1.0 ms | 9,030 / 1.9 ms / 2.9 ms / 3.3 ms | 18,038 / 6.7 ms / 6.8 ms / 7.4 ms |
| infix: *port* | 2,594 / 481 µs / 506 µs / 517 µs | 12,649 / 4.0 ms / 2.3 ms / 2.3 ms | 25,755 / 7.2 ms / 7.7 ms / 7.4 ms | 51,557 / 11.0 ms / 11.3 ms / 12.5 ms |
| pattern: dsc????? | 3,955 / 109 µs / 109 µs / 122 µs | 19,974 / 580 µs / 566 µs / 842 µs | 40,043 / 1.3 ms / 1.3 ms / 1.6 ms | 79,941 / 3.6 ms / 2.8 ms / 4.5 ms |

## Structures built on first use

First call minus the next call, so a number is the build; heap is the change of the managed heap after a full GC.

| Build path | n | Bigram index (`rep` Within) | Text order (`rep*`) | Natural sort permutation (`*`, first query) | Permutation heap | Permutation transient heap / RSS | Natural sort of 10% hits, top 10 (first / warm) |
|---|---:|---:|---:|---:|---:|---:|---:|
| async | 100,000 | 31 ms (+2 MB) | 35 ms (+0 MB) | 112 ms | 2 MB | 8 MB / 0 MB | 12 ms / 5 ms |
| async | 500,000 | 61 ms (+10 MB) | 110 ms (+1 MB) | 680 ms | 10 MB | 51 MB / 0 MB | 45 ms / 33 ms |
| async | 1,000,000 | 115 ms (+19 MB) | 183 ms (+1 MB) | 1270 ms | 20 MB | 102 MB / 16 MB | 79 ms / 54 ms |
| async | 2,000,000 | 198 ms (+36 MB) | 494 ms (+2 MB) | 2524 ms | 40 MB | 203 MB / 95 MB | 106 ms / 99 ms |
| builder | 100,000 | 28 ms (+2 MB) | 35 ms (+0 MB) | 128 ms | 2 MB | 11 MB / 0 MB | 13 ms / 7 ms |
| builder | 500,000 | 70 ms (+10 MB) | 104 ms (+1 MB) | 731 ms | 10 MB | 51 MB / 0 MB | 40 ms / 31 ms |
| builder | 1,000,000 | 110 ms (+19 MB) | 292 ms (+1 MB) | 1093 ms | 20 MB | 102 MB / 0 MB | 61 ms / 48 ms |
| builder | 2,000,000 | 323 ms (+36 MB) | 344 ms (+2 MB) | 2834 ms | 40 MB | 203 MB / 113 MB | 110 ms / 102 ms |
| dict | 100,000 | 30 ms (+2 MB) | 47 ms (+0 MB) | 144 ms | 2 MB | 11 MB / 0 MB | 15 ms / 7 ms |
| dict | 500,000 | 82 ms (+10 MB) | 144 ms (+1 MB) | 750 ms | 10 MB | 51 MB / 8 MB | 43 ms / 33 ms |
| dict | 1,000,000 | 119 ms (+19 MB) | 220 ms (+1 MB) | 1145 ms | 20 MB | 102 MB / 16 MB | 78 ms / 60 ms |
| dict | 2,000,000 | 265 ms (+36 MB) | 462 ms (+2 MB) | 2317 ms | 40 MB | 203 MB / 101 MB | 107 ms / 104 ms |

## Single-document changes against the big index

Each call timed until it returned (the change is published by then); merges run on a background thread.

| Build path | n | add p50 | add p99 | add max | refresh p50 / p99 / max | remove p50 / p99 / max | Merges (background + in the write call) | Documents merged | Merge time | Segments after |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| async | 100,000 | 24 µs | 118 µs | 8.1 ms | 23 µs / 80 µs / 4.2 ms | 7.60 µs / 28 µs / 562 µs | 51 + 1482 | 14,192 | 0.05 s | 7 |
| async | 500,000 | 29 µs | 116 µs | 12.0 ms | 23 µs / 104 µs / 1.2 ms | 2.80 µs / 26 µs / 4.1 ms | 42 + 1516 | 15,330 | 0.08 s | 6 |
| async | 1,000,000 | 22 µs | 92 µs | 7.4 ms | 23 µs / 178 µs / 1.4 ms | 4.50 µs / 23 µs / 1.7 ms | 53 + 1442 | 14,349 | 0.03 s | 9 |
| async | 2,000,000 | 30 µs | 301 µs | 9.1 ms | 18 µs / 444 µs / 2.4 ms | 3.60 µs / 32 µs / 381 µs | 400 + 565 | 12,814 | 0.03 s | 8 |
| builder | 100,000 | 23 µs | 103 µs | 6.8 ms | 25 µs / 88 µs / 1.0 ms | 2.40 µs / 17 µs / 4.2 ms | 54 + 1416 | 15,618 | 0.05 s | 5 |
| builder | 500,000 | 29 µs | 149 µs | 9.1 ms | 22 µs / 113 µs / 2.7 ms | 11 µs / 39 µs / 346 µs | 51 + 1524 | 14,406 | 0.08 s | 4 |
| builder | 1,000,000 | 44 µs | 159 µs | 8.5 ms | 42 µs / 285 µs / 3.6 ms | 4.60 µs / 15 µs / 564 µs | 165 + 1144 | 14,614 | 0.04 s | 8 |
| builder | 2,000,000 | 32 µs | 122 µs | 10.0 ms | 22 µs / 180 µs / 4.2 ms | 8.50 µs / 34 µs / 375 µs | 70 + 1263 | 14,418 | 0.05 s | 8 |
| dict | 100,000 | 37 µs | 672 µs | 6.3 ms | 27 µs / 280 µs / 1.1 ms | 8.10 µs / 42 µs / 428 µs | 260 + 836 | 13,128 | 0.06 s | 9 |
| dict | 500,000 | 21 µs | 272 µs | 28.2 ms | 24 µs / 423 µs / 1.6 ms | 3.60 µs / 67 µs / 3.5 ms | 43 + 1441 | 14,454 | 0.06 s | 8 |
| dict | 1,000,000 | 40 µs | 150 µs | 8.9 ms | 40 µs / 153 µs / 1.5 ms | 4.20 µs / 8.00 µs / 566 µs | 114 + 1243 | 14,117 | 0.04 s | 7 |
| dict | 2,000,000 | 17 µs | 619 µs | 20.2 ms | 42 µs / 1.2 ms / 4.3 ms | 5.00 µs / 39 µs / 656 µs | 533 + 335 | 12,047 | 0.07 s | 8 |

## Extrapolation (an estimate)

A straight line through the two largest measured sizes of each build path (permutation: n log n, query times: linear in n). RAM budget 15 GB. This is a projection, not a measurement; allocator slack, GC behaviour and cache effects change at sizes that were not run.

Build path `async`, from n = 1,000,000 and 2,000,000:

| n | Build time | Peak RSS in build | Fits in RAM? | Heap after GC | Bytes/doc | RSS after GC | Bigram index | Natural sort permutation (time) | Natural sort permutation (extra managed heap while it builds) |
|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|
| 10,000,000 | 0.5 min | 3,320 MB | yes | 1,282 MB | 134 | 3,435 MB | 989 ms | 14.0 s | 1,014 MB |
| 25,000,000 | 1.3 min | 8,089 MB | yes | 3,200 MB | 134 | 8,453 MB | 2471 ms | 37.0 s | 2,536 MB |
| 50,000,000 | 2.7 min | 15.7 GB | NO | 6,397 MB | 134 | 16.4 GB | 4943 ms | 77.1 s | 5,072 MB |

Build path `builder`, from n = 1,000,000 and 2,000,000:

| n | Build time | Peak RSS in build | Fits in RAM? | Heap after GC | Bytes/doc | RSS after GC | Bigram index | Natural sort permutation (time) | Natural sort permutation (extra managed heap while it builds) |
|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|
| 10,000,000 | 0.4 min | 2,243 MB | yes | 1,282 MB | 134 | 1,893 MB | 1617 ms | 15.7 s | 1,014 MB |
| 25,000,000 | 1.1 min | 5,373 MB | yes | 3,200 MB | 134 | 4,457 MB | 4044 ms | 41.6 s | 2,535 MB |
| 50,000,000 | 2.2 min | 10.3 GB | yes | 6,397 MB | 134 | 8,730 MB | 8087 ms | 86.6 s | 5,071 MB |

Query latency at the same targets, scaled linearly from n = 2,000,000 (queries that are O(1) or O(hits of a rare term) will be faster than this):

| Query | count / top10 / all at 10,000,000 | count / top10 / all at 25,000,000 | count / top10 / all at 50,000,000 |
|---|---|---|---|
| term, no hit: zzzqqq | 0.86 µs / 1.02 µs / 0.97 µs | 2.16 µs / 2.55 µs / 2.44 µs | 4.33 µs / 5.10 µs / 4.88 µs |
| term: final | 0.94 µs / 2.23 µs / 1.0 ms | 2.34 µs / 5.59 µs / 2.5 ms | 4.67 µs / 11 µs / 5.0 ms |
| term: jpg (very common) | 0.56 µs / 0.82 µs / 2.9 ms | 1.39 µs / 2.05 µs / 7.2 ms | 2.77 µs / 4.10 µs / 14.4 ms |
| report AND pdf | 592 µs / 544 µs / 692 µs | 1.5 ms / 1.4 ms / 1.7 ms | 3.0 ms / 2.7 ms / 3.5 ms |
| jpg OR png | 1.6 ms / 1.5 ms / 9.6 ms | 4.1 ms / 3.8 ms / 24.1 ms | 8.1 ms / 7.7 ms / 48.1 ms |
| (jpg OR png) AND NOT img | 2.0 ms / 1.9 ms / 9.0 ms | 5.0 ms / 4.8 ms / 22.6 ms | 9.9 ms / 9.6 ms / 45.1 ms |
| prefix: rep* | 435 µs / 379 µs / 2.4 ms | 1.1 ms / 948 µs / 6.1 ms | 2.2 ms / 1.9 ms / 12.1 ms |
| suffix: *ing | 33.3 ms / 34.0 ms / 37.1 ms | 83.2 ms / 85.0 ms / 92.6 ms | 166 ms / 170 ms / 185 ms |
| infix: *port* | 55.1 ms / 56.6 ms / 62.3 ms | 138 ms / 141 ms / 156 ms | 275 ms / 283 ms / 311 ms |
| pattern: dsc????? | 17.9 ms / 14.2 ms / 22.4 ms | 44.9 ms / 35.6 ms / 56.0 ms | 89.7 ms / 71.1 ms / 112 ms |

Build path `dict`, from n = 1,000,000 and 2,000,000:

| n | Build time | Peak RSS in build | Fits in RAM? | Heap after GC | Bytes/doc | RSS after GC | Bigram index | Natural sort permutation (time) | Natural sort permutation (extra managed heap while it builds) |
|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|
| 10,000,000 | 0.4 min | 2,557 MB | yes | 1,282 MB | 134 | 1,856 MB | 1323 ms | 12.9 s | 1,014 MB |
| 25,000,000 | 1.0 min | 6,113 MB | yes | 3,200 MB | 134 | 4,286 MB | 3306 ms | 34.0 s | 2,535 MB |
| 50,000,000 | 2.0 min | 11.8 GB | yes | 6,397 MB | 134 | 8,336 MB | 6613 ms | 70.8 s | 5,070 MB |

