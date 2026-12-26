# C# and Lean/Rust capability matrix

[Architecture](../docs/architecture/lean-rust.md) · [Roadmap](ROADMAP.md) ·
[Process crosswalk](design/ProcessParity.md) · [Query adapters](../rust/RELATIONS-PARITY.md)

This [source review at 0a50552d](https://github.com/cohesivesystems/cohesive/commit/0a50552db84a353109c9af1c74f34d54c97faafa)
compares C# and Lean/Rust in the same SDK checkout. Relative links follow the
checkout. Each C# link identifies the closest behavior to inspect, including
cases where Lean extends the C# model. Read the status **within the named profile**.

| Status | Meaning |
| --- | --- |
| Implemented | Both a Lean definition and a Rust interpretation exist for the named operation and target. |
| Partial | A path through both exists, with an important part of the C# capability still missing or restricted. |
| Reference | A Lean interpretation or bridge exists without a corresponding Rust execution path in this row. |
| Study | An isolated experiment or proof exists outside the deployed application path. |
| Proposed | A specific experiment has acceptance criteria. The proposed interpretation has yet to land. |
| Unsupported | No corresponding portable implementation is identified for the named scope. A dash marks an absent link. |

**Independent qualification is a separate axis.** An evidence link in the
coverage table points to a check or comparison. It does not record a passing
run. A Lean proof, a C# oracle comparison and an adapter crash test answer
different questions. Only carry a result to the exact revisions and profile
recorded below. Unlisted combinations have no qualification claim here.

## Qualification records

| Scope | SDK | Evals base | Provider and profile | Independent observation and limit |
| --- | --- | --- | --- | --- |
| Standalone G0 development | [`0a50552d`](https://github.com/cohesivesystems/cohesive/commit/0a50552db84a353109c9af1c74f34d54c97faafa) | [`05c55f331`](https://github.com/cohesivesystems/cohesive-evals/commit/05c55f331eb9d1a0821be92fbb648a042b161fd4) | PostgreSQL 17.10, Linux arm64 Lean build, native Rust service | The [evaluation report](https://github.com/cohesivesystems/cohesive-evals/pull/539) records 52 public observations and seven isolation controls. [Pinned reproduction](https://github.com/cohesivesystems/cohesive-evals/blob/27504287ca523bb86790ae840b900200f456084d/benchmarks/lean-rust/g0/qualify.py) exercises an external edit and restart. Stock survived while the host-local polling receipt returned 404. This leaves durable polling, distribution and scoring open. |
| Historical task probes | [`17dd0484`](https://github.com/cohesivesystems/cohesive/commit/17dd04848f29494ea264629792417e5f7957ff02) | [`05c55f331`](https://github.com/cohesivesystems/cohesive-evals/commit/05c55f331eb9d1a0821be92fbb648a042b161fd4) | PostgreSQL with MongoDB for materialized search | The [six-probe record](https://github.com/cohesivesystems/cohesive-evals/blob/05c55f331eb9d1a0821be92fbb648a042b161fd4/benchmarks/lean-rust/report.json) covers cancellation, history, dispatch and search. The [reproduction guide](https://github.com/cohesivesystems/cohesive-evals/blob/05c55f331eb9d1a0821be92fbb648a042b161fd4/benchmarks/lean-rust/README.md) identifies separate builds. These are historical reference runs, with no assertion of a single application trajectory or a result on current main. |

The evals harness supplies expectations independently of the SDK implementation.
Neither record proves preservation of general C# semantics. Compare the
[activation bridge](Tests/Bridge.sh) for a direct interpreter comparison and
the [CI recipe](../.github/workflows/cohesive-ci.yml) for the SDK's own checks.

## Workflow and protocol boundary

A participant can start a workflow or address an existing wait. A conversation
turn publishes a request with its expected response port. The workflow owns
the continuation and its registration. The participant owns message routing
and the protocol state. A generic workflow signal and a reply to a particular
turn may carry the same fields and still be inadmissible substitutes.

For the [two-round tender](Examples/TenderRounds.lean), verify that the same
workflow advances through two distinct registrations, an earlier reply cannot
complete the second turn, and a lost acknowledgement can be retried. The
[transactional binding tests](../rust/examples/participant_application.py)
cover rollback within one PostgreSQL authority. A remote peer has its own
commit boundary and retries delivery. There is no distributed atomic commit.

## Coverage

| Capability | Status | Profile | C# reference | Lean | Rust | Evidence | Boundary or next check |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Shapes and identity | Implemented | Portable scalar schemas and keys | [Shapes](../src/Cohesive/Model/Shape.cs) | [IR](Cohesive/Portable/SchemaIR.lean) | [Model](../rust/src/plan/model.rs) | [Keys](Tests/References.lean) | Compare nested identity, optional values and foreign keys across adapters. |
| Entities and transitions | Implemented | Native decisions and events | [Transitions](../src/Cohesive.Transitions/IR/TransitionDefinition.cs) | [Reference](Cohesive/Transitions/Transition.lean) | [Decisions](../rust/src/plan/transitions.rs) | [Events](Examples/Proofs/Events.lean) | Compare rejected writes, snapshot reads and ordered event payloads. Structural patches need separate cases. |
| Activation policies | Reference | C# to Lean bridge | [Transition IR](../src/Cohesive.Transitions/IR/TransitionDefinition.cs) | [Import](Cohesive/Bridge/Import.lean) | — | [C# bridge](Bridge/Program.cs), [Solver cases](Tests/Bridge.sh) | Compare each policy revision and replay witnesses in C#. The bridge covers a flat activation profile. |
| Applications | Implemented | Linked application | [Builder](../src/Cohesive.Application/ApplicationModelBuilder.cs) | [Linker](Cohesive/Portable/Link.lean) | [Plan](../rust/src/plan/application.rs) | [Pins](Tests/DefinitionPins.lean) | Require exact operation revisions and reject missing dependencies. |
| Service operations | Partial | HTTP and JSON Lines | [ServiceDefinition](../src/Cohesive.Api/Services/ServiceDefinition.cs) | [Fulfillment](Examples/Shared/Services.lean) | [Admission](../rust/src/plan/application/service.rs) | [Bindings](Tests/Services.lean) | One optional service. HTTP and JSON Lines check the exact invocation and result. Authorization, lifecycle and deployment-only operations remain open. |
| HTTP APIs | Implemented | Native HTTP and PostgreSQL | [Definition](../src/Cohesive.Api/ApiDefinition.cs) | [IR](Cohesive/Portable/ApplicationIR.lean) | [HTTP](../rust/src/host/http.rs) | [Routes](Tests/ApplicationQueries.py) | Exercise the declared routes. This gives no coverage for gRPC or GraphQL. |
| Browser and clients | Implemented | Generated TS and Wasm preview | [Emitters](../src/Cohesive.CodeGen.Cli/CodeGenEmitKind.cs) | [Contracts](Cohesive/Portable/RuntimeWire.lean) | [Wasm](../rust/src/wasm.rs) | [Chrome](../rust/browser/test.py) | Test both resident and JSON previews. Named event families currently use JSON. |
| Relational queries | Implemented | In-memory catalog | [Nodes](../src/Cohesive.Relations/IR/LogicalQueryNodes.cs) | [Reference](Cohesive/Relations/Plan.lean) | [Memory](../rust/src/plan/query/eval.rs) | [Differential](Tests/Queries.py) | Compare cardinality, scope, correlated rows and aggregate errors on each target. |
| Query placement | Implemented | PostgreSQL and SQLite | [Capabilities](../src/Cohesive.Relations/Realization/RelationQueryCapabilities.cs) | [Requirements](Cohesive/Portable/PlacementWire.lean) | [Planner](../rust/src/plan/query/placement.rs) | [SQL](Tests/Aggregates.py) | PostgreSQL and SQLite have separate pushdown limits. Check residual work and ordering. |
| Query source acquisition | Implemented | PostgreSQL mixed catalog | [Query profile](../src/Cohesive.Relations/Realization/RelationQueryCapabilities.cs) | [Deployment](Cohesive/Deployment.lean) | [Reader](../rust/src/host/postgres/catalog.rs) | [Missing source](Tests/Picking.lean), [Live](../rust/examples/fulfillment/remainder.py) | Reject unbound sources before export. Verify unrelated rows do not exhaust a keyed read. Other plans can still hit a snapshot bound. |
| Temporal relations | Reference | Lean time-indexed queries | [Joins](../src/Cohesive.Relations/IR/TemporalQueryJoins.cs) | [Reference](Cohesive/Relations/Temporal.lean) | — | [As of](Examples/Proofs/Temporal.lean) | Compare valid time and knowledge time independently before enabling general temporal joins. |
| Datalog | Reference | Lean rule evaluation | [Relations](../src/Cohesive.Relations/IR/LogicalQueryNodes.cs) | [Reference](Cohesive/Relations/Datalog.lean) | — | [Rules](Examples/Proofs/Datalog.lean) | Establish the recursive fragment and termination bounds before runtime placement. |
| Materializations | Implemented | Rooted load search | [Channels](../src/Cohesive.Storage/Materialization/MaterializationChannelSemantics.cs) | [Projection](Cohesive/Relations/Rooted.lean) | [PostgreSQL](../rust/src/host/postgres/rooted.rs) | [Load search](../rust/examples/rooted.py) | Test owner moves, fanout, replacement and restart. Requalify each enrichment source and serving target. |
| Incremental page publication | Implemented | Keyed snapshots and PostgreSQL | [Impact compiler](../src/Cohesive.Storage/Materialization/MaterializationImpactPlanCompiler.cs), [PostgreSQL worker](../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedRowsWorker.cs) | [Needs](Cohesive/Relations/PageSource.lean) | [Coordinator](../rust/src/host/pages/coordinator.rs) | [Admission](Tests/PageSource.lean), [Keyed tests](../rust/tests/keyed.rs) | Require bounded owner discovery, both images on moves and fenced progress. Qualify each source and sink pair separately. |
| Subscriptions and feeds | Implemented | PostgreSQL and MongoDB capture | [Subscriptions](../src/adapters/Cohesive.Adapters.Postgres.Integrations/PostgresEventSubscriptions.cs) | [Admission](Cohesive/Relations/Synchronization.lean) | [Authority](../rust/src/host/subscription.rs) | [CDC](../rust/examples/native_cdc.py) | Check provider evidence, lost acknowledgements and cursor recovery for each input. |
| Publication and checkpoints | Implemented | PostgreSQL subscription store | [Synchronization](../src/Cohesive.Storage/Materialization/MaterializationSynchronizationExecution.cs) | [Guarantees](Cohesive/Relations/Publication.lean) | [Store](../rust/src/host/publication.rs) | [Crash suite](../rust/examples/subscriptions.py) | Verify atomic visibility of outputs and progress. External serving cutover requires its own test. |
| Data import | Implemented | PostgreSQL batch | [Ingestion](../src/Cohesive.Integrations/IngestionDefinition.cs), [Backfill](../src/Cohesive.Examples/Integrations/HistoricalBackfillExamples.cs) | [Mapping](Cohesive/Storage.lean) | [PostgreSQL](../rust/src/host/postgres/import.rs) | [Imports](../rust/examples/fulfillment/imports.py) | Test transition invocation and batch rollback separately from file delivery. |
| Migration and backfill | Partial | Bounded PostgreSQL and MongoDB | [Mapping](../src/Cohesive.Relations/Migrations/SchemaMapping.cs), [Run](../src/Cohesive.Storage/Materialization/MigrationRun.cs) | [Mapping](Cohesive/Relations/Migration.lean) | [Backfill](../rust/src/host/postgres/backfill.rs) | [Migration](../rust/examples/migration.py) | Compare restart, key collisions and cutover per source and destination pair. |
| Workflow control | Partial | Serial, scheduled and keyed profiles | [Nodes](../src/Cohesive.Processes/IR/ProcessNodes.cs) | [Effects](Cohesive/Portable/Process.lean) | [Compiler](../rust/src/plan/application/process.rs) | [Node matrix](design/ProcessParity.md), [C# reference](../src/Cohesive.Tests/ExecutionKernel/ProcessReferenceInterpreterTests.cs) | Check each node in its declared execution profile. A portable node alone gives no recovery guarantee. |
| Scoped event handlers | Partial | PostgreSQL bounded fork | [Policies](../src/Cohesive.Processes/IR/ProcessPolicies.cs) | [Scope](Cohesive/Portable/EventScope.lean) | [Lowering](../rust/src/plan/application/process/event_scope.rs) | [C# cases](../src/Cohesive.Tests/ExecutionKernel/ScopedEventHandlerTests.cs), [Examples](Examples/Proofs/EventScope.lean), [Recovery](../rust/src/host/postgres/recovery_tests.rs) | Check rearming, interruption and cancellation with live_scoped_handlers. Child invocations inside a scope are rejected. |
| Durable activation | Partial | PostgreSQL journal | [Interpreter](../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs) | [Workflow](Cohesive/Portable/WorkflowIR.lean) | [PostgreSQL](../rust/src/host/postgres/recovery.rs) | [Recovery](../rust/src/host/postgres/recovery_tests.rs) | Check durable results, cancellation, child ownership, retry and replay after each commit. |
| Atomic scopes and sagas | Partial | Local blocks and receipt-backed steps | [Nodes](../src/Cohesive.Processes/IR/ProcessNodes.cs) | [Script](Cohesive/Portable/Script.lean) | [Scopes](../rust/src/host/postgres/atomic.rs) | [C# compensation](../src/Cohesive.Tests/ExecutionKernel/ParallelCompensationTests.cs), [Scopes](../rust/examples/fulfillment/scopes.py), [Mixed](../rust/examples/mixed_saga.py) | Separate local rollback from compensation across authorities. Verify partial failure and retry. |
| Channels and flows | Partial | PostgreSQL delivery | [Realization](../src/Cohesive/Execution/ChannelRealization.cs) | [Flows](Cohesive/Portable/RelationalFlow.lean) | [PostgreSQL](../rust/src/host/postgres/flows.rs) | [Delivery](Tests/ChannelExecution.lean), [C# signals](../src/Cohesive.Tests/ExecutionKernel/ProcessControlSignalTests.cs) | Check duplicate delivery, ordering and settlement independently for each transport. |
| Shared pure graph | Proposed | Local keyed diamond and one rooted projection | [Interactions](../src/Cohesive/Execution/InteractionContracts.cs) | — | — | — | [#1330](https://github.com/cohesivesystems/cohesive/issues/1330) requires prefix comparison, a broken simultaneous update and a missing dependency. Existing flows do not establish the proposed law. |
| State and windows | Implemented | PostgreSQL keyed windows | [Interaction](../src/Cohesive/Execution/InteractionContracts.cs) | [Computation](Cohesive/Portable/RowComputation.lean) | [Windows](../rust/src/host/postgres/windows.rs) | [Time](Tests/EventWindows.lean) | Lean extension. Check late data, watermark advancement and eviction across restart. |
| Protocol participants | Implemented | SQLite and PostgreSQL | [Channels](../src/Cohesive/Execution/ChannelDefinitions.cs) | [Projection](Cohesive/Protocol/Execution.lean) | [Participants](../rust/src/host/postgres/participant.rs) | [Roles](../rust/examples/protocol.py) | Lean extension. Verify deadlines, stale messages and participant recovery on SQLite and PostgreSQL. |
| Workflow conversations | Implemented | PostgreSQL and external HTTP | [Interpreter](../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs) | [Bindings](Cohesive/Protocol/Reaction.lean) | [Publication](../rust/src/host/postgres/selection.rs) | [C# crash cases](../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs), [Turns](Tests/ParticipantTurns.lean), [HTTP](../rust/examples/external_channels.py) | Match the exact reply port and registration. Roll back the workflow and participant together on publication failure. |
| Storage and partitioning | Partial | PostgreSQL and selected Cosmos keys | [Binding](../src/Cohesive.Storage/IEntityStorageBinding.cs) | [Storage](Cohesive/Storage.lean) | [Keys](../rust/src/host/postgres/partition.rs) | [Storage](Examples/Proofs/Storage.lean) | Check key layout, identity and concurrency against the selected physical store. |
| Independent authorities | Partial | PostgreSQL coordinator and Cosmos item | [Cosmos](../src/adapters/Cohesive.Adapters.Cosmos/CosmosEntityOutboxRepository.cs) | [Mixed](Examples/DurableMixed.lean) | [Item](../rust/src/host/postgres/cosmos.rs) | [Gateway](../rust/examples/mixed_saga.py), [Emulator](../rust/examples/realization.py) | Distinguish a lost response after conditional write from a failed write. Provider outage durability remains an assumption. |
| Infrastructure | Partial | Deployment and live checks | [Infra](../src/Cohesive.Infra/README.md) | [Evidence](Cohesive/Realization.lean) | [Check](../rust/src/host/postgres/qualification.rs) | [Drift](../rust/examples/fulfillment/check.py) | Separate compiled assumptions from live schema and durability checks. Provisioning remains target specific. |
| Assurance | Partial | Lean, SMT and host admission | [Claims](../src/Cohesive.Assurance/Claim.cs) | [SMT](Cohesive/Verification/SMT.lean) | [Admission](../rust/src/plan/frame.rs) | [Replay](Tests/SMT.lean) | Rust trusts the artifact producer. It checks the frame and admitted plan without rechecking Lean proofs. |
| Integration protocols | Unsupported | Partner EDI ingestion | [Ingestion](../src/Cohesive.Integrations/IngestionDefinition.cs) | — | — | — | For a 204, compare new, change, duplicate and control envelopes across FTP and AS2 before testing order acceptance. |
| Identity and access | Unsupported | End-to-end IAM | [Identity](../src/Cohesive.Identity/README.md) | — | — | — | Qualify principal projection, policy denial and tenant isolation across entry points. |
| Presentation | Unsupported | Generated UI and permissions | [Presentation](../src/Cohesive.Presentation/README.md) | — | — | — | Compare projected view actions, permissions and renderer behavior independently of HTTP client generation. |
| Simulation | Unsupported | Scenario engine | [Scenarios](../src/Cohesive.Simulation/README.md) | — | — | — | Compare seeded generation and replay of the same scenario. |
| AI and numerics | Study | Exact integer graph | [Models](../src/Cohesive.AI/README.md) | [Study](design/Inference.lean) | — | [Batch proof](design/Inference.lean) | Exact integer batching only. Training, floating point and target kernels remain unqualified. |
| Semantic inspection | Unsupported | Cross-language workspace | [Workspace](../src/Cohesive.Semantics/SemanticWorkspace.cs) | — | — | — | Compare inspection, provenance and revision differences from a frozen workspace. |
| Authoring and codecs | Implemented | Lean to Rust wire types | [Analyzer](../src/Cohesive.Analyzers/LoweringOutputConstructionAnalyzer.cs) | [Generator](Codegen/Codecs.lean) | [Wire](../rust/src/plan/codec.rs) | [Vectors](Tests/ApplicationCodecs.lean), [Workflow projection](design/Encoding.md#workflow-and-process-projection) | Compare generated wire declarations and reject drift. Roslyn-specific checks require separate Lean diagnostics. |
| Configuration | Unsupported | Scoped configuration profiles | [Options](../src/Cohesive.Configuration/ConfigurationParameterParser.cs) | — | — | — | Compare precedence, defaults and provenance of scoped overrides. |
| CLI and SDK | Partial | Native build and packaging | [CLI](../src/Cohesive.Cli/CliApplication.cs), [SDK](../src/Cohesive.Sdk.Cli/ProjectCheck.cs) | [Export](Cohesive/Portable/Export.lean) | [CLI](../rust/src/bin/cohesive.rs) | [Packaging](../rust/package.sh), [Statement spans](Examples/Proofs/WorkflowDiagnostics.lean) | Check the standalone build and artifact packaging. Full SDK discovery and project diagnostics remain open. |
| Hosting and samples | Implemented | G0 on PostgreSQL | [Host](../src/Cohesive.Host/README.md) | [G0](Examples/Benchmark.lean) | [Service](../rust/src/bin/cohesive-runtime.rs) | [Crash](../rust/examples/fulfillment/recovery.py) | Test host-local and durable admission separately. A public G0 pass cannot qualify the full eval graph. |

## Keeping the comparison current

Update the relevant row when changing a contract, execution boundary or test.
For a new C# family, add a source link even if the other cells have no
implementation. Use `—` for that gap. Update the status and the provider or
execution profile in the same change. Link a positive case and a failure or
refusal. When a run qualifies a profile, add a record with the SDK and harness
revisions, provider version, fixture, outcome, exclusions and a durable result
link. Keep earlier results pinned. Refresh the source review revision only
after auditing the full table.

From the repository root, run `python3 -B lean/Tests/Parity.py`. It checks
the status vocabulary, linked layers, local files and plain Markdown heading
anchors in the coverage table. It checks the structure of qualification records
and the spelling of revision pins offline. It also compares top-level C# project
families under `src/Cohesive*` (excluding test, fixture and benchmark projects),
canonical process nodes and listed PostgreSQL recovery cases. Nested adapters
are compared by scenario.

Reviewers decide between Implemented and Partial, Reference and Study, or
Proposed and Unsupported. Each pair has the same implementation links.
Review the legend, follow the pinned evidence and check the stated limits.
The script cannot validate prose, fetch remote results or establish equivalence.

To compare the C# and Lean activation interpreters directly, run the following
from the repository root with .NET 10 and Z3 installed.

```sh
(cd lean && lake build && dotnet build Bridge -m:1 && bash Tests/Bridge.sh)
```

Run the focused C# process checks separately. They exercise related behavior
on the C# side. Only the activation bridge above compares the two interpreters
on shared inputs.

```sh
cases='FullyQualifiedName~ExecutionKernel.ProcessReference'
cases="$cases|FullyQualifiedName~ExecutionKernel.ProcessControlSignalTests"
cases="$cases|FullyQualifiedName~ExecutionKernel.ChannelAtomicAndRequestReplyCutConformanceTests"
cases="$cases|FullyQualifiedName~ExecutionKernel.ParallelCompensationTests.ReceiptOrderDoesNotChangeDependencies"
cases="$cases|FullyQualifiedName~ExecutionKernel.ParallelCompensationTests.ResumeAfterEachNativeCycle"
dotnet test src/Cohesive.Tests/Cohesive.Tests.csproj --filter "$cases"
```

For live evidence, build with `cd lean && lake build` and return to the repository
root. With Docker available and the PostgreSQL image cached, run

```sh
bash rust/package.sh
python3 -B lean/Tests/Parity.py --postgres
python3 -B rust/examples/fulfillment/check.py --storage \
  --host "$PWD/rust/target/release/cohesive-runtime" \
  --artifact "$PWD/rust/target/benchmark.cohesive"
python3 -B rust/examples/protocol.py --postgres
python3 -B rust/examples/participant_application.py
python3 -B rust/examples/external_channels.py
```

The workflow runner uses a fresh `postgres:17-alpine` database for each
deployment. Fulfillment runs the original admission case with the public crash
suite. Record the SDK pin, adapter versions and scenario with any benchmark
claim. Re-run the paired evaluation before carrying a result to a new SDK pin.
