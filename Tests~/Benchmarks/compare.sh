#!/usr/bin/env bash
# Alternate v0.5.1 and working on one CPU/backend, with separate reusable Unity host projects.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
BASELINE="${1:?baseline package path}"
WORKING="${2:?working package path}"
OUTPUT="${3:?raw output directory}"
RUNS="${4:-20}"
if (( RUNS < 20 )); then echo 'At least 20 paired runs are required' >&2; exit 2; fi
mkdir -p "$OUTPUT"
OUTPUT="$(cd "$OUTPUT" && pwd)"
for ((run=1; run<=RUNS; run++)); do
    # Swap first-in-pair order on alternating runs to reduce warm-machine/order bias.
    if (( run % 2 )); then order=(baseline working); else order=(working baseline); fi
    for name in "${order[@]}"; do
        if [[ "$name" == baseline ]]; then package="$BASELINE"; else package="$WORKING"; fi
        echo "Benchmark pair $run/$RUNS: $name"
        UNISPRING_BENCH_HOST="$OUTPUT/host-$name" bash "$ROOT/Tests~/Benchmarks/run-benchmark.sh" \
            "$package" "$OUTPUT/$name-$run.json"
    done
done
python3 "$ROOT/Tests~/Benchmarks/summarize.py" "$OUTPUT" "$RUNS"
