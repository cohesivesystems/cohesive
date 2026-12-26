# Cohesive as a platform for systems of record

**Architecture review · Design direction · 13 December 2026**

> Historical design review. Start with the [current architecture](../../docs/architecture/lean-rust.md),
> [capability matrix](../PARITY.md) and [roadmap](../ROADMAP.md) for implemented
> boundaries and delivery priorities. The sequence below records the original proposal.

The platform should answer a question a year after a transaction took place. Given this receipt, can we identify the exact rule, authority, observed facts and guarantees under which it committed, explain the decision, and replay it without repeating an external action?

That question connects the [language family](../../docs/architecture/language-family.md) to the [Execution Kernel](../../docs/EXECUTION_KERNEL_GUIDE.md). It also sets a useful standard for generated applications and agent-authored changes.

## What should survive a change of technology?

```text
Lean source ──► typed definitions ──► portable documents ──► linked application
                       │                    │                    │
                reference oracle       inspection, diff     requirements
                proofs and SMT         source maps               │
                                                         placement + evidence
                                                                 │
                                                 ┌───────────────┴─────────────┐
                                            native plan                 client projection
                                                 │                     TS and optional Wasm
                                          decision + intents
                                                 │
                                      conditional durable commit
                                                 │
                                     receipt + outbox + checkpoint*
```

*Keep a checkpoint in the same commit only when the declared transaction boundary covers it. Across separate stores, model distinct commits and an explicit recovery protocol.*

**Lean owns meaning.** Keep authoring definitions, reference semantics and proof statements close together. Heavy proofs and long solver runs should be independently scheduled. A saved model can be inspectable before it qualifies for publication.

**Portable IR carries meaning.** Introduce `Cohesive.Portable.IR` as a family of typed, serializable documents. Reuse the existing typed terms wherever they already express the portable subset. Introduce a distinct wire type where lowering must erase a proof, resolve a reference, or rule out a host-only expression. Generate Rust data declarations and codecs from that description. Keep the Rust interpreter, planner and adapters handwritten. Generated decoders still need linking, semantic validation and adversarial input tests.

**Rust realizes meaning.** Separate decode and link, capability matching, plan preparation, pure evaluation and commit. Plans can be discarded and rebuilt. The application declares required guarantees. A target must explain how it satisfies each requirement, or reject the placement.

## Five contracts to settle before adding more operations

### 1. Identity, evolution and linkage

Use stable IDs, immutable revisions and semantic fingerprints for independently referenced definitions. Give fields, enum members, process steps and other durable references stable identities where renames or reordering matter. Preserve the [workspace’s existing distinctions](../../src/Cohesive.Semantics/README.md).

| Identity | Purpose | Change that should affect it |
| --- | --- | --- |
| Input revision | Reproducible build and cache invalidation | Source, imports, compiler or conventions change |
| Semantic fingerprint | Compare a definition's meaning | A guard, field contract, policy or semantic dependency changes |
| Artifact digest | Verify exact bytes | A bundled source map or evidence record changes |
| Realization identity | Explain a target decision | Provider, binding, configuration or capability evidence changes |
| Occurrence ID and request digest | Recognize retries of one intent | A retry keeps both. Reuse with a different request is a conflict |

Use a versioned envelope, versioned language contracts and a derived required-feature manifest. Keep encoding compatibility, feature support and deployment guarantees separate. Recompute the required features from reachable IR. Reject an understated manifest, unknown required semantics and unresolved exact references. Define canonical ordering, optionality, nulls, scalar encodings, decimal precision, timestamps and equality before relying on cross-runtime hashes.

Treat compilation dependencies as a DAG after grouping recursive definitions. Relationships, Datalog recursion and process loops can have cycles. Resolve local references within each recursive group, then fingerprint the canonical group against its external dependencies. Keep evidence referring to the subject fingerprint outside that fingerprint.

### 2. Operations, authority and observations

Replace the fixed two-input expression boundary with a typed binding context. Each binding declares its type, origin and availability. Preserve convenient names such as `entity` and `cmd`. Lower to dense slots only after checking the context. A state invariant cannot accidentally depend on a request. A caller cannot supply the trusted principal or effective scope through a command field.

Model authorization as a reusable policy over typed facts. The host authenticates and supplies attributable identity facts. Directory queries can use ordinary entities and relations. Define the bootstrap trust root separately. Distinguish denied, unknown and incomplete evaluation in diagnostics. Only an explicit permit authorizes an action. Specify which data and policy revisions must remain current through commit, including revocation behavior across process waits. A partition key alone grants no authority.

### 3. Decision, commit and recovery

A transition takes an explicit snapshot, command and permitted context. It produces a rejection or a candidate change, result and ordered intents. A process takes a checkpoint and observations and produces a successor plus requests. Represent time, generated IDs, external responses and model outputs as supplied or recorded observations. Record order, causal identity, payload contract and uncertainty.

Reuse the [kernel lifecycle](../../docs/EXECUTION_KERNEL_COMPATIBILITY.md) for operation identity, attempts, fencing, receipts, outbox and recovery. Require atomicity only within a declared boundary. A timeout after a possible commit is an unknown outcome. Reconcile through a retained receipt before retrying or compensating. External consumers need their own deduplication or reconciliation contract.

