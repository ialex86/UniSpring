#!/usr/bin/env python3
"""Summarize paired raw JSON without substituting claims for missing profiler data."""
import json
import math
import statistics
import sys
from pathlib import Path

root, runs = Path(sys.argv[1]), int(sys.argv[2])
raw = {name: [json.loads((root / f"{name}-{n}.json").read_text())
              for n in range(1, runs + 1)] for name in ("baseline", "working")}
result = {"runsPerRevision": runs, "unity": raw["baseline"][0]["unity"], "backend": "Editor Mono",
          "scenarios": []}

def stats(samples):
    values = sorted(samples)
    # Nearest-rank percentile: with 20 samples p95 is the 19th value, not the maximum.
    p95 = values[min(len(values) - 1, max(0, math.ceil(.95 * len(values)) - 1))]
    return {"median": statistics.median(values), "p95": p95,
            "min": values[0], "max": values[-1], "range": values[-1]-values[0]}

for index, first in enumerate(raw["baseline"][0]["measurements"]):
    scenario = {"scenario": first["scenario"], "workers": first["workers"], "operations": first["operations"]}
    for name in ("baseline", "working"):
        entries = [run["measurements"][index] for run in raw[name]]
        controls = [run["measurements"][0] for run in raw[name]]
        assert all((e["scenario"], e["workers"], e["operations"]) ==
                   (first["scenario"], first["workers"], first["operations"]) for e in entries)
        scenario[name] = {key: stats([e[key] for e in entries]) for key in
                          ("elapsedMs", "p50Ms", "p95Ms", "mainThreadBytes", "allThreadBytes",
                           "mainAllocEvents", "allAllocEvents")}
        scenario[name]["allocEventsExact"] = all(e["allocEventsExact"] for e in entries)
        scenario[name]["raw"] = [e["elapsedMs"] for e in entries]
        if first["operations"]:
            scenario[name]["mainBytesPerOperationAdjusted"] = stats([
                max(0, e["mainThreadBytes"] - c["mainThreadBytes"]) / first["operations"]
                for e, c in zip(entries, controls)])
            scenario[name]["mainAllocEventsPerOperationAdjusted"] = stats([
                max(0, e["mainAllocEvents"] - c["mainAllocEvents"]) / first["operations"]
                for e, c in zip(entries, controls)])
            # The all-thread counter passed a worker control probe, but the difference also includes
            # unrelated Editor threads. Do not attribute it uniquely to UniSpring workers.
            scenario[name]["nonMainBytesPerOperationUpperBound"] = stats([
                max(0, e["allThreadBytes"] - e["mainThreadBytes"]) / first["operations"]
                for e in entries])
    result["scenarios"].append(scenario)
result["profilerCounterSupported"] = all(run["profilerCounterSupported"] for runs in raw.values() for run in runs)
(root / "summary.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
for row in result["scenarios"]:
    a, b = (row[name]["elapsedMs"] for name in ("baseline", "working"))
    print(f"{row['scenario']} workers={row['workers']}: median {a['median']:.3f} → {b['median']:.3f} ms; "
          f"p95 {a['p95']:.3f} → {b['p95']:.3f}; ranges {a['min']:.3f}-{a['max']:.3f} / "
          f"{b['min']:.3f}-{b['max']:.3f}")
