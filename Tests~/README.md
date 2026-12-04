# Test host project

`UnityProject` is a minimal Unity project used only to compile the package and
run its EditMode tests. Unity does not import folders ending in `~`, so this
project never becomes part of the package.

Unity refuses to open a project path that contains `~`. Copy the template
outside the package and point `Packages/manifest.json` at the package:

```bash
Tests~/run-tests.sh /path/to/Unity
```

The script does this automatically in a temporary directory. To run the tests
by hand:

```bash
cp -R Tests~/UnityProject /tmp/UniSpringTestProject
# set "com.ialex86.unispring": "file:/absolute/path/to/UniSpring" in the manifest
Unity -batchmode -nographics -projectPath /tmp/UniSpringTestProject \
      -runTests -testPlatform editmode -testResults results.xml
```

`com.unity.test-framework` is required in the host manifest; it is not a
dependency of the package itself.

The EditMode suite also enters and leaves real Unity Play Mode three times
with Domain Reload disabled (`PlayModeLifecycleTests`) and restores the editor
setting in `finally`. `StressTests` runs 120,000 mixed operations per worker
configuration (1, 2 and 4 workers), with reproducible seeds 1337, 42137 and
99017. Override each run's seed with `UNISPRING_STRESS_SEED=<integer>`.

Benchmarks are separate from the functional suite. Run the same Unity version
and machine with no other Unity processes competing for CPU:

```bash
bash Tests~/Benchmarks/run-benchmark.sh /path/to/v0.6.0 /path/to/baseline.json
bash Tests~/Benchmarks/run-benchmark.sh /path/to/working/UniSpring /path/to/working.json
bash Tests~/Benchmarks/compare.sh /path/to/v0.6.0 /path/to/working/UniSpring /path/to/raw-json 20
```

`compare.sh` alternates baseline and working (the first-in-pair order swaps),
uses separate persistent Unity host projects and retains every raw JSON and
`summary.json` (median, p95, min, max, range). The benchmark warms each
scenario (including one-off jobs, `[Async]` delivery and retirement), records
throughput and main-thread frame/round latency separately, and does not log
within the timed region. Set `UNISPRING_BENCH_ONLY=<substring>` to run one
scenario group while localizing a change; leave it unset for a full comparison.
The pool group runs 40 000 rounds by default; set
`UNISPRING_BENCH_POOL_ROUNDS=200000` for the longer, less noisy follow-up
(the scenario name carries the round count).
`AllocationProbe` validates `ProfilerRecorder("GC Allocated In Frame")` with a
16 KiB control allocation on main and worker threads and reports the bytes and
events of scheduling and completing 1000 empty Unity jobs. `GC.Alloc` counts
events; its sample values are *not* bytes. `GC.GetAllocatedBytesForCurrentThread`
is retained only as a runtime capability check, not evidence of zero
allocation. Short microbenchmarks remain indicative, not real-time guarantees.
