#!/usr/bin/env python3
"""Turns results/scale/*.json (one file per size and build path) into a Markdown report with an extrapolation.

    python3 scripts/report_scale.py [outdir] [--extrapolate 10000000,25000000,50000000] [--ram-gb 15] > report.md

The extrapolation is an estimate: a straight line through the two largest measured sizes of a build path
(natural sort permutation: n log n), so the more distant the target, the less it can be trusted.
"""
import glob, json, math, os, sys

args = [a for a in sys.argv[1:] if not a.startswith("--")]
opts = {a.split("=")[0]: a.split("=", 1)[1] for a in sys.argv[1:] if a.startswith("--") and "=" in a}
d = args[0] if args else "results/scale"
targets = [int(x) for x in opts.get("--extrapolate", "10000000,25000000,50000000").split(",")]
ram_gb = float(opts.get("--ram-gb", 15))

runs = []
for f in sorted(glob.glob(os.path.join(d, "sharp-*.json"))):
    r = json.load(open(f))
    r["_file"] = os.path.basename(f)
    runs.append(r)
if not runs:
    sys.exit(f"no results in {d}")
runs.sort(key=lambda r: (r["build_mode"], r["n"]))
ok = [r for r in runs if r.get("status") == "ok"]
failed = [r for r in runs if r.get("status") != "ok"]


def us(v):
    if v is None: return "-"
    if v < 10: return f"{v:.2f} µs"
    if v < 1000: return f"{v:.0f} µs"
    if v < 1e6: return f"{v / 1000:.1f} ms" if v < 1e5 else f"{v / 1000:.0f} ms"
    return f"{v / 1e6:.2f} s"


def ms(v): return "-" if v is None else (f"{v:.0f} ms" if v < 10000 else f"{v / 1000:.1f} s")
def mb(v): return "-" if v is None else (f"{v:,.0f} MB" if v < 10000 else f"{v / 1024:.1f} GB")
def n_(v): return f"{v:,}"


def line(a, b, x):
    """Value at x of the straight line through points a=(x1,y1) and b=(x2,y2)."""
    (x1, y1), (x2, y2) = a, b
    return y2 + (y2 - y1) / (x2 - x1) * (x - x2)


out = []
out.append("# SearchEngine.Sharp scale benchmark\n")
env = os.path.join(d, "environment.txt")
if os.path.exists(env):
    out.append("```\n" + open(env).read().strip() + "\n```\n")
out.append("Build paths: `dict` = `Dictionary<int,string>` + `IndexUpdater.RebuildFrom`; `async` = `RebuildFromAsync` over a stream; "
           "`builder` = `IndexSnapshotBuilder.Build` over a stream, seeded into the updater. Peak RSS is the process high-water mark "
           "(VmHWM) at the end of the build; memory per document is the managed heap after a full GC divided by n.\n")

out.append("## Build and memory\n")
out.append("| Build path | n | Build time | of it, generating names | Docs/s | Peak RSS in build | Peak heap in build | Heap after GC | Bytes/doc (heap) | RSS after GC | Gen2 GCs in build | GC pause in build | Tokens |")
out.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
for r in ok:
    b, m = r["build"], r["memory"]
    gen = r["corpus"]["generate_sec_per_million"] * r["n"] / 1e6 if b["generation_is_inside_sec"] else None
    out.append(f"| {r['build_mode']} | {n_(r['n'])} | {b['sec']:.1f} s | {'-' if gen is None else f'{gen:.1f} s'} | {b['docs_per_sec']:,.0f} | {mb(b['peak_rss_mb'])} | {mb(b.get('peak_heap_mb'))} | "
               f"{mb(m['managed_heap_after_gc_mb'])} | {m['bytes_per_doc_heap']:.0f} | {mb(m['rss_after_gc_mb'])} | {b['gc2']} | {b['gc_pause_sec']:.1f} s | {n_(m['unique_tokens'])} |")
for r in failed:
    f = r.get("failure", {})
    out.append(f"| {r['build_mode']} | {n_(r['n'])} | FAILED ({f.get('kind')}) in \"{f.get('phase')}\" | | | {mb(f.get('peak_rss_mb'))} | | | | | | | |")
out.append("")

modes = sorted({r["build_mode"] for r in ok})
qmode = "builder" if "builder" in modes else modes[0]  # the queries do not depend on the build path; one table is enough
out.append("## Queries\n")
out.append("Median of repeated single calls, one thread; `top10` is `Find(..., maxResults: 10)`; `all` returns every id.\n")
sel = [r for r in ok if r["build_mode"] == qmode and "queries" in r]
if sel:
    out.append(f"Index built by `{qmode}`:\n")
    out.append("| Query | " + " | ".join(f"hits / count / top10 / all at {n_(r['n'])}" for r in sel) + " |")
    out.append("|---|" + "---|" * len(sel))
    for q in sel[0]["queries"]:
        cells = []
        for r in sel:
            row = next((x for x in r["queries"] if x["id"] == q["id"]), None)
            cells.append("-" if row is None else f"{n_(row['hits'])} / {us(row['count_us'])} / {us(row['top10_us'])} / {us(row['all_us'])}")
        out.append(f"| {q['desc']} | " + " | ".join(cells) + " |")
    out.append("")

