# Inspect query placement

A [single Lean declaration](../lean/Examples/ReservationAvailability.lean)
exports [reservation availability](../lean/Examples/Availability.lean).
One order key selects reservations inside an authorized partition. Each
occurrence retains its identity and release status even when inventory is
missing. The following deployments use exactly the same artifact.

From `lean/` or an unpacked SDK with its binaries on PATH, run

```sh
cohesive query Examples/ReservationAvailability.lean availability.cohesive
cohesive-runtime explain availability.cohesive
cohesive-runtime explain availability.cohesive Examples/Placement/postgres.json
cohesive-runtime explain availability.cohesive Examples/Placement/split.json > split-plan.json
python3 -m json.tool split-plan.json
```

| Deployment | Reservation access | Inventory access | Join | Observation |
| --- | --- | --- | --- | --- |
| Caller snapshot | Rust | Rust | Rust | One supplied fixture |
| [Database only](../lean/Examples/Placement/postgres.json) | PostgreSQL | Same domain | One PostgreSQL statement | Statement snapshot |
| [Bounded mixed](../lean/Examples/Placement/split.json) | Projected PostgreSQL statement | Partition-scoped key batches | Rust | Independent observations explicitly permitted |

`explain` runs before any row reads. The Rust API is
`QueryPlan::place(Some(deployment_bytes))`. Omit the deployment for memory.
A malformed deployment fails parsing. For a valid but infeasible deployment,
the CLI prints the report and exits unsuccessfully. Check
`PhysicalPlan::available()` before using the report. A successful decision
means the supplied evidence meets a compiler recipe. Operators remain
responsible for validating those claims against the actual storage system.
`explain` and `simulate` work offline. Use [`live`](DATABASES.md) for a
pinned single-statement read against PostgreSQL or SQLite.

