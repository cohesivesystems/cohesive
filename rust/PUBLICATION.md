# Transactional query materialization

[Lean source](../lean/Cohesive/Publication.lean) · [Checked example](../lean/Tests/Publication.lean) · [Planner](src/plan/publication.rs) · [PostgreSQL adapter](src/host/postgres/publication.rs)

A point query defines the result for one current entity. It can be bound to
a direct GET, a materialized GET, or both. Each expression sees the same
row. For a packed order the example selects the released amount under a
hold and the remaining units otherwise. Every other status contributes
zero. A missing source has no result.

```lean
open Cohesive Cohesive.Storage Cohesive.Infra Cohesive.Portable Remainder
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

def available := query Purchase "example/available" 1 {
  select {
    id := entity.id
    units := if entity.status == .packed then
               if entity.held then entity.released else entity.remaining
             else 0
    held := entity.held
    state := entity.status
    label := if entity.held then "held" else "free"
  }
}

def published := materialize available {
  key := id
  maintenance := .transactional
}

def dispatchApi : Api where
  name := "dispatch"
  endpoints := [
    .get "direct" "/direct/{id}" available,
    .get "available" "/available/{id}" published,
    .get "alias" "/alias/{id}" published
  ]

def output := storeView published (.postgres Benchmark.database) {
  table := "available_orders"
  columns := { id := "order_key", units := "count_units" }
}
```

## Binding the result

1. [`materialize`](../lean/Cohesive/Storage/Materialization.lean) declares
   the text result field that identifies each row. With `.transactional`,
   a source write and all its maintained results must commit together.
2. Append `dispatchApi` to `service.apis`. Both stored GETs reference the
   same declaration. Register `available` in the entity module for the
   direct GET. Stored reads need no direct endpoint or direct registration.
3. Set `materializations := [output]` on the infrastructure passed to
   `realize`. A store can also remain private. The checked example maintains
   a second table from the same root without exposing it over HTTP.

Lean and Rust check the query identity, revision and projection. A stored
GET needs exactly one matching store on the coordinator. Missing bindings,
duplicate tables and conflicting operations fail deployment. Stored routes
use the usual API namespace and route checks. Adding an alias or changing
a stored route changes the deployment revision and leaves the database pin
intact. The pin includes the maintained queries and their table layouts.

The C# [reader selection](../src/Cohesive.Api.Execution/Services/ServiceMaterializedReadSelection.cs)
and [PostgreSQL routing](../src/adapters/Cohesive.Adapters.Postgres/PostgresMaterializationBackendRouter.cs)
also separate reader admission from backend placement. C# supports eventual
readers with additional evidence. This profile accepts only synchronous
maintenance on one PostgreSQL authority. Column names default to the query
labels. Use explicit mappings for physical naming conventions such as
snake case.

The [C# expression lowerer](../src/Cohesive/Authoring/ExpressionLowerer.cs)
and [PostgreSQL compiler](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompiler.cs)
preserve the selected branch and the result encoding. Here the Lean type
index enforces matching scalar kinds, including enum identity. The Rust
binder independently checks both alternatives before execution. The evaluator
takes only the selected branch. PostgreSQL uses CASE and compares text using
ordinal equality. The current profile admits required scalars only. It has
no optional-field presence rules or SQLite maintenance adapter.

The key must directly select the entity identity. The adapter quotes
physical names and creates columns of type text (including
enum tokens), boolean or bigint. The PostgreSQL JSON projection admits
2–50 fields including the key. The published GET pins the deployment and
reads only this table. Removing a target row gives 404 until repair or
another source write, even while a direct read can still return the row.

Re-export deployments for `postgres-serial/11`. An existing unmaterialized
source with the exact base pin can install the declared set in one step.
Changing an installed set or upgrading a stored view from profile 10
requires an explicit migration or a fresh store.

## Install and repair

Use an isolated database with one synchronous PostgreSQL coordinator, the
default scope partition and a dedicated public target table. Supply the same
`COHESIVE_RESOURCE_<connection>` URL to each command.

- A fresh `seed` installs the target before inserting the seed rows.
- To add the publication to an existing installation, stop older hosts, back up
  the database, then run `COHESIVE_SETUP=1 cohesive-runtime resync DEPLOYMENT`.
  The previous storage pin must match exactly with only the publication absent.
  The command creates the table and trigger, checks live storage, builds the
  initial result and changes the pin in one transaction. Existing tables with
  the requested name cause installation to fail. A different published contract
  requires an explicit migration.
- Run `cohesive-runtime inspect-infra DEPLOYMENT` before serving. Startup checks
  the pin, logged target, primary key, column types, trigger events, enablement
  and function body. It does not scan all data. Normal hosts have no setup flag.
- To recover missing, stale or extra rows, rerun the same resync command.
  Repair holds writer locks on the ledger and target while scanning current
  rows. Readers can still see the last committed target. Repeating the repair
  preserves unchanged tuples. The host's 15-second statement timeout applies.
  This synchronous operation is intended for bounded stores.

## Guarantees and assumptions

The PostgreSQL adapter uses an AFTER ROW trigger on the entity ledger.
INSERT, UPDATE and DELETE maintain the affected keys, including the prior key
on a move. A target error aborts the source transaction. Rolled-back writes
publish nothing. External writers must preserve the admitted schema, identity
and route, fire ordinary triggers and have the required table privileges.
Use exclusive schema management. TRUNCATE, disabling triggers, replica-mode
writers and independent edits to the target break the change contract.
Restore the trigger configuration and resync before relying on the view.

The SQL DSL constructs the scoped source projection and point read. PostgreSQL
owns the trigger DDL, OLD/NEW handling and conditional conflict update. Both
repair and trigger embed the same compiled projection. No runtime request data
enters SQL syntax.

The C# [per-input contract](../src/Cohesive.Storage/Materialization/Authoring/PerInputMaterialization.cs)
also requires complete keyed replacement and handling of both images.
[C# async rows](../src/adapters/Cohesive.Adapters.Postgres/PostgresAsyncRows.cs)
and the [logical replication source](../src/adapters/Cohesive.Adapters.Postgres/PostgresLogicalReplicationMaterializationChangeSource.cs)
separate baseline, catch-up, durable progress and source settlement. In this
profile one database commit provides atomic visibility and recovery, including
while the host is offline. It adds work and failure coupling to source writes.
There is no replication slot or asynchronous consumer. Cross-store delivery,
joined views, reverse dependencies, concurrent rebuild generations, and arithmetic remain outside this profile.

The [live tests](examples/fulfillment/remainder.py) exercise a fresh install,
transaction rollback, key moves, deletes, repair, wrong bindings, aliases, a private store,
route-only redeployment and drift.
