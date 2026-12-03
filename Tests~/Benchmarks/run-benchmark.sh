#!/usr/bin/env bash
# Same host/workload for a package path at v0.5.1 and the working tree; run serially on the same machine.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PACKAGE="$(cd "${1:-$ROOT}" && pwd)"
OUTPUT="${2:?pass an output JSON path}"
UNITY="${UNITY_PATH:-/Applications/Unity/Hub/Editor/6000.6.6f1/Unity.app/Contents/MacOS/Unity}"
HOST="${UNISPRING_BENCH_HOST:-$(mktemp -d)/UniSpringBench}"
if [[ ! -f "$HOST/Assets/Editor/Bench/BenchmarkRunner.cs" ]]; then
    mkdir -p "$HOST"
    cp -R "$ROOT/Tests~/UnityProject/." "$HOST/"
    mkdir -p "$HOST/Assets/Editor/Bench"
    cp "$ROOT/Tests~/Benchmarks/BenchmarkRunner.cs" "$ROOT/Tests~/Benchmarks/AllocationProbe.cs" \
       "$ROOT/Tests~/Benchmarks/UniSpringBench.Editor.asmdef" "$HOST/Assets/Editor/Bench/"
    cat > "$HOST/Packages/manifest.json" <<JSON
{
  "dependencies": {
    "com.unity.test-framework": "1.8.0",
    "com.ialex86.unispring": "file:$PACKAGE"
  },
  "testables": ["com.ialex86.unispring"]
}
JSON
fi
METHOD="UniSpringBench.BenchmarkRunner.Run"
if [[ "${UNISPRING_BENCH_MODE:-}" == probe ]]; then METHOD="UniSpringBench.AllocationProbe.Run"; fi
UNISPRING_BENCH_PACKAGE="$PACKAGE" UNISPRING_BENCH_OUTPUT="$OUTPUT" \
"$UNITY" -batchmode -nographics -quit -projectPath "$HOST" \
    -executeMethod "$METHOD" -logFile "$HOST/benchmark.log" || {
    echo "Benchmark failed; log: $HOST/benchmark.log" >&2
    exit 1
}
test -s "$OUTPUT" || { echo "Benchmark wrote no JSON; log: $HOST/benchmark.log" >&2; exit 1; }
echo "$OUTPUT"
