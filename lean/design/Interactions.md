# Interaction graphs and channel realization

[Tracking issue #1184](https://github.com/cohesivesystems/cohesive/issues/1184)
covers the first stage. The application declares behavior once. The compiler
extracts who can communicate, what crosses the boundary and where a response
can go. Deployment selects how each communication happens.

[Cross-store migration](Migrations.md) uses one catalog snapshot shared by
all destination materializations. [Incremental synchronization](Synchronization.md)
derives the impact, hydration, projection, publication and settlement flows.
A live migration would additionally require continuous change delivery
from an exact baseline and a separate writer handoff.

## Inspect the graph today

From `lean/`, run `lake build`, then use the
[fulfillment example](../Examples/Interactions.lean).

```sh
lake env lean --run Examples/Interactions.lean
lake env lean --run Examples/Interactions.lean fulfill
lake env lean --run Examples/Interactions.lean reserve
```

The first command prints the full graph as JSON. The second selects outgoing
edges of the existing `fulfill` workflow. The third shows the typed ports of
`takeStock`. In Lean the same inspection can start with a typed declaration.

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

## Computations and typed ports

[Stage 2](https://github.com/cohesivesystems/cohesive/issues/1190) adds a
[computation interface](../Cohesive/Portable/Computation.lean) to the graph.
A node can own durable state, transform a row, maintain a result, run a
workflow or evaluate a pure expression. Those behaviors retain their own IR.
A port describes one kind of value crossing that boundary. Contract vertices
such as `StockDepleted` let us name the same fact across publishers and
subscribers without inventing an executable broker node.

```lean
#eval do
  let graph ← IO.ofExcept service.interactions
  IO.println (Lean.toJson (graph.computation? (.transition takeStock))).pretty
```

| Computation | Inputs | Outputs |
| --- | --- | --- |
| `takeStock` | Normalized quantity with its refinement, inventory snapshot | Reservation result and the two possible named publications |
| `fulfill` | Workflow arguments and operation results | Operation arguments and workflow result |
| Catalog query | Parameters and snapshots from actual scans | Collection of projected rows |
| Reassignment projection | Before and after images of the same Line update | One kind of occurrence, shared by reviews and archive |
| Freight `applyDistance` | Success reply containing meters, mapped command and load snapshot | Transition result |
| Pure expression | Structural input record | The expression's indexed result |

The freight route has its own input role on the handler. The route mapping
stays in the request definition. A raw reply cannot directly satisfy the
handler's command port. Similarly, a read dependency points from a query to
its source while observations flow from the source to the query. A repeated
scan or call has a distinct site but can share a port. An ownership edge alone
does not create a message. State mutation remains internal to the entity
authority. A result port describes the logical value on completion, without
promising completion or a committed write.

An output port plays the role of a `Source` and an input port the role of a
`Sink`. These are aliases for `Port .output` and `Port .input`. A single
transition accepts a command at one port and publishes facts at others.

`source.connect sink` accepts only an output and an input. It checks nominal
role, exact revision, producer filter, constraints and structural type,
including nested layouts and enum cases. On success it returns a Lean function
that transports the value by equality of its types. It never stores a closure
in IR. The [checks](../Examples/Proofs/InteractionGraph.lean) prove that a
two-expression pipeline agrees with direct evaluation for every integer.
An external scheduler instruction with only a reference remains unresolved,
even when both ends lack a schema. Changes can recover the row type from a
linked query catalog. A bare source reference leaves the images unresolved.

This is a local compatibility check. A match assumes normalized values.
Validation of actual data, multiport coordination, correlation, evidence of
publication and physical delivery are separate. Composition across catalogs
will require definition pins and explicit mappings for schema evolution.
The graph is derived, so applications gain these interfaces without writing a
second list of nodes and wires.

## First-class flows and channel capabilities

[Stage 3](https://github.com/cohesivesystems/cohesive/issues/1194) introduces
a **flow** as one named composition from a source port to a sink port.
A **channel** supplies a set of alternative configurations for carrying flows.
A **delivery** is a runtime occurrence. Retrying a delivery does not create a
new flow. One transition can publish to multiple independent consumers. A
request and its reply can occupy different flows on the same channel.

The [warehouse example](../Examples/Flows.lean) declares two private consumers
of the same change projection. Each flow has an identity and revision of its
own. Neither mentions a queue, database or worker.

```lean
def warehouseFlows := flows {
  "warehouse/review-moves" 1 from (.changes reassignments.target) to (.subscription reviews.target) {
    delivery := .atLeastOnce
    recovery := .untilSettled
  }
  "warehouse/archive-moves" 1 from (.changes reassignments.target) to (.subscription archive.target) {
    delivery := .atLeastOnce
    ordering := .named "warehouse/line"
    recovery := .replay archiveWindow
  }
}
```

Run the example from `lean/` to see the port types, source locations, assumptions
and per-flow reasons for rejecting each configuration.

```sh
lake build Examples.Flows
lake env lean Tests/Flows.lean
```

| Candidate assumptions | Reviews | Archive |
| --- | --- | --- |
| Queue with independent receipts until settlement | Satisfied | Missing per-line order and one day of replay |
| Retained log with ordered replay and durable pending work for each reader | Satisfied | Satisfied |
| Retained log without durable pending work | Missing settlement coverage | Satisfied |

These are illustrative profiles. A log window can expire before a stalled
consumer settles its last message. A queue can discard a message immediately
after settlement. This is why the last and first rows together cannot satisfy
a binding that requires **one** configuration to serve both flows.

### Linking and matching

1. Import `Cohesive.Portable` for the [flows syntax](../Cohesive/Syntax/Flow.lean).
   Call `graph.linkFlows warehouseFlows` on an application or deployment
   graph. For standalone operators, pass their interfaces and a graph revision
   to `Flow.link`. The [linker](../Cohesive/Portable/Flow.lean) requires a
   unique common boundary, then applies `Port.connect`. For example, an
   entity supplies two images to a change projection. Select the intended one
   with `via (.image line .before)` or `via (.image line .after)`. Missing,
   ambiguous, incompatible and duplicate directions return structured errors.
   The linker never picks a port by array position or infers a publisher from
   a message's field layout.
2. Import `Cohesive.Channel` for [channel assessment](../Cohesive/Channel.lean).
   Pass a group of linked flows to `warehouseChannel.assess`. The assessment
   maps best-effort delivery to scoped packets, at-least-once delivery
   to reliable retry and at-most-once to duplicate suppression. Protocol exactly-once requires both in one configuration.
   Neither establishes a single business commit. Occurrence flows also require
   preservation of distinct logical identities. Shared use defaults to
   independent routing and progress. [Materialization subscriptions](NativeCdc.md#inspect-the-channels-behind-the-subscription)
   explicitly request `.coupled` progress for branches sharing a checkpoint.
   The variant must then supply `.coupledProgress`. Named order must match
   exactly. Positioned replay requires an order and a positive window at
   least as large as requested. `.untilSettledAndReplay ms` requires both
   that window and durable pending work in the same variant.
3. An invalid profile or malformed binding fails assessment. A well-formed
   report can still have **no match**. Check `report.selected?` to obtain
   the first complete variant by ID. Inspect the alternatives to explain
   rejection. `Report.selected_complete` proves that a selection has a single
   recorded alternative with zero gaps. The [checks](../Examples/Proofs/Flows.lean)
   cover split evidence, missing occurrence identity, exact retention limits,
   direct calls, replies, event subscriptions and ambiguous images.

A direct flow adds an explicit demand to an existing interface. It does not add a
trigger, change workflow sequencing, replace an existing storage or atomicity
requirement, or prove that either endpoint can run. This version checks one
proposed grouping within one local catalog. Revisioned evidence references
identify assumptions, without verifying provider behavior. The PostgreSQL interpreter
accepts only the checked relational subset described below.
Cross-catalog pinning, general projections between arbitrary ports, composing several
channels for one flow and automatic placement remain planned.

## Composing a reliable channel over datagrams

[Study #1211](https://github.com/cohesivesystems/cohesive/issues/1211)
asks whether two logical streams can progress independently on one ordered
connection. Run the [experiment](../Examples/Multiplex.lean) from `lean/`.

```sh
lake build Examples.Proofs.ReliableChannel Examples.Proofs.Multiplex
lake env lean Tests/Multiplex.lean
```

The client interleaves two messages on each stream. Stream 1 sends the
same value twice. Losing its first message leaves a hole at position zero.
The receiver gets the remaining positions in order 3, 1, 1, 2. The two
copies of position 1 occupy one buffer slot. All three distinct positions
wait for the missing message, including both messages on stream 3.

| Schedule | Visible on stream 1 | Visible on stream 3 | Sender knows through |
| --- | --- | --- | --- |
| Shared connection, gap | `[]` | `[]` | 0 units |
| Retransmit position 0, lose the ACK | `[7, 7]` | `[9, 10]` | 0 units |
| Retransmit again, deliver the ACK | `[7, 7]` | `[9, 10]` | 4 units |
| Separate sessions, original gap | `[]` | `[9, 10]` | 0 units on either session |

**The order of composition matters.** Demultiplexing after reassembly
inherits the shared gap. Splitting first and reassembling per stream removes
that particular dependency. Separate sessions can still compete for capacity
or share an outage. This example establishes no general scheduling guarantee.

### What the proofs cover

The [reference machine](../Cohesive/Protocol/Ordered.lean) starts with one
finite batch on a live connection. Every action selects an in-flight packet
by slot or supplies a timer expiry. A later slot can be delivered first.
The network may lose, delay, reorder or duplicate data and ACKs. It cannot
forge or modify them. The receiver only sees the segments it receives.
The sender retains the input and retries its oldest unacknowledged position.

The [Lean proofs](../Examples/Proofs/ReliableChannel.lean) quantify over
all finite schedules and payload types.

* `ordered` and `monotone` show that visible output is a growing prefix
  of the input. `duplicate_suppressed` covers old positions and
  `stream_ordered` projects the prefix property through any stream ID.
* `acknowledged_prefix` bounds sender confirmation by receiver delivery.
  This boundary says nothing about processing or durable application state.
* `recover` constructs a sufficient continuation after any finite disruption.
  A clean round fires a timeout, delivers the retransmission and delivers
  its ACK. At most one such round per outstanding unit suffices. A network
  that drops every retry can prevent delivery indefinitely.

The [assessment checks](../Examples/Proofs/Multiplex.lean) use the existing
`Channel.assess`. The compiler derives two profiles from the ordered rule. Under
arbitrary loss the first profile supplies order and duplicate suppression.
The second adds `reliableRetry` on the assumption that the session survives
and clean rounds occur until completion. It satisfies one direction requesting
`.protocolExactlyOnce`. Grouping two independent directions requires `.independentFlows`,
which both profiles lack. The restock example still needs durable pending work
and destination receipts. These profiles are fixtures outside deployment.
The planner checks declared facilities and does not verify theorem references.

### Scope and C# reconciliation

The [C# provider tests](../../src/Cohesive.Tests/ExecutionKernel/ChannelProviderProtocolConformanceTests.cs)
separate framing, delivery, session continuity and application atomicity.
The [request and settlement tests](../../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs)
also distinguish receipt, admission and checkpointing. Here a position
identifies one unit for the life of a connection. A retry after reconnect
requires a separate application identity and settlement protocol.

The unit can be a byte or a whole tagged frame. The latter abstracts away
encoding and fragmentation. This Lean study models one data direction and
reverse ACKs. It omits handshake, wraparound, adaptive timers, congestion
and receive windows, stream lifecycle, RPC replies and restart. The lists
keep replay and proofs simple at the cost of repeated linear scans. There
is no TCP or HTTP/2 wire implementation. The Rust codec recognizes the
new facility. Rust deployment continues to admit only its configured
PostgreSQL profiles.

## Protocol composition

[Multiparty protocols](Protocols.md) extend this construction to domain
transactions, timed choices and human decisions. The tender example uses
a composed session alongside an independently realized mailbox.

[Protocol](../Cohesive/Protocol.lean) is a versioned construction of a
channel. A flow declares what its recipient needs. A protocol names the
data and feedback routes, defines when the recipient replies and explains
how the sender makes progress. Each route pins a channel and a variant.
Both directions can use the same configuration.

The [restock example](../Examples/Protocols.lean) builds on the ordered
carrier from the preceding study.

```lean
def connection : Protocol.Route := ⟨Multiplex.network, reliable.target⟩

def handoff : Protocol := {
  target := ⟨"restock/handoff", 1⟩
  data := connection
  feedback := connection
  rule := .outbox ⟨"restock/durable-capture", 1⟩ ⟨"restock/atomic-inbox", 1⟩
  progress := some ⟨"restock/relay-recovery", 1⟩
}

def delivery : Except Protocol.Error Protocol.Plan := do
  let lower ← carrier
  Protocol.compile ⟨"restock/delivery", 1⟩ [.composed lower] [handoff]
```

Run `lake build` then `lake env lean Tests/Protocols.lean`. The output includes
the lower protocol and its assumptions, the native variant, a simulated
restart and the decision for the real `restock/samples` flow.

| Boundary | Assumptions | Observable guarantee |
| --- | --- | --- |
| Native data and feedback | Each direction offers `scopedDelivery` | Delivered units came unmodified from this session. Loss and duplication remain possible. |
| Ordered connection | Both directions meet the native contract and the session remains live | A growing prefix in sequence order. An ACK confirms transport. |
| Remote inbox | Durable pending invocation, atomic insert or comparison of the entire occurrence, retained through all retries | One accepted inbox entry per scoped key. The source clears only after a matching receipt. |

Each rule adds `reliableRetry` only with its own progress premise. A reliable
connection cannot make a crashed relay restart. The references are explicit
assumptions. The compiler validates their shape and checks the selected
channel configurations. It does not prove facts about an actual provider.

### How the composition is checked

* Supply a native adapter profile with `.native` or pass a checked lower
  plan with `.composed`. `Protocol.compile` resolves both directions and
  checks their transitive dependencies for incompatible configuration,
  revision or evidence. Only an explicit network event advances feedback.
  The output cannot be its own lower channel.
* Use `plan.channel.assess` for application flows. The channel projection
  preserves the rule's input boundary. A direct value flow cannot use the
  outbox because it lacks a prepared relational invocation. Mixing different
  input boundaries in a single channel is rejected.
* Keep the entire plan for inspection and subsequent composition. The
  channel projection alone loses the dependency graph. A native profile
  is a trusted external assertion. No protocol can automatically inherit
  unrelated ordering, history or atomic settlement claims from its carrier.

### Authoring feedback with ordinary computations

[Configuration sync](../Examples/ConfigurationSync.lean) publishes a setting
to a replica. Each version names one immutable setting. The replica can skip
older versions. Run `lake env lean Tests/Protocols.lean` after `lake build`
to inspect both endpoint programs, their linked flows and the simulation.

```lean
def sync : Endpoints := {
  sender := Controller
  receiver := Replica
  retry := offer
  receive := install
  reply := mapping { installed := source.installed }
  confirm := observe
}

def linked := sync.link wiring [.native Multiplex.datagrams]
def lost := sync.run initial [.timeout, .deliver 0, .drop 0]
def recovered := sync.feedback.run lost retryRound
```

The [endpoint interpreter](../Cohesive/Protocol/Endpoints.lean) uses a
zero-or-one relation for the timeout, a local `Process.invoke` for each
transition and a total projection for the response. The input types of
`install` and `observe` constrain the outputs of `offer` and `reply`.
Rejection preserves the old snapshot. Here that means a duplicate update
still gets a fresh report. A protocol that must distinguish rejection in
the reply needs to record that decision explicitly in receiver state.

| Step | Controller | Replica | Wire |
| --- | --- | --- | --- |
| Initial | pending 3 | installed 1 | empty |
| Timeout | pending 3 | installed 1 | update 3 |
| Deliver update | pending 3 | installed 3 | report 3 |
| Lose report | pending 3 | installed 3 | empty |
| Retry and deliver update | pending 3 | installed 3 | report 3 |
| Deliver report | confirmed 3 | installed 3 | empty |

`Endpoints.link` resolves both carriers and checks both directions with
`Flow.link` and the channel matcher. Each flow inherits the receiving
transition's ID, revision and location in the scope of the wiring.
`.bestEffort` allows both loss and duplication. The carrier must still
exclude fabricated, modified or foreign packets. The two routes share
configuration pins, including transitive dependencies.

A linked experiment has type `Binding Wiring`. It has no channel variant.
Only `Binding Protocol` can advertise facilities, and only through a
qualified rule with explicit assumptions. Adding another experiment
requires no new rule. The [checks](../Examples/Proofs/ConfigurationSync.lean)
cover mismatched layouts, reserved key writes, stale replies, wrong carrier
revisions and loss. Linking requires distinct entity and transition IDs,
existing unrefined control rows, normalized input with no defaults or
validation rules, and no emitted events. The raw Lean simulator is useful
during authoring and does not itself check deployment eligibility.

### Executing and proving feedback

The [feedback interpreter](../Cohesive/Protocol/Feedback.lean) shares one
scheduler across typed sender, receiver, data and reply states. Timer expiry
is an explicit input. Retry intervals and wall time remain execution policy.
An incoming unit produces a new receiver state and a reply on the network.
Any reply can be lost before reaching the sender. The two qualified
[control programs](../Cohesive/Protocol/Controls.lean) use the same
endpoint declarations as the configuration example. Their adapters supply
the observations and payloads that do not fit in scalar control rows.

* Ordered transport keeps sequence positions and buffer membership in
  the control model. The adapter owns the batch and gap buffer, releases
  the contiguous suffix and then projects the cumulative acknowledgement.
* The outbox adapter supplies the full invocation and exact replay comparison
  at each authority. The inbox transition decides whether to insert and
  accept. Only a matching retained entry can clear the pending request.

Each simulation owns its own session or transfer slot. The local row labels
are scoped to that simulation. The proofs reduce the executable decisions
to their buffer and receipt specifications before reasoning about faults.
The serialized control document alone cannot reconstruct those adapters.

The existing [process projection](../Cohesive/Processes/Projection.lean)
relates possible traces via propositions. The executable interpreter
instead selects a particular trace from an explicit fault schedule.

`Ordered.carry` uses a fresh ordered session for one outer packet.
`carry_refines` proves that at teardown the outer state reflects exactly
one delivery or one loss. In the example, transport confirms the request,
the inbox records it, then the response is lost. After restart, the retry
and response both arrive despite the loss of their transport ACKs.

The [outbox](../Cohesive/Protocol/Outbox.lean) models one delivery key and
uses `Invocation.sameReplay` on both sides. The [proofs](../Examples/Proofs/Outbox.lean)
show that the stored entry cannot be replaced and that confirmation implies
retention of the original invocation across any finite schedule of faults
and restarts. One clean round suffices after restart provided the canonical
comparison recognizes its own input. The [checks](../Examples/Proofs/Protocols.lean)
exercise key conflicts, incompatible nested bindings and failure boundaries.

These cuts follow the [SQLite outbox](../../src/adapters/Cohesive.Adapters.SQLite/OUTBOX.md),
[Cosmos replay checks](../../src/Cohesive.Tests/Cosmos/CosmosDomainEventInboxTests.cs)
and [PostgreSQL subscriptions](../../src/adapters/Cohesive.Adapters.Postgres/PostgresCommandSubscriptions.cs).
The destination commits inbox acceptance before the source clears its pending
slot. The [existing PostgreSQL runtime](../../rust/src/host/postgres/flows.rs)
can commit the decision or journal admission, receipt and dequeue together.
The remote protocol cannot discharge `atomicCommandReceipt` or
`atomicAdmissionReceipt`. As in the [C# reaction model](../../src/Cohesive.Processes/Machines/MachineReaction.cs)
and [recovery policy](../../src/Cohesive.Storage/Processes/MachineReactionRecoveryPolicy.cs),
the bound reaction, receipt and retry scheduling are separate concerns.
Lean currently models one explicit timer and one reply per delivery. It
does not implement durable timer scheduling, automatic execution of
arbitrary stacks or runtime deployment of endpoint plans. Rust decodes
the generated delivery vocabulary. The PostgreSQL worker still admits
only its existing at-least-once profile. Application feedback restrictions
are unchanged.

## Temporal relations and flow destinations

[Stage 4](https://github.com/cohesivesystems/cohesive/issues/1197) introduced
typed event receivers. [Stage 5](https://github.com/cohesivesystems/cohesive/issues/1199)
moved the computation into a reusable relation.
[Stage 8](https://github.com/cohesivesystems/cohesive/issues/1209)
links the entire composition. Its source is the output of an exact publisher
or change projection. Its sink is the actual command or workflow input.
The intermediate transformation can drop a row or produce one result row.
The flow owns the routing identity, input mapping and delivery requirements.
A channel realizes the named composition.

The [fulfillment example](../Examples/Receivers.lean) declares two private
operations without adding public routes. It replaces the earlier
`receiver … on …` syntax with the same named row binding used by queries.

```lean
def reservationEvents := StreamRelation.events StockReserved takeStock

/-- Exclude a non-stock SKU and compute a reusable demand classification. -/
def classifyDemand := relation fun fact : StockReserved.fields => {
  where (fact.sku == "NONSTOCK") == false
  select { sku := fact.sku, units := fact.quantity, bulk := 10 <= fact.quantity }
}

def classifier := computation "restock/classify" 1 classifyDemand
def demandSamples := classifier.events StockReserved takeStock

/-- The destination sees just the selected fields. -/
def samples := flow "restock/samples" 1
  from demandSamples as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }

/-- Project depletion facts into the workflow request shape. -/
def depletionRequests := relation {
  from fact in (StreamRelation.events StockDepleted takeStock)
  select { item := fact.sku }
}

/-- Only the conditional depletion publication starts this workflow. -/
def depleted := flow "restock/depleted" 1 from depletionRequests to replenish
  requires { delivery := .atLeastOnce, settlement := .admissionOnce }

def plan := app.linkFlows [samples, depleted]
```

```mermaid
flowchart LR
    takeStock --> StockReserved --> classifyDemand -->|samples| recordDemand
    takeStock -->|last unit| StockDepleted --> depletionRequests -->|depleted| replenish
    replenish --> requestReview
```

Run `lake build Examples.Proofs.Receivers` and
`lake env lean --run Examples/Receivers.lean --inspect` from `lean/` to check the
[executable example](../Examples/Proofs/Receivers.lean) and inspect the two
routes, required facilities, worker policies and selected evidence. A reservation of three out of ten units records a sample. Reserving
all ten also starts replenishment. A pending review can lead to a domain
rejection even after successful input validation. The example processes
events in emission order for simulation. Independent consumers cannot assume
the other one has finished.

### Run a computation without a channel

The [classifier](../Examples/Shared/Classification.lean) has its own identity
and revision. Its [definition](../Cohesive/Portable/RowComputation.lean) pairs
that reference with a typed `Transform`. Lean infers both ports from the body.
Use `classifier.ports` for graph analysis, `classifier.eval` for the reference
semantics and `classifier.exportComputation` for standalone execution.
The [export entry](../Examples/DemandClassifier.lean) needs no application.

Run these commands from `lean/` with the Rust binaries on your path.

```sh
cohesive computation Examples/DemandClassifier.lean /tmp/classifier.cohesive
cohesive-runtime computation /tmp/classifier.cohesive explain
echo '{"sku":"widget","quantity":12}' | cohesive-runtime computation /tmp/classifier.cohesive eval
echo '{"sku":"NONSTOCK","quantity":12}' | cohesive-runtime computation /tmp/classifier.cohesive eval
```

The first row produces `{"bulk":true,"sku":"widget","units":12}`. The second
produces `null` because the predicate filters it out. A missing or ill-typed
field fails the invocation. As with other Lean record inputs, the decoder
ignores extra input fields. Definition fields are strict.

In [#1259](https://github.com/cohesivesystems/cohesive/issues/1259) the
`row-selection/1` profile covers one flat input, a predicate and an ordered
projection producing zero or one row. It supports text, flags, signed 64-bit
integers and declared enums. Arithmetic, joins, durable state, effects and
scheduling are outside this profile. `explain` reports the target, profile,
ordered layouts, enum definitions and a SHA-256 fingerprint of the typed
definition including the body. Reordering JSON object keys preserves this
fingerprint. Changing column order or the predicate changes it. The artifact
envelope separately checks the bytes being loaded.

This follows the C# [execution document](../../src/Cohesive/Execution/ExecutionDefinitionDocument.cs)
and [catalog](../../src/Cohesive/Execution/ExecutionDefinitionDocumentCatalog.cs)
distinction between a definition and an installed interpreter. The current
Lean deployment embeds definitions directly. [Rust](../../rust/src/plan/computation.rs)
prepares one plan per operator ID per deployment and rejects reuse with a
different revision or body. There is no external catalog or cross-deployment
revision registry. Identical definitions share compiled field slots. Each
flow keeps its own destination, receipts, retries and checkpoint.

### Accumulate state by key

A computation can keep a separate running total for each SKU. The
[keyed scan](../Examples/Shared/RunningDemand.lean) declares one initial
record, one simultaneous update and a relation over the updated record.

```lean
def Totals := shape { sku : text, units : integer }

/-- Emit only once the running quantity reaches ten units, then on each
subsequent reservation. Small reservations still contribute to the total. -/
def runningDemand := stateful "restock/running-demand" 1 StockReserved.fields Totals
  (path% sku)
  row{ sku := "", units := 0 }
  (step% { sku := input.sku, units := state.units + input.quantity })
  (relation fun total : Totals => {
    where 10 <= total.units
    select { sku := total.sku, units := total.units, bulk := true }
  })

def totals := runningDemand.events StockReserved takeStock

def recordTotals := flow "restock/totals" 1 from totals as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }
```

In `step%`, every `state` field refers to the **previous** checkpoint and
every `input` field to the current occurrence. The projection reads the new
checkpoint. Its predicate controls emission only. For the first subscriber
the sequence below assumes delivery in the order shown.

| Occurrence | Input | State after settlement | Command |
| --- | --- | --- | --- |
| 1 | A, 6 | A = 6 | None |
| 2 | B, 9 | A = 6, B = 9 | None |
| 3 | A, 4 | A = 10, B = 9 | Record 10 for A |
| 3 again | A, 4 | A = 10, B = 9 | None, already settled |

Use `runningDemand.step prior input` in Lean to inspect one transition.
`runningDemand.advance cells input` selects and updates a cell in an immutable
map. The [flow simulation](../Tests/StatefulFlow.lean) uses `prepareDuring`
with fresh state at the window boundary. It checks replay evidence before
folding distinct occurrences in supplied order. Single-occurrence `prepare`
reports `checkpointRequired` for a matching input.

From `lean/`, try the same computation outside a durable host.

```sh
cohesive computation Examples/RunningDemand.lean /tmp/totals.cohesive
cohesive-runtime computation /tmp/totals.cohesive explain
echo '{"input":{"sku":"A","quantity":6}}' |
  cohesive-runtime computation /tmp/totals.cohesive step
```

The reply carries a `checkpoint` and a null `output`. To continue, send that
checkpoint alongside the next `input`. Omission initializes a fresh cell.
The caller owns checkpoint selection, ordering and duplicate detection.
The runtime checks the computation fingerprint, input key, exact state
fields and scalar types. The fingerprint binds the definition. It cannot
authenticate caller-supplied state or establish that a checkpoint is latest.

The `keyed-scan/1` profile supports a direct text key and a nonempty flat
state. Addition and subtraction in the update check every evaluated signed
64-bit intermediate, including before a later cancellation. Failure returns
no candidate. The result uses ordinary row selection. There are no timers,
window eviction, joins or feedback loops.

This follows the C# [recurrence contract](../../src/Cohesive.Processes/Authoring/ProcessBuilder.Nodes.cs)
and [continuation tests](../../src/Cohesive.Tests/ExecutionKernel/ProcessComputationAuthoringTests.cs)
for a shared initial, current and next state type with validated restore.
C# process recurrence can schedule further activations under progress limits.
Here a new source occurrence drives each step. A scan requires durable
pending work, exact replay and `atomicScanCheckpoint` evidence. The
[PostgreSQL realization](../../rust/RECOVERY.md#keyed-computation-checkpoints)
satisfies the requirement under one transaction authority. The existing
stateless variants still serve deployments without scans.

### Window a scan by event time

[Minute demand](../Examples/Shared/WindowedDemand.lean) keeps one total
per SKU and minute. The clock is a typed field on the reservation event.

```lean
def minuteDemand :=
  (stateful "restock/minute-demand" 1 ReservedAt.fields Totals
    (path% sku)
    row{ sku := "", units := 0 }
    (step% { sku := input.sku, units := state.units + input.quantity })
    runningDemand.result).tumbling (path% occurredMs) (widthMs := 60000) (allowedLatenessMs := 5000)
```

The `tumbling-scan/1` profile uses fixed intervals aligned to zero.
An event at 59,999 ms contributes to [0, 60,000). One at 60,000 ms
starts a separate total. The fold follows delivery order inside each
interval. Each accepted occurrence runs the normal output projection.
Closing a window emits nothing. Use a positive width and nonnegative
timestamps and grace (default zero). Times through the end plus grace
must fit signed 64-bit milliseconds.

A watermark is an explicit, monotone source progress assertion per subscriber.
At 64,999 ms the first interval still accepts delayed events. At 65,000 ms
the runtime retires every key in that interval. A new occurrence in a
closed interval produces a late observation without running the scan or
destination, even for a previously unseen key. An equal advance is a no-op.
Neither the highest event time observed nor elapsed wall time advances progress.

Use `minuteDemand.observe` and `Timeline.advanceTo` in Lean, or run the
same sequence from the `lean` directory with the Rust binaries on PATH.

```sh
cohesive computation Examples/WindowedDemand.lean /tmp/minutes.cohesive
cohesive-runtime computation /tmp/minutes.cohesive timeline <<'JSON'
[{"input":{"sku":"A","quantity":6,"occurredMs":59999}},
 {"watermarkMs":64999},
 {"input":{"sku":"A","quantity":4,"occurredMs":0}},
 {"watermarkMs":65000},
 {"input":{"sku":"A","quantity":9,"occurredMs":1}}]
JSON
```

The third observation emits ten units. The fourth evicts one cell. The
fifth records a late input. Each standalone input denotes a distinct
occurrence. The [durable flow](../Tests/WindowFlow.lean) requires
`atomicWindowEviction` alongside scan evidence and checks replay first.
See [source progress and recovery](../../rust/RECOVERY.md#advance-an-event-time-watermark)
before advancing a live subscriber.

The C# [trace monitor](../../src/Cohesive.Assurance/TraceMonitor.cs) and
[tests](../../src/Cohesive.Assurance.Tests/TraceMonitorTests.cs) separate
redelivery from late evidence and require coverage of contributing
partitions. Here the source owner supplies one combined frontier. A late
receipt is terminal. Correction lineage remains outside this profile.
[Temporal queries](../../src/Cohesive.Relations/Execution/RelationQueryTemporalSemantics.cs)
also make boundary inclusion explicit. This scan fixes the end as exclusive.
A [replication checkpoint](../../src/adapters/Cohesive.Adapters.Postgres/PostgresLogicalReplicationMaterializationChangeSource.cs)
or [publication freshness](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRowsSchedule.cs)
alone cannot establish event-time completeness.

### Reuse a transformation before binding it

A [Transform](../Cohesive/Relations/Mapping.lean) takes input and output
shapes. Its predicate and column mapping contain no source, clock or
destination. Only selected fields are available to the next stage.

```lean
def bulkItems := relation fun sample : classifyDemand.result => {
  where sample.bulk == true
  select { item := sample.sku }
}

def bulk := classifyDemand.compose bulkItems
def bulkSnapshot := bulk.over (Query.scan : Query StockReserved.fields StockReserved.fields)
def bulkStream := reservationEvents.through bulk

def review := flow "restock/bulk" 1
  from reservationEvents through bulk to replenish
  requires { delivery := .atLeastOnce, settlement := .admissionOnce }
```

The final declaration can also say `from bulkStream to replenish`.
`Transform.compose_apply`, `Transform.associative` and `Transform.fusion`
prove row and snapshot equivalence, including dropped and repeated rows.
The temporal interpreter keeps the full original occurrence for replay.
The [composition tests](../Examples/Proofs/Composition.lean) compare executable
bindings for an inline relation and its named equivalent. Equivalent results
alone do not imply identical serialized expressions for arbitrary rewrites.

Each flow has a `transform` site with an `evaluates` edge to an `operator`
node. The operator sees the original fact. The destination mapping sees only
the selected columns. Use `classifier.events` for an emitted fact or
`operator.scan` for a compatible change stream. Inline transformations
inherit the flow ID and revision in the operator namespace. Appending a
further `through` fuses a new body and drops the earlier operator identity.
Name the composed transform with `computation` to share it explicitly.

The edge represents local evaluation. It adds no queue, checkpoint or
intermediate row cache. The channel driver still owns delivery and settlement.
Multi-input joins, sliding windows and feedback need additional execution
semantics and remain outside this single-occurrence fragment.

### SDK migration

Use `Application.linkFlows` on authored `RelationalFlow` values in place of
`linkReceivers`. Direct imports move from `Portable.Receiver` and
`Syntax.Receiver` to `Portable.RelationalFlow` and `Syntax.RelationalFlow`
under `Cohesive`. The `flow … from … to …` syntax still works.
`InteractionGraph.linkFlows` continues to support direct port connections.
Inspection now exposes `flow.source`, `flow.sink`, `declaration.location`
and the `transform` site. Re-export older deployments for `postgres-serial/15`.
The `computation` document replaces the inline `selection`. The flow still
owns the command key and argument expressions. This changes durable flow
pins, so plan an [explicit migration or fresh store](../../rust/RECOVERY.md#execution-policy-and-channel-evidence).

### Which observations count?

A [temporal row](../Cohesive/Relations/Temporal.lean) retains the original
occurrence alongside its selected values. Its effective time says when the
fact applies. Its recorded time says when the authority learned it. Supply
both in one exact logical clock domain. The authority must assign stable
identities to individual emissions, even when several commit together.

```lean
def window : Temporal.Window := { start := 5, stop := 10, knownThrough := 8 }
-- Given an application reference, its partition and a list of occurrences
-- demandSamples.during scope partition window facts
-- Given the linked samples route, prepare the same rows for recordDemand
-- route.prepareDuring window facts
```

For two events effective at 5 and recorded at 8 and 12, the example window
sees only the first. Advancing the recording cut to 12 reveals the second.
An event effective at 10 belongs to the next window. Equal bounds select
nothing. Reversed bounds require an impossible proof. Results retain input
order without promising transport order. The evaluator checks all supplied
evidence for the selected source before returning work, including rows
outside the window or removed by a predicate. Equal retries collapse within
that batch. Distinct IDs survive even if their projected values coincide.
An unfiltered event scan distinguishes the publishers too.

`relation { from move in reassignments select { orderId := move.orderId } }`
reads the existing warehouse change projection directly. The
[change flow](../Examples/Proofs/TemporalChanges.lean) can share that
projection with the review subscription or run without an HTTP view.
`StreamRelation.events` pins a typed publication site for event flows.
[Change catalogs](Subscriptions.md#declare-a-change-source) expose
`orders.changes` before any subscription is declared. The scan uses
`Stream.changes` for complete mutations, including inserts and deletes.
Each unfiltered scan drives all impact flows for that role. The same
`StreamRelation` can project the images for temporal analysis while the
maintenance graph retains the original mutation. The channel supplies
delivery and settlement independently of the observation.
A raw event scan supports queries but cannot establish the publisher for a
destination. `StreamRelation.query` exposes the same selection over ordinary
snapshot payloads. `singleton_eq_query` proves agreement on one admitted row.
Selecting again composes predicates and projections while retaining the
original ID. Flows currently allow zero or one invocation per occurrence.
Join fan-out needs an explicit result identity before it can drive effects.

[Replay checks](../Examples/Proofs/Temporal.lean) use `Row.queryAt` to bind
a projected row as parameters of a catalog query in its original partition.
Use the latest complete snapshot covering the effective point and visible
at the original recording cut. A later correction changes a subsequent
observation. Retrying the earlier observation still sees the prior value.
A missing snapshot, a reversed interval and a tie for latest snapshot have
distinct errors. A valid snapshot can return zero or many matching rows.
This interpretation assumes complete immutable snapshot history. It does
not derive completeness from a cursor or issue corrective commands.
Historical catalog lookup is an explicit reference query. A linked flow
currently contains just selection, projection and destination binding.

### Linking, admission and reference execution

* The [DSL](../Cohesive/Syntax/RelationalFlow.lean) uses the existing typed path
  and expression elaborators. The binder names the only available input.
  Supply a complete flat record in target declaration order. Command keys
  must select text. The trusted partition comes from the application.
  Comparisons, literals and conditional scalar values use the existing
  interaction projection. Arithmetic requires a verified command. The
  inspection JSON uses the shared expression encoder's `entity` selector
  for the left binding. In `relation` this means the original occurrence
  payload. In the destination `projection` it means the selected row.
* The [linker](../Cohesive/Portable/Link.lean) checks the full producer and
  target definitions against the same catalog as API endpoints. An unused
  event declaration cannot supply an output. The [flow linker](../Cohesive/Portable/Flow.lean)
  checks the source against the transformation input, then the transformed
  invocation against the sink. The original event and command can have
  different layouts. Missing, ambiguous or incompatible ports fail linking.
  Inspect `plan.graph` and pass `plan.flows` to channel assessment. A
  successful link says nothing about transport availability.
* [Route.prepare](../Cohesive/Portable/RelationalFlow.lean) ignores unrelated facts,
  rejects foreign scope, stale contracts and missing occurrence IDs, then
  applies the projection and target input checks. The commit authority must
  supply the publication and a stable identity for each individual emission.
  A successful decision can still roll back. Supply it only after commit.
* `plan.dispatch publication step` simulates one delivery to each matching
  composition in declaration order. The supplied step interpreter owns state and
  commits. Workflow starts use `Workflow.run` with its existing limitations.
  Atomic and scheduled targets requiring another interpreter stop explicitly.
  A failed validation, a completed invocation and an interrupted interpreter
  are separate observations. An interruption can leave a commit uncertain.
  Siblings receive their own observations. Subsequent emissions require new
  committed publications. No implicit recursive dispatch occurs.

### Flow requirements, execution and realization

[Stage 6](https://github.com/cohesivesystems/cohesive/issues/1201) introduced
durable delivery. [Stage 7](https://github.com/cohesivesystems/cohesive/issues/1204)
separates the application's observable guarantees from operator choices.
The same `samples` declaration can run with different polling and retry
policies. Its source, predicate, selected fields, command and required
settlement remain identical.

| Layer | Authoritative declaration | What changes |
|---|---|---|
| Flow | [Requirements](../Cohesive/Portable/Flow.lean) and the typed relational destination | What a consumer must observe |
| Execution | [FlowExecution](../Cohesive/Deployment.lean) | How a worker schedules polls, yields and retries |
| Realization | `bindFlow` with a declared resource | Where the obligations are discharged and which evidence applies |

```lean
def planningWorker : FlowExecution := {
  batchSize := 16, idleMs := 50, retryMs := 25, maxRetryMs := 1000 }

-- Use the application's existing deployment and imports.
def bindings := [
  bindFlow samples (.postgres database) planningWorker,
  bindFlow depleted (.postgres database) ]
```

Pass `(flows := bindings)` to `realize`. The compiler checks the supplied resource
against the actual coordinator and evaluates both flows together under one
channel configuration. The process engine determines whether this configuration
supplies atomic workflow admission. Inspect `deployment.flowPlans` for the compiled contracts. Run
`lake env lean --run Examples/Receivers.lean --inspect` to compare each demand
with its selected resource, variant, facilities and evidence revision.

### What exactly happens once?

For one valid, matching occurrence in one flow revision, the consumer may see
multiple attempts. The [channel compiler](../Cohesive/Channel.lean) expands
the optional settlement demand into independently checkable premises.

| Settlement | Required evidence in addition to transport demand |
|---|---|
| `.delivery` (default) | No additional destination guarantee |
| `.commandOnce` | Retry, durable pending work, stable occurrence identity, exact replay and atomic command receipt |
| `.admissionOnce` | The same first four premises and atomic journal admission with its receipt |

A command may refuse the request. The receipt retains that decision.
An admitted workflow can still fail later. Filtered and invalid rows have no
valid destination invocation. A transport offering protocol exactly-once
delivery alone cannot close the gap between a target commit and a checkpoint.
A replayable receipt also cannot make a lossy source reliable.

The [Lean trace proof](../Examples/Proofs/Settlement.lean) fixes a single
identity and serializes attempts. If receipt creation is atomic with a
commit, receipts persist and replay guards exclude fresh commits after
settlement, at most one commit is possible. Starting without a receipt and
assuming eventual settlement gives exactly one. The compiler checks the
declared premises. Progress requires an available target, capacity and a
worker that keeps running. The theorem does not verify PostgreSQL or the
Rust implementation. Live rollback, restart and conflict tests exercise
the realization independently.

The [deployment compiler](../Cohesive/Deployment.lean) exports the stream,
exact subscriber and operation revisions, predicates, mappings, execution
policy and realization. Rust checks the selected variant against the
Lean-generated catalog and actual engine, then resolves the
[expression slots](../../rust/src/plan/flow.rs). Scheduling changes alter the
artifact digest while preserving the storage pin. A changed predicate,
destination demand or channel evidence requires a compatible migration
or a fresh store. This profile binds all flows to one synchronous coordinator.

An output can publish more events. Both compilers reject possible cycles
through commands and serial workflow calls, including conditional paths.
A filter alone cannot prove termination. This check covers the declared
graph. External writers can still introduce feedback outside the model.

The [worker](../../rust/src/host/postgres/flows.rs) preserves independent
progress for each subscriber. A command receipt records the business
decision. A workflow receipt records a durable admission whose execution
can still fail. Both paths settle at the local transaction boundary.
See [recovery and limitations](../../rust/RECOVERY.md#relational-flows)
for source identity, clock assumptions, capacity and the crash suite.
Lean reference dispatch remains a simulation with no persistent inbox.

## Executing a computation on an admitted channel

A computation describes the work done for one bounded delivery. Its channel
determines who can publish the result, where progress survives a restart
and who still needs an acknowledgement. The existing declarations select
these behaviors. There is no second worker graph to author.

From `lean/`, inspect the plans with these commands.

```sh
lake env lean --run Examples/Receivers.lean --execution
lake env lean --run Examples/LoadSearchCdc.lean execution
```

The first command uses `Restock.deployment.executionPlans`. The second uses
`LoadSearch.changes.executionPlans LoadSearch.capture`. Both run the same
admission checks as export. The [plan](../Cohesive/ChannelExecution.lean)
is a derived explanation for a successful delivery with work available.
The artifact, checkpoint and receipt formats stay unchanged.

| Computation | Authority and successful delivery | After interruption |
|---|---|---|
| Restock command or workflow admission, retained collection | One PostgreSQL transaction publishes effects and progress together | An aborted transaction leaves work available. A committed workflow admission can still fail during execution. |
| Deferred query on the source database | A local transaction claims keys and updates the view | Rollback restores the claims. |
| Query projected to a separate PostgreSQL database | Commit replacements and deletes at the destination, then release exact source tickets | The source can redeliver current values. A concurrent edit rotates the ticket so an old acknowledgement cannot erase the edit. |
| Load Search facilities | Publish all affected extents with the MongoDB cursor at the warehouse | Resume from committed progress. An empty batch can still move the token. |
| Load Search loads and stops | Publish all extents, cursors and a pending receipt at the warehouse, reacquire, acknowledge PostgreSQL, commit confirmation | A pending receipt takes the whole next turn. A lost acknowledgement or confirmation retries the same receipt. |

For example, if worker A publishes a load change and worker B confirms its
receipt before A reacquires, A observes the current checkpoint. It cannot
overwrite B's progress or poll another page. If B also published a newer
receipt, A can confirm only the receipt it reads under the new lease.
The inputs in Load Search share one publication authority. Per-input
settlement does not grant independent commits to individual outputs.

The [Rust driver](../../rust/src/host/execution.rs) borrows the writer for
the computation and consumes it at commit. Only a committed replacement can
release its ticket. Polling, retry delays and connection ownership stay with
the host. The [Lean traces](../Tests/ChannelExecution.lean) cover every
combination of progress and receipt observations. The [offline Rust test](../../rust/src/host/execution/tests.rs)
compares the steps and injects interruption at each operation. The Lean
proofs cover ordering and exclusion of fresh computation on recovery.
Database atomicity and provider behavior remain adapter obligations.

This follows the distinction in the [C# runtime ports](../../src/Cohesive/Execution/ChannelRuntimePorts.cs)
between an atomic operation and a separately settled delivery. The Rust
traits are internal and statically dispatched. Registered readers and
publication stores retain their own capability checks. Neither a successful
channel match nor the shared driver supplies a distributed transaction.
Inline transactional views stay in their owning write. Process scheduling,
inbox-driven page refresh, external generation cutover and general protocol
stacks have separate lifecycles.

## Architectural direction

Hydro Lean's [operator signature](https://hydro.run/docs/hydro-lean/using/programs/signature/)
indexes streams by location, element type, ordering and retries. The same
program has [several interpretations](https://hydro.run/docs/hydro-lean/internals/).
Folds can require algebraic proofs when order or multiplicity is uncertain.
Cohesive can carry that idea across OLTP, relations and dataflow by giving
each computation an explicit observation boundary. The portable definitions
remain authoritative. Graph extraction, reference evaluation, visualization,
simulation, verification and physical planning consume them independently.

The next steps expand the local, conditional checks into system-wide reasoning.

1. **Compose systems.** Extend event receivers to external integrations
   and other computation families. Expose selected ports of a group as
   its interface. Derive
   diagrams at system, component and call-site levels. Show conditional paths,
   feedback, ownership, unresolved inputs and response routes. Overlay physical
   resources and runtime traces by provenance. A logical cycle needs explicit
   progress semantics such as a new activation, a delay or a fixed point.
2. **State what can be observed.** Specify acceptable histories per direction
   and subscription. Include ordering scope, multiplicity, missing values,
   freshness, correlation, cancellation and replay. Track finite batches
   separately from live inputs. Record nondeterministic choices such as arrival
   order, timers, batch cuts and external replies where they affect observations.
   Keep application demand separate from the guarantees offered by a target.
   For example, a workflow may tolerate visible intermediate state followed by
   compensation. A workflow requiring atomic visibility cannot use that plan.
3. **Derive realizations.** Use the [relational planner](Relational.md) to
   select coherent capability variants over exact resources, partitions,
   authorities and configurations. A strategy can expand a logical edge into
   another graph. Like reliable transport over lossy packets, each protocol
   must explain which faults it absorbs and what it assumes. Compare local
   transactions, retained change feeds, paired outbox and inbox, leased
   queues, transactional actors, RPC and durable engines. Rank by cost and
   latency only after establishing admissibility. Keep accepted risks visible.
4. **Prove and test composition.** State safety over all observable histories
   and liveness under explicit recovery, fairness and retention assumptions.
   Compose local contracts with channel evidence, then check system properties
   against traces. Distinguish Lean proofs, bounded checks, provider claims,
   conformance tests and observed production behavior. Follow Hydro's treatment
   of the [trust boundary](https://hydro.run/docs/hydro-lean/internals/soundness/)
   and [fairness](https://hydro.run/docs/hydro-lean/internals/liveness/).
   A Lean proof does not establish Rust or vendor conformance. Rust executes
   selected strategies and supplies attributable observations for replay,
   differential testing and optional drift detection.
5. **Optimize under stated laws.** Permit fusion, batching, pushdown,
   repartitioning and parallel execution when the rewrite preserves the
   required observations. Check commutativity for reordering, idempotence for
   replay, partition independence for parallelism and monotonicity where
   coordination can be avoided. Include emitted events, pending requests,
   audit history and failures. Repeating a write that leaves the row unchanged
   can still send a second invoice. Keep a counterexample when a rewrite fails.
6. **Extend computation families.** Use the same composition boundary for
   finite tensor operations, inference pipelines and iterative training.
   Specialized IRs own tensor shapes, numeric tolerances, randomness,
   gradients, model revisions and checkpoint semantics. An inference request
   may be an explicit effect in an OLTP workflow while its implementation is
   a separately placed graph. Sharing a port model imposes no requirement
   that every internal tensor transfer be a durable message.

### Acceptance milestones

* Run the warehouse through local PostgreSQL capture and the inherited log.
  Exercise rollback, interrupted commits, independent pause, replay and
  preservation of distinct IDs. A dirty-key queue cannot reconstruct history.
* Exercise inline and deferred freight settlement using coupled invocation
  and paired channels. Preserve reply authority, deadlines, late replies and
  ambiguous completion. Never move a commit across the inline wait.
* Demonstrate a legal coalescing rewrite for the current index and reject
  the same transformation for history. Explain the difference from the two
  consumers' requirements on one shared stream.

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

* [Temporal join contracts](../../src/Cohesive.Relations/IR/TemporalQueryJoins.cs)
  and [evaluation](../../src/Cohesive.Relations/Execution/RelationQueryTemporalSemantics.cs)
  distinguish invalid intervals, empty inputs and valid matches. Lean starts
  with required natural ticks and half-open windows. C# supports additional
  bound and null policies. Ordinary overlapping join matches retain their
  multiplicity. Only choosing a complete replacement snapshot requires a
  unique winner. As in the PostgreSQL profile, require compatible temporal
  domains and complete inputs. Never convert a Cosmos continuation to time.
* [IndexedObservationOccurrence](../../src/Cohesive.Relations/Physical/IndexedObservationOccurrence.cs)
  supplies an evaluation-local identity. [MachineReactionIdentity](../../src/Cohesive.Processes/Machines/MachineReactionIdentity.cs)
  and the [progress tests](../../src/Cohesive.Tests/Storage/MaterializationProgressStoreTests.cs)
  motivate keeping stable source identity and settlement evidence separate.
  Empty windows and prepared invocations establish no durable progress.

* [RelationQueryBindingFlowAnalyzer](../../src/Cohesive.Relations/IR/RelationQueryBindingFlowAnalyzer.cs)
  replaces the input environment with the projected binding. Lean enforces
  that same visibility through the output index of `Transform`. The
  [reaction analysis tests](../../src/Cohesive.Tests/Machines/MachineReactionAnalysisTests.cs)
  motivate exact revisions and unambiguous recovery identities. Each named
  Lean flow already owns a separate subscriber and receipt history.
* [MachineReaction](../../src/Cohesive.Processes/Machines/MachineReaction.cs)
  links a committed movement to an exact transition through a pure projection.
  [MachineReactionInvocation](../../src/Cohesive.Storage/Processes/MachineReactionInvocation.cs)
  separates preparation from admission and receipt-backed progress. Lean
  selects named transition emissions and can also start a workflow. Episode
  identities and prerequisite reactions are outside this profile.
* [DomainEventPublication](../../src/Cohesive/Execution/DomainEventPublication.cs)
  scopes logical identity and requires after-origin visibility for asynchronous
  delivery. The [PostgreSQL subscription](../../src/adapters/Cohesive.Adapters.Postgres/PostgresCommandSubscriptions.cs)
  can replay after target work and before checkpointing. The
  [Cosmos inbox tests](../../src/Cohesive.Tests/Cosmos/CosmosDomainEventInboxTests.cs)
  reject key reuse with changed content. Lean preserves these distinctions
  without claiming either adapter's durable behavior.

* [ChannelCapabilities](../../src/Cohesive/Execution/ChannelCapabilities.cs)
  and its [conformance cases](../../src/Cohesive.Tests/ExecutionKernel/ChannelCapabilityConformanceTests.cs)
  require one coherent variant. Lean checks all explicitly grouped flows
  together and keeps every alternative for inspection. It separates the
  consumer's delivery contract from the facilities supplying it. The C#
  `ChannelFlowRequirement` concerns session control and completion. A Lean
  flow names the directed application relationship itself.
* [ChannelDefinitionValidator](../../src/Cohesive/Execution/ChannelDefinitionValidator.cs)
  and [protocol tests](../../src/Cohesive.Tests/ExecutionKernel/ChannelProviderProtocolConformanceTests.cs)
  distinguish ordered history, retained latest values and durability until
  settlement. The first Lean profile covers only positioned replay. Session
  resumption, bounds on in-flight work, security and atomic scopes need
  additional evidence.
* The [PostgreSQL outbox](../../src/adapters/Cohesive.Adapters.Postgres/PostgresEntityOutbox.cs)
  retains emission identities, the [SQLite outbox](../../src/adapters/Cohesive.Adapters.SQLite/OUTBOX.md)
  distinguishes direct publication from a process handoff and the
  [Cosmos feed](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosMaterializationChangeFeedReader.cs)
  accepts opaque continuation tokens. None of those facts alone establishes
  the archive's ordering, independent progress and retention window.

* [ChannelRuntimePorts](../../src/Cohesive/Execution/ChannelRuntimePorts.cs)
  and its [contract tests](../../src/Cohesive.Tests/ExecutionKernel/ChannelRuntimePortContractTests.cs)
  distinguish publisher, receiver, replay and settlement capabilities. Logical
  emission identity survives redelivery. Physical positions and transient
  leases belong to runtime adapters. The Lean ports describe values and
  protocol roles before any of those capabilities have been selected.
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
