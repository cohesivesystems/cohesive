---
kind: explanatory
status: draft
authority: cohesive.lean-rust.architecture
owners: [cohesive-core]
applies_to: [lean, rust]
last_verified: 2026-12-26
supersedes: []
---

# Lean and Rust architecture

A developer authors a domain rule in Lean. The compiler lowers it into a typed,
portable definition. A Rust host can load that definition and run it against an
admitted storage configuration. To understand a particular outcome, follow the
rule, the selected plan and the recorded observations through the same revision.

| Question | Start here |
| --- | --- |
| What owns each decision? | [Decisions below](#design-decisions) and the [language family](language-family.md) |
| Which C# behaviors have counterparts? | [Living parity matrix](../../lean/PARITY.md) and [process crosswalk](../../lean/design/ProcessParity.md) |
| What should we build and how will we know it works? | [Development roadmap](../../lean/ROADMAP.md) and [#700](https://github.com/cohesivesystems/cohesive/issues/700) |
| How do I run an application? | [Lean examples](../../lean/Examples/README.md), [Rust host](../../rust/README.md) and [standalone fulfillment](../../rust/examples/fulfillment/README.md) |

## Follow a request through the system

Consider a draft order for two units with five units available and no reservation.

1. **Declare the operation.** The [order and stock rules](../../lean/Examples/Shared/Store.lean)
   and [stock event contracts](../../lean/Examples/Shared/StockEvents.lean) describe local
   decisions. The [fulfillment workflow](../../lean/Examples/Benchmark.lean) checks the
   order, prior reservation and stock, then reserves, submits and records a line.
   The HTTP binding handles admission and polling. Direct submit is a separate
   operation that skips reservation.
2. **Choose a realization.** The [deployment](../../lean/Examples/BenchmarkDeployment.lean)
   combines the application with [infrastructure](../../lean/Examples/Shared/LocalInfra.lean).
   In a Lean module that imports `Examples.BenchmarkDeployment`, run
   `#eval IO.ofExcept Benchmark.deployment.checkLinks` to catch a missing
   query source or an invalid workflow scope before solver or database work.
   [Verified export](../../lean/Cohesive/Deployment.lean) is a separate gate.
3. **Admit the artifact.** The host checks the [frame](../../rust/src/plan/frame.rs)
   when present, [links the plan](../../rust/src/plan/application.rs) and checks
   [the selected store](../../rust/src/host/postgres/qualification.rs). The host
   supplies credentials. A deployment claiming a supported capability still needs
   a compatible live database.
4. **Execute and observe.** On success the order is submitted, one reservation
   exists and both read views show three available. If submission rejects after
   reservation, the workflow requests release. Only a successful release permits
   the compensated rejection. A failed release is an execution failure.
   [Lean properties](../../lean/Examples/Proofs/Benchmark.lean) and
   [host checks](../../rust/examples/fulfillment/check.py) cover different parts of that claim.
5. **Lose a reply.** A request ID identifies an admission. A workflow instance and
   step occurrence identify work. A stored step receipt lets recovery distinguish
   a committed effect from a new attempt. The host-local queue loses its polling
   history on restart even when writes survive. The [durable variant](../../lean/Examples/DurableFulfillment.lean)
   requires a PostgreSQL journal and has its own [restart tests](../../rust/examples/fulfillment/recovery.py).

Changing transport, storage or admission lifetime can change observable behavior.
Record each choice in the deployment and test the failure path that distinguishes it.

### Inspect the boundary locally

From `lean/` with the [packaged SDK](../../rust/examples/fulfillment/README.md#declare-and-build-the-deployment)
and Z3 on PATH, inspect the workflow's outgoing calls and build its two projections.

```sh
lake build Examples.Benchmark
lake env lean --run Examples/Interactions.lean fulfill
cohesive build Examples/BenchmarkApplication.lean application.cohesive
cohesive deployment Examples/BenchmarkDeployment.lean benchmark.cohesive
```

The [graph inspector](../../lean/Examples/Interactions.lean) needs no database.
The application describes what can be called. The deployment adds the selected
resources, publication protocols and admission policy. Inspect the provider's
live settings separately before accepting writes.

## Design decisions

### Keep distinct languages and one owner per rule

People and agents edit [Lean source](../../lean/README.md). Typed schemas, named
enums, refinements, references and paths carry domain meaning through elaboration.
Lean definitions also support ordinary theorem statements and executable reference
evaluation. Keep heavier proofs in [proof modules](../../lean/Examples/Proofs).
Keep unsupported constructs explicit at lowering or admission.

The [application linker](../../lean/Cohesive/Portable/Link.lean) resolves exact
references across [entities](../../lean/Cohesive/Portable/EntityIR.lean),
[transitions](../../lean/Cohesive/Portable/TransitionIR.lean),
[queries](../../lean/Cohesive/Portable/QueryIR.lean) and
[workflows](../../lean/Cohesive/Portable/WorkflowIR.lean). Each IR retains its own
semantics. A relation owns order and multiplicity. A transition owns snapshot
reads, guards and candidate writes. A process owns continuation and effect order.
The [interaction graph](../../lean/design/Interactions.md) exposes their connections.

Start changes by examining the C# contract, reference interpreter, adapters and
failure fixtures. Record intentional differences in the matrix. C# supplies
behavioral comparisons. The [C# activation bridge](../../lean/Bridge/Program.cs)
imports a narrow C# profile into Lean. It is a separate path from Lean-authored
applications and their Rust deployments.

### Separate semantic identity, transport and execution

[Lean generates wire declarations](../../lean/Codegen/Codecs.lean) for Rust.
Rust owns the handwritten interpreter, placement, scheduling and I/O. Keep
[source diagnostics](../../lean/Examples/Proofs/WorkflowDiagnostics.lean) close to
the author. Regenerate derived [codecs](../../rust/src/plan/codec.rs) from their
contracts. A change to a rule should require rebuilding its artifact, with a
runtime upgrade only when the host needs new semantics.

The [encoding contract](../../lean/design/Encoding.md) distinguishes versioned
definition references, semantic fingerprints, exact payload bytes and physical
plans. Application frames carry required capabilities. Rust recomputes demands
and rejects mismatches. Standalone documents have their own envelopes.
JSON is the interoperable default. The browser's resident binary preview is a
private optimization. It sets no format for persisted artifacts or journals.

### Separate requirements from provider evidence

A workflow can require durable recovery. A store can advertise conditional
writes. The [realization compiler](../../lean/Cohesive/Realization.lean) must
establish how the selected facilities meet the demand. A conditional write alone
cannot preserve a workflow continuation. Compare [storage mappings](../../lean/design/Storage.md)
and [adapter profiles](../../lean/design/AdapterExtensions.md) per authority,
partition, configuration and revision.

A lock can expire while a writer is still active. If safety relies on fencing,
the write authority must reject the stale generation. The [realization study](../../lean/design/Realization.md)
also explains the distinction between an assumption, evidence, a counterexample
and permission to accept risk. The G0 profile explicitly accepts loss of local
admissions. A general waiver engine and continuous vendor reconciliation remain proposals.

### Name the boundary of each effect

| Construct | What the author declares | What the realization must account for |
| --- | --- | --- |
| Transition and event | A decision with ordered emissions | Which writes, receipts and outbox entries commit together. An event has no required reply. |
| Workflow request or wait | A response contract, continuation and permitted outcomes | Registration, correlation, deadline, retries and settlement. A reply from an earlier turn cannot complete a later one. |
| Stream and relation | Typed occurrences and a transformation over them | Source identity, order, time, multiplicity and retained state where required. |
| Flow and channel | A named composition from source port through computation to sink port, with required guarantees | Delivery, buffering, deduplication, publication and acknowledgement. A provider may compose several interactions to satisfy one flow. |
| Materialization and subscription | A derived result and the inputs that maintain it | Dependency discovery, old and new owners, checkpoints, rebuild and visible generation. |
| Protocol and participant | Permitted exchanges, roles, choices and time bounds | Local inbox and outbox, participant state and any workflow handoff. An external peer owns its commit. |

The [common Rust driver](../../rust/src/host/execution.rs) lets a bounded
computation borrow state while a channel owns publication. For [subscriptions](../../lean/design/Subscriptions.md)
outputs and progress may be committed before a separate provider acknowledgement.
A retry must settle the outstanding receipt. Likewise an asynchronous log can be
implemented using append, fetch and checkpoint RPCs. Each call can fail separately.
Only the composed history shows whether the promised delivery behavior holds.
This is a design example, with [implemented feed profiles](../../lean/design/NativeCdc.md)
and [multiparty protocols](../../lean/design/Protocols.md) documented separately.

Use [atomic scopes](../../lean/design/Transactions.md) within an admitted
transaction authority. Use [durable receipts and compensation](../../rust/RECOVERY.md)
across independent commits. A timeout can leave the outcome unknown. Reconcile it
before repeating an effect. Compensation records a further action and cannot erase
a fact a peer has observed.

### Change placement only when observations agree

A [logical query](../../lean/design/Relational.md) can be interpreted in memory or
lowered through [SQL](../../rust/SQL.md). Inspect [placement](../../rust/PLACEMENT.md)
for pushed operations, residual work, ordering, bounds and refusal reasons.
For a keyed materialization the query defines the result, the
[coordinator](../../rust/src/host/pages/coordinator.rs) maintains it and a view
can expose it. The [source adapter](../../lean/design/PageSources.md) must supply
the required snapshot and change images. A faster lookup that misses a previous
owner after a move changes the result.

[Service operations](../../lean/Examples/Shared/Services.lean) give bindings a
typed target. Clients can use generated TypeScript without Wasm. Optional
[Wasm preview](../../rust/src/wasm.rs) runs Rust against a local snapshot.
The committing host still validates current state. A route, partition key or
client preview grants no authority. Broader IAM and new transports require
their own admission and conformance work.

## Evidence and open decisions

A Lean theorem covers its stated model and assumptions. An SMT result covers
the encoded obligation. A bounded exploration covers its enumerated histories.
Rust, browser and database comparisons are empirical. A digest identifies bytes
or a canonical subject under a specified scheme. The runtime trusts the producer
for verification claims. See [assurance evidence](../assurance/evidence.md).

The [original platform review](../../lean/design/platform-review.md) and
[inference study](../../lean/design/inference-review.md) preserve earlier design
questions. [#1330](https://github.com/cohesivesystems/cohesive/issues/1330)
proposes a bounded experiment on sharing and incremental maintenance. Whether a
shared computation graph should be authored, derived or both remains open.
The [roadmap](../../lean/ROADMAP.md) gives the decision criteria.