The [C# reconciliation](RELATIONS-PARITY.md) maps each supported behavior
to a reference implementation and tracks provider-specific gaps. Placement
v4 supports [joined and correlated aggregates](AGGREGATES.md) and changes
physical fingerprints.
For deployments predating v2, replace the original
top-level profile string on each binding with the versioned `adapter`
object shown in the examples and approve a fresh physical fingerprint.
The Lean artifact and its logical identity are unchanged.

## Inspect the contract in Lean

Import `Cohesive.Portable.PlacementWire` to inspect deployments or reports
without loading a database driver. This example prints the logical paths
and stage indices of a previously saved explanation.

```lean
import Cohesive.Portable.PlacementWire
open Cohesive.Portable.Wire.Placement

def main : IO Unit := do
  let json ← IO.ofExcept (Lean.Json.parse (← IO.FS.readFile "split-plan.json"))
  let report : Manifest ← IO.ofExcept (Lean.fromJson? json)
  for r in report.requirements do
    IO.println s!"{r.node} → {r.stage?}"
```

The [wire declarations](../lean/Cohesive/Portable/PlacementWire.lean)
generate the [Rust codecs](../lean/design/Encoding.md#query-deployment-and-physical-manifests).
Lean's JSON reader supports inspection. Rust admits the deployment and
computes the physical pin. The host accepts only a fresh plan matching
the approved pin. SQL text in a saved explanation is never execution input.

The [SQL renderer migration](SQL.md#compatibility-with-existing-deployments)
changes physical pins for composed aggregate statements within v4. Re-run
`explain` and approve the new pins before deploying affected queries.
Omit `maxAggregateRows` to use
the planner bound. Explicit `null` is invalid. Supply consistency,
guarantees and column encodings as string tokens.

## Read the evidence

- `logical` pins the exact Lean artifact. `physical` also covers the planner
  version, policy, normalized bindings, capability evidence and outcome.
  Rebind when metadata changes. Compare the fresh fingerprint with the
  approved one before reading. Neither digest authenticates the producer.
- `requirements` gives each logical occurrence a path, operator, expression
  demands, realization and zero-based stage index when admitted. Scans carry
  the source revision, partition selector and `schema` digest. The digest
  covers the complete entity and referenced enum definitions. Obtain it from
  the memory explanation and verify the actual mapping before pinning it.
- `methods` shows each source's advertised operations.
  `bindings` records the deployment's evidence. The caller must trust the
  deployment separately from the model. A domain identifies one execution
  and snapshot boundary. Two servers running PostgreSQL need separate IDs.
- `stages` exposes the actual statement with positional parameters, projected
  fields, batch size and enforced limits. Bind in the reported parameter
  order. Scoped lookups use `$1` for the trusted partition and `$2` for
  the text key. Pages may also bind signed integers. `rejected` records why
  an alternative was unavailable. Match its stable `code` and logical `node`
  when tooling needs to distinguish a missing mapping from a policy failure.
  The [v4 rejection codes](../lean/Cohesive/Portable/PlacementWire.lean)
  are shared by the Rust planner and the report reader. For example,
  `crossSourceJoin` can explain why a mixed plan skipped a single SQL
  statement. Use `location` to determine whether the whole plan is available.
  The report's source location identifies the Lean export.
  Reports omit row values, arguments, credentials and partition tokens.

## What qualifies

[Placement](src/plan/query/placement.rs) tries one statement first under
either remote policy. Only `boundedMixed` permits a split, and only with
`independent` consistency. Removing the right-hand transfer grant, requiring
a single snapshot or switching the split deployment to `databaseOnly`
rejects the plan. No policy authorizes an implicit fallback to the memory
runner. `cohesive-runtime query` is always the explicit local interpreter.

The [shared lookup planner](src/plan/query/access.rs) accepts a direct
text-field equality with a named parameter on a scoped scan, followed by
a flat projection or a left join on text fields with direct projections.
An optional conjunction can also compare a direct Boolean column to a
flag literal. For example, [active lines](../lean/Examples/Demand.lean)
exclude released reservations before packing. The source evaluates this
test even in a split plan. A filter-only column requires a validated
mapping and stays out of the transfer.
Both sources need a declared index beginning with partition and lookup key.
Database execution requires one domain and the same adapter profile.
Index evidence checks access eligibility. Each engine still chooses its own
physical access path. The compiler does not promise a particular index scan.

For [ordered pages](../lean/design/Storage.md#native-page-placement),
supply `pageAccess` on a native adapter to attest uniqueness and text
ordering. Inspect [pageIndex](../lean/design/Storage.md#reading-the-index-advice)
for the equality prefix, varying directions and quoted physical terms.
[Joined and grouped pages](../lean/design/Storage.md#paging-joined-rows-and-totals)
also report `pageInputs` by scan occurrence. A right lookup can require
uniqueness in addition to its index. Grouped output gets input advice
only, since an aggregate can change every output rank.
Only a complete single-statement lowering qualifies for live execution.

[Adapter profiles](src/plan/query/adapter.rs) distinguish statement
compilers from batch readers. The [SQL renderer](src/plan/query/sql.rs)
checks explicit namespace, table, logical-to-physical column mappings and
a dedicated non-null signed 64-bit ordinal unique within the partition.
That ordinal defines source order and witnesses right-side presence. An
unmatched join produces a missing record. A matched zero stays zero.
Each JSON object supports up to 50 fields. SQL parameters identify the
trusted partition separately from an argument with any user-defined name.

| Profile | Required physical evidence |
| --- | --- |
| `postgres16OrderedV2` | UTF-8 PostgreSQL 16, text including enum codes, bigint and Boolean columns, binary C key comparison. Each quoted identifier fits 63 UTF-8 bytes. |
| `sqliteOrderedV1` | SQLite with JSON functions, text including enum codes, signed 64-bit integer columns and Boolean integers restricted to 0 or 1. Keys use BINARY equality and identifier collisions are checked ignoring ASCII case. |

Only demanded fields require mappings. Columns used for filtering, partition
scope or correlation count even when they never appear in the result.
Mapped values must use the declared encoding and be non-null. The deployment
attests the actual storage domain, including text representability and
SQLite storage classes. The compiler trusts those facts. See the
[SQLite comparison](../lean/Tests/Placement.py) for an alternate mapping
of the same fields using a quoted column name and a different ordinal.

The `partitionBatchV2` contract accepts distinct keys in one trusted
partition and must return every occurrence in source order within each key.
The deployment supplies `maxBatchKeys` and `maxKeyBytes`. An oversized
batch policy fails placement. A key over the UTF-8 limit fails before
any key batch is sent. The mixed SQL driver requests at most the transfer
row limit plus one. A consumer must reject an overflow probe row.
A point reader that discards duplicates cannot satisfy this contract.
The split requires a different domain and explicit `transfer` grants for
every intermediate field, including outbound join keys. The authorized
partition is implicit in both requests. [Aggregate pushdown](AGGREGATES.md)
requires one complete statement. The compiler can group before and after
a left join and bind aggregate children as scalar, collection or existence
results in a single database. It rejects cross-domain aggregate plans.

## Exercise the split

The [simulator](src/plan/query/batch.rs) checks the expected physical
fingerprint before reading requests. The two sources are in-process fixtures.
The driver executes locally against its fixture and the right adapter
builds an index over scoped rows. Only projected values reach the join.
This tests the transport contract without advertising live Cosmos support.

```sh
pin=$(python3 -c 'import json; print(json.load(open("split-plan.json"))["physical"])')
cohesive-runtime simulate availability.cohesive Examples/Placement/split.json "$pin" west <<'JSON'
{"args":{"id":"A"},"rows":{"example/order":[],"example/reservation":[{"id":"r1","partition":"west","orderId":"A","sku":"X","quantity":2,"released":false}],"example/inventory":[]}}
JSON
```

The result contains one row with `stock: null`. The separate `fixture`
counters show one distinct key and two simulated round trips. For repeated
keys the [test](../lean/Tests/Placement.py) transfers four driver rows and two
inventory rows, then restores seven result occurrences.

Limits apply across the entire invocation. `rows` counts transferred rows
from both sources. `bytes` charges compact positional JSON arrays for each
row and each outbound key batch. It excludes network framing. `roundTrips`
includes the driver and each nonempty batch. `batchSize` bounds distinct
keys per request. `fanOut` bounds matches per key, and `outputRows` bounds
the restored result. The shared work guard charges scoped fixture scans and
candidate pairs. Any exhaustion fails the request without partial results.
Input decoding, fixture indexing and final JSON size have no memory cap.
Use bounded fixtures. Live provider metrics and catalog discovery remain open.

Run `python3 Tests/Queries.py` to compare memory and mixed observations
with Lean and execute the generated statements using Python's SQLite
module. With the repository's `postgres:16-alpine` Docker image already
present, add `--postgres` to execute the generated statements in a disposable,
network-isolated database. Both database tests compare the full ordered
join and an ID-only projection with Lean, and the mixed driver with its
scoped input fixture. They also check ordered groups, exact integer
arithmetic, named errors and input probes against the aggregate contract.
