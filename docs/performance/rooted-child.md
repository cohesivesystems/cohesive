# Indexed child edits in rooted relations

[Baseline 301dfa0d](https://github.com/cohesivesystems/cohesive/commit/301dfa0d) and
[candidate 306ee8e0](https://github.com/cohesivesystems/cohesive/commit/306ee8e0)
use the [same driver](../../src/Cohesive.Relations.Benchmarks/RootedAcquisitionProfile.cs).
Both already retain acquired inputs, emit keyed edits and patch eligible parent fields.
The candidate also [patches direct child rows](../../src/Cohesive.Relations/Authoring/RootedChildChange.cs).

## Results

The stop edit alternates the first stop's rank between zero and the collection size.
For multiple stops this moves it between the two ends. At 256 stops the candidate
was about 35 times faster at the median and allocated 92.5% fewer bytes. It won
all six paired rounds at all three sizes. Neither revision made any provider calls.

At 32 affected loads the carrier control took 65.5–66.6 µs across the three sizes.
Small differences between revisions should be interpreted cautiously on a shared
host. Carrier allocation rose by about 0.3 KiB across 32 loads. Retained memory
varied with collection size. At 32 stops it increased by about 3% and at 256 stops
it decreased by about 3%.

The identity index locates the previous input and projected item. Binary search
finds the old and new positions using rank and ordinal identity. No sibling DTO
is reconstructed or compared structurally. Immutable source, ordering and result
arrays still copy slots. The time and space per edit can therefore grow with the
collection. These measurements exclude opening the snapshot, I/O, and persistence.
They do not estimate the costs of inserts, deletes or moves between owners.

## Measurements

[Raw measurements](evidence/rooted-child/rounds.csv) contain 144 rows.
Cells show baseline → candidate, with medians across six processes per revision.
Wins count rounds with lower candidate p50. See the [measurement protocol](rooted-acquisition.md#method)
for the workload, percentile estimator, allocation counters and retained heap probe.
The driver checks document replay against independently constructed records, the
affected owners and unchanged group results outside timing.

| Edit | Stops per load | Roots | p50 µs | Change | p95 µs | Allocated KiB/edit | Retained KiB/snapshot | Wins of 6 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| stop | 1 | 1 | 20.2 → 5.8 | -71.3% | 22.7 → 6.9 | 31.3 → 9.1 | 4.3 → 4.1 | 6 |
| carrier | 1 | 1 | 4.7 → 4.5 | -3.9% | 5.0 → 4.9 | 7.7 → 7.8 | 4.2 → 4.0 | 4 |
| carrier | 1 | 8 | 17.9 → 17.6 | -1.5% | 20.1 → 18.7 | 31.5 → 31.6 | 28.5 → 26.7 | 4 |
| carrier | 1 | 32 | 67.1 → 65.5 | -2.4% | 95.7 → 78.6 | 113.3 → 113.6 | 112.0 → 104.5 | 5 |
| stop | 32 | 1 | 48.9 → 6.1 | -87.5% | 96.0 → 6.8 | 71.8 → 11.9 | 27.0 → 27.8 | 6 |
| carrier | 32 | 1 | 4.6 → 4.5 | -1.3% | 5.0 → 5.1 | 7.7 → 7.8 | 26.6 → 27.5 | 5 |
| carrier | 32 | 8 | 18.1 → 17.8 | -1.4% | 19.4 → 18.9 | 31.5 → 31.6 | 208.1 → 214.6 | 4 |
| carrier | 32 | 32 | 67.0 → 66.6 | -0.6% | 99.3 → 80.0 | 113.3 → 113.6 | 830.4 → 856.1 | 4 |
| stop | 256 | 1 | 258.4 → 7.4 | -97.1% | 409.8 → 8.5 | 421.0 → 31.4 | 203.5 → 197.4 | 6 |
| carrier | 256 | 1 | 4.6 → 4.6 | -0.4% | 5.2 → 5.2 | 7.7 → 7.8 | 203.4 → 197.2 | 4 |
| carrier | 256 | 8 | 18.1 → 17.8 | -1.9% | 19.6 → 19.0 | 31.5 → 31.6 | 1,621.8 → 1,572.4 | 5 |
| carrier | 256 | 32 | 69.0 → 66.6 | -3.4% | 101.2 → 83.2 | 113.3 → 113.6 | 6,485.5 → 6,288.0 | 5 |

## Reproduce

Run from the SDK repository root in Bash. The local runs used .NET 10.0.13,
Release on Apple M5 Max, tiered compilation disabled and default thread pool
settings. Each fresh process runs 16 warmups and 128 timed changes per case.
Alternate the order of the two builds for each pair.

```bash
set -eu
B=$(mktemp -d)
P=src/Cohesive.Relations.Benchmarks
echo "$B"
for ref in 301dfa0d 306ee8e0; do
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
 if (( round % 2 )); then refs=(301dfa0d 306ee8e0); else refs=(306ee8e0 301dfa0d); fi
 for ref in "${refs[@]}"; do
  echo "$round $ref"; profile_rooted_changes "$ref" 128 "$round"
 done
done
```