Replay evaluates historical facts under the pinned definition with no external effects. A new attempt follows current authorization and retry policy. A simulation can substitute facts, but must label the resulting trace accordingly. Capture only necessary data, with access, retention and redaction rules. Report incomplete replay if required observations have expired.

### 4. Claims, evidence and publication

Preserve [Assurance’s distinction](../../docs/assurance/evidence.md) between model, encoding and realization obligations. Bind evidence to the precise claim, subject, assumptions, dependency closure, scope, method, toolchain and applicable target. Assess it under a separately versioned acceptance policy.

A Lean proof may discharge an identical obligation already scheduled for SMT. A stock theorem over mathematical integers alone leaves intermediate overflow, codec behavior, interpreter conformance and atomic storage open. Bounded checks, simulation and empirical evaluations retain their limits. A digest covers integrity. Production admission also needs a trusted producer and an explicit evidence policy.

The [infrastructure realization study](Realization.md) applies this distinction to entity handoff and development durability. It includes executable Lean proofs, counterexamples and scoped risk decisions.

### 5. Independent projections and targets

| Block | Meaning to preserve | Qualification example |
| --- | --- | --- |
| Shapes and entities | Presence, nullability, stable keys, revisions and migrations | Rename a field without losing stored rows |
| Relations and Datalog | Multiplicity, ordering, nulls, completeness, snapshot and recursion | Local and pushed-down queries agree on duplicates and missing facts |
| Transitions | Original snapshot, ordered guards, candidate invariants, checked arithmetic | Two concurrent reserves cannot oversell |
| Processes and integrations | Waits, effect identity, cursor progress, retry and compensation | Recover after an acknowledged write and lost reply |
| Identity and policy | Trusted bindings, permitted reads and writes, scope and freshness | A grant expires while a workflow waits |
| API and presentation | Distinct operation, transport, view, action and disclosure contracts | Same operation via HTTP and a process, with a minimal client projection |
| Application, storage and infra | Required guarantees, capabilities, placement and lifecycle | Reject a transaction spanning unsupported partitions before deployment |
| Simulation and assurance | Observation scope, deterministic schedules, claims and counterexamples | Reproduce a fault trace from its retained inputs |
| AI and numerics | Model and dataset identity, tensor shape, precision, tolerance and evaluation scope | Replay a recorded prediction, then separately evaluate a newer model |

A tool exposed to an AI agent is an authorized operation projection. A numerical model is a separate computational definition. Preserve both paths. A recorded inference can explain a prior decision even when re-running the model would produce a different value.

## Engineering priorities

- **Developer loop.** Cache elaboration and evidence by their exact inputs. Invalidate changed dependents, discard stale worker results and keep the last admitted revision serving. Map source spans to IR nodes, plan instructions and redacted diagnostics. Expose inspect, explain, compare and replay over the same documents.
- **Rust dependencies.** Have core depend on IR. Runtime and simulation can both consume core. Adapters implement owned ports, and the composition root selects them. Keep provider SDKs and async infrastructure out of pure evaluation. Treat strict `no_std` support as a separate qualification target.
- **Performance.** Retain a simple evaluator for differential tests. Measure model load, edit latency, allocation, p95 and p99 under contention, batch throughput, Wasm startup and bytes copied. Intern enum codes and use slots in prepared plans. Compare flat bytecode and columnar execution on representative workloads before adding AOT or JIT. Keep compiled layouts private. Coarse calls still incur memory and marshalling costs.
- **Client distribution.** Build a separate public artifact from an allowlisted dependency set. Exclude server-only rules, directory facts, secrets and production seeds. Bind the projection to its source revision. Keep TypeScript HTTP usable without Wasm. Revalidate on the authority that commits. Specify safe-integer or lossless wire representations per field.

## Next milestone

Follow the [delivery plan](../ROADMAP.md#standalone-fulfillment). Develop [#714](https://github.com/cohesivesystems/cohesive/issues/714) before expanding [#707](https://github.com/cohesivesystems/cohesive/issues/707). Use the existing examples as compatibility fixtures. Keep the first projected read small while the envelope evolves.

1. Export one HTTP-independent inventory operation, one relation and their exact references. Generate Rust wire types. Show that a source move, guard edit and HTTP route edit affect the appropriate identities independently.
2. Invoke the same inventory operation through HTTP and a process with typed scope. Compare Lean, native and permitted Wasm behavior. Reject a spoofed tenant and an unsupported placement. Make stale client revisions visible.
3. Run [fulfillment](https://github.com/cohesivesystems/cohesive/issues/715) with one durable adapter. Start at five, reserve two, lose the reply, restart, then retry. Stock must still be three. Reject a changed payload under the same occurrence. Fail order submission, compensate once, and retry compensation. Stock must finish at five. Replay the explanation without touching storage or external systems.

The last test is the first meaningful systems-of-record milestone. A VM benchmark can proceed independently once the decision and observation contracts are stable.
