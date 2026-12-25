# Packed blocks for individual child edits

## Decision

Use packed blocks for large child sequences. Moving one stop between the
ends of a 256-stop load took 6.04 µs at the median, down from 6.63 µs
with the tree and 7.36 µs with flat arrays. Blocks won all six rounds
against each baseline. They reduced allocation by 64% compared with flat
arrays and brought retained memory within 1.3 KiB of the flat snapshot.

The first edit still allocated 1.8 KiB more than flat arrays. Its small
latency difference versus flat arrays is inconclusive. Smaller collections
remained flat. Carrier renames had similar median times across stop counts,
with slight increases in allocation and retained memory compared with arrays.

## How it works

[ChildSequence](../../src/Cohesive/Model/ChildSequence.cs) keeps up to 32
items per block. A single edit cuts at the source and destination, reuses
whole blocks, and joins adjacent pieces that fit. The new snapshot owns its
directory of block offsets. Slices at a cut are copied so removing an item
cannot keep it alive via an old backing array. A full array read copies
blocks in bulk and caches the result for that snapshot.

The first edit at 64 or more items packs the sequence. An edit starting
below 32 items restores flat storage. The gap avoids repeating conversions
when a collection grows and shrinks around the threshold. Both thresholds
are heuristics. A lookup searches offsets or ordered block boundaries.
Each edit still copies directory entries proportional to the number of
blocks. Initial packing and materializing a contiguous result take linear
work. This is a tradeoff for moderate fanout, with no constant-time claim.

[Sequence tests](../../src/Cohesive.Tests/Model/ChildSequenceTests.cs) compare
1,500 edits with a sorted list, including positional reads, insertion points,
growth, moves, shrinkage and historical forks. Rooted tests also cover
concurrent array reads and replay.

## Matched measurements

