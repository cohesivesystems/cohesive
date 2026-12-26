# Lean and Rust development roadmap

[Architecture and decisions](../docs/architecture/lean-rust.md) ·
[C# parity and evidence](PARITY.md) ·
[Platform issue #700](https://github.com/cohesivesystems/cohesive/issues/700)

This is a proposed order of work following the
[SDK baseline](https://github.com/cohesivesystems/cohesive/commit/0a50552db84a353109c9af1c74f34d54c97faafa).
Use the matrix for what runs today. Advance a milestone when its observable
acceptance cases pass on the named profile. A roadmap entry changes no benchmark
pin, release policy or supported provider.

## Next decisions

Two tracks can proceed independently. Keep a working application as the control
while testing the smallest useful change to the compiler.

| Order | Work | Exit evidence |
| --- | --- | --- |
| Application | [Qualify standalone fulfillment](#standalone-fulfillment) under [#725](https://github.com/cohesivesystems/cohesive/issues/725) | A versioned offline SDK and separately editable app. Repeat the public contract and isolation checks from the delivered package. |
| Compiler | [Compare local computation histories](#bounded-computation-graph) under [#1330](https://github.com/cohesivesystems/cohesive/issues/1330) | C# and Lean agree with independent rebuilds after every edit. The deliberately broken strategies fail at known prefixes. |
| After the local comparison | [Transfer to one rooted projection](#rooted-transfer) | Explain the necessary dependencies, reproduce the first disagreement and record a decision on graph authorship and reuse. |
| After each change to a target | [Requalify affected profiles](#release-evidence) | Include the supported case, a rejected configuration and recovery or replay where the contract requires it. |

## Standalone fulfillment

[The Aspire-first reference](../eng/examples/aspire-first/FULFILLMENT.md)
and [#715](https://github.com/cohesivesystems/cohesive/issues/715) supplied
the business scenario. [Benchmark](Examples/Benchmark.lean) and the
[generic Rust service](../rust/examples/fulfillment/README.md) now implement
a standalone application. Neither Aspire nor an application-specific Rust
handler is required. Use three separate acceptance cases.

1. **Public G0.** On PostgreSQL 17, provision offline and run the
   [public checks](https://github.com/cohesivesystems/cohesive-evals/blob/05c55f331eb9d1a0821be92fbb648a042b161fd4/benchmarks/order-fulfillment/conditions/conventional/tests/contract_tests.py)
   on a fresh service. Test direct submit, prior reservations, compensation,
   live stock and both views at their row and byte limits. Hold a write to
   observe pending polling, replay the same ID, change its input, fill the
   admission limit and restart. Confirm the chosen [host-local profile](Examples/Shared/LocalInfra.lean)
   loses polling history while committed stock remains.
2. **Durable recovery.** Use [required workflow durability](Examples/DurableFulfillment.lean)
   and the [PostgreSQL crash suite](../rust/examples/fulfillment/recovery.py).
   Interrupt each step, including compensation. Recover the original result
   without double effects. Test [independent stores](../rust/examples/REALIZATION.md)
   separately. For [Cosmos #706](https://github.com/cohesivesystems/cohesive/issues/706),
   record which claims came from a gateway double, emulator or actual provider.
3. **Participant delivery.** Rebuild a changed Lean application outside the SDK
   checkout against pinned compiled modules and solver. Keep the participant
   disconnected from SDK sources, maintainers' fixtures, credentials and other
   tasks. Show a changed route through the identical runtime. Publish and
   register only through the evaluation owners' release process. The local
   [development result](PARITY.md#qualification-records) leaves this gate open.

For subsequent tasks, carry forward the application, prior checks and data.
Retest cancellation, ranked picking, historical import, allocation and incremental
publication on a **single identified SDK** before claiming a continuous trajectory.
Exercise a large unrelated catalog, shared-stock contention, an owner move and
restart after publication. Record conflicts under optimistic and serialized
execution separately. Keep independent task probes, migrated references, author
effort and runtime performance in separate reports.

## Bounded computation graph

[Issue #1330](https://github.com/cohesivesystems/cohesive/issues/1330) proposes
a test of shared pure computations. First define the observer, source keys,
revisions, tombstones, duplicate policy, stale edits and conflicting deliveries.
Preserve input provenance and effect boundaries. Start from [typed ports and
flows](design/Interactions.md) and the [C# interaction contracts](../src/Cohesive/Execution/InteractionContracts.cs).

Sum positive contributions by key into `s`. Share that subtotal between
`2s` and `s + 1`, then multiply. For `s = 1 → 2`, the pair moves from
`(2, 2)` to `(4, 3)` and the product from 4 to 12. A coherent observer must
never see `(4, 2)`. Updating the product without the simultaneous change term
incorrectly gives 10. Include both defects and delete one of two equal
contributions owned by different keys.

Compare an incremental strategy with independent full reconstruction after every
prefix of all 4,096 length-three histories over the proposed 16 deliveries.
Compare the C# and Lean output histories as well. Record the smallest divergence,
source identities, compiler versions and assumptions. A proof about updates
after admission leaves the admission rules and the Rust interpretation to check.
Measure retained bytes, work per edit and latency only after correctness.

## Rooted transfer

Reuse [Load Search](Examples/LoadSearch.lean), the [C# impact compiler](../src/Cohesive.Storage/Materialization/MaterializationImpactPlanCompiler.cs)
and the [Rust rooted fixture](../rust/examples/rooted.py). On a common source
version, move a child, resolve a missing lookup, delete a root and replay a page.
Check both owners, unchanged siblings, order and multiplicity. Drop one dependency
as a negative control. A claim about coherent publication requires a real
[subscriber](design/Subscriptions.md) observing outputs and progress.

**Stop for a design decision.** Which edges follow from existing expressions?
Which require author intent? Compare a derived graph, explicit composition and
a combination against the same counterexamples. Document what each translation
loses. Keep the specialized IRs. A public graph format, universal runtime or
distributed scheduler would need separate justification.

The [proposed follow-up sequence](https://github.com/cohesivesystems/cohesive/issues/1330#issuecomment-8093998828)
asks three further questions. Do two consumers share one logical save after
a lost reply? Can a split read preserve one compatible snapshot during a
concurrent update? Can a receiver recover a vote and settle delivery after a
crash? A retained pure subtotal alone answers none of them.

## Further work by dependency

| Direction | Reuse first | Evidence needed before extending support |
| --- | --- | --- |
| Authoring and inspection | [Workflow diagnostics](Examples/Proofs/WorkflowDiagnostics.lean), [deployment checks](Tests/Picking.lean), [SDK packaging](../rust/package.sh) | Reproduce authoring mistakes on a clean client. Show the failing statement, required binding or unsupported feature before service startup. |
| Verified lowering and assurance | [#778](https://github.com/cohesivesystems/cohesive/issues/778), [activation bridge](Bridge/Program.cs), [assurance contracts](../docs/assurance/evidence.md) | Relate native Lean machine steps to portable steps. Track claim, assumptions, numeric bounds and evidence separately. Replay counterexamples in the receiving interpreter. |
| Relational programming | [Typed relations](design/Relational.md), [Datalog](Examples/Proofs/Datalog.lean), [placement](../rust/PLACEMENT.md) | Check temporal scope, recursion bounds, completeness for negation and ordering. Reject unsupported pushdown or report bounded residual work. |
| Infrastructure and evolution | [Realization study](design/Realization.md), [storage](design/Storage.md), [migrations](design/Migrations.md) | Explain capability derivations, explicit acceptance of risk and drift. Test stale writers, backfill restart, rollback and compatibility of outstanding waits. |
| Durable execution alternatives | [Transactions](design/Transactions.md), [recovery](../rust/RECOVERY.md), [protocols](design/Protocols.md) | Compare any new engine, including a possible Restate adapter, against the same receipt, suspension, cancellation and compensation traces. |
| Integrations and IAM | [C# ingestion](../src/Cohesive.Integrations/README.md), [identity](../src/Cohesive.Identity/README.md) | Separate transport acknowledgement from tender acceptance. Exercise a new and changed EDI 204, duplicates and human review. Authenticate at the boundary and check explicit authorization, scope and revocation at resume. |
| Services and clients | [Service bindings](Examples/Shared/Services.lean), [browser checks](../rust/browser/test.py), [synchronization](design/Synchronization.md) | Compare HTTP with a second protocol before generalizing. For editable grids specify conflict handling, snapshot plus deltas, authorization, backpressure and resumption before adding WebSocket transport. |
| Runtime performance | [Encoding](design/Encoding.md), [Rust engineering](../rust/QUALITY.md) | Compare the same decisions, events and failures with setup, allocation and tail latency included. Evaluate compact encoding, bytecode or AOT only for a measured bottleneck. |
| Simulation and numerical graphs | [C# simulation](../src/Cohesive.Simulation/README.md), [inference study](design/inference-review.md) | Replay supplied observations without external effects. Distinguish the exact [integer batching study](design/Inference.lean) from floating-point, model quality, training and checkpoint claims. |

## Release evidence

For a changed capability, update its [matrix row](PARITY.md#coverage), scope,
unsupported case and test links in the same change. Include source, artifact
and toolchain revisions, deployment, provider configuration, observation and
result. Record historical pins separately. Never silently transfer a result to
a different target. Run the [index and relevant conformance checks](PARITY.md#keeping-the-comparison-current).
