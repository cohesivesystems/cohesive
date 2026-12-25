# Carrier renames with independent stop collections

Both versions retain admitted inputs and call no providers for the measured changes.
The remaining question is whether the interpreter must visit every stop to rename a
carrier. The [parent update](../../src/Cohesive.Relations/Authoring/RootedParentChange.cs)
uses the compiled relationship and projection slots to patch eligible text fields.
It shares the prior child arrays, order, and dependencies. The existing selector
differentials still handle visibility and group changes. The [guide](../../src/Cohesive.Relations/rooted-view.md#parent-only-lookup-edits)
describes the applicability limits.

## Where the time went

This diagnostic on 29624b65 measured 32 affected loads. Each number is the mean
time per carrier rename in microseconds across 128 edits. Timings include probe
overhead. They exclude acquisition and publication bookkeeping. The separate
uninstrumented comparison below reports medians and tail latency.

| Phase | 1 stop | 32 stops | 256 stops | KiB/edit at 256 |
|---|---:|---:|---:|---:|
| Independent projection, collection assembly and validation | 79.36 | 495.04 | 3,835.78 | 6,896.5 |
| Materialize DTOs | 4.86 | 38.61 | 274.59 | 323.5 |
| Convert DTOs back to observations | 28.93 | 269.32 | 2,084.20 | 1,553.0 |
| Derive and apply structural edits | 32.59 | 186.80 | 1,360.21 | 1,746.3 |

The largest costs were assembly with validation and converting DTOs back into
observations. Optimizing the DTO constructor alone would leave both costs in place.
[Phase data](evidence/rooted-parent/profile.csv) includes current-thread managed allocations.
The fixture uses synchronous in-memory readers.

## Matched comparison

At 32 affected loads, median rename latency stayed between 66.7 and 67.4 µs
across 1, 32 and 256 stops. Allocation held at 113.3 KiB per edit. At 256 stops
the median dropped from 8.57 ms to 67.4 µs (about 127×), and p95 fell from
11.55 ms to 89 µs. The cost still scales with the number of affected parents.
Retained memory still grows with the initial collection size.

All nine rename cases improved in all six rounds. Stop-edit p50 moved between
−1.1% and +1.4%, with no consistent improvement across sizes. Stop changes still
use general projection. These numbers describe a warmed in-memory interpreter
with verified direct DTOs. They do not measure database, network or persistence costs.

Each cell shows 29624b65 → 3121fd53. Roots are affected loads per edit. Wins count
pairs with lower candidate p50. [All measured rounds](evidence/rooted-parent/rounds.csv)
include provider counts and exact byte measurements.

| Edit | Stops per load | Roots | p50 µs | Change | p95 µs | Allocated KiB/edit | Retained KiB/snapshot | Wins of 6 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| stop | 1 | 1 | 20.4 → 20.5 | +0.6% | 25.1 → 23.8 | 31.3 → 31.3 | 4.3 → 4.3 | 1 |
| carrier | 1 | 1 | 19.4 → 4.7 | -75.9% | 22.7 → 5.3 | 29.9 → 7.7 | 4.2 → 4.2 | 6 |
| carrier | 1 | 8 | 139.5 → 18.0 | -87.1% | 223.8 → 20.0 | 211.8 → 31.5 | 28.5 → 28.5 | 6 |
| carrier | 1 | 32 | 582.2 → 67.4 | -88.4% | 953.0 → 91.1 | 840.8 → 113.3 | 112.0 → 112.0 | 6 |
| stop | 32 | 1 | 48.8 → 48.3 | -1.1% | 82.6 → 56.0 | 71.8 → 71.8 | 27.0 → 27.0 | 3 |
| carrier | 32 | 1 | 44.8 → 4.6 | -89.8% | 48.2 → 5.3 | 63.5 → 7.7 | 26.6 → 26.6 | 6 |
| carrier | 32 | 8 | 354.0 → 17.9 | -95.0% | 553.9 → 18.6 | 480.8 → 31.5 | 208.1 → 208.1 | 6 |
| carrier | 32 | 32 | 1,502.0 → 66.7 | -95.6% | 1,936.1 → 83.4 | 1,916.8 → 113.3 | 830.4 → 830.4 | 6 |
| stop | 256 | 1 | 247.4 → 250.9 | +1.4% | 418.0 → 431.9 | 421.0 → 421.0 | 203.5 → 203.5 | 3 |
| carrier | 256 | 1 | 238.0 → 4.7 | -98.0% | 407.0 → 5.5 | 356.3 → 7.7 | 203.4 → 203.4 | 6 |
| carrier | 256 | 8 | 2,049.4 → 17.9 | -99.1% | 2,553.4 → 19.2 | 2,823.1 → 31.5 | 1,621.8 → 1,621.8 | 6 |
| carrier | 256 | 32 | 8,569.3 → 67.4 | -99.2% | 11,550.8 → 89.0 | 11,286.2 → 113.3 | 6,485.7 → 6,485.5 | 6 |

## Verification and reproduction

The [same driver](../../src/Cohesive.Relations.Benchmarks/RootedAcquisitionProfile.cs)
ran on both pins, using the [previous measurement protocol](rooted-acquisition.md#method)
on the same Apple M5 Max with .NET 10.0.13. The [first run](evidence/rooted-parent/initial.csv)
compared 29624b65 with 66076aee. Stop edits took 1.7–3.3% longer at the median.
The final candidate adds an early traversal direction check. The second run uses
a fresh baseline. Neither comparison isolates the guard's contribution. Absolute
timings on a shared development host can vary.

Run from the SDK repository root using Bash. Benchmark processes run serially.
The diagnostic diff applies to a temporary copy after the uninstrumented comparison.

```bash
set -eu
B=$(mktemp -d)
P=src/Cohesive.Relations.Benchmarks
echo "$B"
for ref in 29624b65 3121fd53; do
  mkdir "$B/$ref"
  git archive "$ref" | tar -x -C "$B/$ref"
  (cd "$B/$ref" && dotnet build "$P" -c Release -p:NuGetAudit=false)
done
export DOTNET_TieredCompilation=0
function profile_rooted_changes() {
  dotnet "$B/$1/$P/bin/Release/net10.0/Cohesive.Relations.Benchmarks.dll" --rooted-acquisition "$2" > "$B/$1-$3.csv"
  tail -1 "$B/$1-$3.csv"
}
for round in 1 2 3 4 5 6; do
 if (( round % 2 )); then refs=(29624b65 3121fd53); else refs=(3121fd53 29624b65); fi
 for ref in "${refs[@]}"; do
  echo "$round $ref"; profile_rooted_changes "$ref" 128 "$round"
 done
done
patch="$PWD/docs/performance/evidence/rooted-parent/profile.diff"
(
  cd "$B/29624b65"
  git apply --unidiff-zero "$patch"
  dotnet build "$P" -c Release --no-restore
  dotnet "$P/bin/Release/net10.0/Cohesive.Relations.Benchmarks.dll" --rooted-acquisition 128
)
```

Probe rows 0–3 follow the phase table order and precede the corresponding workload
line. They report mean microseconds and bytes per edit. The diagnostic measures
four disjoint regions with stopwatch timestamps and thread allocation counters.
