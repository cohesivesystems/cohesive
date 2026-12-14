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
| [SQL construction](../src/adapters/Cohesive.Adapters.Sql/README.md), [parameter slots](../src/adapters/Cohesive.Adapters.Sql/SqlParameterSlots.cs) and [PostgreSQL dialect](../src/adapters/Cohesive.Adapters.Postgres/PostgresSqlDialect.cs) | The [SQL renderer](src/plan/query/sql.rs) shares quoting, slot reuse, ordering and query construction. Dedicated typed partition and argument slots avoid name collisions. | Check quoted physical names, 63 versus 64 UTF-8 bytes, one reused partition slot and deterministic fingerprints after mapping reordering. |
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
  Registration against actual metadata, connection affinity, cancellation,
  keyset paging, continuation integrity and provider telemetry remain open.
  The work guard and simulated payload counters do not measure provider
  memory, wire bytes or billed reads. The current SQL recipe requires
  non-null scalar inputs and a unique ordinal. Nullable operands, contributor
  identity, wider joins, temporal values and paging need separate contracts.
