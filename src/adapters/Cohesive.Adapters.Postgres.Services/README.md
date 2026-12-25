# PostgreSQL service preparation

Optional integration of `Cohesive.Api.Execution` service selections with PostgreSQL runtime readers and
`Cohesive.Infra` evidence. The base PostgreSQL adapter does not depend on service hosting.

## Current membership and approvals

Use the same primary data source for the mapped entities and `PostgresMembershipDirectory`.
For a command requiring two users, run `cohesive snippet PostAs` or MCP `learn(example: "ParticipantGrant")`.
Bind the authenticated user to `IActorCommand.Actor` in `PostAs`. The directory checks that user's
grant on every command. `ParticipantGrant.On` checks a distinct user from the locked row
when the Process invokes the selected transition. A replay that returns earlier skips only
the participant check. Every first approval must reach that transition.

## Infrastructure

For infrastructure authoring, use
`infra.Resource(store).Persistent().Postgres(bindings, endpoints.Plan)`.
This prepares the selected queries once, contributes provider-neutral requirements and retains the exact
immutable PostgreSQL evidence on that resource. The default implementation ID is
`postgres/{node.Value}/implementation`; pass `implementation:` to override it.
The application still selects the database bindings and endpoint plan explicitly, so multiple databases
cannot be silently conflated. The portable definition contains requirements; native preparation is an
in-memory authoring attachment, not a serialized second authority.

Declare relational queries through API implementation Bind calls (or explicit `ServiceDependencies.Query` for separately authored services).
`bindings.PrepareService(endpoints.Plan, implementationId)` validates endpoint coverage and derives
provider-neutral snapshot requirements and native PostgreSQL evidence directly from the portable
implementation plan. No application-level query forwarding catalog is needed. Separately declared
services and explicit dependency selections remain supported by the same preparation path. `persistence.Query(service, query)` checks the exact
semantic inputs and prepares a reader using the selected row and byte bounds. Both paths run at setup,
without database IO; schema installation, credentials, privileges and runtime readiness remain separate.

A native statement snapshot satisfies either `SingleSnapshot` or the weaker `IndependentSources`
requirement. It never implies a snapshot across query invocations. `ServiceQueryConsistency` has moved
to the provider-neutral `RelationQueryConsistency` in Relations. Endpoint `Bind` and runtime persistence
resolution require this choice explicitly; every reader declares its actual guarantee.
The service selections remain host attachments to canonical query IR, not a second query definition.

Tests in `PostgresServiceSelectionTests` cover exact selection, bounds, immutable registration, unselected
queries and consistency rejection. The Aspire-first integration tests exercise the resulting readers and
process bindings against real PostgreSQL, including receipt replay and cross-partition isolation.

`persistence.ForServices(validatedReceipts)` attaches the same native mappings to `IServicePersistence`.
Process observation contracts select a unique registered entity mapping; no entity/repository list is repeated
at each service binding. Repositories are shared within this resolver's host lifetime. Native query preparation
still receives explicit complete-result bounds. The resolver owns no data sources and performs no schema IO.


`ForServices` shares repository instances by observation contract and query readers by exact query instance
and row/byte bounds within one resolver. Preparation is synchronized and successful readers are retained
for that host scope; failed preparation is not cached. Inputs and results remain invocation-scoped.

## Heterogeneous preparation

`bindings.PrepareComposedService(endpointPlan, offlineSources, policy)` prepares the actual native prefix
(where available), acquisition placement and bounded physical evaluation without clients or IO. It
rejects a `SingleSnapshot` selection. Runtime `Bind` consumes that exact preparation and checks source,
partition, selector, query and result-bound affinity before constructing readers. Native prefix physical
preparation is reused, not compiled again at reader construction.

`preparation.Bind(postgres, receipts, remoteRegistrations)` creates the host-scoped `IServicePersistence`
for the entire selected query set, without a second list of `.Query(...)` registrations. Each
`EntityStorageRegistration` pairs an adapter-declared repository with its query acquisition source.
Local repositories use the PostgreSQL fallback; unselected queries do not fall back to another placement.
Readers are cached by exact query authority within this resolver; requested bounds and consistency are
checked on every resolution, including cached readers. Failed preparation is not cached. Native PostgreSQL
bindings must be the same immutable declaration used by preparation.

