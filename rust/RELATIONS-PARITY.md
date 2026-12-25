# Catalog queries and the existing adapters

This comparison scopes [physical planning](PLACEMENT.md) for
[#762](https://github.com/cohesivesystems/cohesive/issues/762).
The C# implementations supply production design experience and acceptance
cases. The [Lean evaluator](../lean/Cohesive/Relations/Plan.lean) defines
the observations for this IR. Adapter evidence applies only to the
implementation and operating conditions that earned it.

## What carries over

| C# reference | Rust decision | Acceptance case |
| --- | --- | --- |
| [Native target](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryTargetProfile.cs) and [source reader](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQuerySourceTargetProfile.cs) | A tagged [adapter](src/plan/query/adapter.rs) couples its version to its own evidence. The planner distinguishes a statement compiler from a key reader. | A shared domain alone cannot qualify a join between different compilers. |
| [Binding validator](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryBindingSemanticValidator.cs) and [compiler tests](../src/Cohesive.Tests/Postgres/PostgresRelationQueryCompilerTests.cs) | Derive field demand from both sides of the predicate, scope, projections and correlation. Check SQL encoding and nullability for the selected fields. | An ID-only query requires ID, partition and order key. Dropping the predicate column fails. Omitting quantity and inventory succeeds. |
| [SQL construction](../src/adapters/Cohesive.Adapters.Sql/README.md), [parameter slots](../src/adapters/Cohesive.Adapters.Sql/SqlParameterSlots.cs) and [PostgreSQL dialect](../src/adapters/Cohesive.Adapters.Postgres/PostgresSqlDialect.cs) | The [SQL DSL](SQL.md) shares identifier validation, quoting and slot reuse across [query lowering](src/plan/query/sql.rs) and mutations. Dedicated typed partition and argument slots avoid name collisions. | Check quoted physical names, 63 versus 64 UTF-8 bytes, one reused partition slot and deterministic fingerprints after mapping reordering. |
| [SQLite compiler](../src/adapters/Cohesive.Adapters.SQLite/SqliteRelationQueryCompiler.cs) and [target](../src/adapters/Cohesive.Adapters.SQLite/SqliteRelationQueryTargetProfile.cs) | Dialects own equality, Boolean representation, identifier comparison and JSON construction. A dedicated non-null ordinal witnesses right-side presence and preserves input occurrence order. | Execute both dialects. Compare missing inventory, zero stock, Boolean values, repeated matches and cross-partition keys with Lean. |
| [Composed preparation](../src/adapters/Cohesive.Adapters.Postgres/PostgresComposedQueryPreparation.cs) and [prefix selection](../src/adapters/Cohesive.Adapters.Postgres/PostgresPersistenceBindings.Split.cs) | The [lookup planner](src/plan/query/access.rs) checks one closed split below the final join. It prepares the transferred fields once and prefers a complete statement. | Project only permitted columns. Reject a split under database-only or single-snapshot policy. |
| [Reader policy](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQuerySourcePolicy.cs) and [reader tests](../src/Cohesive.Tests/Postgres/PostgresRelationQuerySourceReaderTests.cs) | Validate requested batch width against reader capacity. Check each distinct key's UTF-8 length before lookup. Probe for one excess driver row. | Reject a multibyte oversized key and exhausted transfer, fan-out, result or trip budgets without partial results. |
| [Compilation contracts](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompilationContracts.cs) | Preserve logical identity separately from the versioned [placement report](src/plan/query/placement.rs). The Rust vocabulary covers this IR and links failure codes to node occurrences. | Rebinding to a different mapping or reader changes the physical pin. Reject stale pins before decoding fixture rows. |

[Conformance tests](../lean/Tests/Placement.py) use one set of
[Lean observations](../lean/Tests/Queries.lean) for memory, SQL and the
simulated mixed join. The two engines run actual generated statements.
The split tests check the database driver separately from the simulated
transport. They do not establish live cross-provider guarantees.

## Native aggregation

The [PostgreSQL compiler](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompiler.cs)
accumulates integer sums in numeric and checks narrowing at group boundaries.
The Rust [aggregate renderer](src/plan/query/sql/aggregate.rs) follows that
rule and retains unprojected keys and empty global groups. Lean specifies
a floor average, distinct from the C# decimal average. The
[SQLite dialect](../src/adapters/Cohesive.Adapters.SQLite/SqliteSqlDialect.cs)
provides aggregate grammar. SQLite needs separate evidence for integer
accumulation across cancellation. See [arithmetic and limits](AGGREGATES.md)
and the [cross-engine comparisons](../lean/Tests/Aggregates.py).

## Joined and correlated groups

The [PostgreSQL join compiler](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompiler.cs)
compiles derived inputs separately and preserves right-side presence. The
[SQLite compiler](../src/adapters/Cohesive.Adapters.SQLite/SqliteRelationQueryCompiler.cs)
also distinguishes missing bindings from matched values. The Rust
[statement compiler](src/plan/query/sql/compose.rs) uses the right ordinal
as its witness. The Lean IR counts joined occurrences. Counting non-null
values of an optional record would require a separate measure contract.

The C# supplied-root correlation check requires an unambiguous occurrence.
A Lean child can have many parent invocations in one statement. Give each
parent position its own identity and preserve that identity through each
reduction. Test repeated keys, empty global groups, missing rows and error
precedence with the [Lean fixtures](../lean/Tests/Queries.lean).

## Connecting an execution driver

The [native query boundary](src/plan/query/live/mod.rs) borrows the typed
statement retained by the planner. The connection registry belongs to the
host. The deployment and explanation contain no connection strings. The
registry must establish that a driver really serves the named execution
domain. Matching a domain label alone cannot prove that two connections
reach the same server, database or effective role.

| C# reference | Rust contract and qualification |
| --- | --- |
| [PostgresQueryRowsReader](../src/adapters/Cohesive.Adapters.Postgres/PostgresQueryRowsReader.cs) and [tests](../src/Cohesive.Tests/Postgres/PostgresRelationQueryCompilerTests.cs) | Match the planned database and resolve argument slots before I/O. Reject stale pins, mixed execution, malformed arguments and mismatched providers. Fail the whole invocation on result overflow. |
| [PostgresNpgsqlExecution](../src/adapters/Cohesive.Adapters.Postgres/PostgresNpgsqlExecution.cs) | Bind provider values by type. Consume results sequentially under a deadline. The current Rust SQL contract returns a single JSON column with an ordered stream of records or one aggregate envelope. Row and byte limits apply before publication. |
| [SqliteDatabase](../src/adapters/Cohesive.Adapters.SQLite/SqliteDatabase.cs) and [command scope](../src/adapters/Cohesive.Adapters.SQLite/SqliteCommandScope.cs) | Keep command reuse within the owning connection. Read existing files without creating, migrating or changing their durability profile. A caller deadline needs a separate native interrupt or lock-wait policy to limit work after cancellation. |
| [SQLite row reader](../src/adapters/Cohesive.Adapters.SQLite/SqliteRelationQueryRowReader.cs) and [tests](../src/Cohesive.Adapters.SQLite.Tests/SqliteRelationQueryRowReaderTests.cs) | Validate the complete [result layout](src/plan/query/live/result.rs), including enum tokens, i64 bounds, nested collections and optional records. An invalid final row must invalidate all prior rows in the request. |

The C# SQLite write profile configures WAL, foreign keys, synchronization
and a minimum engine version. A query-only adapter must never silently
adopt those write-side responsibilities. Similarly, PostgreSQL session
leases protect cooperating operator writes. A single query obtains a
statement snapshot without taking a lease. Callers needing a shared
transaction across multiple queries require a separate ownership contract.

The [SQLx integration](DATABASES.md) uses a lazy pool for each registered
domain. PostgreSQL checks the read-only session and sets a statement timeout.
SQLite limits lock waits and checks a cancellation token in its VM progress
handler. Both stream through one typed binding and result path. Only fully
drained statements return their connection to the pool. The [driver tests](../lean/Tests/Live.py)
compare both engines with Lean and force a timeout on each.

## Services and processes

The [linked example](../lean/Examples/OrderQueries.lean) declares a catalog
read once. Its proof of identity is the checked Lean definition, the
application digest and the separately approved physical plan. Each
protocol and process call resolves to the same operation slot.

| C# reference | Rust and Lean interpretation |
| --- | --- |
| [ServiceQueryBinding and ServiceRuntime](../src/Cohesive.Api.Execution/Services/ServiceQueryBinding.cs) | C# checks the canonical definition reference, authorizes the operation, injects scope and rejects overrides. Lean compares the entire lowered definition before emitting the target. Rust validates the application, derives the query fingerprint from its exact embedded bytes and injects the application partition separately. Per-user authorization is still open. |
| [ASP.NET query binding](../src/adapters/Cohesive.Adapters.AspNet/Relations/RelationQueryEvaluationApiOperationBinding.cs) | The transport binds the request and propagates cancellation. Rust uses typed JSON arguments and the shared reader deadline. Dropping the read future discards its checkout. Explicit propagation of client disconnects through a process remains unqualified. |
| [ProcessQuery](../src/Cohesive.Processes/Authoring/ProcessQuery.cs) | The C# contract carries an exact query dependency, consistency and row and byte budgets. Rust takes consistency from the approved deployment and uses host-wide per-invocation limits. Both existence tests and typed bindings await the complete validated bag. |
| [Async process interpreter](../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.Async.cs) | C# retains results by occurrence and checks request equality before reuse. The local Rust profile awaits each occurrence once and rejects recovery profiles requiring a scheduler. Durable execution would need to record the exact observation for replay. |

### Result binding in workflows

- [Service dependencies](../src/Cohesive.Api.Execution/Services/ServiceDependencies.cs)
  select the exact reader and consistency policy. The [C# dependency tests](../src/Cohesive.Tests/GeneratedProcessDependencyTests.cs)
  exercise a typed array result and composition with later operations. In
  Lean the query determines the row type. Both linkers check that the
  consumer names a preceding binding of the exact declared query.
- [ProcessReferenceInterpreter](../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
  checks the output contract before advancing a continuation. The
  [Rust interpreter](src/plan/application/process.rs) uses the existing
  result decoder before retaining direct scalar fields. A failure aborts
  the workflow. Empty and multiple results have explicit control flow.
  The [Lean oracle](../lean/Tests/OrderQueries.lean) checks the number of
  reads and the commands derived from those rows.

### Bounded iteration and C# partition work

The C# [builder](../src/Cohesive.Processes/Authoring/ProcessBuilder.Nodes.cs)
binds a finite collection to a child process, a progress identity and
[explicit limits and failure policy](../src/Cohesive.Processes/IR/ProcessHigherOrderPolicies.cs).
The [reference interpreter](../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
validates and sorts identities, registers children, tracks active work
and caps starts per activation and capacity domain. The [partition tests](../src/Cohesive.Tests/ExecutionKernel/ProcessHigherOrderReferenceInterpreterTests.cs)
cover malformed identities, partial starts, cancellation and checkpoint restore.

The [typed authoring API](../src/Cohesive.Processes/Authoring/ProcessComputationAuthoring.cs)
distinguishes a unique progress identity from a potentially shared capacity
identity. The [validator](../src/Cohesive.Processes/IR/ProcessDefinitionValidator.cs)
checks that selector in item scope. The [continuation validator](../src/Cohesive.Processes/Execution/ProcessContinuationValidator.cs)
rechecks persisted identities. With one permit each for A and B, the C#
test starts the first and third children for keys A, A, B, B. The local scheduler
uses this same rule within a batch, using captured position for progress.

| Concern | Local query loop |
| --- | --- |
| Identity | A single validated result fixes the order. Position distinguishes duplicates within one invocation. It is unsuitable as a durable identifier across fresh reads. |
| Limits | The reader bounds total rows, bytes and time. The model bounds admission with a positive literal. Rust can use fewer workers. |
| Capacity | `partition by` selects one direct text column. Each observed key gets one slot per batch within this pass. No static domain list, cross-request lock or tenant routing is implied. |
| Preflight | Check all derived keys and payloads before the pass. Unkeyed positions or distinct scheduling keys may share reads. Conflicting writes fail before dispatch, even across batches. |
| Failure | C# supports cancelling sibling work or continuing admission after failure. The local loop drains its admitted batch and stops further admission. Faults precede domain exits, then the lowest position wins. |
| Recovery | Volatile workflows commit each transition independently. The [local journal](DURABLE.md) atomically records an inline batch or child delivery with its progress. Lean's scheduled `forEachPartition` effect remains separate. |

### Recovering a captured pass

The C# test `ForEachPartition_BoundsStartsAndParallelismAcrossReplayCheckpointRestoreAndLaterAdmission`
round-trips a continuation with two outstanding child requests. It records
individual replies before starting the next child. Related tests reject
substituted pending identities and terminal children missing their accepted
operation or deterministic reply.

The C# [child adapter](../src/Cohesive.Storage/Processes/ProcessChildDurableOperationAdapter.cs)
initializes an exact child definition, resumes partially completed work
and reconciles terminal evidence against the parent's pending operation.
Its [retry tests](../src/Cohesive.Tests/ExecutionKernel/ProcessChildDurableOperationAdapterTests.cs)
check that retries reuse the terminal child and reconciliation does not
redispatch a worker request.

The Rust [local child profile](DURABLE.md#execute-a-child-per-reservation)
uses one journal for the parent, child and entity projection. The capture
fingerprint, batch and original position identify an occurrence. Each
dispatch records the exact versioned target and projected payload before
any child executes. The same commit records its writes and either a wait
or a terminal reply, including any parent exit. Retrying a completed
position returns current status. Restore recomputes local decisions over
private state and verifies the projection before accepting more work.

### Resuming partition children

In C#, `SelectActivationCause` distinguishes fresh work, targeted inbox
inputs, ready continuations, durable cuts and due timers. The interpreter's
`ResumeExistingWaits` checks each registration. `ResumePartitionRequest`
matches an outstanding emission, contract and child origin before consuming
a terminal reply. An active child wait leaves the parent's request pending.

The [local Rust profile](DURABLE.md#suspend-a-child-until-a-scan) binds
each wait to its parent capture, position, batch and exact continuation
in an acyclic graph. Only a checkpoint, an eligible clock reading or the
registered signal can select an authored edge. Waiting children retain
capacity. A repeated execute or drain cannot cross a wait. The driver
submits one observation at a time and orders equal-time events. The
[Lean reference cases](../lean/Tests/ChildWait.lean) exercise clocks and
signals at both boundaries, including a previous activation past the deadline.
The [C# wait builder](../src/Cohesive.Processes/Authoring/ProcessBuilder.Nodes.cs)
defines a minimum addressability horizon. Rust keeps accepted observations
for the journal lifetime. Only an explicit clock delivery expires a signal.
A refusal stops later batches after the join. It does not cancel pending
siblings or prevent them from committing further writes.

One trusted journal permits atomic publication without a separate worker
receipt store. There is no general inbox, outgoing request dispatch, nested
child, cancellation or recovery of an independent worker. Those require
reply origin checks and reconciliation across stores.

### Journal compaction

The C# [process store document](../src/Cohesive.Storage/Processes/ProcessDurableStoreDocument.cs)
pairs a checkpoint with mutation and commit receipts. The
[compatibility validator](../src/Cohesive.Storage/Processes/ProcessCheckpointCompatibilityValidator.cs)
checks schema, compilation policy, definition and continuation before use.
The [runtime](../src/Cohesive.Storage/Processes/ProcessDurableRuntime.cs)
checks prior activations before rejecting stale work.

The [assurance file host](../eng/examples/assurance/FileCaptureHost.cs)
provides a separate precedent for periodic compaction. It publishes a
checkpoint with receipts before deleting covered files and validates the
remaining tail at startup. Its [crash tests](../src/Cohesive.Adapters.OpenTelemetry.Tests/CaptureHostTests.cs)
exercise interrupted publication and old-position redelivery.

The Rust [keyed journal](DURABLE.md#compact-the-application-journal)
uses the same 32-event interval after explicit opt-in. It keeps one file
under an application lock, so the entire checkpoint and suffix replace
the previous generation together. There is no separate cleanup phase.
Physical pins and artifact revision bind each capture. Retry digests suffice
because this protocol returns current status on redelivery. It cannot
reproduce historical response bodies or support fenced independent workers.
Unlike the assurance example, this local profile has no byte or delivery
quota. A failed automatic checkpoint fails publication of that delivery.

## Remaining differences

- **Composition.** The C# adapter finds a unique maximal closed projection
  and rejects incomparable candidates. The current Rust subset has one
  possible cut for a mixed join. Aggregate plans require complete native
  placement. Future search must check closure and ambiguity
  before choosing by cost.
- **Source-specific evidence.** The [Cosmos profile](../src/adapters/Cohesive.Adapters.Cosmos/CosmosRelationQueryTargetProfile.cs)
  constrains container placement and exact binary64 integers. The simulated
  key reader preserves whole signed integers and all duplicate occurrences.
  A live Cosmos reader must establish its own encoding, identity and
  completeness guarantees.
- **Runtime qualification.** The Rust CLI trusts supplied storage evidence.
  Registration against actual metadata, connection affinity across registries,
  provider continuation tokens and provider telemetry remain open.
  [Native keyset paging](../lean/design/Storage.md#native-page-placement)
  uses parameterized SQL on PostgreSQL and SQLite.
  The work guard and simulated payload counters do not measure provider
  memory, wire bytes or billed reads. The current SQL recipe requires
  non-null scalar inputs and a unique ordinal. Nullable operands, contributor
  identity, wider joins, temporal values and nested paging need separate contracts.

## Joined and grouped page orders

[SQLite join compilation](../src/adapters/Cohesive.Adapters.SQLite/SqliteRelationQueryCompiler.cs)
retains left identity when the matched right fields cover a unique key.
Its [multiplication tests](../src/Cohesive.Adapters.SQLite.Tests/SqliteRelationQueryCompilerTests.cs)
show why a left ID alone can fail. Rust admits the same cardinality
argument for a direct right lookup. The Lean optional right record has
no required identity to break a one-to-many tie. A subsequent GROUP BY
can recover a total key after counting every match.

[PostgreSQL compilation](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompiler.cs)
requires an exact unique final order independent of outer absence and
separates grouping from paging. Rust proves uniqueness across the tuple,
including fixed equality fields and varying group keys. It retains the
[whole-input checks](AGGREGATES.md) for both dialects. See the
[worked plans](../lean/design/Storage.md#paging-joined-rows-and-totals)
for the ASCII constraint and separate index recommendations.

## Ordered relational computations

The warehouse C# implementation in `cohesive-evals` builds claims with
`RelationQuery` and then walks sorted tickets with a per-SKU dictionary.
The C# [SQL window builder](../src/adapters/Cohesive.Adapters.Sql/SqlWindowExpressions.cs)
keeps the ordering inside the window. The Lean query model makes the
calculation explicit and preserves encounter order for later operators.

```lean
def totals := windowSum demand fun d => {
  total := d.requested partitionBy [d.orderId]
}

def competition := windowSum claims fun c => {
  prior := c.requested partitionBy [c.sku] orderBy c.priority desc c.orderId asc
}
```

Both computations add one integer column to every input row. An empty
partition key list means one global partition. Without an ordering the
frame contains the whole partition. With an ordering it contains only
strictly preceding rows, so the first prefix is zero. Keys must be distinct
integer or text fields. Ties in a partition fail the query. Text follows
UTF-16 ordinal order, including across the supplementary character boundary.
[Lean](../lean/Cohesive/Relations/Plan.lean) enumerates peers directly.
[Rust](src/plan/query/page.rs) sorts positions and accumulates in i128.
Each published sum must fit i64.

For allocation, combine repeated lines before checking completeness. Filter
out invalid tickets before computing competition. A projected join with
`otherwise` emits one left-only projection on a miss, for example zero stock.
With fixed nonnegative stock and positive demands, the amount consumed by
earlier tickets equals `min(stock, prior)`. Each grant is the smaller of the
request and the remaining stock. Only then compute each order's granted total.

### Grouped reads on PostgreSQL

A Lean `GroupedView` binds a catalog query to a paired list and detail GET.
The query must use one text parameter and the exact registered sources of
a single PostgreSQL deployment. The [compiler](src/plan/query/sql/ordered.rs)
supports flat scans, filters, projections, projected joins, grouping with
keys, counts and sums, and both sum frames. It rejects other operators at
admission. The deployment pins the additional query separately so adding
the read preserves the application ledger identity.

A single statement reads the ledger and the external tables under one snapshot.
The strict frame uses `ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING`.
PostgreSQL sums bigint inputs in numeric and checks narrowing. A separate
duplicate check in the statement rejects ambiguous orders even if a later
filter would hide the offending rows. Location equality preserves native
index access and verifies ordinal equality. Ledger identities use the key
column. Quantities reuse the same precise-or-scaled read as online migration.

The [group projection](src/plan/view/grouped.rs) requires constant header,
priority and visibility per key and unique child keys. The list selects
visible groups by descending priority and ascending key, then applies
`take`. Detail appends the key to the route and can return hidden or
lower-ranked groups. Both read the complete result before selection.
The row limit applies to the flat result and the byte limit to both
the transferred JSON and the final web-encoded response. As with ordinary
views, exceeding either budget returns 422 `ReadResultTooLarge`. The C#
collection reader similarly treats exceeding a result limit as a domain
error. Missing storage returns 503 `repositoryUnavailable`, while ambiguous
ordering or invalid computation data returns 500 `executionFailed`. Both
routes return 405 with `Allow: GET` for other methods.

The SQL limit allows one extra row. Regardless of branch order, a duplicate
marker either reaches the host or the host has already received too many rows
to publish a result. These limits do not cap database work. SQL execution recomputes on demand.

SQLite shares window rendering. The grouped executor currently requires
PostgreSQL for exact accumulation, ordinal order and the ledger snapshot.
Standalone normalized database placement rejects these new operators
until the adapter can also preserve encounter order and semantic failures.
See [differential fixtures](../lean/Tests/Queries.lean) and the
[live read checks](examples/fulfillment/remainder.py).

## Optional keyed members on a point GET

The C# warehouse reads a projected inventory entity with an embedded order
limit. The inherited Lean ledger has no such field. The allocation contract
requires the response to omit the limit on legacy rows. A deployment can
extend just the GET, leaving workflow reads and the existing row shape alone.

```lean
private def limits := shape { sku : text, max_per_order : integer }

def withLimits (base : Deployment) : Deployment :=
  { base with lookups := [
      .integerField "stock" stockSummary "warehouse_limits" limits
        (fun l => l.sku) (fun l => l.max_per_order) "maxPerOrder" 1 2147483647] }
```

The deployment digest pins this GET. The linker requires the actual point
query and a fresh response label. The PostgreSQL interpreter supports one
optional int32 member per GET and one dedicated table per binding. The
table belongs exclusively to this deployment scope. Keys are local entity
IDs. Shared multi-tenant tables and remote authorities are unsupported.

Run `cohesive-runtime lookup-schema <deployment>` and apply the printed
DDL with the migration role before verification. The command never connects
or modifies existing tables. The host verifies the text primary key and
required integer column, then checks the declared range at read time even
on preexisting tables. There is no write grant or default value.

The [SQL compiler](src/plan/query/tables.rs) uses one statement and the
normal ledger route. As in the C# PostgreSQL and SQLite left joins, a
missing right row preserves the left row. The [reader](src/host/postgres/lookup.rs)
projects through the linked point query, omits the unmatched member and
returns 404 for a missing entity even if a lookup exists. Invalid values
and duplicate matches fail with 500. Storage outages return 503. This
presentation adds no order acceptance or reservation policy.
