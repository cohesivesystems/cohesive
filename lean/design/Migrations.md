# Cross-store migrations

[Issue #1220](https://github.com/cohesivesystems/cohesive/issues/1220)
implements a bounded, offline migration. A sales database stays authoritative
while the runtime builds a private collection of order summaries. A successful
run establishes that the collection matched the projection of a particular
source observation. It makes no claim about later changes.

## Declare the relation once

The [example](../Examples/Migration.lean) uses the same two orders, shared
customer and region as the [C# fixture](../../src/Cohesive.Relations.TestFixtures/MigrationFixture.cs).

```lean
def summaries := relation Sales {
  from order in orders key order.id
  select {
    id := order.id,
    regionCode := lookup optional c in customers key c.id via order.customerId select
      lookup optional r in regions key r.id via c.regionId select r.code
  }
}

def upgrade : Migration Sales summaries.output Summary := {
  id := ⟨"sales/order-summary", 1⟩
  source := location%
  sourceSchema := ⟨"sales", 3⟩
  targetSchema := ⟨"sales/summary", 1⟩
  projection := summaries
  key := path% id
}
```

The ordinary relation preserves an order with a missing customer or
region and reports a null region code. The migration demands a complete
`Summary` on every root. The compiler requires an exact text identity
projection and complete scalar coverage. Renaming a field is explicit.
Joins that drop orders, generated identities, aggregation, merging,
collections in the result and implicit defaults fall outside this profile.
The Rust evaluator reports the root and first missing hop before creating
a candidate. Inputs include unreachable rows in the declared collections.

[Migration.interactions](../Cohesive/Relations/Migration.lean) derives a
typed flow from the source snapshot to a materialization. One delivery
carries a consistent observation of **all** source collections. Each table
is an input to that observation. The materialization exposes the full
target extent at its result port. The at-least-once requirement permits
repeating a transfer. Operators must actually retry interrupted runs.
The offline interpreter executes the admitted projection directly. This
inspection graph installs no background consumer or publication route.

The mapping revision identifies the projection and both schema references.
The mapping fingerprint covers its normalized IR, including field layouts
and traversals, excluding the declaration location. The plan fingerprint
also covers provenance, placement and paging. Changing the placement
preserves the mapping fingerprint and invalidates previous checkpoints.

## Run the example

From `lean/`, build the binaries with the existing optional document driver.

```sh
cargo build --locked --manifest-path ../rust/Cargo.toml --features mongodb --bins
bin=../rust/target/debug
"$bin/cohesive" migration Examples/Migration.lean summary.cohesive
"$bin/cohesive-runtime" migration summary.cohesive explain
"$bin/cohesive-runtime" migration summary.cohesive preview <<'JSON'
{"orders":[{"id":"17","customerId":"C"},{"id":"18","customerId":"C"}],
 "customers":[{"id":"C","regionId":"R"}],"regions":[{"id":"R","code":"WEST"}]}
JSON
```

For the live path supply `COHESIVE_RESOURCE_sales` as a PostgreSQL URL and
`COHESIVE_RESOURCE_reports` as a MongoDB URI with a default database.
The example reads logged public tables `orders(id, customer)`,
`customers(id, region)` and `regions(id, code)`. Each id is the primary key.
All columns are required text. The operator must keep the resources stable,
prevent other writers from changing the candidate and retain the generation
ID. Credentials stay outside the artifact.

```sh
"$bin/cohesive-runtime" migration summary.cohesive start
# Set generation to the returned generation ID before continuing.
"$bin/cohesive-runtime" migration summary.cohesive resume "$generation"
"$bin/cohesive-runtime" migration summary.cohesive verify "$generation"
```

* `start` preflights the entire source and creates a fresh
  `migration_<generation>` collection. It transfers up to one page. The
  sample deliberately uses one order per page. An empty or one-page
  candidate is verified immediately.
* `resume` repeats preflight, checks the generation and checkpoint,
  scans every existing document and finishes pending pages. A crash can
  leave exact documents from the next page ahead of the checkpoint.
  The worker reuses those writes, refuses conflicts and advances the
  checkpoint by compare-and-swap only after acknowledged inserts.
* `verify` is read-only. It requires a final checkpoint and complete
  enumeration. It compares every native key and BSON row, including
  detection of unexpected, missing or changed rows. An equal count is
  insufficient. `verified` describes only the returned observation.
  The generation remains private even after successful verification.

The [host](../../rust/src/host/postgres/rooted/migration.rs) uses one
read-only repeatable-read transaction per invocation with row filtering
by PostgreSQL row security disabled or refused. Source acquisition uses
the shared SQL renderer, column resolution and table qualification.
The full declared inputs are sorted by exact logical identity and hashed
in memory. Each retry must observe identical contents, projected values
and plan. This is **content equality** across observations. It cannot
detect changes reverted between observations, unrelated columns or a
different server supplying identical values. An incompatible cut needs
a fresh generation. Abandoned collections remain for operator cleanup.

MongoDB uses primary reads and majority read and write concerns. Each
document has a text `_id` and a scalar `row`. The checkpoint uses integer
`_id` 0, distinct from the string "0". A successful readback assumes
exclusive access and a trusted checkpoint store. Digests identify inputs
and do not authenticate the store. No reader is switched. Never use a
candidate as a live writer on the strength of this result alone.

## Qualification and differences from C#

The [C# design](../../docs/design/relation-data-migrations.md) and
[qualification](../../docs/design/migration-qualification.md) cover a
PostgreSQL-to-Cosmos path. This implementation uses the existing MongoDB
driver and performs the joins in Rust. It reads at most 1,000 rows per
input plus one overflow sentinel, with a 4 KiB canonical JSON limit per
input and output row, a 16 MiB serialized source limit and 1–100 roots
per checkpoint. These are admission limits, independent of driver memory.
The CLI preview also has the standard 2 MiB stdin limit. The profile
admits PostgreSQL text, bigint and boolean columns.

The [live suite](../../rust/examples/migration.py) compares Rust with
[Lean evaluation](../Tests/Migration.lean) and a separate MongoDB scan.
Run `python3 -B ../rust/examples/rooted.py --bin ../rust/target/debug --mongo`
with cached `postgres:17-alpine` and `mongo:8.0` Docker images. It covers
dangling references, interrupted checkpoint publication, cut drift, wrong
values, missing and extra keys, and the transfer limit. The live runtime
compares stored data with its own recomputation. It does not invoke the
Lean oracle on production data. The C# retained-transaction protocol,
independent native-vs-reference execution, partitioned spill verifier
and Cosmos generation lifecycle remain separate qualification work.

## Evolution beyond this profile

1. Compare pinned application and placement revisions. Generate a
   reviewable Lean mapping for unambiguous changes. Require explicit
   decisions on renames, splits, merges, defaults and identity changes.
   No generated physical DDL should become the semantic authority.
2. Admit a physical plan from adapter capabilities. An in-place alteration,
   a staged SQL transform and a cross-store rebuild can share the same
   mapping when they preserve identities, constraints and coverage.
3. For online maintenance, bind an exact baseline to a retained change
   stream. Derive impact and refresh flows from the same projection.
   Customer and region edits can affect many orders. Include deletions
   and require reconciliation of incremental and complete results at
   the same source position.
4. Make cutover a durable process. Fence old writers, settle in-flight
   writes, drain to a final position, verify again and then switch routing.
   Recovery after the first destination write needs reverse propagation,
   replay or a declared loss policy. A read-only projection such as this
   summary drops information and cannot automatically replace its source.
