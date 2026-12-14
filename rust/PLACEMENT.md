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
The CLI does not open provider connections.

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
- `profiles` describes the supported methods and required guarantees.
  `bindings` records the deployment's evidence. The caller must trust the
  deployment separately from the model. A domain identifies one execution
  and snapshot boundary. Two servers running PostgreSQL need separate IDs.
- `stages` exposes the actual statement with positional parameters, projected
  fields, batch size and enforced limits. `$1` is the trusted partition and
  `$2` the named key argument. Bind both as text. `rejected` records why
  an alternative was unavailable. Source locations identify the Lean export.
  Reports omit row values, arguments, credentials and partition tokens.

## What qualifies

[Placement](src/plan/query/placement.rs) tries one statement first under
either remote policy. Only `boundedMixed` permits a split, and only with
`independent` consistency. Removing the right-hand transfer grant, requiring
a single snapshot or switching the split deployment to `databaseOnly`
rejects the plan. No policy authorizes an implicit fallback to the memory
runner. `cohesive-runtime query` is always the explicit local interpreter.

The [PostgreSQL recipe](src/plan/query/postgres.rs) accepts a direct
text-field equality with a named parameter on a scoped scan, followed by
a flat projection or a left join on text fields with direct projections.
Both sources need a declared index beginning with partition and lookup key.
Database execution requires one domain and the same adapter profile.
Index evidence checks access eligibility. PostgreSQL still chooses its own
physical access path. The compiler does not promise a particular index scan.

The `postgres16OrderedV1` contract uses UTF-8 PostgreSQL 16 with tables
in `public`, non-null scalar columns matching the IR (text including enum
wire codes, bigint and boolean), binary C collation for keys, and a reserved
non-null bigint `__ordinal` unique within each partition that encodes source
order. Text must be PostgreSQL-representable. The restricted SQL renderer
accepts ASCII letters, digits and underscores up to 63 bytes for emitted
identifiers. Each JSON object supports up to 50 fields. Partition scope for
the right side stays in the join condition so absent stock remains visible.

The `partitionBatchV1` contract accepts distinct keys in one trusted
partition and must return every occurrence in source order within each key.
A point reader that discards duplicates cannot satisfy this contract.
The split requires a different domain and explicit `transfer` grants for
every intermediate field, including outbound join keys. The authorized
partition is implicit in both requests. Grouping, computed projections,
derived joins and correlation remain memory-only in this release.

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
with Lean. With the repository's `postgres:16-alpine` Docker image already
present, add `--postgres` to execute both generated statements in a disposable,
network-isolated database. The test checks the complete ordered result
against Lean and the projected driver against the scoped fixture.
