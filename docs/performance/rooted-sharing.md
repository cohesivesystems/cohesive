# Structural sharing for rooted child edits

[Indexed arrays](https://github.com/cohesivesystems/cohesive/commit/23c19712) and
[shared snapshots](https://github.com/cohesivesystems/cohesive/commit/779f49fb)
both project only the changed child. This comparison asks what it costs to
retain the other children across edits.

## When it helps

For a load with 256 stops, moving one stop repeatedly between the two ends
reduced median warm edit time by 9% and allocation by 61%. The shared version
won all six rounds. Retaining one edited snapshot cost an extra 30 KiB (15%).
Small collections remained flat and saw small overheads. At a single stop
the extra 0.08 µs appeared in all six rounds. Carrier renames show no consistent
benefit. Some carrier p95s increased, particularly at 32 loads with 32 stops.

The [sequence implementation](../../src/Cohesive/Model/ChildSequence.cs) promotes
each edited sequence with at least 64 entries to an immutable list on demand.
This threshold is a heuristic. Admitted inputs, ordering keys and projected
children promote independently. Updates copy affected tree paths. Previously
published snapshots remain valid. Reading a length needs no flattening.
Requesting the public immutable array materializes and caches a contiguous
view for that snapshot. Full evaluation and multi-item edits can still flatten
a sequence.

This favors a stream of individual edits consumed as deltas. For sparse edits
or consumers reading the whole document every time, the previous implementation
was faster in the probes below. These measurements exclude providers, storage,
transport and initial acquisition. They cover rank changes, not owner moves,
insertion or deletion.

## Repeated edits

[Raw rounds](evidence/rooted-sharing/rounds.csv) use the unchanged
[indexed child benchmark](rooted-child.md#measurements). The table gives
medians across six processes per revision, baseline → candidate. Each process
times 128 edits per case after 16 warmups. Wins count lower paired p50s.
Both versions made zero timed provider calls across all 144 cases.

| Edit | Stops | Roots | p50 µs | p95 µs | KiB/edit | Live KiB/snapshot | Wins of 6 |
|---|---:|---:|---:|---:|---:|---:|---:|
| stop | 1 | 1 | 5.94 → 6.02 | 6.96 → 7.03 | 9.1 → 9.2 | 4.1 → 4.2 | 0 |
| carrier | 1 | 1 | 4.60 → 4.63 | 5.08 → 5.19 | 7.8 → 7.8 | 4.0 → 4.1 | 2 |
| carrier | 1 | 8 | 18.00 → 17.83 | 19.25 → 18.79 | 31.6 → 31.8 | 26.7 → 27.4 | 4 |
| carrier | 1 | 32 | 66.88 → 68.23 | 76.48 → 89.77 | 113.5 → 114.5 | 104.5 → 107.5 | 2 |
| stop | 32 | 1 | 6.36 → 6.54 | 7.23 → 7.25 | 11.9 → 12.3 | 27.8 → 27.9 | 3 |
| carrier | 32 | 1 | 4.64 → 4.73 | 5.08 → 5.19 | 7.8 → 7.8 | 27.5 → 27.5 | 1 |
| carrier | 32 | 8 | 18.63 → 18.52 | 21.98 → 26.70 | 31.6 → 31.8 | 214.6 → 215.3 | 4 |
| carrier | 32 | 32 | 67.94 → 69.04 | 80.34 → 110.75 | 113.5 → 114.5 | 856.1 → 859.1 | 2 |
| stop | 256 | 1 | 7.73 → 7.00 | 8.90 → 7.77 | 31.4 → 12.3 | 197.4 → 227.5 | 6 |
| carrier | 256 | 1 | 4.69 → 4.71 | 5.14 → 5.38 | 7.8 → 7.8 | 197.2 → 197.3 | 2 |
| carrier | 256 | 8 | 18.21 → 18.63 | 20.00 → 20.00 | 31.6 → 31.8 | 1572.4 → 1573.1 | 1 |
| carrier | 256 | 32 | 69.60 → 70.15 | 92.71 → 85.60 | 113.5 → 114.5 | 6288.0 → 6291.0 | 3 |

## First edit and full reads

[Additional probes](evidence/rooted-sharing/boundaries.csv) use the same
[extended driver](../../src/Cohesive.Relations.Benchmarks/RootedAcquisitionProfile.cs)
on both revisions. Each first edit starts from a newly opened snapshot,
excluding opening from the timer. Each read case starts with a warmed stream
and requests the full Stops array immediately after each edit. These probes
measure current-thread allocations for synchronous in-memory steps. The main
benchmark measures total process allocations. Compare within each row.
The additional probes ran alongside the local test suite, so absolute timings
are indicative. All six paired results agreed in direction for each probe.

| Case | Stops | p50 µs | Thread KiB/edit | Wins of 6 |
|---|---:|---:|---:|---:|
| first | 256 | 9.64 → 19.45 | 31.4 → 64.9 | 0 |
| read | 256 | 7.56 → 10.32 | 31.3 → 20.7 | 0 |

## Reproduction

From the repository root at the report revision, with .NET 10, run the
following in Bash. Use a fresh temporary directory. The second pass copies
only the driver to enable the two extra cases on both builds.

```bash
set -eu
B=$(mktemp -d)
P=src/Cohesive.Relations.Benchmarks
export DOTNET_TieredCompilation=0
for ref in 23c19712 779f49fb; do
  mkdir "$B/$ref"
  git archive "$ref" | tar -x -C "$B/$ref"
done
for mode in warm boundaries; do
  args=()
  for ref in 23c19712 779f49fb; do
    if [[ $mode == boundaries ]]; then
      cp "$P/RootedAcquisitionProfile.cs" "$B/$ref/$P/"
      args=(--boundaries)
    fi
    (cd "$B/$ref" && dotnet build "$P" -c Release -p:NuGetAudit=false)
  done
  for round in 1 2 3 4 5 6; do
    if (( round % 2 )); then refs=(23c19712 779f49fb); else refs=(779f49fb 23c19712); fi
    for ref in "${refs[@]}"; do
      dotnet "$B/$ref/$P/bin/Release/net10.0/Cohesive.Relations.Benchmarks.dll" \
        --rooted-acquisition "${args[@]}" 128 > "$B/$ref-$mode-$round.csv"
    done
  done
done
echo "$B"
```
