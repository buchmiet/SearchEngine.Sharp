#!/usr/bin/env bash
# Scale benchmark (SearchEngine.Sharp only): one process per size and build path, one after the other.
#   scripts/run-scale.sh [outdir]          then:   python3 scripts/report_scale.py [outdir]
#
# SIZES   document counts, default "100000 500000 1000000 2000000"; "10000000 25000000 50000000" for the large runs
# BUILDS  build paths, default "builder". dict = Dictionary<int,string> + RebuildFrom, async = RebuildFromAsync over a
#         stream, builder = IndexSnapshotBuilder.Build over a stream, seeded into the updater (no copy of the entries).
# RSS_LIMIT_MB   a run whose resident memory passes this is ended with a message and a result file (default: none)
# HARD_LIMIT_GB  sets DOTNET_GCHeapHardLimit, so the runtime throws OutOfMemoryException (reported, exit 3) instead of
#                the kernel killing the process (exit 137, no message)
# ADDS, REFRESHES, REMOVES   single-document changes timed against the big index (defaults 2000, 500, 500)
# Expected time and memory per size are in README.md (Scale benchmark). Exit codes of one run: 0 ok, 3 out of memory, 4 RSS limit.
set -uo pipefail
cd "$(dirname "$0")/.."
OUT="${1:-results/scale}"; mkdir -p "$OUT"
SIZES="${SIZES:-100000 500000 1000000 2000000}"
BUILDS="${BUILDS:-builder}"
dotnet build -c Release -v q --nologo >/dev/null || exit 1
DLL=bin/Release/net11.0/SearchEngine.ThreeWayBenchmark.dll

extra=()
[ -n "${RSS_LIMIT_MB:-}" ] && extra+=(--rss-limit-mb "$RSS_LIMIT_MB")
[ -n "${ADDS:-}" ] && extra+=(--adds "$ADDS")
[ -n "${REFRESHES:-}" ] && extra+=(--refreshes "$REFRESHES")
[ -n "${REMOVES:-}" ] && extra+=(--removes "$REMOVES")
[ -n "${HARD_LIMIT_GB:-}" ] && export DOTNET_GCHeapHardLimit="$(printf '0x%X' $((HARD_LIMIT_GB * 1024 * 1024 * 1024)))"

{ echo "date: $(date -u +%FT%TZ)"; echo "commit: $(git rev-parse --short HEAD 2>/dev/null)"; nproc | sed 's/^/vcpu: /'; grep -E 'MemTotal|MemAvailable' /proc/meminfo; } > "$OUT/environment.txt"

for n in $SIZES; do
  for b in $BUILDS; do
    tag="sharp-$n-$b"
    echo "== $tag" >&2
    dotnet "$DLL" --mode scale --n "$n" --build "$b" --out "$OUT/$tag.json" "${extra[@]}" 2> "$OUT/$tag.log"
    code=$?
    case $code in
      0) ;;
      3) echo "   out of memory (see $OUT/$tag.log)" >&2 ;;
      4) echo "   stopped at the RSS limit (see $OUT/$tag.log)" >&2 ;;
      137) echo "   killed by the kernel, almost certainly out of memory: set HARD_LIMIT_GB or RSS_LIMIT_MB to get a result file" >&2 ;;
      *) echo "   exit $code (see $OUT/$tag.log)" >&2 ;;
    esac
  done
done
