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
[exact integer aggregate compiler](src/plan/query/sql/aggregate.rs) builds
checked arithmetic, overflow reporting and floor rounding from SQL expressions.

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
| [Joins](src/plan/query/sql.rs) | Inner and left joins, JSON objects, optional projections | Right-side scope stays in ON. The admitted non-null ordinal distinguishes an absent row from a matched row with zero or false values. |
| [Pages](src/plan/query/sql/page.rs) | Ordering, keyset predicates, LIMIT, OFFSET, index keys and grouped row numbering | The planner establishes total order and text comparison evidence. Grouped pages apply the boundary after reduction. |
| [Composed queries](src/plan/query/sql/compose.rs) | CTEs, filtered measures, windows, correlated subqueries, JSON packing and failure selection | One bounded bag per materialized input. Parent occurrences stay distinct even when their keys repeat. |
| [Read tables](src/plan/query/tables.rs) | PostgreSQL snapshot with tagged UNION ALL branches, JSON keys and declared fields | One read includes the ledger. The host binds the roots array before the limit, checked at admission. |
| [Rooted SQLite](src/plan/query/sql/rooted.rs) | Tagged JSON scans and keyed updates | Each resource still has one UNION ALL snapshot. Physical columns are key-first for schema checks. SQL slots follow the SET fields and then the key. |
| [PostgreSQL backfill](src/plan/query/tables.rs) | Admission upsert, row claim, ordered ticket selection, projected inserts and cursor update | All writes and progress share one statement. A short write fails the checkpoint constraint and rolls everything back. |

### Compatibility with existing deployments

SQL spelling contributes to the physical fingerprint. The
[placement tests](../lean/Tests/Placement.py) retain the original approvals for
direct reads, joins and transfers. Composed aggregate CTEs now quote generated
names and use the renderer's expression formatting. Run `explain` again and
approve changed fingerprints before deployment. Keep the previous runtime
available for replay of histories pinned to the old statements. The logical
artifact and deployment schema are unchanged.

## C# comparison and scope

