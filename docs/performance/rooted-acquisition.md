# Rooted acquisition under individual changes

[Full refresh at 1fb0019a](https://github.com/cohesivesystems/cohesive/commit/1fb0019abebdba4e7234f8a75bc6da813eb458c0) and
[incremental acquisition at 7d8dc9a1](https://github.com/cohesivesystems/cohesive/commit/7d8dc9a11ff89247ef3b171ea61737880ebe6574)
run the same [driver](../../src/Cohesive.Relations.Benchmarks/RootedAcquisitionProfile.cs).
Both have keyed child edits and cached projections. The parent refreshes each affected
load from both readers. The candidate retains reachable inputs and requests new keys.

## Findings

- All 12 steady-state workloads went from two reader calls per affected load to zero.
  These edits introduce no new lookup keys. Both readers return pre-indexed arrays in
  memory. The timings exclude network, database and row decoding costs.
- With 256 stops per load, carrier renames improved median latency in all six pairs
  at every fanout. At 32 loads, p50 fell 8.6%, p95 fell 12.9% and allocation fell 9.8%.
  The live snapshot grew by 343 KiB (5.6%).
- A single stop edit among 256 improved p50 by 3.4% and allocation by less than 1%.
  With 32 stops its p50 improved in three of six pairs. With one stop, both edit
  types cost more time and memory. The per-root cache has a measurable fixed cost.
- With no reader calls, candidate carrier latency still grew from 539 µs to 7,786 µs
  at 32 loads as their collections grew from one to 256. The next measurement should
  separate collection assembly, DTO materialization and structural comparison for
  a parent-only edit. This experiment does not attribute costs to individual methods.

## Measurements

Each cell gives full refresh → incremental acquisition. The change column uses unrounded
medians. Wins count paired rounds with lower candidate p50. [Round data](evidence/rooted-acquisition/rounds.csv)
includes provider calls, process order and exact bytes. Roots are loads affected per edit.

| Edit | Stops per load | Roots | p50 µs | Change | p95 µs | Allocated KiB/edit | Retained KiB/snapshot | Wins of 6 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| stop | 1 | 1 | 18.6 → 19.8 | +6.2% | 20.6 → 21.8 | 30.0 → 31.3 | 3.5 → 4.3 | 1 |
| carrier | 1 | 1 | 18.2 → 18.7 | +2.4% | 19.4 → 20.6 | 28.8 → 29.9 | 3.3 → 4.2 | 0 |
| carrier | 1 | 8 | 130.4 → 133.9 | +2.7% | 155.8 → 151.8 | 202.0 → 211.7 | 22.4 → 28.5 | 0 |
| carrier | 1 | 32 | 527.3 → 539.1 | +2.2% | 790.8 → 793.4 | 801.8 → 840.7 | 87.9 → 112.0 | 1 |
| stop | 32 | 1 | 47.2 → 46.7 | -1.1% | 50.9 → 51.1 | 72.0 → 71.8 | 24.7 → 27.0 | 3 |
| carrier | 32 | 1 | 45.8 → 43.9 | -4.1% | 49.0 → 46.0 | 67.2 → 63.5 | 24.6 → 26.6 | 6 |
| carrier | 32 | 8 | 353.8 → 338.5 | -4.3% | 497.4 → 486.7 | 509.3 → 480.7 | 192.3 → 208.1 | 6 |
| carrier | 32 | 32 | 1,461.5 → 1,384.8 | -5.2% | 1,741.6 → 1,731.3 | 2,030.8 → 1,916.7 | 767.5 → 830.4 | 6 |
| stop | 256 | 1 | 246.5 → 238.2 | -3.4% | 331.8 → 325.7 | 424.3 → 421.0 | 192.6 → 203.5 | 6 |
| carrier | 256 | 1 | 243.5 → 223.6 | -8.2% | 316.0 → 272.5 | 394.8 → 356.3 | 192.5 → 203.4 | 6 |
| carrier | 256 | 8 | 1,999.1 → 1,814.0 | -9.3% | 2,375.7 → 2,113.7 | 3,129.6 → 2,823.0 | 1,536.0 → 1,621.8 | 6 |
| carrier | 256 | 32 | 8,519.1 → 7,786.3 | -8.6% | 11,955.5 → 10,414.5 | 12,512.6 → 11,286.2 | 6,142.9 → 6,485.7 | 6 |

## Method

Apple M5 Max, macOS 27.2.1 arm64, .NET SDK 10.0.402, .NET runtime 10.0.13, Release.
Six paired rounds ran serially, each revision in a fresh process, alternating which
revision went first. Tiered compilation was disabled to avoid changing code tiers
during short samples. Thread pool settings were unchanged. The host was shared
with other development work and a separate warehouse workload may have overlapped.
Small differences and tail estimates should be treated as local diagnostics.

A stop edit toggles the first stop's rank between zero and the collection size,
moving it between the ends when there are at least two stops. A carrier rename changes
one shared row. All loads pass a positive amount filter and contribute to a market
count and sum. Each operation includes the source edit and advancing the snapshot.
Only the latest state is needed. The driver checks expected DTO fields, child order,
replay of document edits, affected root count and unchanged group totals before and
after timing. It exits on mismatch.

Each case warms up for 16 edits, measures retention separately, then times 128 successive
edits without forced collections. Reported p50 and p95 are medians of six nearest-rank
percentiles. Allocation is the median process-wide managed allocation per operation
from `GC.GetTotalAllocatedBytes(true)`. Retention is the median live managed heap
increase per independent snapshot after two updates, measured using compacting full
collections with 2–64 copies sharing the plan and external inputs. This estimates
steady state, excluding historical snapshots, native memory and external source data.
GC and host scheduling can affect individual rounds, particularly the tail.

## Reproduce

From the repository root at the benchmark commit, use Bash with the .NET 10 SDK.
Only the profile and its command registration are overlaid on the archived revisions.
The output filenames identify revision and round.

```bash
set -eu
B=$(mktemp -d)
P=src/Cohesive.Relations.Benchmarks
echo "$B"
for ref in 1fb0019a 7d8dc9a1; do
  mkdir "$B/$ref"
  git archive "$ref" | tar -x -C "$B/$ref"
  cp "$P"/{Program,RootedAcquisitionProfile}.cs "$B/$ref/$P/"
  (cd "$B/$ref" && dotnet build "$P" -c Release -p:NuGetAudit=false)
done
export DOTNET_TieredCompilation=0
function profile_rooted_changes() {
  dotnet "$B/$1/$P/bin/Release/net10.0/Cohesive.Relations.Benchmarks.dll" --rooted-acquisition "$2" > "$B/$1-$3.csv"
  tail -1 "$B/$1-$3.csv"
}
for round in 1 2 3 4 5 6; do
 if (( round % 2 )); then refs=(1fb0019a 7d8dc9a1); else refs=(7d8dc9a1 1fb0019a); fi
 for ref in "${refs[@]}"; do
  echo "$round $ref"; profile_rooted_changes "$ref" 128 "$round"
 done
done
```
