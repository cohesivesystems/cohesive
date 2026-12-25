# C# and Lean/Rust capability matrix

Use this index to decide whether a particular interpretation is ready for a task.
The C# column links to the closest contract or implementation to compare. Some rows
extend that model. Lean is the semantic authority for its portable artifacts.
Rust links identify execution or admission paths. Evidence links point to probes,
proofs or a more detailed comparison. A dash means no corresponding implementation
or evidence has been identified in that layer. A link alone establishes neither
equivalence nor a passing run.

This checkout brings together workflow `52896a58`, protocol `a3606a8b` and
C# baseline `356fe0c8`. These are integration inputs. Follow the relative links
for the current revision. The [process crosswalk](design/ProcessParity.md) and
[query adapter comparison](../rust/RELATIONS-PARITY.md) describe narrower limits.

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

| Capability | C# reference | Lean | Rust | Evidence | Boundary or next check |
| --- | --- | --- | --- | --- | --- |
| Shapes and identity | [Shapes](../src/Cohesive/Model/Shape.cs) | [IR](Cohesive/Portable/SchemaIR.lean) | [Model](../rust/src/plan/model.rs) | [Keys](Tests/References.lean) | Compare nested identity, optional values and foreign keys across adapters. |
| Entities and transitions | [Transitions](../src/Cohesive.Transitions/IR/TransitionDefinition.cs) | [Reference](Cohesive/Transitions/Transition.lean) | [Decisions](../rust/src/plan/transitions.rs) | [Events](Examples/Proofs/Events.lean) | Compare rejected writes, snapshot reads and ordered event payloads. Structural patches need separate cases. |
| Activation policies | [Transition IR](../src/Cohesive.Transitions/IR/TransitionDefinition.cs) | [Import](Cohesive/Bridge/Import.lean) | — | [C# bridge](Bridge/Program.cs), [Solver cases](Tests/Bridge.sh) | Compare each policy revision and replay witnesses in C#. The bridge covers a flat activation profile. |
| Applications | [Builder](../src/Cohesive.Application/ApplicationModelBuilder.cs) | [Linker](Cohesive/Portable/Link.lean) | [Plan](../rust/src/plan/application.rs) | [Pins](Tests/DefinitionPins.lean) | Require exact operation revisions and reject missing dependencies. |
| Service operations | [ServiceDefinition](../src/Cohesive.Api/Services/ServiceDefinition.cs) | [Fulfillment](Examples/Shared/Services.lean) | [Admission](../rust/src/plan/application/service.rs) | [Bindings](Tests/Services.lean) | One optional service. HTTP and JSON Lines check the exact invocation and result. Authorization, lifecycle and deployment-only operations remain open. |
| HTTP APIs | [Definition](../src/Cohesive.Api/ApiDefinition.cs) | [IR](Cohesive/Portable/ApplicationIR.lean) | [HTTP](../rust/src/host/http.rs) | [Routes](Tests/ApplicationQueries.py) | Exercise the declared routes. This gives no coverage for gRPC or GraphQL. |
| Browser and clients | [Emitters](../src/Cohesive.CodeGen.Cli/CodeGenEmitKind.cs) | [Contracts](Cohesive/Portable/RuntimeWire.lean) | [Wasm](../rust/src/wasm.rs) | [Chrome](../rust/browser/test.py) | Test both resident and JSON previews. Named event families currently use JSON. |
| Relational queries | [Nodes](../src/Cohesive.Relations/IR/LogicalQueryNodes.cs) | [Reference](Cohesive/Relations/Plan.lean) | [Memory](../rust/src/plan/query/eval.rs) | [Differential](Tests/Queries.py) | Compare cardinality, scope, correlated rows and aggregate errors on each target. |
| Query placement | [Capabilities](../src/Cohesive.Relations/Realization/RelationQueryCapabilities.cs) | [Requirements](Cohesive/Portable/PlacementWire.lean) | [Planner](../rust/src/plan/query/placement.rs) | [SQL](Tests/Aggregates.py) | PostgreSQL and SQLite have separate pushdown limits. Check residual work and ordering. |
| Temporal relations | [Joins](../src/Cohesive.Relations/IR/TemporalQueryJoins.cs) | [Reference](Cohesive/Relations/Temporal.lean) | — | [As of](Examples/Proofs/Temporal.lean) | Compare valid time and knowledge time independently before enabling general temporal joins. |
| Datalog | [Relations](../src/Cohesive.Relations/IR/LogicalQueryNodes.cs) | [Reference](Cohesive/Relations/Datalog.lean) | — | [Rules](Examples/Proofs/Datalog.lean) | Establish the recursive fragment and termination bounds before runtime placement. |
| Materializations | [Channels](../src/Cohesive.Storage/Materialization/MaterializationChannelSemantics.cs) | [Projection](Cohesive/Relations/Rooted.lean) | [PostgreSQL](../rust/src/host/postgres/rooted.rs) | [Load search](../rust/examples/rooted.py) | Test owner moves, fanout, replacement and restart. Requalify each enrichment source and serving target. |
| Incremental page publication | [Impact compiler](../src/Cohesive.Storage/Materialization/MaterializationImpactPlanCompiler.cs), [PostgreSQL worker](../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedRowsWorker.cs) | [Needs](Cohesive/Relations/PageSource.lean) | [Coordinator](../rust/src/host/pages/coordinator.rs) | [Admission](Tests/PageSource.lean), [Delivery](../rust/src/host/pages/external.rs) | Require bounded owner discovery, both images on moves and fenced progress. Qualify each source and sink pair separately. |
| Subscriptions and feeds | [Subscriptions](../src/adapters/Cohesive.Adapters.Postgres.Integrations/PostgresEventSubscriptions.cs) | [Admission](Cohesive/Relations/Synchronization.lean) | [Authority](../rust/src/host/subscription.rs) | [CDC](../rust/examples/native_cdc.py) | Check provider evidence, lost acknowledgements and cursor recovery for each input. |
| Publication and checkpoints | [Synchronization](../src/Cohesive.Storage/Materialization/MaterializationSynchronizationExecution.cs) | [Guarantees](Cohesive/Relations/Publication.lean) | [Store](../rust/src/host/publication.rs) | [Crash suite](../rust/examples/subscriptions.py) | Verify atomic visibility of outputs and progress. External serving cutover requires its own test. |
| Data import | [Ingestion](../src/Cohesive.Integrations/IngestionDefinition.cs), [Backfill](../src/Cohesive.Examples/Integrations/HistoricalBackfillExamples.cs) | [Mapping](Cohesive/Storage.lean) | [PostgreSQL](../rust/src/host/postgres/import.rs) | [Imports](../rust/examples/fulfillment/imports.py) | Test transition invocation and batch rollback separately from file delivery. |
| Migration and backfill | [Mapping](../src/Cohesive.Relations/Migrations/SchemaMapping.cs), [Run](../src/Cohesive.Storage/Materialization/MigrationRun.cs) | [Mapping](Cohesive/Relations/Migration.lean) | [Backfill](../rust/src/host/postgres/backfill.rs) | [Migration](../rust/examples/migration.py) | Compare restart, key collisions and cutover per source and destination pair. |
| Workflow control | [Nodes](../src/Cohesive.Processes/IR/ProcessNodes.cs) | [Effects](Cohesive/Portable/Process.lean) | [Compiler](../rust/src/plan/application/process.rs) | [Node matrix](design/ProcessParity.md), [C# reference](../src/Cohesive.Tests/ExecutionKernel/ProcessReferenceInterpreterTests.cs) | Check each node in its declared execution profile. A portable node alone gives no recovery guarantee. |
| Durable activation | [Interpreter](../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs) | [Workflow](Cohesive/Portable/WorkflowIR.lean) | [PostgreSQL](../rust/src/host/postgres/recovery.rs) | [Recovery](../rust/src/host/postgres/recovery_tests.rs) | Check durable results, cancellation, child ownership, retry and replay after each commit. |
| Atomic scopes and sagas | [Nodes](../src/Cohesive.Processes/IR/ProcessNodes.cs) | [Script](Cohesive/Portable/Script.lean) | [Scopes](../rust/src/host/postgres/atomic.rs) | [C# compensation](../src/Cohesive.Tests/ExecutionKernel/ParallelCompensationTests.cs), [Scopes](../rust/examples/fulfillment/scopes.py), [Mixed](../rust/examples/mixed_saga.py) | Separate local rollback from compensation across authorities. Verify partial failure and retry. |
| Channels and flows | [Realization](../src/Cohesive/Execution/ChannelRealization.cs) | [Flows](Cohesive/Portable/RelationalFlow.lean) | [PostgreSQL](../rust/src/host/postgres/flows.rs) | [Delivery](Tests/ChannelExecution.lean), [C# signals](../src/Cohesive.Tests/ExecutionKernel/ProcessControlSignalTests.cs) | Check duplicate delivery, ordering and settlement independently for each transport. |
| State and windows | [Interaction](../src/Cohesive/Execution/InteractionContracts.cs) | [Computation](Cohesive/Portable/RowComputation.lean) | [Windows](../rust/src/host/postgres/windows.rs) | [Time](Tests/EventWindows.lean) | Lean extension. Check late data, watermark advancement and eviction across restart. |
| Protocol participants | [Channels](../src/Cohesive/Execution/ChannelDefinitions.cs) | [Projection](Cohesive/Protocol/Execution.lean) | [Participants](../rust/src/host/postgres/participant.rs) | [Roles](../rust/examples/protocol.py) | Lean extension. Verify deadlines, stale messages and participant recovery on SQLite and PostgreSQL. |
| Workflow conversations | [Interpreter](../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs) | [Bindings](Cohesive/Protocol/Reaction.lean) | [Publication](../rust/src/host/postgres/selection.rs) | [C# crash cases](../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs), [Turns](Tests/ParticipantTurns.lean), [HTTP](../rust/examples/external_channels.py) | Match the exact reply port and registration. Roll back the workflow and participant together on publication failure. |
| Storage and partitioning | [Binding](../src/Cohesive.Storage/IEntityStorageBinding.cs) | [Storage](Cohesive/Storage.lean) | [Keys](../rust/src/host/postgres/partition.rs) | [Storage](Examples/Proofs/Storage.lean) | Check key layout, identity and concurrency against the selected physical store. |
| Infrastructure | [Infra](../src/Cohesive.Infra/README.md) | [Evidence](Cohesive/Realization.lean) | [Check](../rust/src/host/postgres/qualification.rs) | [Drift](../rust/examples/fulfillment/check.py) | Separate compiled assumptions from live schema and durability checks. Provisioning remains target specific. |
| Assurance | [Claims](../src/Cohesive.Assurance/Claim.cs) | [SMT](Cohesive/Verification/SMT.lean) | [Admission](../rust/src/plan/frame.rs) | [Replay](Tests/SMT.lean) | Rust trusts the artifact producer. It checks the frame and admitted plan without rechecking Lean proofs. |
| Integration protocols | [Ingestion](../src/Cohesive.Integrations/IngestionDefinition.cs) | — | — | — | For a 204, compare new, change, duplicate and control envelopes across FTP and AS2 before testing order acceptance. |
| Identity and access | [Identity](../src/Cohesive.Identity/README.md) | — | — | — | Qualify principal projection, policy denial and tenant isolation across entry points. |
| Presentation | [Presentation](../src/Cohesive.Presentation/README.md) | — | — | — | Compare projected view actions, permissions and renderer behavior independently of HTTP client generation. |
| Simulation | [Scenarios](../src/Cohesive.Simulation/README.md) | — | — | — | Compare seeded generation and replay of the same scenario. |
| AI and numerics | [Models](../src/Cohesive.AI/README.md) | [Study](design/Inference.lean) | — | [Batch proof](design/Inference.lean) | Exact integer batching only. Training, floating point and target kernels remain unqualified. |
| Semantic inspection | [Workspace](../src/Cohesive.Semantics/SemanticWorkspace.cs) | — | — | — | Compare inspection, provenance and revision differences from a frozen workspace. |
| Authoring and codecs | [Analyzer](../src/Cohesive.Analyzers/LoweringOutputConstructionAnalyzer.cs) | [Generator](Codegen/Codecs.lean) | [Wire](../rust/src/plan/codec.rs) | [Vectors](Tests/ApplicationCodecs.lean) | Compare generated wire declarations and reject drift. Roslyn-specific checks require separate Lean diagnostics. |
| Configuration | [Options](../src/Cohesive.Configuration/ConfigurationParameterParser.cs) | — | — | — | Compare precedence, defaults and provenance of scoped overrides. |
| CLI and SDK | [CLI](../src/Cohesive.Cli/CliApplication.cs), [SDK](../src/Cohesive.Sdk.Cli/ProjectCheck.cs) | [Export](Cohesive/Portable/Export.lean) | [CLI](../rust/src/bin/cohesive.rs) | [Packaging](../rust/package.sh) | Check the standalone build and artifact packaging. Full SDK discovery and project diagnostics remain open. |
| Hosting and samples | [Host](../src/Cohesive.Host/README.md) | [G0](Examples/Benchmark.lean) | [Service](../rust/src/bin/cohesive-runtime.rs) | [Crash](../rust/examples/fulfillment/recovery.py) | Test host-local and durable admission separately. A public G0 pass cannot qualify the full eval graph. |

## Keeping the comparison current

Update the relevant row when changing a contract, execution boundary or test.
For a new C# family, add a source link even if the other cells have no
implementation. Use `—` for that gap. Prefer a named scenario with an
observable success and failure case over an overall percentage.

From the repository root, run `python3 -B lean/Tests/Parity.py`. It checks
local links, top-level C# project families under `src/Cohesive*` (excluding test,
fixture and benchmark projects), canonical process nodes and listed PostgreSQL
recovery cases. Nested adapters are compared by scenario. The check cannot
establish runtime equivalence or exhaustively discover adapter capabilities.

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
