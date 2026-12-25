# Cohesive implementation roadmap

[Issue #700](https://github.com/cohesivesystems/cohesive/issues/700) tracks the Lean
authoring path and Rust runtime. [Orders](Examples/Orders.lean) and
[Stock](Examples/Stock.lean) are small independent examples. [Fulfillment](Examples/Fulfillment.lean) adds partitioned identity and typed
references, a typed release command, a record event and a closed result.
[Inventory](Examples/Inventory.lean) executes reserve and release on the same stock row.
The [standalone fulfillment plan](#standalone-fulfillment) tracks reference
application parity and benchmark participation. The [C# parity matrix](PARITY.md)
tracks implementation boundaries and links to test evidence.

The [relational programming plan](design/Relational.md) tracks shared typed
projections, materialization, temporal evidence and infrastructure qualification.
[Page sources](design/PageSources.md) cover incremental publication, source
guarantees and online changes of units.

The [encoding plan](design/Encoding.md) separates semantic identity, artifact bytes
and prepared plans. JSON remains the default. Use `cohesive build --framed`
for verified application requirements and a semantic SHA-256 fingerprint.
Deterministic CBOR is the first compact codec to evaluate.

## Where a feature goes

| Area | Lean authority | Rust support today |
| --- | --- | --- |
| Contracts and values | [Model](Cohesive/Model) holds shapes, paths, expressions, enums, refinements and codecs | [Model](../rust/src/plan/model.rs) and [validation](../rust/src/plan/validation.rs) support flat state, scalar command fields and one level of command arrays |
| Authoring | [Syntax](Cohesive/Syntax) resolves names and builds typed terms | The runtime consumes the derived artifact |
| Entities | [Entity IR](Cohesive/Portable/EntityIR.lean) binds exact identity, direct references, invariants, typed seeds, point reads and initializers to [checked schemas](Cohesive/Portable/SchemaIR.lean) | [Entity preparation](../rust/src/plan/entities.rs) resolves a root and its targets and projects typed keys |
| Decisions | [Transitions](Cohesive/Transitions) defines the reference semantics and weakest preconditions. [Portable definitions](Cohesive/Portable/TransitionIR.lean) preserve guards, snapshot reads, writes and emissions through linking | [Transitions](../rust/src/plan/transitions.rs) executes verified operations with typed record emissions and closed outcomes or legacy text outputs |
| Queries | [Relations](Cohesive/Relations) defines reference behavior. [Query IR](Cohesive/Portable/QueryIR.lean) retains scoped arguments, ordered projections, joins, groups and child observations | Typed root point reads and [standalone catalog queries](../rust/README.md#run-a-catalog-query) over supplied in-memory snapshots. [Physical planning](../rust/PLACEMENT.md) covers scoped PostgreSQL and SQLite lookups, [joined and correlated aggregate pushdown](../rust/AGGREGATES.md) and bounded mixed joins. [Native SQLx drivers](../rust/DATABASES.md) execute single-statement reads. Live mixed joins and Datalog execution remain open |
| Workflows | [Workflow.run](Cohesive/Portable/Application.lean) interprets finite linked workflows. [Effect.resumeWait](Cohesive/Portable/Process.lean) selects an edge for an explicit observation | Hosts can [bind and traverse catalog results](../rust/DATABASES.md#use-query-rows-in-a-workflow) and invoke commands across roots. The [Unix journal](../rust/DURABLE.md) resumes keyed batches and acyclic child workflows. [PostgreSQL recovery](design/ProcessParity.md) also covers typed workflow continuations and multiparty protocol turns |
| Assurance | [Verification](Cohesive/Verification) contains solver translation and compatibility analysis | Rust checks the declared evidence marker, model digest, typed plan and runtime invariants. It trusts the build producer |
| Transport and adapters | [Application IR](Cohesive/Portable/ApplicationIR.lean) links entities, operations, workflows and protocol bindings before [publication](Cohesive/Portable/ApplicationJson.lean) | [Host](../rust/src/host) dispatches HTTP and JSON Lines with in-memory atomic single-key updates |

Keep the Lean definition executable as a reference. Add syntax only after
the semantic operation is clear. Lower into typed portable definitions with explicit unsupported cases.
Project them at the [application encoding boundary](Cohesive/Portable/ApplicationJson.lean). Keep publication
checks in [export](Cohesive/Portable/Export.lean). Resolve IDs and capabilities
once during [plan preparation](../rust/src/plan/mod.rs). Model-specific Rust,
TypeScript or HTTP handlers would create an additional source of behavior.

## Interactions and channels

The [interaction plan](design/Interactions.md) covers typed computation ports,
named flows and channel capability matching. Use `application.interactions`,
`graph.linkFlows` and `channel.assess` to inspect a proposed binding.
[Warehouse flows](Examples/Flows.lean) exercise independent subscriptions,
settlement and ordered replay. [Relational flows](Examples/Receivers.lean)
compose source and sink ports through [reusable transformations](Examples/Proofs/Composition.lean).
The same filter and projection can run on a snapshot or feed a keyed command
or workflow start from a committed publication or row change. [Temporal checks](Examples/Proofs/Temporal.lean) exercise
late arrivals, replay and historical catalog queries in Lean. [PostgreSQL flow delivery](../rust/RECOVERY.md#relational-flows)
commits a destination command or a workflow admission with each receipt.
[Flow bindings](design/Interactions.md#flow-requirements-execution-and-realization)
separate execution policy from settlement and channel evidence. Next,
qualify separate target authorities and bounded retention.

## Standalone fulfillment

Build one Lean domain model and run its compiled artifact in a standalone Rust
service with PostgreSQL. Use the [Aspire-first behavior](../eng/examples/aspire-first/FULFILLMENT.md)
as the reference. Aspire, the .NET host and the Lean toolchain stay out of the
deployed service. Local development should require only the SDK and a disposable
database for durable scenarios. A fresh database per run makes setup repeatable.

The [platform design](design/platform-review.md) records the architecture,
including identity and authority, typed evidence, replay, performance and
browser projections. [Inference](design/inference-review.md) is a future use
of the same compiler and adapter principles. Its [batching proof](design/Inference.lean)
stays outside the application build.

### Two acceptance targets

| Target | Required demonstration |
| --- | --- |
| [Reference application #715](https://github.com/cohesivesystems/cohesive/issues/715) | Create a draft, reserve two of five, submit and create exactly one reservation. Show three available through both views. Recover after a lost reply and restart without double effects. Exercise cancellation, rejection, compensation and replay. |
| [Benchmark readiness #725](https://github.com/cohesivesystems/cohesive/issues/725) | Run the [G0 HTTP contract](https://github.com/cohesivesystems/cohesive-evals/blob/2859341b0836965113c317177d35351e05facae5/cross-layer/order-fulfillment/conditions/cohesive/CONTRACT.md) against a clean standalone service. Supply an isolated application that an agent can change using a frozen SDK. Preserve earlier behavior and data as tasks evolve. |

Keep admission policy explicit. The host-local G0 profile retains admissions
and results for one host lifetime. [Durable fulfillment](Examples/DurableFulfillment.lean)
persists admissions and resumes interrupted work in PostgreSQL. Both must distinguish a rejected domain
decision from a physical failure. A disconnected client cannot cancel accepted
work. A process spans independent commits.

### G0 development baseline

[Benchmark](Examples/Benchmark.lean) now supplies the workflow, dynamic stock
commands, reservation creation and live query. [Native Lean theorems](Examples/Proofs/Benchmark.lean)
check stock preservation and compensation. The [standalone adapter and reproduction guide](../rust/examples/fulfillment/)
cover PostgreSQL 17, atomic step receipts and the declarative HTTP contract.
The [generic host](../rust/src/bin/cohesive-runtime.rs) serves the compiled
application. Run the [storage and crash tests](../rust/examples/fulfillment/check.py)
separately from scored evaluation of a frozen SDK under #725.

### Delivery order

1. **Link operations and reads** ([#714](https://github.com/cohesivesystems/cohesive/issues/714),
   [#711](https://github.com/cohesivesystems/cohesive/issues/711)).
   [Inventory](Examples/Inventory.lean) now combines a guarded stock adjustment
   with a [typed point read](Cohesive/Portable/IR.lean). One declared root,
   one POST and one optional GET share the current in-memory row. The example
   pins the GET partition and uses restricted URL identifiers. It is a development
   fixture, with a partition-selecting adjustment route that must stay off the
   benchmark surface. [OrderService](Examples/OrderService.lean) now links
   creation, lookup and direct submit to the same order declaration. This
   profile supports one initializer and one bodyless transition.
   [Store](Examples/Store.lean) now links separate operations, projections
   and workflows across two roots. Rust verifies the [definition index](design/Encoding.md#definition-index-1)
   and application manifest during admission. Lean generates [Rust codecs](design/Encoding.md#generated-rust-codecs)
   for references, schemas, enums, refinements, entity catalogs, point reads,
   expressions, validation, transition bodies, relational query operators,
   native workflow and process contracts, application catalogs, operation
   envelopes, endpoints, framed payloads, digest wrappers, capability tokens
   and manifests. [Journal contracts](Cohesive/Portable/JournalWire.lean)
   also generate the schedule and keyed replay records, including checkpoints.
   [Query deployment contracts](Cohesive/Portable/PlacementWire.lean)
   generate placement policies, source bindings, physical evidence and
   the approved query pins shared with durable recovery.
   [Runtime envelopes](Cohesive/Portable/RuntimeWire.lean) cover JSON Lines,
   HTTP response bodies, Wasm preview, validation and query results.
   [Diagnostics](Cohesive/Portable/DiagnosticWire.lean) define shared
   invocation codes and statuses, structural input codes and ordered issues.
   Placement rejections carry typed codes and logical occurrence paths.
   [Status replies](Cohesive/Portable/RuntimeStatus.lean) reuse the journal's
   typed deliveries and waits.
   Rust recomputes application demands and checks each query's
   scope and result layout before choosing a physical plan.
2. **Compose the workflow** ([#707](https://github.com/cohesivesystems/cohesive/issues/707)).
   Store validates a caller-supplied quantity and reuses it for compensation.
   Benchmark adds dynamic typed inputs and reservation creation. Resolve the order and existing reservation,
   read stock, guard reserve against current availability, submit, then create
   the reservation keyed by the order. Follow an explicit release edge on
   submission rejection. Compare Lean and Rust traces including the ordering
   of failures. Direct submit must bypass stock and reservation writes.
3. **Serve the two views.** Follow the [relational programming plan](design/relational-programming.md)
   for typed sources, correlated queries, aggregation and execution placement.
   Derive order details and reservation availability
   from the same live facts. Compare to `Query.eval` for missing rows, empty
   arrays, joins and multiplicity. Check ordinal ordering and the exact count
   and encoded byte limits independently per endpoint. Return no partial reads.
4. **Qualify PostgreSQL and recovery.** Seed an empty database offline. Commit each
   guarded mutation and its receipt together. Reconcile ambiguous commits before
   retrying. Interrupt after each step, including release, then verify stock,
   reservations, recorded results and any outbox effects. Reject reuse of an
   occurrence with different input. Defer [Cosmos #706](https://github.com/cohesivesystems/cohesive/issues/706)
   until the PostgreSQL path works.
5. **Qualify the benchmark application.** Expose the exact public routes, DTOs,
   input errors, admission conflicts, capacity limits and polling behavior.
   Run the shared visible checks unchanged on a fresh database. Pin SDK,
   application, toolchain, database and benchmark revisions. Publish the SDK
   first, then register the condition in `cohesive-evals`. Keep evaluation
   material and future tasks outside participant workspaces. Development runs
   using a changing SDK cannot establish a benchmark score.
6. **Keep client behavior aligned** ([#717](https://github.com/cohesivesystems/cohesive/issues/717)).
   Generate TypeScript HTTP clients usable without Wasm. Test optional local
   previews against the same Lean examples. Project only client-safe data for
   deployment and revalidate authority and current stock at commit.

For each slice, add an example under [Examples](Examples) and use Lean to
generate expected results. Extend [native tests](Tests/Runtime.py) and
[browser tests](../rust/browser/test.mjs) where supported. Include invalid
artifacts and unsupported capabilities. Demonstrate deterministic regeneration
and explain any deliberate change to the wire version or fingerprint.

## What the packing example establishes

[OrderQueries](Examples/OrderQueries.lean) serves pinned reads and uses typed
results in volatile workflows. [DurablePacking](Examples/DurablePacking.lean)
captures the ordered reservation rows once. The parent admits one occurrence
per SKU in each bounded batch. A child can commit a slot update, suspend at a
checkpoint, wait for a timer and accept a scan by a deadline. The
[restart tests](Tests/DurablePacking.py) compare both database providers
with Lean and interrupt publication before and after suspension.

The query database is read-only. Local entity writes, pending waits and
replies share a private Unix journal. A trusted caller supplies observations.
An expired scan retains the slot update and a waiting child retains its
admission. [Opt-in checkpoints](../rust/DURABLE.md#compact-the-application-journal)
bound event replay. Retained receipts, query rows and whole-file replacement
still limit this adapter to small runs.

For standalone fulfillment, the next recovery milestone is a database
transaction covering the guarded write and a durable receipt. Test ambiguous
commits, retries and explicit release before claiming benchmark parity.
Independent workers, cancellation, a persistent inbox and live mixed-provider
execution each need their own conformance tests.

## Separate C# bridge pilot

The [activation pilot](Cohesive/Bridge/Import.lean) starts from C# builder
source and interprets its derived canonical IR in Lean. Its direction and
verification scope are independent of the Rust export path.

1. Compile Driver reactivation with the C# builder. Supply the validated definition
   payload, exact definition reference and a named policy to the Lean tool.
2. Resolve the supported wire subset into typed paths and a transition. Reject
   unsupported effects, expressions, types, and guards. Never silently drop an
   invariant or narrow an integer at the boundary.
3. Compute a predicate for the *body*. Check whether the authored admission
   implies it. Preserve policy restrictions and ordered rejection outcomes
   independently of the derived safety condition.
4. Return a reified condition linked to the input revision. Exercise it against
   the reference interpreter. This is a conformance check, not a production
   commit receipt or a proof that the wire decoder preserves all C# semantics.

## Longer-term verification and compiler work

| Stage | Work | Evidence required to advance |
| --- | --- | --- |
| Contracts | Exact shape graph references, optionality, collections, numeric ranges, binding scopes, source maps | Round trips, typed resolution and negative tests for unsupported documents |
| Transition assurance | Extend checked arithmetic to input and state predicates, emission and outcome predicates, machine movement and broader C# imports | Extend the existing WP equivalence proof and C# witness replay. Validate SMT lowering and check unsat certificates |
| Relations and logic | Catalog-indexed queries, bag and ordered observations, mutually recursive predicates, stratified negation | Prove query rewrites under declared multiplicity. Extend the positive least-model proof to predicate catalogs. Require completeness for negation |
| Process execution | Tokens, scoped effects, waits, fork/join, cancellation and durable operations | Compare logical and crash/recovery traces under explicit atomicity, fencing and reconciliation assumptions. Prove progress separately |
| Coordination | Compose automata, hide internal actions, choose declared information orders | Establish projection and confluence results for the supported processes. Retain counterexample histories and hidden commitments |
| Planning | Scoped Horn capability derivations, global resource constraints, storage, interaction and placement | Check derivation and feasibility certificates against one coherent variant. Keep optimality separate. Distinguish advertised, qualified and observed capabilities |
| Realization | Lower checked plans to C#, native kernels, SQL or WASM | Prove plan transformations. Differentially test emitters, codecs and adapters. Bind evidence to compiler, profile and artifact fingerprints |
| Evolution | Schema and continuation migration, compatibility, rollback and replanning | Check commuting diagrams or declared refinements. Compare migration, overlap and recovery costs against staying put |
| Numerical workloads | Typed tensor graphs, inference, training and checkpoint policies | Verify dimensions, resource bounds and numerical assumptions. Separate formal error bounds from empirical quality |

Keep the Driver example as a small regression for the bridge and live reload.
Use fulfillment to test the interactions between the planned language areas.
Prefer independently checked evidence when expanding the trusted base.
