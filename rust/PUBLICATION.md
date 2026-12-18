# Transactional keyed publication

[Lean source](../lean/Cohesive/Publication.lean) · [Checked example](../lean/Tests/Publication.lean) · [Planner](src/plan/publication.rs) · [PostgreSQL adapter](src/host/postgres/publication.rs)

Use a `Storage.KeyedMeasure` when one source entity determines one signed
integer for its own key. In the example a packed order under hold contributes
its released allowance. Other packed orders contribute the remaining units.
All other states contribute zero. The first matching guard wins. A missing
order has no row.

```lean
def available : KeyedMeasure Purchase where
  id := "example/available"
  revision := 1
  source := location%
  cases := [
    (transitionExpr% entity.status == .packed && entity.held == true, transitionExpr% entity.released),
    (transitionExpr% entity.status == .packed, transitionExpr% entity.remaining)]
  otherwise := .lit 0

def output := publishInTransaction available
  (table := "available_orders") (keyColumn := "order_key")
  (value := "units") (key := "id") (path := "/available/{id}")
```

Set `publication? := some output` in the deployment infrastructure. The
definition has a Lean evaluator. Lowering uses the existing invariant language,
source entity contract and generated expression codec. The adapter checks the
exact revision, scalar kinds, route overlap and storage placement again.
A GET uses the deployment fingerprint for revision checks and only reads the
published table. Removing the row gives 404 until repair or a new source write.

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
joined views, reverse dependencies, concurrent rebuild generations, arithmetic
and multiple publications per deployment remain outside this profile.

The [live tests](examples/fulfillment/remainder.py) exercise a fresh install,
transaction rollback, key moves, deletes, repair, wrong bindings and drift.
