# Maintaining a relational transformation

[Issue #1224](https://github.com/cohesivesystems/cohesive/issues/1224) connects
the C# [rooted synchronization work](https://github.com/cohesivesystems/cohesive/issues/698)
to [typed flows](Interactions.md) and [cross-store migration](Migrations.md).
Local replay and [durable PostgreSQL subscriptions](Subscriptions.md)
use the same rooted projection as a full read.

## One transformation, several interpretations

Let `F(S)` denote the complete **keyed** result of a relation or a family
of destination relations on a valid source observation `S`.

| Interpretation | Observation and obligations |
| --- | --- |
| Query | Read a result at one observation. A missing optional lookup can yield null. |
| Materialization | Keep a keyed result, its source revision and any dependencies needed for refresh. |
| Migration | Construct every required destination at a pinned cut. Verify keys, values and coverage before accepting the candidate. |
| Synchronization | Advance a result through a retained sequence of changes. At each accepted boundary the result must agree with a clean rebuild. |
| Online migration | Additionally fence writers, reconcile at the final position and transfer authority with an explicit recovery plan. |

A target schema expressed through total, identity-preserving paths in a
source schema admits the pullback interpretation Δ described in the
[C# migration design](../../docs/design/relation-data-migrations.md).
The mapping goes from the target schema to the source schema. Instance
data travels in the opposite direction. A required path is an obligation.
A check on one cut supplies evidence for that cut. A general schema law
requires a separate justification.

The author can also declare relational transformations with explicit
multiplicity and identity. OrderSplit groups agreeing projections on the
chosen customer ID. Inferring this identification from column names
would change the domain. Neither grouping nor an arbitrary join by itself
establishes a left or right pushforward (Σ or Π). Reserve those names
for operators with the corresponding laws. A split can lose information,
so successful replay supplies no general inverse or rollback guarantee.

## Inspect and run OrderSplit

The [example](../Examples/OrderSplit.lean) defines `extract` and `embed`
once. The following declaration derives the maintenance graph.

```lean
def destinations := [extract.extent, embed.extent]
def maintenance := Synchronization.migration destinations

def syncOrders := subscription "orders" {
  maintain := maintenance
  source := sales
  settlement := .explicit
}
```

`sales` is the [independent change catalog](Subscriptions.md#declare-a-change-source).
`maintenance.graph` describes the transformation before binding.
`syncOrders.graph` scopes publication and settlement to the consumer.
[Realization](Subscriptions.md) selects the physical resources separately.

For the [Load Search relation](../Tests/Nested.lean), the equivalent entry
point is `Synchronization.view search ⟨"load/search", 2⟩ "test"`. The view
uses the driver's identity even if it is hidden in the result. Both
entry points use the projection's exact input roles. An order input
contributes to two computations but has a single feed.

From `lean/`, these commands require no running database.

```sh
lake build
cargo build --manifest-path ../rust/Cargo.toml --locked --bins
bin=../rust/target/debug
lake env lean --run Examples/OrderSplit.lean graph
"$bin/cohesive" migration Examples/OrderSplit.lean /tmp/orders.cohesive
lake env lean --run Examples/OrderSplit.lean replay |
  "$bin/cohesive-runtime" migration /tmp/orders.cohesive replay
```

The first page moves order 19 from customer 17 to customer C. Customer
17 remains because orders 17 and 18 still contribute. The second page
corrects product A. Only orders 17 and 18 need new projections. Both
pages have position 1 because orders and products are independent inputs.
The result reports the artifact revision, complete extents, checkpoints
and affected **source roots** per destination. The same protocol is
available as `cohesive-runtime mapping-backfill FILE replay`.

## Derivation and execution

```mermaid
flowchart LR
    F[Committed images] --> I[Impact]
    I -->|Root keys| H[Hydrate]
    S[Source snapshot] --> H
    H --> P[Project]
    P -->|Replacements and deletions| M[Maintain contributions]
    M --> B[Publish all branches and progress]
    B -->|Committed receipt| A[Settle input]
```

[Lean](../Cohesive/Relations/Synchronization.lean) links typed computation
ports, including an ordered occurrence per source and a receipt addressed
to each subscription. The delivery requirements include retention until
settlement. The incoming position belongs to the feed and accompanies the
page through execution. The graph is an inspection of dependencies and
handoffs. It alone cannot establish a provider's recovery guarantees.

[Rust](../../rust/src/plan/rooted/sync.rs) fuses those stages over the
admitted rooted plans. It consumes Lean-generated page and response codecs.
There is no separate graph file to edit or general-purpose graph scheduler.
The projection, identity policy and table roles remain in the original
artifact. The replay provider supplies the whole input snapshot in memory.

1. Build each branch once. Keep the projection and dependency memberships
   **per source root**. Record every requested lookup key, including misses
   and intermediate hops. A later insert into an empty lookup can matter.
2. Apply a page in source order. A before image must match the retained
   row exactly. Root edits invalidate both identities, child moves invalidate
   both owners, and lookup edits invalidate roots that requested either key.
3. Union dirty roots per branch. Re-evaluate only those roots against the
   resulting snapshot. Remove prior contributions even when a root vanished.
   Replace their dependencies. For a derived identity, regroup the remaining
   contributions and check whole-row agreement after the complete page.
4. Expose a new position only after all destinations pass. A conflicting
   identity or unresolved required hop prevents a successful result.
   A local failure discards the request. Recover by replaying the baseline
   and the retained prefix. No command here modifies a live generation.

`Synchronization.page` accepts one typed collection path and a nonempty list
of `Rooted.Change` values. Each input starts at zero and advances by one.
Only an identical retry of that input's latest page is a no-op. Gaps, older
positions, conflicting retries and mixed-input pages fail. The bounded
profile uses up to 100 pages of 100 changes each, 1,000 rows per source,
4 KiB per input row, 16 MiB serialized result and 2 MiB CLI input.
Migration destinations retain the 4 KiB document limit. The local profile
scans source and dependency sets and regroups outputs on every page.
Only projection work is incremental. No throughput claim follows.

## State, occurrences and evidence

The correctness condition is `maintain(F(S), changes) = F(apply(S, changes))`
at each successful boundary, including absence of deleted keys. A stop
moving from A to B to C can invalidate three roots. A current-state view
can refresh each once at the final observation. Movement history still
owes both occurrences. A billing workflow also owes effect evidence.

Lean proves two restricted laws. `refresh_exact` requires every unchanged
selection outside the dirty set to agree with the rebuild. `refresh_union`
permits combining dirty sets at the **same** final observation. Neither
proves coverage for arbitrary routing or allows dropping occurrences.
The [differential harness](../../rust/examples/synchronization.py) compares
each prefix against fresh Lean evaluations for Load Search and OrderSplit.
It checks dependency replacement after an owner move, missing lookup
recovery, deletion of the last contributor, page-wide renames, conflicts,
position gaps and redelivery. Run the rooted suite described in
[Migrations](Migrations.md#qualification-and-differences-from-c).

## Requirements for additional live providers

The C# [builder](../../src/Cohesive.Storage/Materialization/Authoring/RootedSynchronization.cs)
checks complete input binding, capability evidence, delivery bounds and
stable feed identity. The [subscription coordinator](https://github.com/cohesivesystems/cohesive/pull/709)
and [MongoDB and PostgreSQL feed bindings](https://github.com/cohesivesystems/cohesive/pull/1217)
supply the conformance cases for [retained subscriptions](Subscriptions.md). The local interpreter assumes a trusted
baseline and complete caller-supplied changes. It cannot detect a change
omitted from an otherwise contiguous log.

The [native CDC profile](NativeCdc.md) binds PostgreSQL and MongoDB
inputs with a writer fence at provisioning. Evaluate additional realizations
against the following requirements and diagnose missing evidence.

- Bind one scoped feed per input. Pin the projection revision, physical
  source identity, provider limits and selected capability evidence.
  Require a retained baseline plus catch-up, complete mutation coverage,
  before images or an equivalent retained membership index, and replay.
- Treat provider positions as opaque within their physical scopes.
  An idle MongoDB cursor can advance a resume token without delivering a
  row. A PostgreSQL replication position has its own acknowledgement rules.
  Neither is the local integer replay position. Independent positions
  alone cannot establish a consistent cross-database transaction.
- Commit destination updates, reverse dependencies and conditional
  checkpoint advancement together. If storage spans authorities, require
  an equivalent staged publication protocol or reject that placement.
  Re-read progress after ambiguous completion. Retry any owed provider
  acknowledgement before reading another page. Require explicit settlement
  only for feeds with that obligation.
- Qualify restart, lost acknowledgement, retention expiry, stale fencing,
  transaction boundaries, bounded work, backpressure and lag reporting.
  Use clean rebuilds at comparable cuts. Keep writer handoff separate.