Infrastructure inference decomposes the preparation into source acquisition requirements and workload
evaluation requirements. Evidence retains canonical query, placement, physical-plan and native SQL
fingerprints plus result bounds. Capability identities are based on semantic query identity/revision;
a compiler change updates evidence, not the capability identity. Cosmos source evidence comes from its
registered adapter capability profile and bounded partition policy. No leaf or aggregate claims a shared
snapshot across reads. The graph must associate each source with its actual native resource and connect
workload dependencies. Offline evidence does not validate deployment, credentials or runtime readiness.

The SQL prefix must enforce the application's partition predicate; this API does not invent filters or
prove that an arbitrary author-written predicate implements the intended tenancy policy. Remote acquisition
is checked against the explicit logical partition and its selected native source policy.

## Model-owned policy and DI

Configure `.TransitionReceipts(new PostgresTransitionReceiptOptions(...))` on offline
`PostgresPersistenceBindings`. `PostgresStorageComposition` validates that table when binding the data source
registered under `Bindings.Database.Value`. `ComposeServices(nativeSources, policy)` provides the equivalent
mixed-source declaration. Application admission supplies query selections later through placement; `PrepareEvidence` supplies infrastructure evidence from those selections without IO. Both implement `IServiceStorageComposition`.

Native Npgsql and Cosmos clients remain owned by their DI registrations or external callers. Schema creation is
explicit; composition binding runs only the model-selected schema policies and native callbacks. Optional Marten history and direct outbox attachments
remain separate from receipt policy and must use the same data source. Existing explicit `Bind`/`ForServices`
paths remain available for adoption without a storage model or DI.

Native compilation is shared by offline evidence and runtime readers through an owner-scoped weak preparation
slot on the exact immutable mapping instance and compilation request. Successful artifacts are reused; failed
preparation is not published. Parameters, reads and results are never cached. Different mapping instances do
not share native artifacts.

`PrepareComposedService` produces offline query evidence and explicit native binding only. DI hosts instead use
`ComposeServices`, whose `PostgresComposedStorageComposition` owns all native source declarations and prepares
that same evidence as `Preparation`. Offline preparation does not implement the storage composition interface,
so `StorageModelBuilder.Compose` cannot accept it. No throwing getter selects a mode at runtime.

Shared initialization first admits validate-only product schemas, then prepares history (including native identity
validation), followed by product/receipt/outbox preparation. Explicit CreateIfMissing bootstrap permits absent
product tables.
A later phase can fail after earlier schemas were prepared; the whole initialization is not one distributed
transaction. Embedded SQL uses the same locked transaction as built-in creation; custom callbacks own their
transaction policy. Runtime provenance keeps the `di/<database>` default, with an explicit authority override.

## Run a generated atomic command directly

Use `PrepareAtomic` for a finite command owned by a host that already handles
request admission. Both class-based and lambda declarations supply a
`ProcessModel<TInput, TResult>`. Prepare once after completing the model.

```csharp
var cancel = storage.PrepareAtomic(commands.CancelRemainder, scope,
    authorizeResource, timeout: TimeSpan.FromSeconds(5),
    authorizeQuery: authorizeQuery, receipts: AtomicReceiptPolicy.StateOnly);
```

Pass the authenticated request context separately on every invocation.

```csharp
var result = await cancel.ExecuteAsync(context, orderId);
if (result.IsTransitionRejected)
    return Results.Conflict();
return Results.Ok(result.RequireResult());
```

The binding takes the exact model dependencies. Scope, grants and timeout
remain host decisions. Omit the query grant only for commands without native
queries. A grant covers the full projection. Check all partition predicates
before authorizing it. StateOnly is an explicit choice for existing rows
on a registration shared with receipt-backed commands.

Each invocation runs one fresh activation by default. If authorization and
other callbacks can run more than once, opt in when preparing the command.

```csharp
var resilient = cancel.WithConflictRetries(maxAttempts: 3);
var result = await resilient.ExecuteAsync(context, id);
```