The reference [C# builders](../src/adapters/Cohesive.Adapters.Sql/README.md),
[slot tests](../src/Cohesive.Tests/Sql/SqlParameterSlotsTests.cs),
[PostgreSQL cases](../src/Cohesive.Tests/Postgres/PostgresSqlConstructionTests.cs)
and [SQLite cases](../src/Cohesive.Adapters.SQLite.Tests/SqliteSqlConstructionTests.cs)
inform the [Rust conformance suite](src/sql/tests.rs). Rust uses consuming
builders, a closed dialect enum and an in-process template. The existing
physical manifest remains the persisted representation.

- [SqlJoinProjection](../src/adapters/Cohesive.Adapters.Sql/SqlJoinProjection.cs)
  uses a presence witness for optional matches. Rust keeps that decision in
  the planner so the renderer only needs the join, null test and projection.
- [SqlOrdering](../src/adapters/Cohesive.Adapters.Sql/SqlOrdering.cs) and
  [KeysetAfter](../src/adapters/Cohesive.Adapters.Sql/SqlConstruction.cs)
  align ordering and continuation terms. C# additionally supports nullable
  keys and explicit null placement. Rust admits required, uniquely ordered
  keys. Uniform directions use tuple comparison. Mixed directions use an
  inclusive first-key bound plus strict lexicographic comparisons. The same
  terms supply the candidate index, with table qualifiers removed.
- PostgreSQL uses exact numeric accumulation and ordered JSON aggregation.
  SQLite uses bounded signed limbs, ordered input to JSON aggregation and
  explicit JSON tagging across subqueries. Logical labels are literal keys.
  The shared renderer quotes them independently from identifiers and rejects
  duplicate labels and objects wider than 50 fields.

Storage-specific DDL, the [indexed JSONB lookup](src/host/postgres/catalog.rs)
paired with the partial index predicate, and fixed storage commands remain in
the adapter. The DSL has no general lateral sources or alias allocator.

## Verification

From this directory run `cargo test --locked --features databases`. The
SQLite test opens an in-memory database. To run the identical insert,
conflict update, keyed edit, read and delete cases on a disposable PostgreSQL
database, set `COHESIVE_STORAGE_TEST_URL` and run
`cargo test --locked --features databases sql::tests::live::postgres_commands -- --ignored`.
The fixture uses connection-local temporary tables. The
[live query suite](DATABASES.md) compares both adapters to Lean and checks
the approved physical plans.

## Rendering cost

[SqlParameterSlots](../src/adapters/Cohesive.Adapters.Sql/SqlParameterSlots.cs)
keeps the C# binding order in a list and resolves runtime names through a
case-sensitive dictionary. The [Rust allocator](src/sql.rs) borrows keys
from the input tree until the final template takes ownership. It uses the
ordered vector alone for up to 16 distinct keys, then builds a lookup index
once. Only the vector determines marker numbers. The same allocator serves
typed query arguments and keeps the trusted partition separate.

A local threshold sweep found little benefit from hashing the first few
names. At 64 distinct names, switching after 16 took about 3.7 µs against
5.7 µs for a linear scan. The extra index uses memory proportional to the
number of distinct names during compilation. Repeating one name never
creates an index. The SQL writer starts with 128 bytes for small commands
and appends escaped identifier spans, numbers and placeholders directly.
One-digit positions append a single ASCII digit. Larger slot numbers use
the integer formatter. The finished template owns the text and each distinct
binding name.

During the relational migration, a comparison against `0119ff55` found
that formatting every repeated marker cost more after extending the
expression renderer. With the single-digit path, 1,024 references to one
parameter took 9.09 µs versus 14.95 µs at that revision. The 1,024 distinct
case took 55.54 µs versus 56.22 µs. All ten cases emitted identical SQL and
bindings with unchanged allocation counts. These timings measure the
standalone renderer on the development machine.

To compare the working tree against the original DSL, run from the repository
root with that trusted commit available locally.

```sh
python3 rust/bench/sql.py 46bf069339d3812dd7040fb99d2e4e28fd607f81
```

The [driver](bench/sql.py) compiles the [same standalone harness](bench/sql.rs)
against each revision with `rustc -O`. Separate counting builds verify the
SQL text and ordered bindings and count allocator calls for one operation.
Timing builds use 100 warmups and nine timed batches per case, with 20,000
iterations for each small case and 40,000 divided by width for wider cases.
The report takes the median of six batch medians per revision, alternating
the order in pairs. Each iteration includes dropping the result.

The wide cases project either distinct names or one repeated name. They
measure rendering alone. The aggregate and dispatch edit cases also measure
tree construction plus rendering. Driver I/O, placement, and database
execution are outside these measurements. The host reuses admitted templates
when executing requests.

Local example on Apple Silicon (arm64 macOS, rustc 1.98.1, optimized),
comparing `46bf0693` with `20c52c20`. The timing and allocation runs used
separate executables. All ten cases matched on SQL text and ordered names.
The last two columns count allocation calls and reallocation calls separately.

| Operation | Before µs | After µs | Speedup | Allocations before → after | Reallocations before → after |
| --- | ---: | ---: | ---: | ---: | ---: |
| Aggregate build and render | 1.185 | 0.570 | 2.08× | 36 → 23 | 14 → 0 |
| Aggregate render | 0.849 | 0.200 | 4.24× | 18 → 5 | 14 → 0 |
| Edit build and render | 1.011 | 0.522 | 1.94× | 35 → 21 | 8 → 0 |
| Edit render | 0.777 | 0.261 | 2.97× | 21 → 7 | 8 → 0 |
| 64 distinct | 8.485 | 4.462 | 1.90× | 132 → 70 | 66 → 6 |
| 64 repeated | 3.618 | 1.313 | 2.76× | 132 → 4 | 7 → 2 |
| 256 distinct | 76.313 | 16.713 | 4.57× | 516 → 264 | 262 → 10 |
| 256 repeated | 13.804 | 4.543 | 3.04× | 516 → 4 | 9 → 4 |
| 1,024 distinct | 1,025.643 | 63.618 | 16.12× | 2,052 → 1,034 | 1,034 → 14 |
| 1,024 repeated | 58.605 | 17.432 | 3.36× | 2,052 → 4 | 11 → 6 |
