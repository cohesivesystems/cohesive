# Relational programming in Lean and Rust

**Design proposal for [#707](https://github.com/cohesivesystems/cohesive/issues/707) under [#700](https://github.com/cohesivesystems/cohesive/issues/700)**

A developer should be able to define a query once, evaluate it on fixtures in Lean, then ask where each operation will run for a particular deployment. The compiler must explain which data crosses a boundary and which guarantees survive. If it cannot satisfy the contract, it must reject the plan before reading data.

```text
Lean definition → typed logical query → portable IR → Rust physical plan
                          │                                  │
                  reference evaluator              database, memory or both
                          └──── compare results and errors ────┘
```

## Start with fulfillment

Preserve the public behavior of the [reference queries](../../eng/examples/aspire-first/Orders.Model/FulfillmentQueries.cs) in the standalone service. Add one separate aggregate to exercise the language.

| Read | What the caller observes | What it tests |
| --- | --- | --- |
| Order details | An optional order with a collection of reservations | Distinguish a missing order from an existing order with no reservations. Preserve child identity and order. |
| Reservation availability | Historical reservation details with current stock when present | Keep released reservations, separate reservations for the same SKU, and missing inventory. A missing stock value differs from zero. |
| Active demand by SKU | One group per order and SKU with active reservations, with total units and count | Filter released rows before grouping. Show that a derived table and an equivalent correlated subquery agree. |

For example, order A has active reservations of two and three units for SKU X and a released reservation of seven. Order B has four active units for X. Availability for A retains the three reservation identities. Active demand for A returns **five units across two reservations**. Removing inventory X from the fixture must leave the demand unchanged and produce absent availability. An inventory lookup can deduplicate keys for transport, but it must restore every matching input occurrence.

## Original implementation milestones

For current scope, see the [relational design](Relational.md) and [Rust qualification notes](../../rust/RELATIONS-PARITY.md). The examples and remaining work below reflect the original proposal.

This document records the design and its acceptance criteria. The linked PRs
show which parts have executable examples. The [roadmap](../ROADMAP.md)
tracks what the checked-out SDK supports.

| Area | Implementation | Still open |
| --- | --- | --- |
| Logical queries | [Typed catalog](https://github.com/cohesivesystems/cohesive/pull/766), [grouping and correlation](https://github.com/cohesivesystems/cohesive/pull/770), [left joins](https://github.com/cohesivesystems/cohesive/pull/772) and [Rust snapshot execution](https://github.com/cohesivesystems/cohesive/pull/774) | Additional aggregate semantics, paging and general set operations |
| Placement | [Physical plans](https://github.com/cohesivesystems/cohesive/pull/775), [aggregate pushdown over joins and subqueries](https://github.com/cohesivesystems/cohesive/pull/780) and [live PostgreSQL and SQLite reads](https://github.com/cohesivesystems/cohesive/pull/782) | Live mixed-provider execution, metadata qualification and Cosmos |
| Applications | [Pinned HTTP reads](https://github.com/cohesivesystems/cohesive/pull/784), [typed result bindings](https://github.com/cohesivesystems/cohesive/pull/786) and [suspended partition children](https://github.com/cohesivesystems/cohesive/pull/809) | The database supplies query results. The local journal owns workflow writes. Database-backed recovery and remote workers need separate evidence. |
| Datalog | [Lean reference semantics](../Cohesive/Relations/Datalog.lean) and a [reachability proof](../Examples/Proofs/Datalog.lean) | Predicate catalogs, stratification and portable execution |

Use the [C# execution model](../../src/Cohesive.Relations/docs/EXECUTION_AND_ADAPTERS.md)
for comparison. Each Rust adapter needs its own conformance evidence.

## Author one logical query

A relation describes a reusable computation over supplied facts. A named query adds typed invocation parameters, versioned identity, source dependencies and a result contract. Follow the [language ownership rules](../../docs/architecture/language-family.md#relations). Keep storage bindings, credentials and adapter policies in application composition.

```lean
def activeDemand := relation sources fun p : DemandFilter => {
  from r of activeLines
  groupBy { orderId := r.orderId, sku := r.sku } into g
  aggregate {
    orderId := g.orderId, sku := g.sku,
    units := sum(r.quantity), reservations := count()
  }
  having d => p.minimum <= d.units
}
```

The [fulfillment example](https://github.com/cohesivesystems/cohesive/blob/3f2b04152571045d7000c3ead7e186572ce48a8d/lean/Examples/Demand.lean)
defines `activeLines` to select unreleased reservations for one order.
`DemandFilter` supplies the order ID and threshold. The host supplies
partition scope. A [catalog declaration](https://github.com/cohesivesystems/cohesive/blob/3f2b04152571045d7000c3ead7e186572ce48a8d/lean/Examples/Shared/Queries.lean)
assigns the reusable computation an operation ID and revision.

Use the same projection machinery for named queries, derived tables and nested results. Keep direct point reads available. A planner may specialize a general query to a key read only when the complete scoped key, uniqueness, projection, absence behavior and authorization agree.

### Bindings and observation contracts

1. **Resolve names in Lean.** Extend [typed expressions](../Cohesive/Model/Core.lean) with a binding environment for parameters, trusted context, source rows, outer rows, group keys and aggregate results. Check aliases and scope before assigning dense slots. Reject references to an ungrouped field after grouping. A workflow binding of a query result must carry its actual result type.
2. **Make cardinality explicit.** `One` rejects zero or multiple rows. `Optional` accepts zero or one and rejects multiple rows. `Many` accepts an empty collection. Distinguish missing bindings, nullable scalar values and empty collections. Make the behavior of predicates on absent values explicit.
3. **Preserve observations.** Record whether the caller observes a bag, set or ordered sequence. Specify equality, collation, null ordering and stable tie breakers for paging. A rewrite must preserve every observable property, including cardinality errors. Keep existing ordered evaluation compatible.
4. **Lower once.** Lean supplies reference evaluation and derives a versioned portable document. Retain source spans, exact dependencies and the logical fingerprint. Rust validates the document and prepares a physical plan. No Lean closures or database expressions enter the portable model.

### Aggregates and subqueries

Start with grouped count and sum, grouped filters and multiple measures over the same group. Follow the [existing integer aggregate contract](../../src/Cohesive.Relations/README.md#integer-totals-and-grouped-predicates). Accumulate exactly and check the declared result width at the group boundary, including groups later rejected by a filter. An empty global sum and count are zero. Grouping an empty input yields no groups.

Specify null handling, filtered and distinct inputs, average precision and rounding, empty extrema and Boolean quantifiers before admitting those operations. Add set operations, windows and temporal queries as separate capabilities with explicit evidence.

Represent correlation as references to outer bindings. Support derived tables, scalar and collection subqueries, membership, existence and anti-joins. For a per-order count, a correlated count over no children returns zero. A rewrite to preaggregation and a left join must restore that zero. Counting the outer placeholder row would return one. Test both formulations against the same fixtures. Require a bounded acquisition plan for correlated remote reads.

## Plan execution before reading data

Lean defines the observations to preserve. Rust links the artifact to actual sources and prepares a plan for a particular deployment. Prefer an exact database plan when eligible. A deployment may require database-only execution, allow a bounded split, or select an explicit in-memory target for simulation and testing.

1. **Derive requirements.** For each demanded expression and operation, record the required value semantics, output fields, lineage, ordering, completeness, authorization and snapshot guarantees. A target supporting `sum` might still lack the required accumulator width.
2. **Bind real sources.** Check the adapter profile and version against the actual schema, indexes, partition keys, collations and execution domains. Two tables using the same provider may be in different databases. A source reader that fetches records by key supplies no evidence for join pushdown.
3. **Reject invalid candidates.** Apply the [capability decisions](../../src/Cohesive.Relations/docs/CAPABILITIES.md#reading-realization-decisions) per requirement. Native and composed strategies must preserve all guarantees. Constrained strategies require validated boundaries. Overrides need attributable evidence. Report unavailable requirements at the relevant Lean source span.
4. **Choose among feasible plans.** Compare reads, transfers, latency, buffering and compute. Validate row, byte, batch, fan-out, memory and round-trip limits independently of cost estimates. Reject unauthorized movement of fields or rows before transfer. A database-only policy rules out local relational operators, including residual filters.
5. **Bind and execute.** Fingerprint the physical plan against the logical revision, exact mappings, compiler, adapter evidence and policy. Recheck that evidence when reusing a plan. If it changes, replan under the same requirements or reject. Enforce budgets at runtime. Exhaustion fails a complete-result request without publishing a partial answer. A timeout cannot silently trigger a broader scan.

### The same availability query in two deployments

The mixed placement below is a target for conformance testing. Only the single-database path has live Rust drivers. Use the [existing placement comparison](../../eng/examples/aspire-first/README.md#what-changes-with-placement) as the acceptance test. Run the standalone service without an Aspire dependency.

| Stage | One PostgreSQL database | PostgreSQL orders and reservations, Cosmos inventory |
| --- | --- | --- |
| Restrict the order and read its reservations | PostgreSQL | PostgreSQL |
| Acquire the referenced inventory | Same SQL statement | Rust deduplicates scoped keys and requests bounded Cosmos batches |
| Left join and project availability | PostgreSQL | Rust restores per-reservation rows and unmatched keys |
| Consistency | One statement snapshot | Independent observations only when explicitly permitted |

For a frozen fixture, compare both outputs with Lean. Under concurrent updates the two placements offer different consistency. If a single snapshot is required, the mixed plan must fail before I/O. Repeat this test after caching the more permissive plan. Preserve the logical fingerprint when changing source placement. A change in the requested observation contract is a separate semantic change.

### Show the developer the decision

Run `cohesive-runtime explain FILE DEPLOYMENT` for a standalone query or
`cohesive-runtime explain-queries FILE DEPLOYMENT` for a linked application.
An editor could project the same structured plans. The following mixed
placement illustrates a proposed display and limits for a future live adapter.

```text
fulfillment/reservation-availability    mixed    independent sources
01  PostgreSQL  filter scoped order, read reservation demand
02  transfer    projected demand only, at most 1,000 rows and 1 MiB
03  Rust        extract distinct (partition, sku) keys
04  Cosmos      read inventory by key, at most 10 batches of up to 100 keys
05  Rust        left join on scoped key, project and enforce response limits
    reason      inventory lies outside the PostgreSQL execution domain
    rejected    database-only would require a join across execution domains
```

Link each stage to source, evidence, enforced limits and redacted native statements. Keep planned estimates separate from measured rows, bytes, round trips, peak memory and duration. A plan diff should make a new transfer or local operator visible in review. Do not log raw parameter values or business records.

## Extend Datalog in Lean

Reuse the typed source catalog, binding environment, projections and expression rules. Keep the distinction between rows and facts explicit. A join can produce multiple equal rows. Two derivations of the same fact contribute one fact.

For a first test, take edges A → B, A → C, B → D and C → D. Both paths establish reachability from A to D. A count of distinct nodes reachable from A is three. Add D → A to test cyclic input and termination. Test a separate pair of mutually recursive predicates so the design cannot rely on a single recursive slot.

- Give every predicate a typed signature. Require each head variable and every variable in a negative literal to be bound by a positive premise or a typed input. Resolve mutually recursive definitions as a group with exact external dependencies.
- Evaluate each positive recursive group to its least fixed point. Start with a finite active domain. If a rule can generate new values without a proven bound, require an explicit evaluation budget. Rust can use semi-naive evaluation, deriving new facts from changes since the previous round.
- Allow negation and ordinary non-monotone aggregates over completed lower strata. Reject dependency cycles through negation or unsupported aggregates. Preserve the existing distinction between complete and limited results. A limited result cannot certify absence, an exact count or a permission that depends on either.
- Admit database recursion only with evidence for set semantics, snapshot consistency, termination and completeness. Otherwise require an explicitly permitted bounded Rust plan. Explain the transfer boundary and avoid an unbounded sequence of remote reads per round.

## Delivery and exit criteria

| Step | Deliverable | Evidence to advance |
| --- | --- | --- |
| 1 · [#761](https://github.com/cohesivesystems/cohesive/issues/761) | Catalog sources and lexical bindings in Lean, with a projected key read and a two-source left join | Existing point reads remain equivalent. Reject unknown names, unrelated keys, invalid scope and ambiguous output labels. Compare missing, repeated and cross-partition keys. |
| 2 · [#761](https://github.com/cohesivesystems/cohesive/issues/761) | Grouping, aggregates, correlated queries and the portable Rust in-memory evaluator | Compare canonical rows, errors and ordering with Lean. Cover empty inputs, duplicate paths, scalar multiplicity, overflow and the fulfillment fixtures above. |
| 3 · [#762](https://github.com/cohesivesystems/cohesive/issues/762) | Database-only PostgreSQL plan and an inspectable mixed plan | Demonstrate the two placements, exact plan differences and rejection before reads for incompatible guarantees. Exercise runtime limits and stale metadata. Qualify mixed execution with real adapter tests before advertising support. |
| 4 · [#763](https://github.com/cohesivesystems/cohesive/issues/763) | Predicate catalogs, stratification and portable fixed-point evaluation | Compare Rust with the Lean oracle for cycles, duplicate derivations, mutual recursion, exclusions and budget exhaustion. |

Design for recursion in step 1. Keep the first implementation small enough to review one source-to-result trace. In parallel, [#758](https://github.com/cohesivesystems/cohesive/issues/758) carries refinements through workflow inputs so dynamic quantities retain the same validation and browser bounds. Use [standalone fulfillment](../ROADMAP.md#standalone-fulfillment) for the end-to-end checks. Benchmark qualification remains a separate [#725](https://github.com/cohesivesystems/cohesive/issues/725) milestone.