Each cell lists **flat arrays / tree / blocks**. The revisions were
[23c19712](https://github.com/cohesivesystems/cohesive/commit/23c19712),
[7504ab10](https://github.com/cohesivesystems/cohesive/commit/7504ab10) and
[70f1ff02](https://github.com/cohesivesystems/cohesive/commit/70f1ff02).
Wins count rounds where blocks had a lower p50 than arrays / tree.
The six rounds used every order once. Each value is the median of six
process measurements. These are local measurements on a shared host.

[Warm data](evidence/rooted-blocks/rounds.csv) use the
[existing driver](../../src/Cohesive.Relations.Benchmarks/RootedAcquisitionProfile.cs)
with 16 warmups, 128 timed edits and process-wide allocation counters.
All 216 cases reported zero timed provider reads. The heap probe measures
one live snapshot per copy after two edits. See the [measurement protocol](rooted-acquisition.md#method).
The harness checks affected roots, replay and aggregate results outside timing.

| Edit | Stops | Roots | p50 µs | p95 µs | KiB/edit | Live KiB/snapshot | Wins |
|---|---:|---:|---:|---:|---:|---:|---:|
| stop | 1 | 1 | 5.79 / 5.79 / 5.83 | 7.13 / 6.75 / 6.60 | 9.1 / 9.2 / 9.2 | 4.1 / 4.2 / 4.2 | 3 / 3 |
| carrier | 1 | 1 | 4.58 / 4.63 / 4.50 | 5.13 / 5.06 / 4.71 | 7.8 / 7.8 / 7.8 | 4.0 / 4.1 / 4.1 | 3 / 4 |
| carrier | 1 | 8 | 17.69 / 17.48 / 17.40 | 19.15 / 18.36 / 18.16 | 31.6 / 31.8 / 31.9 | 26.7 / 27.4 / 27.6 | 3 / 2 |
| carrier | 1 | 32 | 65.73 / 66.02 / 65.19 | 74.10 / 85.56 / 73.98 | 113.5 / 114.6 / 114.8 | 104.5 / 107.5 / 108.2 | 4 / 3 |
| stop | 32 | 1 | 6.19 / 6.17 / 6.00 | 6.69 / 7.14 / 6.61 | 12.1 / 12.2 / 12.0 | 27.8 / 27.9 / 27.9 | 4 / 5 |
| carrier | 32 | 1 | 4.46 / 4.60 / 4.42 | 4.71 / 4.98 / 4.71 | 7.8 / 7.8 / 7.8 | 27.5 / 27.5 / 27.6 | 4 / 3 |
| carrier | 32 | 8 | 17.52 / 18.08 / 17.35 | 18.25 / 19.37 / 17.85 | 31.6 / 31.8 / 31.9 | 214.6 / 215.3 / 215.5 | 4 / 3 |
| carrier | 32 | 32 | 65.31 / 66.58 / 64.75 | 73.58 / 74.00 / 72.25 | 113.5 / 114.6 / 114.8 | 856.1 / 859.1 / 859.9 | 4 / 4 |
| stop | 256 | 1 | 7.36 / 6.63 / 6.04 | 7.92 / 7.19 / 6.58 | 31.6 / 12.4 / 11.4 | 197.4 / 227.5 / 198.7 | 6 / 6 |
| carrier | 256 | 1 | 4.48 / 4.48 / 4.40 | 4.81 / 4.88 / 4.69 | 7.8 / 7.8 / 7.8 | 197.2 / 197.3 / 197.3 | 3 / 5 |
| carrier | 256 | 8 | 17.71 / 17.65 / 17.36 | 18.37 / 18.48 / 17.86 | 31.6 / 31.8 / 31.9 | 1572.4 / 1573.1 / 1573.3 | 5 / 3 |
| carrier | 256 | 32 | 66.65 / 68.42 / 65.46 | 81.98 / 95.10 / 76.96 | 113.5 / 114.6 / 114.8 | 6288.0 / 6291.0 / 6291.8 | 4 / 4 |

[Boundary data](evidence/rooted-blocks/boundaries.csv) measure the first
edit of a newly opened snapshot, and a warmed edit followed by requesting
the entire Stops array. Each probe uses 128 samples, excluding acquisition.
Allocation covers the current thread on these synchronous steps. Compare
within rows. The workload excludes transport, persistence and serialization.
It does not time moves between owners, arbitrary middle edits or bulk updates.

| Case | Stops | p50 µs | Thread KiB/edit | Wins |
|---|---:|---:|---:|---:|
| first | 256 | 8.75 / 15.98 / 8.48 | 31.7 / 64.9 / 33.5 | 4 / 6 |
| read | 256 | 7.48 / 10.00 / 6.77 | 31.5 / 20.8 / 19.7 | 5 / 6 |

## Reproduce

Run from the repository root in Zsh with .NET 10. Copy the same driver into
all three builds to include the boundary probes introduced after 23c19712.
The order file gives the revision and position for each round.

```zsh
set -e
K=$PWD
B=$(mktemp -d)
echo "$B"
P=src/Cohesive.Relations.Benchmarks
head=70f1ff02
for ref in 23c19712 7504ab10 "$head"; do
  mkdir "$B/$ref"
  git archive "$ref" | tar -x -C "$B/$ref"
  cp "$K/$P/RootedAcquisitionProfile.cs" "$B/$ref/$P/"
  (cd "$B/$ref" && dotnet build "$P" -c Release -p:NuGetAudit=false > "$B/$ref.log" 2>&1)
done
export DOTNET_TieredCompilation=0
n=0
for order in "23c19712 7504ab10 $head" "7504ab10 $head 23c19712" "$head 23c19712 7504ab10" "$head 7504ab10 23c19712" "23c19712 $head 7504ab10" "7504ab10 23c19712 $head"; do
  n=$((n+1))
  echo "$order" >> "$B/order"
  for ref in ${=order}; do
    exe="$B/$ref/$P/bin/Release/net10.0/Cohesive.Relations.Benchmarks.dll"
    dotnet "$exe" --rooted-acquisition 128 > "$B/$ref-$n.csv"
    dotnet "$exe" --rooted-acquisition --boundaries 128 > "$B/$ref-$n-bound.csv"
    echo "$n $ref"; grep 'stop,256' "$B/$ref-$n.csv"
  done
done
```
