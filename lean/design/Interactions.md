# Interaction graphs and channel realization

[Tracking issue #1184](https://github.com/cohesivesystems/cohesive/issues/1184)
covers the first stage. The application declares behavior once. The compiler
extracts who can communicate, what crosses the boundary and where a response
can go. Deployment selects how each communication happens.

## Inspect the graph today

From `lean/`, run `lake build`, then use the
[fulfillment example](../Examples/Interactions.lean).

```sh
lake env lean --run Examples/Interactions.lean
lake env lean --run Examples/Interactions.lean fulfill
```

The first command prints the full graph as JSON. The second selects outgoing
edges of the existing `fulfill` workflow. In Lean the same inspection can
start with a typed declaration.

```lean
import Examples.Benchmark
open Cohesive.Portable Benchmark

#eval do
  let graph ← IO.ofExcept service.interactions
  IO.println (Lean.toJson (graph.outgoing (.workflow fulfill))).pretty
  IO.println (Lean.toJson (graph.incoming (.event StockDepleted))).pretty
```

The workflow has five read sites and four command calls. One of those calls
releases stock if order submission fails. The stock transition emits
`StockReserved` on the successful path and `StockDepleted` only when the last
unit is reserved. Neither the number of HTTP bindings nor the number of enum
cases determines the number of interactions.

The [graph](../Cohesive/Portable/InteractionGraph.lean) is a directed multigraph.
A site says an interaction is present in the program. It does not establish
path feasibility, runtime multiplicity or successful delivery. Traverse
`incoming` and `outgoing` by node and filter by `use`. Ownership and reads
are structural dependencies. A request has an outward direction and one
return route per possible outcome. A path through a shared contract vertex
does not authorize a reply to a different caller. Respect the caller, site,
outcome and producer selector when interpreting edges.

| Entry point | Source of truth |
| --- | --- |
| `Application.interactions` | The linked application, including private operations, their bodies and logical views required by APIs |
| `InteractionGraph.derive` | An already linked definition, optionally enriched with semantic consumers |
| `Deployment.interactions` | A checked deployment, including private subscriptions and materializations without a GET |
| `Interaction.interactions` | The separate transition request profile, including the three private commands and the inline or deferred settlement choice |

Inspection performs no I/O, SMT checks or runtime registration. The original
IR owns payload shapes, predicates, request mappings and policies. The graph
uses its exact local IDs and revisions, with separate namespaces for operations,
events, projections and consumers. Each edge retains the declaration source
where available and the path to the use within the body. Continuations are
visited once, including cyclic schedules. Repeated calls and self-joins keep
separate paths. Scans come from the query tree, which can use fewer sources
than its input catalog. Multiple routes to one consumer share one subscription.

The JSON is an inspection projection. Recompute it from the linked revision.
Never use an array index or body path as a durable occurrence ID. Published
definition fingerprints belong to the existing definition index. Any future
persisted plan must bind those fingerprints and the graph interpretation
version. The existing executable artifact and its Rust admission stay unchanged.

### Boundaries of the first stage

* A scheduled adapter instruction can reference a contract outside the local
  catalog. An await names an input without enough information to infer a
  sender or even an event versus a signal. The graph keeps the incoming
  contract open. A signal retains its address expression. A timer or control
  transfer alone introduces no communication.
* A transition's anonymous text or record output is scoped to the producer.
  Named subscriptions require the precise published schema and optional
  producer revision. A declaration alone creates no emission edge.
* Query and command dependencies come from bodies. API dispatch, response
  shaping, imports, database tables and worker control routes are outside this
  graph. Existing page publication is a deployment of an ordered query.
  An inherited queue does not imply a new domain event subscription.
* Graph inspection does not certify a compatible channel or infer a missing
  trigger. Applications currently declare some consumer requirements through
  API views and others only in deployment. Make semantic subscriptions
  independently authorable before moving placement policy between services.

## The warehouse acceptance case

The warehouse owns a retained log of line changes. The index worker already
knows how to poll that log and record receipts. Reviews and the archive want
independent histories of reassignment occurrences.

```mermaid
flowchart LR
    Line -->|committed images| Reassignments
    Reassignments -->|subscription| Reviews
    Reassignments -->|subscription| Archive
    Picks -->|scans| Line
```

This is a logical slice of the [warehouse model](../Examples/Reassignment.lean).
The index can coalesce dirty locations. History must retain distinct moves
even when their payloads are identical. Attaching the archive must preserve
the index receipt and review progress. A physical plan might use a producer
outbox, an inherited page inbox and separate subscriber ledgers, or a
different set of resources satisfying the same requirements. The inherited
page inbox accepts keys and delegates deduplication to a trusted routine.
It cannot stand in for a general event inbox.

## Channel plan

1. **Extract interactions** (implemented here). Keep the graph derived.
   [Conformance examples](../Examples/Proofs/InteractionGraph.lean) cover
   conditional emission, typed calls, compensation, child workflows,
   scheduled waits, settlement, independent consumers and stale links.
2. **Declare channel requirements.** Bind requirements to an exchange,
   direction or subscription. Infer mandatory needs from typed operations,
   recovery and maintenance semantics. Show provenance for defaults and
   overrides. Keep a logical consumer distinct from its competing workers.
3. **Compile realizations.** Join requirements to coherent capability
   variants using the [relational plan](Relational.md). Include exact resource
   configuration, partition, authority and evidence. Reject incompatible
   combinations before ranking by cost, latency or placement preferences.
4. **Qualify existing capture.** Interpret the warehouse graph via local
   PostgreSQL capture and via the inherited log and index. Rerun the
   inherited-outbox and reassignment probes. Require rollback, replay,
   independent pause, preserved IDs and recovery across interrupted commits.
5. **Add explicit receivers.** Declare event-triggered processes and directed
   entity commands with typed payload projections and authority selection.
   Resolve subscriptions without requiring exposure through an API.
6. **Realize request/reply.** A coupled invocation and paired one-way channels
   share two logical directions. Preserve correlation, outcome identity,
   reply authority, deadlines, cancellation, late replies and ambiguous
   completion. Never move a state commit across an inline wait. Qualify the
   freight example against synchronous and durable profiles.
7. **Extend adapters.** Compare in-process execution, partitioned document
   stores, retained logs, leased queues, HTTP/RPC, sessions, datagrams and
   durable engines. Select capabilities per configured adapter. Rust owns
   execution, transport, credentials and observations.
8. **Assure the whole graph.** Attach Lean proofs, bounded checks, simulations,
   provider assumptions and optional operational observations to obligations.
   Recheck after model or capability drift. Distinguish safety from liveness
   assumptions such as eventual worker recovery and sufficient retention.

### What a realization must explain

For each direction consider topology, routing and isolation, framing, retention,
progress, ordering scope, redelivery, settlement, flow control, cancellation,
security and resource limits. Report native, composed, conditional or unavailable
support. Record accepted risks explicitly with scope and owner. A waiver is
never evidence of a stronger guarantee.

For a committed event, check the cuts between the producer commit, transport,
consumer commit and acknowledgement. A local transaction can cover several
cuts. Across authorities the compiler needs evidence for durable capture,
stable logical identity, retry, deduplication and settlement after durable
progress. Protocol-level duplicate suppression alone cannot prove a business
effect happens once. Preserve uncertainty after an ambiguous external call.

For example, a transient transport alone cannot support replay of all moves.
A retained source plus a recoverable subscriber may supply it if identity,
retention and recovery are compatible. An inherited queue of dirty locations
loses multiplicity and fails the history requirement even when durable.

## C# reconciliation

* [InteractionContractCatalog](../../src/Cohesive/Execution/InteractionContractCatalog.cs)
  links exact contract families, revisions, fingerprints and terminal outcomes.
  Lean uses linked local references before publication. It currently lacks a
  full external interaction catalog.
* [ProcessRequestRequirements](../../src/Cohesive.Processes/Compilation/ProcessRequestRequirements.cs)
  inventories uses by node, distinguishing external requests from child
  processes. Exhaustive Lean matches cover the process, transition and query
  unions. The [emission lowerer](../../src/Cohesive.Transitions/Execution/TransitionEmissionEnvelopeLowerer.cs)
  leaves occurrence and causation evidence to execution.
* [ChannelInteractionBindings](../../src/Cohesive/Execution/ChannelInteractionBindings.cs)
  preserves paired and coupled directions. [ChannelRequirements](../../src/Cohesive/Execution/ChannelRequirements.cs)
  and [ChannelRealization](../../src/Cohesive/Execution/ChannelRealization.cs)
  separate needs from capability variants and disallow mixing evidence across
  alternatives. Retain that rule for compositions.
* Reuse the [request and atomicity crash cases](../../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs)
  and [materialization progress cases](../../src/Cohesive.Tests/Storage/MaterializationChannelSemanticsTests.cs)
  when implementing execution. A static graph cannot attest those outcomes.
