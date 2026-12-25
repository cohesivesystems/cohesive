# Cohesive.Storage

## Recover missing current state

```csharp
var runtime = EntityRuntime.For(items).Recoverable().Audit(a => a.Field(x => x.Units));
// Resolve IEntityRecovery through the storage binding in a restricted maintenance host.
int restored = await recovery.RestoreAsync(tenant, ["x", "y"], ct);
```

Recovery keeps complete private state replacements, including fields omitted by audit.
Protect the entire store and its backups accordingly. Ordinary commands still read current
state. Repair reads only the enrolled stream and never runs a transition, issues a receipt
or publishes an event. A repeated repair verifies the current records and returns zero.
Keep writers offline during enrollment and repair. Use stable identities, one placement
and an unchanged storage layout. The stream must survive intact. Interior gaps fail
closed, but loss of an entire suffix cannot be detected without an independent head.
This convention does not provide temporal queries, retention, physical deletes or
migration between versions. In-memory binding rejects it.

See [PostgreSQL](../adapters/Cohesive.Adapters.Postgres/README.md#offline-recovery)
and [Cosmos](../adapters/Cohesive.Adapters.Cosmos/README.md#offline-recovery).

## Committed entity history

Declare public scalar fields once. Each binding supplies an `IEntityAuditReader` over the same
opening state, committed changes and summaries. Authorize the subject and partition in the caller.

```csharp
var runtime = EntityRuntime.For(items).Audit(a => a
    .Field(x => x.Units, "In stock", name: "units")
    .Format(" → ", " · "));
var memory = new InMemoryEntityOutboxRepository(runtime, partitionKeyPolicy);
IEntityAuditReader reader = memory.Audit;
var timeline = await reader.ReadAsync(tenant, id, cancellationToken: ct);
```

Pass the same immutable runtime to PostgreSQL's `storage.Entity(runtime, mapping)` or
the Cosmos repository constructor. PostgreSQL's `BindAsync` and `PrepareAsync` install capture
before returning. Read via `persistence.Audit(items)` or `repository.Audit` on Cosmos and memory.
The domain model stays unchanged. Each binding commits the visible snapshot with the state.
Append `.RequireAllWriters()` inside the audit recipe to require direct database writes too. Only the
PostgreSQL trigger supports this guarantee. A read exceeding the snapshot bound fails as a whole.
Use repository history for reconstruction. This public timeline intentionally discards private values.

### Actor and source

Opt in on each participating runtime. Authenticate first, choose public identifiers at the host
boundary, then pass one enriched context to all writes in the same action.

```csharp
var runtime = EntityRuntime.For(items).Audit(a => a.WithAttribution().Field(x => x.Units));
var action = context.WithAuditAttribution(new(actorId, source, "adjust", Guid.NewGuid()));
await repository.Upsert(action, updatedItem);
var activity = await reader.ReadActivityAsync(tenant, id, cancellationToken: ct);
```

Authorize the activity read separately. The ordinary history JSON stays field-only. Older edits
and writes without an enriched context have null attribution. An opening or unchanged visible
state adds no activity. A change ID correlates entries and supplies no deduplication or authorization.

PostgreSQL repository writes, including local transaction transitions, scope the action to the
write. A second actor on the same subject in one transaction aborts the commit. Enabling the
policy upgrades the trigger under lock. Keep the option enabled on subsequent bindings.
Other writers can produce unattributed entries. Trusted database access is required because
SQL clients can set session variables. Cosmos stores the action with the snapshot in the same
logical partition batch. Only participating repository writers provide this guarantee.

## Implicit committed machine occurrences

`EntityMachineOccurrence.FromReceipt(receipt)` projects named movements from an authoritative atomic
entity transition receipt. No machine Emit declaration is needed. Applied/NoChange receipts retain
named self-loops; rejected operations and successful preservation produce no occurrences. Use
`occurrence.Matches(typedMovement)` for exact machine-revision and edge matching. The existing
receipt reference plus movement node identifies the occurrence across replay. The projection does
not publish, authorize or dispatch anything; trusted receipt resolution remains the host's boundary.
See [the tender occurrence example and reaction plan](../../docs/research/tender-acceptance/reactions.md).

`Cohesive.Storage` defines provider-neutral durability, source acquisition, aggregate storage realization, and
relation-derived materialization contracts for Cohesive systems.

Typed entity repositories preserve the underlying repository's batch capabilities, item limits, input order, and
requested atomicity. `UpsertBatch(context, entities, atomicity)` maps ordinary records through the same selectors as
single writes, then invokes one native batch. Per-candidate concurrency tokens use the canonical
`EntityBatchWriteRequest` overload. Unsupported atomicity is rejected instead of silently using independent writes.

Durable Process workers default to `ProcessCheckpointVerification.Standard`: atomic receipts, storage CAS and
worker fences retain their durability boundaries. The first activation retains clean-start compatibility evidence;
later activations omit recurring continuation hashes. Select `Diagnostic` on `ProcessDurableRuntimeOptions` to
require before/after hashes on every receipt. Each receipt declares its policy, so missing required hashes are
rejected during admission. Commit retries still reject changed content; complete checkpoint comparison runs only
on a commit-ID collision. The small intent digest is prepared before entering the provider. Checkpoint/store wire schemas are intentionally replaced; existing wire
formats are not admitted. See [the contract and qualification](../../docs/performance/durable-bookkeeping.md).

The activation-host factory overload of `ProcessDurableRuntime` receives the acquired snapshot, so an adapter can
bind fresh effect commits to the exact physical worker lease. Logical continuation and operation identities stay
unchanged across replacement workers. The adapter must enforce ownership atomically with each effect; a runtime
lease alone does not fence external state. `ProcessWorkerFenceException` carries only `StaleFence` or `LeaseExpired`:
the runtime stops that interpretation without committing a semantic failure checkpoint. Read-only receipt replay
can still resolve already committed work. Factory hosts are activation-local and must not be reused for another
acquired snapshot. Atomic prevention of an unstarted child does not acquire a lease or invoke the factory.

## Install

```bash
dotnet add package Cohesive.Storage
```

## Register a Relation source

Storage can attach an entity repository to the canonical Relations acquisition port. Shape, source identity, limits,
and version projection are derived or declared once:

<!-- docs-sync:storage-relation-source:start -->
```csharp
var source = EntityRelationQuerySourceRegistration.InMemory(
    loadShape,
    repository,
    logicalPartition: RelationQueryLogicalPartitionIdentity.WholeSource,
    observationVersionSemanticPath: FieldPath.FromField("SourceEntityVersion"),
    limits: new(
        maximumBatchSize: 100,
        maximumBufferedRows: 10_000,
        maximumFanOut: 100,
        maximumConcurrency: 4));

var catalog = new EntityRelationQuerySourceCatalog([source]);
IRelationQueryEvaluator evaluator = catalog.CreateEvaluator(physicalPlanningPolicy);
var outcome = await evaluator.EvaluateAsync(evaluation, cancellationToken);
```
<!-- docs-sync:storage-relation-source:end -->

Relations remains authoritative for filters, joins, projections, aggregation, and paging. Storage contributes bounded
physical acquisition and exact source evidence.

## What this package owns

- Entity repository and observation-stream ports.
- The atomic durable Process aggregate, store contract, and provider-neutral reference runtime.
- Canonical Relation source registration and evaluator composition.
- Aggregate storage structures and target realization documents.
- Relation-derived materialization definitions, impact planning, rebuilds, and incremental synchronization.
- Generation allocation, sealing, validation, promotion, cleanup, routing, and progress evidence.
- Query-authority and lifecycle-control contracts used by storage adapters.

## Important boundaries

`Cohesive.Storage` does not define another query language, Transition model, or Process model. It consumes exact
semantic documents and compiled evidence from those owning blocks. Provider SDKs and physical schemas remain in
adapter packages.

Retained entity snapshots and Transition operation commits use the explicit lossless
`EntityStorageJson.CreateOptions()` profile. It reuses the core PortableValue tagged node codec for
detached observation fields; ordinary JSON serialization is unchanged. Payload format 2 and
`sha256-entity-v2` commit fingerprints require explicit migration of older retained evidence. Request
and operation identities remain stable so old receipts cannot be mistaken for missing operations.
See the [SQLite adoption and migration notes](../adapters/Cohesive.Adapters.SQLite/OUTBOX.md).

`InMemoryProcessDurableStore` is the copy-on-write reference implementation and semantic test oracle. It is not a
production durability provider and does not claim physical exactly-once publication.

Materialization uses the Relations dependency manifest and lineage rather than copying their edges into a second
model. When an incremental route cannot be proven within configured limits, planning fails closed or requires an
explicit rebuild policy.

## Continue

- [Internals](INTERNALS.md) covers the durable Process aggregate, source contracts, storage realizations,
  materialization lifecycle, routing, and query authority in detail.
- [Index synchronization runbook](../../docs/INDEX_SYNC_RUNBOOK.md) covers the operational path.
- [`Cohesive.Relations`](../Cohesive.Relations/README.md) owns relation/query semantics and dependency evidence.
- [`Cohesive.Adapters.Postgres`](../adapters/Cohesive.Adapters.Postgres/README.md),
  [`Cohesive.Adapters.Cosmos`](../adapters/Cohesive.Adapters.Cosmos/README.md), and
  [`Cohesive.Adapters.Elastic`](../adapters/Cohesive.Adapters.Elastic/README.md) provide physical interpretations.

## Experimental atomic commit declarations

`Cohesive.Storage.Commits.IStorageCommitExecutor` accepts an immutable `StorageCommitIntent`:
conditional portable item writes, explicit query guard dependencies and a retained operation result.
SQLite and Cosmos interpreters commit the writes and receipt atomically within their advertised
placement limits. `ReconcileAsync` resolves exact receipts after uncertain acknowledgments without
reading later state. Missing evidence is `Unknown`, not proof that an operation rolled back.

This bounded profile owns dedicated item storage; it does not yet enlist arbitrary repository tables.
See the [decision and native capability boundaries](../../docs/decisions/declarative-storage-commits.md).

Third-party interpreters implement the public executor interface and advertise their capability
profile. Intent inspection, strict serialization and result factories are public; no friend-assembly
registration or access to adapter internals is required.

Commit preflight is `executor.Validate(intent)`: it includes adapter-encoded payload limits without
I/O. `Capabilities.ValidateStructure(intent)` only checks placement and dependencies; full capability
validation requires serialized byte evidence when a payload budget is declared. Query guard writes
must carry a non-null token captured before the query; initialize a missing guard separately.


### Durable Process JSON depth

Checkpoint, commit, and durable-store serialization and content fingerprints share the bounded
profile exposed by `ProcessDurableCheckpointJsonSerializer.CreateOptions` (maximum JSON depth 256).
Tagged portable values use additional containers per domain object or array; the storage budget
includes those tags and surrounding checkpoint/store envelopes. It does not relax semantic value
validation. Canonical recovery uses the same configured depth for parsing and typed projection.
Values beyond the budget fail serialization or produce a structured invalid-JSON recovery diagnostic.
Existing supported values retain their canonical bytes and fingerprints; the change expands the
accepted nesting range without changing the wire representation. `ProcessStorageDepthTests` covers
nested value round trips, fingerprint stability, shallow-byte compatibility, and bounded rejection.

## Checked immutable receipt projection

`ProcessTransitionOperationBinding.CreateProcessDefinitionLink()` supplies the native receipt-contract
attestation only when the repository declares atomic state/receipt support and its entity shape matches
the Transition observation. It performs no reads or writes; provider conformance still qualifies the claim.
`EntityTransitionReceiptReferences.ValueContract` is the single portable locator contract already used
by the native adapter, not a second receipt schema.

`EntityTransitionReceiptReferences.ResolveSnapshotAsync` resolves an immutable commit snapshot using
the expected Transition, admitted authority/continuation and trusted physical partition. It rejects
unqualified providers and mismatched locators before repository access, validates the resolved evidence,
and requires an explicit resource-authorization callback before returning the original snapshot/token.
Provider errors and cancellation propagate. Missing evidence never falls back to a current entity read.

This operation supports Process result enrichment and is also reused by service committed-entity result
reads. For example, after commit A is followed by mutation B, resolving A still returns A's fields and
concurrency token; a wrong tenant, attempt, Transition or partition returns no snapshot. In-memory tests
cover those boundaries and denied resource disclosure. Optional Cosmos integration remains a separate gate.

`ProcessEnrichmentUsesAuthorizedOriginalReceiptAfterLaterWrite` exercises this boundary with the native
Process interpreter, Transition storage adapter and a registered hosted query. A customer is committed
with status `pending`, another writer changes it to `later`, and enrichment still returns `pending`
with the original token. Denied disclosure fails the Process while preserving the committed entity and
its interaction; it does not roll back or repeat the Transition. This is in-memory integration evidence,
not Cosmos conformance or deployed recovery qualification.

### Typed identity preparation and migration (unreleased PR405)

`IEntityRepository.IdentityField` is a required member. Decorators must forward it from their underlying
repository; native implementations explicitly return their semantic mapped identity field, or null when
choosing the legacy Id/Key convention. This source-breaking requirement prevents an omitted wrapper
member from silently changing a Sku identity to an incidental Id property. Update custom repository and
wrapper implementations before compiling against this change. A deliberately chosen null remains an
explicit convention policy, not automatic metadata discovery.

`PrepareIdentitySelector<T>` retains finite metadata and lazy delegates per closed CLR type/property.
Both mapped-field and conventional selection return the same prepared delegate on warm lookup; no
expression construction, reflection, property filtering or new closure occurs in that lookup. Untyped
Upsert uses this path; typed batch mapping selects once per batch. Entity/request values are never cached.
Initialization and compilation happen on first use, not per write. Identity formatting preserves existing
EntityId/string/invariant formattable behavior; formatting non-string values may allocate their text.

`EntityIdentitySelectorTests.Warm_selector_lookup_and_string_extraction_do_not_allocate_per_call` warms
20,000 calls then measures 100,000 same-thread selector lookups plus string identity reads in Release.
It requires at most 1 KB total measured allocation for each mapped/convention case, tolerating fixed runtime
bookkeeping while rejecting even one byte per invocation. This isolates identity selection; it is not a
zero-allocation claim for complete writes, version selection, canonical state construction or provider IO.

Observation-based in-memory and Cosmos outbox repositories use shared Id/Key typed-write conventions
unless a mapping or caller selector is supplied. The in-memory POCO seed constructor accepts an optional
`idFieldName`: an explicit field is retained as `IdentityField` for both seeds and later typed writes,
independent of whether seeds are null, empty or populated. Omission keeps typed conventions and the
legacy `Id` seed-import field. Serialized field names, including `JsonPropertyName`, are authoritative;
a POCO lacking an explicitly configured field fails during typed preparation. Snapshot imports already
carry canonical envelope identities and do not infer a POCO mapping.

## Explicit creation versus upsert

`IEntityRepository.Create(context, state, policy)` makes absence-fenced creation versus unconditional
replacement explicit. `CreationCapabilities.Require(policy)` admits that guarantee at registration.
PostgreSQL and memory support atomic absence; typed wrappers forward the capability and policy.
`Upsert` remains the ordinary update primitive. A pre-read followed by upsert is not atomic creation.
The typed ASP.NET `Create(endpoint, EntityCreationPolicy.IfAbsent, ...)` binding prepares the implied
creation transition once and maps duplicate identities to sanitized 409s; it does not recheck capabilities
on each request. Choose `ReplaceExisting` explicitly to retain the old upsert-backed API behavior.
This is an authoring change: migrate former `CreateIfAbsent` and implicit `Create` calls to the policy form.

## Shared receipt commit protocol

`EntityTransitionCommitProtocol` owns exact replay, creation-intent replay and conditional-conflict diagnostics.
Each store supplies one native atomic state/receipt attempt. The protocol tries that attempt first: success
requires **zero external receipt lookups**. Only a conditional conflict triggers exact receipt resolution,
followed by creation-intent lookup when needed. There is at most one native attempt and one lookup pass;
exceptions and ambiguous acknowledgements propagate without retry. Conditional conflicts use consistent
`/write/subjectCondition` or `/write/expectedConcurrencyToken` locations and preserve subject, fence and native
provider status details for repository/operator callers; do not expose these native diagnostics directly to clients.
The process adapter preserves code and location but projects a safe message without provider evidence.

Before sanitizing it, the adapter delivers the original result and trace context to subscribers attached
through `adapter.SubscribeTransitionFailures(Action<EntityTransitionFailureDiagnostic>)` or the same method
on the built `HostedServiceProcess`. The returned `IDisposable` releases that observer. Subscriptions belong
to that exact adapter/host instance: sharing a trace, repository or process does not share private failures.
There is no global `DiagnosticListener`, automatic exporter, persistence, or replay. Callbacks run synchronously,
may run concurrently for separate operations, and must route private identities/tokens/provider details only
to protected sinks. Disposal prevents future delivery but a delivery already in flight may still invoke its callback. One failing
observer cannot affect the operation or other observers. Each recoverable callback failure increments
`cohesive.execution.diagnostic.subscriber.failures` on the existing `Cohesive.Execution` meter, with no tags,
exception or private payload. Listening only to this counter does not enable general execution telemetry. Subscriber snapshots are read without acquiring the registration lock.
Tests cover the counter, isolation, disposal, complete detail
and exclusion from serialized portable failures. The fulfillment example consumes this typed API in its
host-owned debug logger through `AddCohesiveTransitionFailureLogging(hostedProcess)` in `Cohesive.Host.Services`.
The native host starts subscriptions and releases them on stop or disposal; an unstarted host never subscribes.
Repeated registration of a process subscribes once per host, and disabled Debug logging skips argument construction.

Fresh success returning the exact immutable candidate also needs no full commit-content hash. Request
fingerprints remain eager for exact locators; creation-intent and full commit fingerprints are prepared
on demand and reused for that live request/commit. A distinct returned candidate still requires complete
fingerprint comparison. Persistence and external receipt admission retain their canonical fingerprints and
integrity checks; this optimization does not turn object identity into external evidence or change digest formats.
See [entity-transition fingerprint measurements](../../docs/performance/entity-transition-fingerprints.md).

PostgreSQL and SQLite rely on their native unique receipt fences, with no receipt SELECT inside a successful
commit. A unique violation rolls back the entity write before shared conflict resolution reads and validates
retained evidence. Provider locks, transactions and encoding
remain native. Creation replay retains the original attempt's evidence and compares candidate and result.

`EntityTransitionOperationCapabilities.PartitionKey` optionally declares fixed trusted receipt placement.
Process transition bindings inherit it and reject an explicit mismatch at construction. Dynamic repositories
retain explicit host/context placement. Physical placement is not authorization.

`EntityTransitionReceiptConformance` supplies concurrent replay, stale-fence and creation replacement/conflict
cases used by memory, SQLite, PostgreSQL and the environment-gated Cosmos suite. Native corruption and rollback
cases remain with their providers. See `TransitionReceiptValidationBenchmarks` for warm encoding cost; no cache
bypasses validation of retained or externally modified evidence.

## Direct receipt-backed Transition execution

For C# callers, `EntityTransitionClient` accepts the authored typed transition and a CLR command directly:

```csharp
var tenders = new EntityTransitionClient(repository, authority, authorize: AuthorizeOperation,
    partitionKey: tenantPartition);
tenders.Prepare(model.Accept); // Optional eager validation during host setup.

var execution = await tenders.ExecuteAsync(model.Accept, tenderId, new EpisodeCommand(1),
    operationId: new ActivationId(idempotencyKey), context: context,
    expectedConcurrencyToken: observedToken);
```

The facade owns only preparation and CLR input projection. Each exact immutable document instance is
compiled once per configured facade; simultaneous preparation shares that result, failed preparation can
be retried, and weak ownership does not accumulate abandoned revisions. Caches never cross repositories,
authorities, authorization policies, catalogs or compiler configuration. Equivalent separately reconstructed
documents may compile separately; names are never cache keys. No input, permission or runtime decision is cached.

`Prepare` performs compilation and native binding validation without IO or authorization. Omit it for
lazy first-call preparation, or invoke it for each operation during host construction to surface unsupported
plans before requests arrive. Compilation failures preserve their coded diagnostics through the existing
`ProcessTransitionBindingException` preparation boundary (also used by the direct executor); the name does
not imply Process execution. The optional `shapeGraph` is passed to compilation for referenced contracts.

`TInput` is determined by the typed transition handle. Commands use the standard `ObservationValue.FromObject`
projection and the compiled input contract, not a fresh CLR type mapper or inferred duplicate schema. Null
commands are allowed only by that contract. Custom CLR encodings must already be supported by the standard
portable projection; the facade does not introduce an independent serializer. Provide `interactionContracts`
for emitting transitions and `createRequestTarget` for request response targets. The default empty catalog
supports transitions without emissions; unresolved emissions fail through the existing lowerer before commit.

The return type remains `EntityTransitionExecutionResult`, retaining canonical typed outcome and durable receipt
rather than materializing a new CLR outcome DTO. Typed and lower-level calls can replay one another's receipts.
Authorization, identity conflicts, concurrency, exceptions, diagnostics and delivery ownership are unchanged.

`DirectTransitionExecutor` binds an exact compiled Transition, repository, interaction catalog, trusted
authority and mandatory authorization callback. Construct it once per binding. It uses the same internal
`EntityTransitionExecutor` as `EntityTransitionProcessOperationAdapter`: exact receipt lookup, current-state
read, optional captured-token check, pure decision, emission lowering, state projection and atomic commit.
It does not invent a Process definition, continuation, token or invocation node.

```csharp
var executor = new DirectTransitionExecutor(plan, repository, contracts, authority,
    authorize: AuthorizeOperation, partitionKey: tenantPartition);
var execution = await executor.ExecuteAsync(context,
    new DirectTransitionOperation(new ActivationId(idempotencyKey)),
    subject, typedInput, expectedConcurrencyToken: observedToken);
```

The host supplies a stable identity unique within the bound repository and reuses it after ambiguous failure.
Authority, exact Transition revision/fingerprint, subject and typed input participate in the request fingerprint;
reusing an identity for changed content fails with identity conflict. Exact replay precedes current-state reads
and the optional concurrency check, preserving the original decision, snapshot and emission identities after
later entity changes. Exceptions after an uncertain commit propagate; retry the same operation to resolve them.
The executor does not retry automatically. Rejected admission, domain rejection and no-change decisions on
existing subjects are retained just like applied decisions. Pre-commit validation errors have no receipt.

Authorization belongs to the host. `authorize(context, request)` runs before **any executor repository access**
on every call, even replay. It must authorize the trusted authority, requested entity operation, and disclosure
of retained snapshots. It may perform its own resource-policy reads; identifiers and partition placement are
not credentials. A false result yields a structured denied result with no receipt. The result's `Operation`
contains trusted native diagnostics and receipt details; do not serialize it to untrusted callers. Its `Result`
reuses the existing typed outcome/envelope contract, with safe storage-failure messages. No Process runs.

Direct envelopes use `TransitionInteractionOrigin` and deterministic request/node-derived identities, with
durable, after-commit delivery demands and the compiled document's provenance. The receipt's publication
authority is `ReceiptHandoff`: the invoking host owns delivery from the receipt. This is **not** an automatic
outbox publisher or a background receipt scanner. No second entity/direct-outbox write is performed. Process
invocations keep `ProcessInteractionOrigin` and their sole `ProcessOutbox` publication authority. Request
emissions require an explicit response-target policy; missing targets fail lowering before commit.

Binding validates the machine contract, entity shape, atomic-receipt capability and trusted partition before IO.
Direct subject creation is currently unsupported and fails at construction: a rejected creation has no entity
whose concurrency fence can retain its outcome. Process creation keeps its existing durable enclosing-ledger
semantics. Supporting direct creation requires a separately specified operation ledger, not a fabricated Process.

Receipt identity is a validated structural projection, `EntityTransitionOperationIdentity`: activation plus
all Process coordinates or none. Partial coordinates are rejected when rehydrating. Existing Process request,
commit and storage-key canonical bytes/fingerprints remain unchanged (the published alpha144 vectors still
pass). The portable receipt-reference **value contract** evolves to allow absent Process coordinates; persisted
Process definitions/continuations pinned to the old required-coordinate locator contract need an explicit
revision/migration and cannot be silently mixed with the new one. No in-flight definition migration is provided.

Tests cover direct application and all retained rejection categories, exact replay after later writes, lost
acknowledgements, commit races, fresh authorization, emission origin and serialization, and SQLite reopen.
The tender two-cycle runtime uses this API, including out-of-order reaction delivery and deterministic replay.

## Optional instance authoring

`StorageModel` groups any number of native offline bindings, including different databases or providers.
Assign strongly typed properties in the constructor with `Storage.Define(() => AdapterBindings.Define(...))`.
Each recipe runs once during declaration and must return frozen, validated bindings without IO. Adapter errors
surface immediately; failed recipes add nothing. Activation freezes membership, and `Definition` exposes the
same native objects in declaration order without re-preparing them. It is an authoring collection, not a new
portable storage IR. Use `StorageModelBuilder` directly when a subclass is unnecessary, or use adapter builders
alone. Runtime connections remain explicit attachments.


For example, one `FulfillmentStorage : StorageModel` declares its selected native binding sets
using `Storage.Define(...)`. Properties retain their native binding types; the base
class does not select a provider or require another subclass for each database. Different adapters can
contribute their own immutable binding types through the same builder.

`EntityPartitionKeyPolicy.Fixed(value, observationField)` exposes fixed partition evidence and rejects writes whose declared field differs. Cosmos repositories propagate that evidence to process lookup/receipt admission; delegate policies do not manufacture fixed evidence.

## Replacement-action reconstitution

`EntityReconstitution` validates consecutive `EntityStateAction` replacements against the canonical
entity definition. Stream position is separate from semantic version; replay never reevaluates a
transition or publishes an envelope. PostgreSQL supplies conditional append, exact checkpoints and
atomic composition with existing transition receipts and outbox contracts. This initial action
contract stores complete canonical state; it is not a custom domain-event reducer.

### Composite preparation

`StorageModelBuilder.Compose` retains one `IStorageComposition` over the exact native bindings previously
contributed with `Define`. Foreign instances are rejected; subsequent source additions and a second composition
are rejected. `StorageModel.Composition` exposes the shared preparation, and `RequireComposition<T>` provides
its adapter API. This is offline placement/preparation, not a second client registry.

`IEntityStorageBinding` connects an entity's acquisition declaration to its native runtime registration.
Its `BindAsync` borrows host-registered resources and validates required metadata. Service adapters implement
`IServiceStorageComposition` in Api.Execution to return prepared service persistence. The Storage layer does
not reference API or infrastructure packages. Each provider remains responsible for its native configuration
and guarantees; composition never upgrades independent sources to a shared snapshot.

### Rooted synchronization plans

`Materialization.Synchronize` compiles the change inputs for a single-root paged
view. Pass the same `RootedRelation<Route>` used for hydration and a provider
`MaterializationSourceDescriptor` per feed. The example assumes three descriptors
obtained from the corresponding sources. The PostgreSQL logical replication
adapter exposes one as `source.Descriptor`. The facility descriptor in the
[contract tests](../Cohesive.Tests/RootedSynchronizationTests.cs) is synthetic.

```csharp
var result = Materialization.Synchronize(new("load-search"), routes)
    .From<Load>(new("loads"), loads, maximumItems: 32, maximumBytes: 1_000_000)
    .From<Stop>(new("stops"), stops, maximumItems: 32, maximumBytes: 1_000_000)
    .From<Facility>(new("facilities"), facilities, maximumItems: 16, maximumBytes: 1_000_000)
    .Compile();

if (result.Artifact is { } plan)
    Console.WriteLine(System.Text.Encoding.UTF8.GetString(plan.CanonicalBytes()));
else
    foreach (var diagnostic in result.Diagnostics)
        Console.WriteLine($"{diagnostic.Code} at {diagnostic.Location} {diagnostic.Message}");
```

The relation supplies the route for each image. A load uses its own identity.
An inverse stop traversal uses `LoadId` on both images so moving a stop from A
to B refreshes both loads. A facility uses its identity to find roots through
the persisted traversal input, including lookups that were missing at backfill.
When the root shape has a default string identity, `BuildRelation` rejects a
different projection key. Both `From<T>` and `ChangeKeys<T>` require one input
per shape across all roles. This excludes a load with a parent-load traversal
as well as separate pickup and drop facility traversals. A typed change could
affect both roles. Selecting just one would skip refreshes. A role-specific
read can still select the parent traversal. Unknown or duplicate bindings fail
during authoring. Missing feeds and insufficient provider guarantees produce
diagnostics and no partial plan.

Each source must prove bounded, at-least-once complete mutation delivery with
before images and baseline catch-up. A provider may support a current resumable
cut without exposing the start of its retained history. The selected evidence
preserves that distinction and transaction limits. A settlement decision is
included only when the source advertises the `ExplicitSettlement` guarantee.
For transaction-aligned feeds a whole transaction can exceed a
page target within the provider's hard limits.

The plan references the exact compiled relation revision. Its fingerprint covers
the canonical input order, routes, feed and source identities, domains, bounds
and selected evidence. For a fixed profile ID, raising a selected provider limit
changes the plan fingerprint even if the requested budget stays the same.
Unselected evidence is excluded. The fingerprint identifies the exact proof
used to compile the plan. A changed proof calls for revalidation and does
not by itself invalidate stored positions. Checkpoint compatibility still
depends on source continuity and dependency routes.

Treat the JSON as a derived artifact. Recompile from source to change it. Compilation performs no I/O and cannot verify a live feed's
image schema or retention window.

### Rooted subscriptions

Declare the runtime feeds once on the bound view. The PostgreSQL logical
replication feeds expose retained starts and explicit settlement. The
[MongoDB adapter](../adapters/Cohesive.Adapters.MongoDB/README.md) supplies
a current resumable cut and requires no acknowledgement.

```csharp
var facilitiesFeed = await MongoChangeFeed<Facility>.OpenAsync(
    facilities, f => f.Id, positionKey, ct);
var sync = view.Synchronize()
    .From<Load>(new("loads"), roots, maximumItems: 32, maximumBytes: 1_000_000)
    .From<Stop>(new("stops"), children, maximumItems: 32, maximumBytes: 1_000_000)
    .From<Facility>(new("facilities"), facilitiesFeed, maximumItems: 16, maximumBytes: 1_000_000);

var subscription = view.Subscribe(sync);
await view.InitializeAsync(ct);
await subscription.ProvisionAsync(ct);
await view.BackfillAsync(ct);
var refreshed = await subscription.PollAsync(ct);
```

Call `sync.Compile()` to inspect the plan and diagnostics without opening
a cursor. Runtime feeds stay on the builder. Subscription snapshots the
bindings. Descriptor-only declarations still support offline compilation
and require explicit feeds at bind time.

Reserve a dedicated view connection and a single consumer per partition. The
caller owns the feeds and connection. Before initial backfill, provisioning
records each retained start or current resumable cut. Retries keep existing
positions. On restart with a published view, bind and poll directly. Missing
progress after backfill, expired history or a replacement source requires
rebuilding in a fresh partition. Never reset a live slot to skip a gap.

Each poll requests one page per feed in plan order. An error stops the pass.
Earlier feeds retain their commits. PostgreSQL applies a page and conditionally
advances its checkpoint in one transaction under the view writer lock.
After commit, Storage settles explicit acknowledgements. Every poll first
replays the saved settlement for that feed, covering a lost commit response or
a crash before feedback. Providers must accept idempotent replay. Empty
caught-up watermark writes are coalesced for one minute to limit feedback
from the checkpoint table itself. Counts include repeated root refreshes.

Bind a new plan after a projection cutover. The subscription checks the compiled
relation revision at bind time. PostgreSQL checks the published view revision
under the writer lock once per page, including empty watermark advances.
Enabling `UseSourceLookups()` changes that physical revision even when the
relation stays the same. Rebuild before switching writers. Grouped dependency
storage still requires the view's explicit offline migration for existing stores.
Compatible dependency routes, execution domain, exact physical scope
and settlement identity permit reuse of saved progress. There is no shared
order or transaction across feeds. See the [live two-feed test](../Cohesive.Tests/Postgres/PostgresLogicalReplicationIntegrationTests.cs)
for a stop move during cutover. Hosted scheduling and adoption by the
[Load Search example](../../eng/examples/load-search) remain under
[#698](https://github.com/cohesivesystems/cohesive/issues/698).

### Partitioned materialization composition

`MaterializationPartitionedRebuildCompiler` binds a canonical materialization and
its impact plan to explicit logical partitions, native source profiles and a
target descriptor. It reuses the rebuild, synchronization, hydration and durable
state interpreters. `MaterializationRelationReadPlans` derives separate baseline
and inverse-impact acquisition plans from the same semantic relation;
`RelationQueryMaterializationImpactReader` executes those reads through admitted
Relations source readers. The freight harness and the Aspire OrderShadow example
share this recipe. Neither the recipe nor current-state enrichment promises a
cross-source historical snapshot or promotes a generation automatically.

### Materialization model declarations

`MaterializationModel` is optional constructor-authoring syntax over
`MaterializationModelBuilder`. Include immutable preparations produced by the
existing `Materialization.Define(...).Build().Prepare(impactPolicy)` path.
`Definition` freezes ordered membership once; model activation calls the same
completion boundary. Duplicate semantic IDs fail during registration. Declaration
and completion perform no native IO; each prepared document remains the semantic
authority and the catalog adds no alternate format or IDs.

Native preparation returns `BoundMaterialization`, containing the admitted
partitioned compilation, resolved ports and synchronization work store. It borrows
all native resources; the host owns their lifetimes. This runtime value is separate
from model activation and can be created directly without a model subclass.

### Shadow parity evidence

`MaterializationShadowVerification.CompareAsync` reuses an admitted rebuild's root
read and hydration bindings to compare complete bounded live outputs with a candidate
reader. It retains the existing convergence receipt and rechecks exact plan affinity,
feed coverage and freshness; it also captures every source position before and after
comparison. Missing, extra and changed canonical item IDs are reported deterministically.
Neither payload values nor a promotion authorization are produced. Failed/incomplete
reads and exceeded bounds throw, rather than returning a partial passing report.

The candidate reader must honor the requested generation and limit, validate its native
envelope and prove exhaustion. `ElasticMaterializationTarget.ReadValuesAsync` provides
that reader by reusing its existing validated seal-content scan. Callers own native
resources and must exclude competing candidate writers for the whole comparison.
`Matches` describes observed parity under that boundary, not transactional consistency
or a guarantee that the generation remains fresh after observation. See the
[operator example](../../eng/examples/aspire-first/OrderMaterialization/README.md#compare-before-considering-a-read-switch).

Each invocation performs one bounded root/hydration traversal, one candidate scan and
two position inspections per feed. It performs no comparison polling and no target
GET per item. Values are retained only for the bounded invocation.

Explicit `ProcessCompilationOptions.RequiredGuarantees` participate in recovery admission. A takeover policy can
select `ProcessRecoveryRequirements.WorkerTakeover`; the runtime then requires an attributed recovery profile on its
activation-host composition before creating or advancing checkpoints. Missing guarantees yield the same structured
realization diagnostics used by tooling. Native PostgreSQL supplies this evidence through `CreateFencedRuntime`.
Keep the selected policy consistent across restoration; it is explicit compilation configuration, not a new process
wire identity. Hosts without an explicit policy retain their existing reference/runtime behavior.

Durable checkpoint schema `cohesive-process-durable-checkpoint/v8` retains the complete
`ProcessCompilationOptions` selected at initialization, including atomic scope and explicit guarantees.
Every checkpoint mutation preserves this policy; aggregate commits cannot replace it. Recovery compares
it structurally with the supplied plan before acquiring ownership or invoking a host, including activation
replays. A mismatch reports `storage.processes.checkpoint.compilationPolicyIncompatible` at
`/compilationOptions`. Restore the original policy; changing it requires an explicit execution migration,
which is not implemented. Even adding guarantees requires that explicit decision.

This policy is immutable execution metadata, separate from process-definition identity and logical receipt
identities. It uses the existing canonical checkpoint serialization and content fingerprints. Older schemas
are rejected; missing or null policy fields are not canonical v8 checkpoints. No implicit upgrade is provided.
Target capability admission still runs independently: matching the retained policy does not make an
unqualified host capable of satisfying it.

### Publish a complete query value per input

`Materialization.DefinePerInput(id, query)` prepares an independently replaceable value for each input of a typed query. An obligatory source-field equality to the invocation parameter supplies a route automatically when that source occurs once and feeds only the filter. Register remaining single-owner source shapes with `Route<TSource>((image, side, ct) => ...)`. Preparation rejects uncovered sources and a reader prepared for a different query.

Bind an input enumerator and an idempotent whole-value replacement with `Prepare(reader, enumerate, replace)`. Rebuild into an empty generation. For each committed change, supply complete before/after images to `ApplyAsync`; a move refreshes both keys, and an empty result replaces the previous value. The host owns the consistent source cut, old/new lookup snapshots, serialization or generation fencing, target writes, retries, and checkpoint advancement. Source changes that may affect arbitrarily many keys require a different routing strategy.

### Hosted per-input indexes

Bind a typed query with `DefinePerInput(...).PrepareIndex(reader, enumerateKeys, target)`. A direct key route such as `.Route<Stock>(s => s.Location)` supplies the field for both in-memory routing and physical capture. An obligatory input-equality filter can supply this route automatically.

The PostgreSQL adapter's `PostgresPerInputIndex<TResult>` is a hosted service. Use `Watch<Stock>(new("public", "stock"))` to capture old and new keys inside the writer's transaction. Column names default to snake case. Use `Fixed<T>()` only for sources that remain unchanged for the workload. Every source needs a policy. This realization supports a non-null text key on a physical table. An indirect route, such as looking up a reservation's parent location, requires input keys captured at the change's before/after cut; direct-column capture rejects such a route.

First startup installs capture before scanning and serves only after first promotion. The initial target namespace must be empty or exclusively owned with its retained PostgreSQL state. The reader and baseline enumerator must use connections independent of the worker transaction. Size the pool for both. `BeginAsync(pagesPerSecond)` starts another generation; `SetRateAsync(0)` pauses baseline work at a committed boundary. Dirty-key publication continues to both generations. `StatusAsync()` reports committed progress. An optional shared index-sync admission gate can reserve downstream capacity for live work across indexes. The pages/s ceiling is specific to this hosted realization.

Replacement is idempotent per generation and key. The worker serializes target writes through a PostgreSQL control row, persists a promotion intent and fences all watched tables before the final queue check and external swap. Lost acknowledgments can repeat a replacement or a promotion. The Elastic target verifies the active alias and treats a repeated successful swap as success. Run cooperating workers against the same source database and keep generation indexes and the alias exclusive to the publication. Independent writers to the target and split-brain database failover are outside the fence.

### Direct commands with PostgreSQL

For a flat entity with Id and Tenant, the following composition uses snake-case columns,
transition receipts and an atomic direct outbox. Supply the authorization policy even
for replays. The host chooses the public response and operation key.

```csharp
var orders = new DomainModelBuilder().Version("1").Entity<Order>("orders");
var ship = orders.Command<Ship, string>(t => t
    .Requires((o, c) => c.Quantity > 0 && c.Quantity <= o.Remaining, (_, _) => "NotShippable")
    .Set(o => o.Remaining, (o, c) => o.Remaining - c.Quantity)
    .Emit((_, c) => new Shipped(c.Key, c.Quantity))
    .Return("ok"));
var store = await PostgresCommandStore.OpenAsync(orders, app.Services, db, "orders", "shipping", "local");
var command = new PreparedEntityCommand<Order, Ship, string>(ship, store.Repository,
    new("shipping", "local"), authorize);
app.MapGroup("/orders").MapCommand(command, c => c.Key, respond);
await store.SubscribeAsync("carrier", deliver, stoppingToken);
```

For a command with no request body, supply a stable ID and only the outcome type.
The authoring overload uses the same portable singleton input as a parameterless
transition. A prepared command can also run directly with
`await prepared.ExecuteAsync(subjectId, operationId, context)`.

```csharp
var reset = meters.Command<ResetOutcome>(t => t
    .Requires((m, _) => m.Reading > 0, (_, _) => ResetOutcome.Empty)
    .Set(m => m.Reading, 0)
    .Emit(recorded.Contract, (m, _) => new Recorded(m.Reading, 0))
    .Return(ResetOutcome.Reset), id: "meters/reset");
var prepared = new PreparedEntityCommand<Meter, Unit, ResetOutcome>(
    reset, store.Repository, new("lab", "one"), authorize);
app.MapCommand("/meters/{id}/reset", prepared,
    http => http.Request.Headers["Idempotency-Key"].ToString(),
    (meter, _) => Results.Ok(meter),
    (_, outcome) => Results.Conflict(outcome), retryConflicts: 2);
```

The route reads the key once and supplies Unit internally. It neither reads nor
advertises a JSON body. Blank keys return 400. The caller must reuse its key
for HTTP retries. A new key asks for another decision. The applied callback
receives the retained snapshot and the rejection callback receives the subject
ID and outcome. Existing enum classifications also work with an explicit route
pattern. Both bindings use the request operation context when registered.
Configure its middleware before endpoints. Otherwise the principal and request
cancellation token supply the context.

The transition and its Events are canonical exportable documents. IDs derive from the
entity shape and kebab-case CLR names. Pin command and typed event IDs before renaming
types and pin node IDs when changing step order across durable versions. A reused key is
scoped to the command and subject. A changed revision conflicts with an old receipt by default.
Pass replayFrom with an exact prior transition reference only when the input contract and
response projection are compatible. The old receipt requires separate permission. The
lookup never executes old logic or writes a new receipt.

Open validates existing tables by default. Opt into CreateIfMissing for a fresh database.
Reserve a dedicated table prefix for each authority and partition. Use the partition as
the interaction tenant. Publication starts with new direct commits only. Process-owned
receipts keep their existing publication path. Avoid a second dispatcher for returned events.

Run one worker per subscription name. Each starts scanning retained history on restart,
skips acknowledged commits per subject and delivers all envelopes at least once until
acknowledged. Bound calls, deduplicate downstream, and return false for temporary failures.
An exception stops the worker. Slow handlers can delay the next page. Retention, leader
election and poison-message handling remain application responsibilities.

### Process transition contention

When two Process occurrences update the same subject, a confirmed conditional write
conflict permits a new decision against current state. The adapter starts again at
receipt lookup with the same occurrence and input. Only the winning receipt can
publish envelopes. Request target factories must tolerate repeated lowering.
The adapter allows up to 16 attempts including the first, then returns the last
conflict. Cancellation interrupts retries. Creation, captured concurrency tokens,
direct calls, identity conflicts and exceptions (including unknown commit outcomes)
retain their single-attempt behavior. Redelivery still checks the durable receipt.

### Authoritative entity events

Use `EntityRuntime.For(items).EventSourced()` to record an opening snapshot followed by the
executed changes of applied transitions. Replay checks each before-value and applies the
already resolved assignments, including state machine changes. A visible audit can select a
smaller set of fields. Keep the private stream protected like the entity itself.

For a CLR event, register the producer once and select its typed relation by declaration.
Here the command calls the quantity Amount and the event calls it Units.

```csharp
var added = items.Event<StockAdded>();
var add = items.Transition<ReceiveStock, bool>(new("stock/receive"), new("1"), t => t
    .Set(s => s.Units, (s, c) => s.Units + c.Amount)
    .Emit(added, e => e.Map(f => f.Units, c => c.Amount))
    .Return(true));
var runtime = EntityRuntime.For(items).EventSourced().Record(add);
var facts = runtime.EventsOf(added);
var daily = facts.SumByUtcDay(f => f.Units);

record ReceiveStock(int Amount, string PurchaseOrderId);
record StockAdded(int Units, string PurchaseOrderId);
```

The relation resolves the exact registered contract and reducer fingerprint. It rejects
unknown revisions and incompatible schemas. The same relation works with ReadEventsAsync,
QueryEventsAsync and incremental daily totals. Registration alone does not dispatch events.

An inferred event can also register its producer directly.

```csharp
var added = items.Event("StockAdded");
var add = items.Transition<AddStock, bool>(new("stock/add"), new("1"), t => t
    .Set(s => s.Units, (s, c) => s.Units + c.Units)
    .Emit(added, e => e.Include(c => c.PurchaseOrderId))
    .Return(true));
var runtime = EntityRuntime.For(items).EventSourced().Record(add);

record AddStock(int Units, string PurchaseOrderId);
```

The event policy retains the emitted payload and exact generated reducer reference.
It checks that replay reconstructs the proposed entity before append. Producers registered
together under one event ID and revision must agree on payload and evolution fingerprints.
Retain prior producers for historical facts with `Retain`. Compare the generated documents with
previous releases and bump the event revision for incompatible changes. A new runtime alone
cannot detect an omitted historical registration until it encounters an unknown reducer.

PostgreSQL `PrepareTransition` can record that single registered fact in the private stream.
It performs no external dispatch. Additional emissions require an outbox-enabled binding.
`PrepareStateOnlyTransition` continues to reject emissions.

For an explicitly mapped business fact, share its state assignments between the command and a
versioned evolution. Keep validation and publication on the command.

```csharp
void Increase(TransitionBuilder<Item, StockAdded, bool> t) =>
    t.Set(s => s.Units, (s, e) => s.Units + e.Units).Return(true);

var add = items.Transition<StockAdded, bool>(new("stock/add"), new("1"), t =>
{
    t.Requires((s, input) => input.Units > 0, (_, _) => false);
    Increase(t);
});
var added = items.Transition<StockAdded, bool>(new("stock/added"), new("1"), Increase);
var runtime = EntityRuntime.For(items).EventSourced()
    .Record(add, (_, input) => new StockAdded(input.Units), added);
```

The projection can also take values from the preceding state. The SDK checks that the fact
reconstructs the exact proposed state before append. The stream stores the selected payload
and exact evolution reference in place of the changes for that command. Other commands
continue to record changes. Keep historical evolutions registered while their facts exist.
An unavailable revision, a gap or a mismatched state fails closed. The application must
retain compatible entity shapes. There is no automatic schema migration or upcasting.

`EntityEventPolicy.Prepare` and `Apply` are store independent. The adapter owns position
fencing and atomic persistence. The initial binding is PostgreSQL. Recovery by complete
replacements and Marten history remain separate options.

### Propagating events through an expression

An event explains the action. Its registered reducer determines what changed in the
entity. A differentiated expression then determines what changed in a dependent value.
For example, a balance of 300 drops to 185 and then 100. The first payment leaves
`Balance > 100` true. The second changes it to false.

```csharp
using Cohesive.Model;
using Cohesive.Model.Expressions;

var plan = Expr.Gt(Expr.Field("Balance"), Expr.Const(100m)).Differentiate();
var projection = runtime.Events!.Project(opening, plan);
foreach (var entry in tail)
{
    var update = projection.Apply(entry);
    projection = update.Next;
    if (update.Change is not ObservationChange.Unchanged)
        Console.WriteLine((projection.Action.Position, projection.Value));
}
```

Supply the opening and consecutive `EntityStreamEntry` values from one subject.
Keep `Next` even when the result stays the same. The projection is immutable, so a
failed step leaves the previous position available for retry. `EntityChange` is
relative to the prior entity observation. `Change` is relative to the prior expression
value. `EvaluatedNodes` counts expression work only. An edit to an unrelated field can
advance the stream with zero expression evaluations.

If several expressions follow the same stream, call `runtime.Events.ApplyWithChange(previous, entry)`
once per entry and feed its `Change` to each initialized differential. The returned
`Action` is the basis for the next replay step. The SDK compares affected root fields
after validation, including derived fields. It follows the original reducer for each
fact and honors before-value evidence for stored patches. Reporting defaults on
`IncludeRevision` do not participate in replay.

For a PostgreSQL registration, read one bounded subject history directly.

```csharp
var points = await persistence.ReadProjectionHistoryAsync(
    runtime, partition, id, plan, maximumRows: 1000);
```

Authorize the caller to read the historical state used by the expression. Each point
contains the stream position, entity version, resulting value and output change.
The opening supplies a replacement. Subsequent positions include unchanged outputs.
An absent stream returns an empty list. Exceeding the row or replay byte budget fails
the read. Each call replays the subject from the opening and caches expression results
within that call. It creates no database objects or persistent projection checkpoints.
This API handles one subject and the [supported expression fragment](../Cohesive/README.md#incremental-expression-evaluation).
Joins and cross-subject aggregates require their own maintenance rules.

### Typed event relations

Select an exact recorded evolution on the same runtime. The source excludes openings,
patches and other revisions, even those with the same payload type. Each
`RecordedEvent<StockAdded>` carries partition, subject, stream position, a nullable
recording instant and the typed payload.

```csharp
var additions = runtime.EventsOf(added);
var daily = additions.SumByUtcDay(fact => fact.Units);
var facts = await persistence.ReadEventsAsync(additions, partition);
var expected = daily.Evaluate(facts, partition);
var totals = await persistence.MaterializeAsync(daily, "stock_added_daily");
var rows = await totals.ReadAsync(partition);
```

The portable declaration retains the evolution reference, payload contract and
selected field. The grouping query uses the UTC day number as an integer key and
widens the measure to a signed 64-bit sum. Use a direct required Int32 or Int64 field.
The in-memory interpretation requires a complete bounded input with unique stream positions
per subject. The [PostgreSQL target](../adapters/Cohesive.Adapters.Postgres/README.md#event-totals)
maintains that specific aggregate transactionally. This first target does not incrementally
maintain arbitrary query plans.

### Reading historical revisions through a current event contract

Keep the event identity stable when the CLR record changes. Register the old producer
with `Retain` for recovery and historical reads. Register the new writer with `Record`.
For a rolling deployment where both writers should remain enabled, use `Record` for both.

```csharp
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;

var accounts = new DomainModelBuilder().Entity<Account>("accounts");
var original = accounts.Event<OriginalPayment>(new("payment-posted"), new("1"));
var current = accounts.Event<PaymentPosted>(original.Id, new("2"));

var pay = accounts.Transition<OriginalPayment, bool>(new("pay"), new("1"), t => t
    .Set(s => s.Balance, (s, c) => s.Balance - c.Debit)
    .Emit(original).Return(true));
var charge = accounts.Transition<PaymentPosted, bool>(new("pay"), new("2"), t => t
    .Set(s => s.Balance, (s, c) => s.Balance - c.Debit - c.Fee)
    .Emit(current).Return(true));

var runtime = EntityRuntime.For(accounts).EventSourced().Retain(pay).Record(charge);
var latest = runtime.EventsOf(current);
var changes = latest.CompareRevision(original);
var payments = latest.IncludeRevision(original, d => d.Default(f => f.Fee, 0m));

record Account(decimal Balance);
record OriginalPayment(decimal Debit);
record PaymentPosted(decimal Debit, decimal Fee);
```

`changes.Required` contains Fee. The application knows that historical payments had no fee.
A read of a revision 1 debit of 115 through `payments` yields `PaymentPosted(115, 0)`.
`latest` still selects only revision 2. Neither operation rewrites the stream. Recovery
runs each fact's original reducer, even if an application later changes a reporting default.
Keep the original producer or its archived event definition for as long as those entries exist.

Compatibility compares direct serialized field names, types, cardinality, presence,
nullability and annotations. Added optional fields may be absent and new required
nullable fields receive null. Supply an explicit constant for each new required non-null
field. A default cannot replace an existing field. Removed or renamed serialized fields,
type changes and changes inside an existing nested record require a separate projection.
Keeping an existing serialized name via JsonPropertyName preserves its identity.
This covers event payload evolution with the same entity state schema.

Include each historical revision directly against the selected schema. The SDK checks
the registered revision and fingerprint, rejects duplicate inclusions and keeps one
combined row and byte budget for PostgreSQL reads. Use `ReadEventsAsync` or
`QueryEventsAsync` with the resulting relation. Its `Revisions` list exposes the
exact sources and portable defaults. Integer daily totals apply the same defaults in
backfill and live maintenance. Use a new target name if the selected revisions or
the measured field's historical values change.

### Retiring the original command implementation

Export the event while building the release that owns its producer. The archive contains
the entity identity, versioned event contract and exact replay transition. It excludes
command inputs, admission rules and the code that populates the fact.

```csharp
using System.IO;
using Cohesive.Transitions.Authoring;

var accounts = new DomainModelBuilder().Entity<Account>("accounts");
var original = accounts.Event<OriginalPayment>(new("payment-posted"), new("1"));
var pay = accounts.Transition<Pay, bool>(new("pay"), new("1"), t =>
{
    var debit = t.Let("debit", (s, c) => c.Amount * c.ExchangeRate);
    t.Set(s => s.Balance, (s, c) => s.Balance - debit.Value)
        .Emit(original, e => e.Map(f => f.Debit, debit))
        .Return(true);
});
File.WriteAllText("payment-v1.json", pay.DerivedEvent!.ToJson());

record Account(decimal Balance);
record Pay(decimal Amount, decimal ExchangeRate);
record OriginalPayment(decimal Debit);
```

Ship that file as a trusted release artifact. A later application can remove the old
command, its input and the old CLR event record. It needs only the current entity shape,
the new producer and the file.

```csharp
using System.IO;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;

var accounts = new DomainModelBuilder().Entity<Account>("accounts");
var archived = DerivedEntityEvent.FromJson(File.ReadAllText("payment-v1.json"));
var current = accounts.Event<PaymentPosted>(new("payment-posted"), new("2"));
var charge = accounts.Transition<PaymentPosted, bool>(new("pay"), new("2"), t => t
    .Set(s => s.Balance, (s, c) => s.Balance - c.Debit - c.Fee)
    .Emit(current).Return(true));

var runtime = EntityRuntime.For(accounts).EventSourced()
    .Retain(archived)
    .Record(charge);

var payments = runtime.EventsOf(current)
    .IncludeRevision(archived, d => d.Default(f => f.Fee, 0m));

record Account(decimal Balance);
record PaymentPosted(decimal Debit, decimal Fee);
```

`FromJson` checks the archive format, portable documents, fingerprints, payload
agreement and replay structure. The archive fingerprint detects accidental changes.
It does not authenticate the publisher. Load artifacts only from a trusted release.
`Retain` compiles the reducer against the registered entity and checks its state
contract. It adds no command to the writer lookup. For a still-active revision use
`Record` instead. The same revision cannot be both archived and writable.

`runtime.EventsOf(current).CompareRevision(archived)` reports the fields that need
defaults before inclusion. Each archive must match its registered reducer exactly.
The default in this example applies only to reads. Recovery still subtracts the original
debit from the previous balance. Keep each file while its revision appears in the stream.
A change to the entity state schema requires a separate migration.

### Correlating an audited field with its event

For an event-sourced runtime with `Audit(a => a.WithAttribution().Field(x => x.Units, name: "quantity"))`,
supply a trusted `OperationContext.WithAuditAttribution(...)` once per action. Keep the
change ID out of the command and business fact. Authorize access to the subject,
audit data and event payload before making either read.

```csharp
var history = persistence.History(runtime);
var snapshot = await history.AtRevisionAsync(partition, id, revision, ct);
if (snapshot is null) return Results.NotFound();
var units = snapshot.LastChange(stock => stock.Units);
var addition = await units.EventAsync(added, ct);
return Results.Ok(new { units.After, units.Revision, added = addition?.Payload.Units });
```

The typed selector uses the audit field declaration including its alias. One audit
read supplies all field lookups on the revision. Revision zero is the opening. If
a later edit changes only the label, the Units change still refers to the original
stock action. Net no-ops do not advance the visible revision.

`EventAsync` identifies a fact of the exact registered evolution for that action,
partition and subject. Opening values, missing attribution, historical changes with
no link and actions without that event return null. Multiple matching facts fail.
Use a fresh trusted ID for each action. An action may span subjects. Correlation
establishes shared action identity, not field-level causality within a multi-write
transaction. The first adapter is PostgreSQL.

### Explain a field at a committed revision

Declare the source order once. Use direct scalar selectors and a stable rule ID.
The enrollment snapshot is revision zero. A source revision belongs to one
proposal and is independent of the order of commits.

```csharp
var title = new FieldReconciliation<Listing, string>("title", "titles/v1", absent: "")
    .PreferOverride("editor", x => x.Title, x => x.Editor)
    .Prefer("catalog", x => x.Catalog, x => x.CatalogVersion)
    .Prefer("vendor", x => x.Vendor, x => x.VendorVersion);
var runtime = EntityRuntime.For(listing).Audit(title.Capture);
var current = title.Resolve(row);

// Authorize tenant and listing before looking up the enrolled audit.
var cut = await ReconciliationSnapshot.ReadAsync(reader, tenant, id, revision);
var then = cut is null ? null : title.Explain(cut);
```

Capture composes with an existing allowlist and honors its aliases. A blank
override actor disables that proposal. A zero field revision means unknown.
On assignment update the value and its contributing revision together, even
when the value matches the old one. On omission keep both. On withdrawal
write the absent value. Only an actual change to an audited scalar advances
the visible history. The writer owns authentication, ordering and deduplication.

A decision lists all sources in priority order, the winner and present
alternatives in descending order. Equal values from different sources stay
distinct. Keep the rule that was in effect at the requested revision when
changing policy. Display labels never identify sources or fields.

The reader loads one bounded timeline (1,000 snapshots by default). Reuse
the same cut for every field in a response. A missing subject or revision
returns null. Incomplete capture or an exceeded bound fails closed. Only
include data the caller may see in the returned proposals. Test examples
cover independent counters, hidden writes, rollback and storage reopen in
[FieldReconciliationTests](../Cohesive.Tests/Storage/FieldReconciliationTests.cs).

### Conditional sources and time

A preferred catalog title may be usable only on a premium listing and
for 24 hours from publication. Pass the same instant to each field.

```csharp
var titles = new FieldReconciliation<Listing, string>("title", "titles/v2", absent: "")
    .PreferOverride("editor", x => x.Title, x => x.Editor)
    .Prefer("catalog", x => x.Catalog, x => x.CatalogVersion)
    .When("catalog", x => x.Tier, "premium", "tier")
    .FreshFor("catalog", x => x.Issued, TimeSpan.FromHours(24))
    .Prefer("vendor", x => x.Vendor, x => x.VendorVersion);
var live = titles.Resolve(listing, asOf);
var prior = titles.Explain(snapshot, asOf);
```

Only present proposals compete. A failed condition records its source
and the first failure code in declaration order. Use
`decision.Excluded.IsDefaultOrEmpty` before enumerating. Passing no clock
to a time-dependent rule throws. Issuance uses positive Unix seconds.
Zero means `unknown-time`. Times before issuance give `not-yet-effective`.
At issuance plus the window a proposal becomes `expired`. Store the
original source time alongside the value, preserving it on retries and
unrelated edits. A decision depends on both the revision and the evaluation
instant. A clock tick creates no history entry.

For PostgreSQL, keep the old fields first when extending an existing audit.
Apply the old capture declaration, then the new rule's capture to append
dependencies. After preparing the new columns and before binding, call
`await bindings.ExtendAuditAsync(db, priorAudit, defaults)` with the exact
old convention and a dictionary of scalar legacy defaults by canonical
field name. The upgrade checks the prior trigger, layout and live suffix
values under a source lock, then appends the defaults to retained snapshots
and replaces capture atomically. It skips missing installations and checks
already upgraded ones. Allow for a full history rewrite. Use only with
ordinary entity audit and drained older writers. Keep the old rule for
legacy revisions. Never infer a past publication time from migration time.

### Rolling out a new preference

Persist the policy ID on the entity. Read it from the same revision as
the proposals. Reordering retains source selectors, overrides, eligibility
requirements and their reason codes.

```csharp
var vendorFirst = titles.Reprioritize("titles/v3", "editor", "vendor", "catalog");
var versions = titles.VersionedBy(x => x.Policy, vendorFirst);
var runtime = EntityRuntime.For(entity).Audit(versions.Capture);
var current = versions.Resolve(listing, asOf);
var earlier = versions.Explain(snapshot, asOf);
```

The original rule covers an empty marker. To distinguish two cohorts from
before IDs existed, add `.LegacyWhen(x => x.Tier, "", original)` with
another retained rule. A nonempty ID always wins. Unknown IDs fail closed.
Each ID must retain its meaning across deployments. The application ships
the immutable rule definitions with the reader and keeps every version
needed by history. Capture includes the marker and the union of dependencies.
For an existing audit, keep the old layout first and extend it explicitly.

Deploy readers before changing IDs. Pin the target population and approved
version. Commit the ID in an authorized transaction on each current entity,
guarded by its previous version. A retry skips completed entities. A change
of rule creates one audit revision even when the displayed winner is
unchanged. Resolve from stored proposals on read, including amendments made
while rollout was in progress. The policy set performs no writes, scheduling
or external calls.

### Preview a policy on a fixed population

Read authorized revisions in one partition. Keep the subject IDs and
revisions with the evaluation instant to reproduce the comparison later.

```csharp
var cuts = new List<ReconciliationSnapshot>();
foreach (var (id, revision) in approvedOrders)
{
    var cut = await ReconciliationSnapshot.ReadAsync(reader, partition, id, revision,
        cancellationToken: ct);
    cuts.Add(cut ?? throw new InvalidOperationException("Missing approved revision."));
}
var impact = versions.Preview(vendorFirst.Rule, asOf, cuts);
foreach (var row in impact.Rows.Where(x => x.ValueChanged || x.SourceChanged))
    Console.WriteLine($"{row.Id} at {row.Revision} {row.Before.Rule} → {row.After.Rule}");
```

Both decisions use the same historical facts and instant. A missing winner
differs from a winner with the default value. Values use the default equality
comparer for the field type. A different source or override actor counts as
a source change even when values agree. Affected subjects count once.
All rows retain both decisions, including unchanged winners, exclusions and
alternatives. The SDK rejects duplicate IDs, mixed partitions, unknown rules
and missing required evidence.

The caller authorizes and bounds the population, uses one entity reader
and retains the rule definitions. Reading successive latest revisions
does not guarantee a simultaneous database snapshot. Use a fixed revision
list or obtain a consistent cut from storage when that guarantee matters.
Preview performs no storage reads or writes. Approval and committing a
policy remain separate application operations.

### Previewing commands at a past revision

Prepare a vocabulary once against the same history and live transitions. Here
`Adjustment` carries an operation name and a quantity. Each request supplies its
own quantities. The seed supplies stable identity and placeholders for private fields.

```csharp
var simulation = history.Simulation<Adjustment>(
        (tenant, id) => new Stock(id, tenant, 0, "", ""),
        step => step.Operation, maximumSteps: 8)
    .Command("add", adjust, step => new Add(step.Quantity))
    .Command("take", take, step => new Add(step.Quantity));

// After authorizing access to this subject and checking the request shape
var trace = await simulation.RunAsync(partition, id, revision, steps, ct);
if (trace is null) return Results.NotFound();
return Results.Ok(trace.Select(s => new { s.IsAccepted, s.State.Units }));
```

Use pure selectors and immutable records. Check `Supports` when validating a request.
Invalid lengths and unknown commands throw before the read. The default audit bound
is 1,000 snapshots. Each call reads one timeline, overlays the audited fields through
the selected revision, and executes the prepared offline transitions in order. A
rejected step leaves the previous state available for the next step. Decision evidence
is local to that preview. The interpreter never commits or dispatches emissions.

Registration requires a matching entity and machine. All compiled state reads and
writes must be direct audited fields, including guards and machine dependencies.
Do not use the seed to reconstruct missing business data. Project only authorized
fields to the caller. The evidence describes the current rules applied to historical
data and cannot authorize a later live write. For generated test sequences use
Transition Assurance. For timed multi-actor scenarios use Cohesive.Simulation.
