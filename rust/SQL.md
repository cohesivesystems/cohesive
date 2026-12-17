# SQL construction for Rust adapters

Application authors use Lean relations, transitions and import projections.
The planner chooses a physical recipe after checking semantic requirements
against the available evidence. The [SQL module](src/sql.rs) gives adapters
a shared target language for implementing those recipes. It has no dependency
on the Lean wire schema, SQLx, or the host.

## Writing a query

An adapter can build a single tree and compile it twice.

```rust
use cohesive_host::sql::{Dialect, Expr, Select, Table, col, param};

let demand = Select::from(Table::new("order_lines").alias("l"))
    .column(col("l", "sku"))
    .project("quantity", Expr::Sum(Box::new(col("l", "quantity"))))
    .filter(col("l", "order_id").binary_text().eq(param("order")))
    .group_by(col("l", "sku"));

let pg = demand.compile(Dialect::Postgres)?;
let lite = demand.compile(Dialect::Sqlite)?;
assert_eq!(pg.parameters(), ["order"]);
assert_eq!(lite.parameters(), ["order"]);
```

The comparison uses PostgreSQL `COLLATE "C"` or SQLite `COLLATE BINARY`.
Native SUM here assumes that the adapter has already established the input
domain, empty-group behavior and result type. The portable
[exact integer aggregate compiler](src/plan/query/sql/aggregate.rs) still
implements its own overflow checks and rounding.

## Construction contract

- Use `Table::new("t").in_schema("public")` for two identifiers. A dot in a
  name stays inside its quoted token. PostgreSQL rejects identifiers over
  63 UTF-8 bytes. SQLite compares unquoted and quoted identifiers with ASCII
  case folding. Schema metadata must come from admitted mappings.
- Bind user data with `param`. A single traversal allocates numbered slots in
  first-use order across all CTEs, scalar subqueries and the main command.
  Repeated names reuse a position. No parsing of completed SQL is involved.
  Pass the template to a driver matching `dialect()` and bind in
  `parameters()` order. Adapters own scalar validation and encoding.
- A projected INSERT uses named expressions for destination columns.
  UPDATE and DELETE require an explicit restriction. Compilation rejects
  empty projections and assignments, duplicate labels and invalid conflict
  fields. The SQLite update uses OR ABORT to override table conflict policy.
- The renderer checks grammar for the supported target profiles. It does
  not resolve database schemas, validate SQL scalar types or establish
  cardinality, isolation or authorization. Callers supply a single-row
  guarantee for scalar subqueries. The profiles assume modern SQLite with
  JSON functions, UPDATE FROM, MATERIALIZED and RETURNING, or PostgreSQL
  with the standard identifier limit.
- Inspect `Error.code`, `Error.dialect` and `Error.detail` on failure.
  SQLite rejects row claims, writable CTEs and PostgreSQL clock expressions.
  Never retry by silently removing a requested guarantee. Another physical
  plan requires a fresh placement decision.

## Current integrations

| Consumer | What the shared tree constructs | Invariant |
| --- | --- | --- |
| [Scoped reads](src/plan/query/sql.rs) | Partition and lookup predicates, mixed-plan transfer SELECT | Partition and user arguments use distinct roles even when they have the same name. A probe row detects overflow. |
| [Rooted SQLite](src/plan/query/sql/rooted.rs) | Tagged JSON scans and keyed updates | Each resource still has one UNION ALL snapshot. Physical columns are key-first for schema checks. SQL slots follow the SET fields and then the key. |
| [PostgreSQL backfill](src/plan/query/tables.rs) | Admission upsert, row claim, ordered ticket selection, projected inserts and cursor update | All writes and progress share one statement. A short write fails the checkpoint constraint and rolls everything back. |

Physical plans include SQL text in the digest. The [placement tests](../lean/Tests/Placement.py)
retain the original v4 approvals. Render a lowercase single-letter alias
without quotes and leave simple WHERE conjunctions unwrapped. Keep the
grouping of nested arithmetic and disjunctions. A future formatting change
must account for approvals and durable replay.

## C# comparison and scope

The reference [C# builders](../src/adapters/Cohesive.Adapters.Sql/README.md),
[slot tests](../src/Cohesive.Tests/Sql/SqlParameterSlotsTests.cs),
[PostgreSQL cases](../src/Cohesive.Tests/Postgres/PostgresSqlConstructionTests.cs)
and [SQLite cases](../src/Cohesive.Adapters.SQLite.Tests/SqliteSqlConstructionTests.cs)
inform the [Rust conformance suite](src/sql/tests.rs). Rust uses consuming
builders, a closed dialect enum and an in-process template. The existing
physical manifest remains the persisted representation.

The first migration leaves JSON object projections, outer joins, exact
aggregate and keyset lowering, external table snapshot unions, DDL and
fixed storage commands in their current emitters. They share applicable
identifier, collation and slot policy. Window functions, array and lateral
sources, captured constant codecs, alias allocation and formatted output
remain outside this subset. Document database adapters keep their own grammar.

## Verification

From this directory run `cargo test --locked --features databases`. The
SQLite test opens an in-memory database. To run the identical insert,
conflict update, keyed edit, read and delete cases on a disposable PostgreSQL
database, set `COHESIVE_STORAGE_TEST_URL` and run
`cargo test --locked --features databases sql::tests::live::postgres_commands -- --ignored`.
The fixture uses connection-local temporary tables. The
[live query suite](DATABASES.md) compares both adapters to Lean and checks
the approved physical plans.