The limit includes the first attempt. A PostgreSQL serialization failure
(40001) or deadlock (40P01) wrapped by the executor restarts the entire
transaction with fresh reads, authorization and attempt identity. All attempts
share the configured timeout. The final attempt supplies the evidence.
Connection loss, uncertain commits and post-commit response handling never
trigger replay. Keep external side effects out of retryable callbacks.

A handled
`TryTransition` rejection returns the declared result. A strict refusal
aborts the transaction. Preserve other faults and cancellation separately.
`Execution` contains protected evidence for diagnostics. Result decoding
happens after commit, so decoding errors do not imply rollback.
Use the lower-level binding when supplying your own continuation or attribution.

## Host a staged import

Use `PostgresStagedImport<T>` to apply a complete immutable batch already in PostgreSQL. Each source
has a dedicated cursor table, a single trusted tenant and one worker. A batch has a nonempty text
`batch_id` and unique integer `ordinal` values. Gaps and negative ordinals are valid. Keep source rows
available and unchanged, including during pause and recovery. Do not reuse a batch identity.
A composite primary key on the two source columns supports ordered selection.

Make the input implement `IStagedRow` with a `StagedPosition Position` property. Keep the cursor
transition in the same generated process as the domain changes. For example, in a partial command model
with two declared creation transitions:

```csharp
readonly Transition<StagedImportCursor, StagedPosition, bool> Advance = StagedImportCursor.Advance;

void Declare()
{
    Process.Atomic<Ticket, bool>("ImportTicket", async (process, row) =>
    {
        var accepted = await process.TryTransition(Advance, row.Position.BatchId, row.Position);
        if (!accepted) return false;
        await process.Transition(Assign, row.OrderId, row);
        await process.Transition(AddLine, row.OrderId, row);
        return true;
    }, id: "warehouse/import-ticket");
}
```

Register `StagedImportCursor.Map(b, "picking_import_jobs")` alongside the two entities in the
same PostgreSQL bindings. Bind the prepared storage and generated command once:

```csharp
// Using Cohesive.Adapters.Postgres.Services and Cohesive.Adapters.AspNet.Services
builder.Services.AddStagedImport(db => new PostgresStagedImport<Ticket>(
    BindStorage(db), commands.ImportTicket, new("warehouse", "local"), authorize,
    source: new("public", "picking_history"), maximumRate: 128));
var app = builder.Build();
app.MapImport<Ticket>("/picking-imports/{batch}").RequireAuthorization("warehouse");
```

Register one singleton NpgsqlDataSource and one import per input type. The positional record
`Ticket(StagedPosition Position, string OrderId)` receives the selected position and `order_id`.
Use one public constructor with one StagedPosition. Other parameters map to non-null snake_case
columns with matching Npgsql CLR types. Startup checks names and types. Null values fail on read.
For conversions, nullable fields or alternate names pass the explicit reader and timeout instead.
The default command timeout is five seconds.

The route group exposes GET status, PUT with `{"rowsPerSecond": 16}` and POST to `/pause` and
`/resume`. Missing jobs return 404 and out-of-range rates return 400. Apply a policy covering the
selected batch. Non-HTTP hosts can resolve `IStagedImport<Ticket>` from Cohesive.Api.Execution.Services.

Startup creates the cursor table if missing. Provision the domain schema and grant access before
starting. The host prepares the command with resource authorization and checks for the shared Advance
dependency. The author must put it first, return false on rejection without effects, and let any later
refusal abort the transaction. Dependency checks cannot prove control flow or payload correctness.
Use a dedicated, trusted binding. Authorize requests in the application before calling
`StartOrUpdateAsync`, `StatusAsync` or `SetPausedAsync`. A rate change preserves pause and completion.
Pause locks the cursor so earlier commits settle before acknowledgment and a stale selection cannot
advance a paused batch. Restart reads the durable rate and cursor. The timer is local, with no catch-up
burst or distributed rate guarantee. Running batches are processed in batch key order.

An exception stops the worker and propagates to the host. Recover by restarting against the same
database. A lost commit response requires no second ledger because reselection observes committed
progress. This assumes all business writes participate in the same transaction. External acquisition,
coverage receipts, separate-store progress and settlement remain under Cohesive.Integrations.