out.append("## Structures built on first use\n")
out.append("First call minus the next call, so a number is the build; heap is the change of the managed heap after a full GC.\n")
out.append("| Build path | n | Bigram index (`rep` Within) | Text order (`rep*`) | Natural sort permutation (`*`, first query) | Permutation heap | Permutation transient heap / RSS | Natural sort of 10% hits, top 10 (first / warm) |")
out.append("|---|---:|---:|---:|---:|---:|---:|---:|")
for r in ok:
    s = r.get("structures", {})
    if not s: continue
    p = s.get("natural_sort_permutation_first_query", {})
    h = s.get("natural_sort_of_hits_jpg_top10", {})
    out.append(f"| {r['build_mode']} | {n_(r['n'])} | {ms(s['bigram_index']['build_ms_estimate'])} ({s['bigram_index']['heap_delta_mb']:+.0f} MB) | "
               f"{ms(s['text_order_prefix_glob']['build_ms_estimate'])} ({s['text_order_prefix_glob']['heap_delta_mb']:+.0f} MB) | {ms(p.get('first_ms'))} | {mb(p.get('heap_delta_mb'))} | {mb(p.get('transient_heap_mb'))} / {mb(p.get('transient_rss_mb'))} | "
               f"{ms(h.get('first_ms'))} / {ms(h.get('second_ms'))} |")
out.append("")

out.append("## Single-document changes against the big index\n")
out.append("Each call timed until it returned (the change is published by then); merges run on a background thread.\n")
out.append("| Build path | n | add p50 | add p99 | add max | refresh p50 / p99 / max | remove p50 / p99 / max | Merges (background + in the write call) | Documents merged | Merge time | Segments after |")
out.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
for r in ok:
    c = r.get("changes")
    if not c: continue
    a, rf, rm, m = c["add"], c["refresh"], c["remove"], c["merges_after_all"]
    out.append(f"| {r['build_mode']} | {n_(r['n'])} | {us(a.get('p50_us'))} | {us(a.get('p99_us'))} | {us(a.get('max_us'))} | "
               f"{us(rf.get('p50_us'))} / {us(rf.get('p99_us'))} / {us(rf.get('max_us'))} | {us(rm.get('p50_us'))} / {us(rm.get('p99_us'))} / {us(rm.get('max_us'))} | "
               f"{m['background_merges']} + {m['synchronous_merges']} | {n_(m['documents_written'])} | {m['merge_sec']:.2f} s | {m['segments']} |")
out.append("")

out.append("## Extrapolation (an estimate)\n")
out.append(f"A straight line through the two largest measured sizes of each build path (permutation: n log n, query times: linear in n). "
           f"RAM budget {ram_gb:g} GB. This is a projection, not a measurement; allocator slack, GC behaviour and cache effects change at sizes that were not run.\n")
for mode in sorted({r["build_mode"] for r in ok}):
    pts = sorted([r for r in ok if r["build_mode"] == mode], key=lambda r: r["n"])
    if len(pts) < 2:
        continue
    a, b = pts[-2], pts[-1]
    out.append(f"Build path `{mode}`, from n = {n_(a['n'])} and {n_(b['n'])}:\n")
    out.append("| n | Build time | Peak RSS in build | Fits in RAM? | Heap after GC | Bytes/doc | RSS after GC | Bigram index | Natural sort permutation (time) | Natural sort permutation (extra managed heap while it builds) |")
    out.append("|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|")
    for t in targets:
        build = line((a["n"], a["build"]["sec"]), (b["n"], b["build"]["sec"]), t)
        peak = line((a["n"], a["build"]["peak_rss_mb"]), (b["n"], b["build"]["peak_rss_mb"]), t)
        heap = line((a["n"], a["memory"]["managed_heap_after_gc_mb"]), (b["n"], b["memory"]["managed_heap_after_gc_mb"]), t)
        rss = line((a["n"], a["memory"]["rss_after_gc_mb"]), (b["n"], b["memory"]["rss_after_gc_mb"]), t)
        big = b.get("structures", {}).get("bigram_index", {}).get("build_ms_estimate")
        perm = b.get("structures", {}).get("natural_sort_permutation_first_query", {}).get("first_ms")
        big_t = None if big is None else big * t / b["n"]
        perm_t = None if perm is None else perm * (t * math.log2(t)) / (b["n"] * math.log2(b["n"]))
        fits = "yes" if peak / 1024 < ram_gb * 0.9 else ("tight" if peak / 1024 < ram_gb else "NO")
        tr = b.get("structures", {}).get("natural_sort_permutation_first_query", {}).get("transient_heap_mb")
        tr_t = None if tr is None else tr * t / b["n"]
        out.append(f"| {n_(t)} | {build / 60:.1f} min | {mb(peak)} | {fits} | {mb(heap)} | {heap * 1048576 / t:.0f} | {mb(rss)} | {ms(big_t)} | {ms(perm_t)} | {mb(tr_t)} |")
    out.append("")

    if mode == qmode and "queries" in b:
        out.append(f"Query latency at the same targets, scaled linearly from n = {n_(b['n'])} (queries that are O(1) or O(hits of a rare term) will be faster than this):\n")
        out.append("| Query | " + " | ".join(f"count / top10 / all at {n_(t)}" for t in targets) + " |")
        out.append("|---|" + "---|" * len(targets))
        for q in b["queries"]:
            cells = [f"{us(q['count_us'] * t / b['n'])} / {us(q['top10_us'] * t / b['n'])} / {us(q['all_us'] * t / b['n'])}" for t in targets]
            out.append(f"| {q['desc']} | " + " | ".join(cells) + " |")
        out.append("")

print("\n".join(out))
