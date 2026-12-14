# Push a scoped aggregate into a database

[ActiveDemand](../lean/Examples/ActiveDemand.lean) exports the existing
[fulfillment query](../lean/Examples/Demand.lean). It selects active
reservations for one order, groups by order and SKU, sums units, counts
reservations and applies a minimum to each total. The trusted caller supplies
the partition separately.

From `lean/` or an unpacked SDK with its binaries on PATH, run

```sh
cohesive query Examples/ActiveDemand.lean demand.cohesive
cohesive-runtime explain demand.cohesive Examples/Placement/postgres.json
cohesive-runtime explain demand.cohesive Examples/Placement/sqlite.json
```

Both reports should show `location: database` and a single statement.
Inspect `stages[0].parameters` to bind arguments in first-use order.
For this query the slots are partition (text), orderId (text) and minimum
(signed 64-bit integer). With the [fixture](../lean/Examples/Proofs/Demand.lean)
and inputs `west`, `A`, `5`, both engines return

```json
{"rows":[{"orderId":"A","sku":"X","units":5,"reservations":2}]}
```

The two active lines contribute 2 and 3. The released line contributes
nothing. SKU Y has one unit and misses the threshold. The CLI compiles SQL.
The [test harness](../lean/Tests/Aggregates.py) supplies database connections,
physical rows and typed arguments. Live Rust drivers remain separate work.

## Eligibility

The [planner](src/plan/query/aggregate.rs) accepts a complete global or keyed
group over one scoped scan. A mandatory equality between an indexed text
field and a named parameter must occur in the row filter. The declared index
starts with partition and that field. A direct projection may precede
grouping. The final filter over measures implements `having`.

- Keys and numeric or distinct selectors use direct scalar fields. Grouping
  retains keys omitted from the result. Text comparison uses binary equality.
- Measures include count, distinct count, sum, minimum, maximum, floor
  average, any and all. Each can have a local filter. Predicates can use
  fields, named parameters, Boolean literals, equality, integer `<=` and
  conjunction. All referenced source fields require exact non-null mappings.
- See [placement](PLACEMENT.md) for the required ordering, schema, snapshot
  and encoding evidence. SQLite needs JSON functions and support for
  materialized CTEs (3.35 or later). Integer storage classes matter for
  arithmetic and Boolean columns must contain 0 or 1.
- Computed projections, groups over joins, correlation and partial aggregate
  transfers have no remote recipe. A rejected deployment reports the
  logical node and reason. Explicit local evaluation remains available.

## Results and limits

The [renderer](src/plan/query/sql/aggregate.rs) returns a single JSON value.
The first source ordinal in each group determines output order and failure
precedence. Within a group the first failing measure wins. The statement
checks every group for errors **before** applying the final filter. A sum
outside i64 yields `{"error":{"overflow":"units"}}` for a measure named
`units`, even when the group would fail the threshold.

An empty keyed input yields no groups. An empty global input yields one
group. Counts and sums start at zero, any at false and all at true. An
empty minimum, maximum or floor average yields a named failure such as
`{"error":{"empty":"mean"}}`. Measure-local filters can empty one measure
without removing the group.

Set `adapter.maxAggregateRows` on the SQL binding to a value from 1 through
1,000,000. The default is 1,000,000. The statement probes for one extra
matching row after partition and row filtering, before grouping. For example,
a cap of 2 on the example above returns `{"error":{"workLimit":2}}`. This
resource failure takes precedence over measure evaluation. No partial
groups escape. The cap bounds accumulator input. It provides no bound on
rows examined by the database, bytes read or final JSON size.

## Exact arithmetic

Lean computes the mathematical sum and checks the final result. For example,
`[INT64_MAX, 1, -1]` must succeed. An average may also be representable
when its numerator exceeds i64. `avgFloor([-2, 1])` must yield -1.

| Reported accumulator | Strategy |
| --- | --- |
| PostgreSQL `numeric` | Accumulate exactly, range-check the sum before casting, and use integer quotient and remainder for floor averages. |
| SQLite `signedLimbs32` | Split each input at B = 2³² using signed integer division and remainder. Sum both parts independently, keeping every intermediate in i64 under the input cap. |

For SQLite let H and L be the high and low sums. Normalize the high part
as `H + floor(L/B)` and check that it fits signed 32 bits before multiplying
by B and adding the nonnegative low remainder. For an average of n inputs,
use `trunc(H/n)*B + floor(((H % n)*B + L)/n)`. Here % has the sign of the
dividend. Both dialects subtract one from a truncated quotient exactly when
the remainder is negative.

[Lean proofs](../lean/Examples/Proofs/AggregateArithmetic.lean) cover these
identities and bound the remaining numerator under a conservative 2³⁰
input ceiling. The compiler checks that the maximum probe fits that ceiling.
The proofs concern integer arithmetic. Run `python3 Tests/Queries.py` for
SQLite or add `--postgres` for both engines using the local PostgreSQL 16
Docker image. These tests compare the SQL results and errors with the
[Lean evaluator](../lean/Tests/Queries.lean).
