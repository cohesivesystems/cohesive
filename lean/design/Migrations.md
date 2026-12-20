# Cross-store migrations

[Issue #1220](https://github.com/cohesivesystems/cohesive/issues/1220)
and [#1222](https://github.com/cohesivesystems/cohesive/issues/1222) cover bounded, offline migrations. A sales database stays authoritative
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
projection and complete field coverage. Renaming a field is explicit.
Every projected to-one join must resolve, including each hop inside a
collection. A root with zero children supplies an empty array.
The Rust evaluator reports the root and first missing hop before creating
a candidate. Inputs include unreachable rows in the declared collections.

## Split a catalog and embed joined rows

[OrderSplit.lean](../Examples/OrderSplit.lean) takes three legacy orders
that repeat one customer. It produces one customer document and three
order documents. The customer and one order both have ID `17`.

```lean
def customers := relation Sales {
  from o in orders key o.id
  select { id := o.customerId, name := o.customerName }
}

def documents := relation Sales {
  from o in orders key o.id
  select {
    id := o.id, customerId := o.customerId,
    lines := collect {
      from l in lines key l.id where l.orderId == o.id orderBy l.sequence asc
      select {
        id := l.id, sku := l.sku,
        title := lookup optional p in products key p.sku via l.sku select p.title
      }
    }
  }
}

def extract : Migration Sales customers.output Customer := {
  id := ⟨"sales/extract-customers", 1⟩
  source := location%
  sourceSchema := ⟨"sales", 4⟩
  targetSchema := ⟨"sales/customers", 1⟩
  projection := customers
  key := path% id
  identity := .derive
}

def destinations := [extract.extent, embed.extent]
```

Each extent has a typed relation, an independent destination contract
and a text key. The order mapping `embed` keeps the default `.preserve`,
which requires projecting the original root key. With `.derive`, the
selected target field supplies the identity. It can come from another
column or a resolved lookup. Repeated keys must have exactly equal
projected values, including child order. Conflicting names for customer
`17` reject the entire migration before it writes anything. Blank keys
and duplicate **source** identities always fail.

Use `Migration.evalAll destinations fixture` for a reference evaluation
in Lean. `Migration.realizeAll` binds the union of source inputs. All
mappings share the same source revision. Both mapping IDs and destination
IDs must be unique. Shared inputs must agree on layout, key and owner
scope, even when the projections select different columns. Each source
is acquired once. The example qualifies PostgreSQL tables
`legacy_orders(id,customer,name)`, `legacy_lines(id,owner,sequence,sku)`
and `legacy_products(sku,title)`. Lines have primary key `(owner,id)` and a
bigint sequence. The other primary keys are `id` and `sku`, respectively.

Several sibling collections are supported at one level. Each projects its
child key and orders by optional ascending integer sequence then ordinal
child ID. The same ID is legal under different owners. An orphan fails
preflight even though an ordinary rooted read would omit it. Joins are
keyed to-one paths or owner-correlated collections. Arbitrary many-to-many
joins, deeper arrays, synthesized or composite destination keys and
general inter-destination foreign key checks remain outside the profile.
Here both references to the customer ID come from the same order field.

[Migration.interactionsAll](../Cohesive/Relations/Migration.lean) derives
one typed flow per destination from a shared snapshot port. One delivery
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

The draft artifact from #1221 changes here. Rebuild from Lean and start
a fresh generation. The wire plan now contains a nonempty `mappings` list
with an explicit identity mode per projection. The checkpoint pin counts
distinct destination `documents` across the whole set. The single-mapping
authoring form `upgrade.realize` still works.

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

To inspect the split, build `Examples/OrderSplit.lean` instead. The
`explain` command shows both identities and three scans. The multi-extent
`preview` result indexes `extents` by destination ID and then by row key.
A singleton preview retains the original `rows` map.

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
document contains a `row` with native scalar fields and ordered BSON
arrays. One private collection per generation keeps every destination
behind the same checkpoint. A singleton uses a text `_id`. For multiple
extents, `_id` is the ordered BSON document `{extent, key}`. Thus identical
keys in two destinations cannot collide. Pages advance in destination ID
then key order, independently of source scan order. The checkpoint uses
integer `_id` 0. Only the fully verified set is a successful result. A
crash can leave a partial private candidate. A successful readback assumes
exclusive access and a trusted checkpoint store. Digests identify inputs
and do not authenticate the store. No reader is switched. Never use a
candidate as a live writer on the strength of this result alone.

## Qualification and differences from C#

The [C# design](../../docs/design/relation-data-migrations.md) and
[qualification](../../docs/design/migration-qualification.md) cover a
PostgreSQL-to-Cosmos path. This implementation uses the existing MongoDB
driver and performs the joins in Rust. The C#
[SchemaMappingDocument](../../src/Cohesive.Relations/Migrations/SchemaMappingDocument.cs)
requires one identity-preserving result per root. That is the default here.
The explicit derived-key policy extends it using the C# nested assembler's
conflict rule and owner-local occurrence semantics. The migration tests
retain complete preflight and exact readback across the wider scope. It reads at most 1,000 rows per
input plus one overflow sentinel, with a 4 KiB canonical JSON limit per
input and output row (including all nested items), a 16 MiB limit each
for serialized source and grouped output, and 1–100 destination documents
per checkpoint. These are admission limits, independent of driver memory.
The CLI preview also has the standard 2 MiB stdin limit. The profile
admits PostgreSQL text, bigint and boolean columns.

The [live suite](../../rust/examples/migration.py) compares Rust with
[Lean evaluation](../Tests/Migration.lean), the
[split fixtures](../Tests/OrderSplit.lean) and a separate MongoDB scan.
Run `python3 -B ../rust/examples/rooted.py --bin ../rust/target/debug --mongo`
with cached `postgres:17-alpine` and `mongo:8.0` Docker images. It covers
dangling references, interrupted checkpoint publication, cut drift, wrong
values, missing and extra keys, and the transfer limit. The live runtime
compares stored data with its own recomputation. It does not invoke the
Lean oracle on production data. The C# retained-transaction protocol,
independent native-vs-reference execution, partitioned spill verifier
and Cosmos generation lifecycle remain separate qualification work.

## Incremental replay

[Maintaining a relational transformation](Synchronization.md) derives the
typed maintenance graph and runs the same projections over retained input
pages. Local replay validates the result at each position. A
[durable subscription](Subscriptions.md) can also maintain the entire
candidate in PostgreSQL with a checkpoint shared by all its destinations.
Application cutover still requires an explicit transfer of authority.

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
