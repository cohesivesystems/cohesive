# Cohesive.Adapters.Cosmos

## Offline recovery

Bind a [recoverable runtime](../../Cohesive.Storage/README.md#recover-missing-current-state)
to the repository. Stop writers and call `await repo.EnrollRecoveryPartitionAsync(tenant, ct)`
before switching traffic. This drains bounded pages and commits per subject. Rerun on
interruption. Use `EnrollRecoveryAsync(tenant, id, ct)` for a single ID. Enrollment and new writes create
a private replacement in the same container and partition batch. Each write adds
one item and verifies the current replacement on updates. Use only enrolled writers,
stable item IDs, a single write region, session consistency or stronger and no expiry.
Reserve the `recovery-` prefix. Budget for the complete extra document and native
batch limits. Protect private replacements from direct updates and deletes.

With writers stopped, call `await repo.Recovery.RestoreAsync(tenant, ids, ct)`.
It checks positions and reads the last image per subject, preserving the audit cursor
and logical concurrency token. Missing documents are created together in one batch
with new service ETags. Limit requests to 100 subjects and the native payload budget.
Verification reads position metadata proportional to the stream length.

`Cohesive.Adapters.Cosmos` provides Azure Cosmos DB interpretations for Cohesive entity storage, Relations,
materialization sources, Process Transition receipts, domain-event inboxes, outbox records, and vector storage.

## Install

```bash
dotnet add package Cohesive.Adapters.Cosmos
```

## Transactional entity audit

```csharp
var runtime = EntityRuntime.For(items).Audit(a => a.Field(x => x.Units, "Stock"));
var writer = new CosmosEntityOutboxRepository(runtime, container, partitionKeyPolicy);
await writer.Upsert(context, item);
var timeline = await writer.Audit.ReadAsync(tenant, id, cancellationToken: ct);
```

For repository and query composition pass `runtime: runtime` to `CosmosEntityStorageBinding`.
Both binding paths attach capture at construction and validate coverage before the first write.
Drain older writers and route **all** writes through the bound repository. External and
unenrolled writers bypass capture, so binding rejects `RequireAllWriters()`. Use stable identities,
the observation serializer, an indexed `/partitionKey` container with no TTL and a single writer
region. Reserve the `entity-audit-v1` discriminator and `audit-` ID prefix. Keep the same native
client session for read-your-writes, propagate session tokens across hosts or use strong consistency.

Existing items supply their opening values until their first enrolled write. That batch persists
the opening and any visible change together with the ETag-fenced replacement. New items start
at their created values. Immutable audit documents add up to two operations to a native batch.
Budget for the batch size and payload limits including receipts and outbox entries. For coordinated
updates, use `EnlistReplaceAsync` once per subject with the final state and expected token.
Execute only after all staging succeeds and check the native response. Keep every write in
one container and logical partition. A failed batch commits no audit records.

The reader pins the subject's committed position and checks the snapshot sequence for gaps.
Changing the captured field layout on enrolled items requires migration. Display labels and
separators can be changed at read time. The adapter does not support physical deletion or key reuse
for enrolled items. The change feed is unnecessary for capture.

## Collect Cosmos operation telemetry

`CosmosClientFactory` enables the Cosmos SDK's native `Azure.Cosmos.Operation` activities by default. Query text
remains suppressed, telemetry upload to Microsoft remains disabled, and the SDK's slow-operation diagnostic
thresholds are unchanged. Register the published source name with the host's existing OpenTelemetry tracer provider:

```csharp
services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource(CosmosClientFactory.OperationActivitySourceName));
```

The resulting operation activities are children of the current ASP.NET request activity and provide database-client
duration for direct comparison with API request duration. Cosmos attributes and slow-request diagnostics can also
expose request charge, status/substatus, retry or throttling evidence, response size, and the SDK's internal request
timeline, subject to the SDK version and exporter.

Callers can replace the configuration with the SDK type directly. `CosmosClientFactory` snapshots the public
configuration before caching, so an existing client cannot be mutated indirectly and clients with incompatible
telemetry settings are not reused:

```csharp
var client = CosmosClientFactory.Shared.CreateCosmosClient(new CosmosClientFactoryOptions
{
    Endpoint = endpoint,
    TelemetryOptions = new CosmosClientTelemetryOptions
    {
        DisableDistributedTracing = false,
        DisableSendingMetricsToService = true,
        QueryTextMode = QueryTextMode.None,
        CosmosThresholdOptions = new CosmosThresholdOptions
        {
            PointOperationLatencyThreshold = TimeSpan.FromMilliseconds(500),
            NonPointOperationLatencyThreshold = TimeSpan.FromSeconds(2)
        }
    }
});
```

The current stable Cosmos SDK exposes operation/network meter constants in generated documentation but keeps their
enablement and dimension options internal. Cohesive does not use reflection or a preview SDK to bypass that boundary;
native client metrics remain deferred until Microsoft publishes a stable public configuration API.

## Build a safe Cosmos query

The standalone builder validates property paths and operators, creates deterministic parameters, and never accepts
raw SQL fragments:

```csharp
var id = CosmosSqlExpression.Property("c", FieldPath.FromField("Id"));
var status = CosmosSqlExpression.Property("c", FieldPath.FromField("Status"));

var template = new CosmosSqlBuilder("c")
    .Select(id, "id")
    .Select(status, "status")
    .Where(CosmosSqlExpression.Binary(
        CosmosSqlBinaryOperator.Equal,
        status,
        CosmosSqlExpression.RuntimeParameter("status")))
    .OrderBy(id)
    .OffsetLimit(offset: 0, limit: 100)
    .BuildTemplate();

var statement = template.Bind(new Dictionary<string, object?>
{
    ["status"] = "open"
});
```

Use the canonical compiler when the query must retain Relation semantics, plan affinity, capability evidence, and
provenance. Placement and the Cosmos storage binding remain explicit persisted interpretations of that plan.

## Implemented interpretations

- Parameterized Cosmos SQL compilation for the supported canonical Relation/query slice.
- Bounded Cosmos SDK source acquisition and materialization change sources.
- Entity repository and embedded aggregate storage realization.
- Atomic Process Transition execution with exact partition-local replay receipts.
- A durable, target-deduplicating canonical domain-event inbox.
- Safe standalone Cosmos SQL construction.
- Outbox persistence and vector storage integrations.

## Important boundaries

Cosmos `JOIN` expands arrays within one document; it is not a cross-document join. Cross-container relationships use
bounded reads and local correlation when the physical plan can preserve the requested semantics.

Process Transition receipt lookup requires exact point-read partition placement. The adapter fails with structured
capability evidence when that placement cannot be resolved and never substitutes a cross-partition scan for atomic
subject authority.

Missing values, `null`, ordering, paging, aggregation, partition scope, and continuation behavior are represented
explicitly. Unsupported combinations fail with structured diagnostics rather than inheriting SDK coercions.

## Continue

- [Internals](INTERNALS.md) contains Process Transition receipts, the domain-event inbox, full SQL builder, canonical
  compilation, semantic envelope, acquisition, materialization, query authority, and storage realization details.
- [Relations execution and adapters](../../Cohesive.Relations/docs/EXECUTION_AND_ADAPTERS.md) explains composed
  PostgreSQL/Cosmos reads.
- [Relations capability reference](../../Cohesive.Relations/docs/CAPABILITIES.md) records the generated profile.
- [`Cohesive.Storage`](../../Cohesive.Storage/README.md) owns the provider-neutral storage contracts.

## Experimental atomic storage commits

Create `CosmosStorageCommitExecutor` with `CreateAsync(client, databaseId, containerId, target)`.
It verifies a single observed writable region, `/partitionKey` container partitioning and disabled
TTL, then realizes conditional writes plus a receipt in one transactional batch. Other targets or
partitions are rejected; native limits include the receipt. The conservative serialized document
budget is 1 MiB. It owns a dedicated document namespace and uses a lossless stream codec independent
of the client's serializer. Recreate the executor after topology or consistency changes.

Query-dependent commits require the explicit all-writers guard protocol and a Strong account/read
profile. The local vNext emulator's Eventual profile cannot qualify these reads; it still exercises
native batch, ETag and exact receipt behavior. Run those integration checks by setting
`COSMOS_STORAGE_COMMIT_CONNECTION_STRING` and filtering `CosmosStorageCommitTests`.
See the [commit decision and deferred adoption work](../../../docs/decisions/declarative-storage-commits.md).

For commit profiles below Strong, an item conflict or token mismatch followed by an invisible receipt
returns `Unknown`, including Session profiles after restart. Reconcile the exact intent when visibility
catches up; do not treat this as a definitive precondition failure. `executor.Validate(intent)` measures
native documents and the receipt before any I/O, using the same encoding and byte budget as execution.

## Declared entity storage and query acquisition

`CosmosEntityStorageBinding` declares one canonical entity in the standard observation container format.
Its identity field and fixed string partition policy supply both `CosmosEntityOutboxRepository` and
bounded relation-query acquisition. `Query.Binding` is offline metadata for placement and infrastructure
evidence; `Bind(container)` supplies the matching `EntityStorageRegistration` without opening a connection.
The host retains native client ownership and verifies actual partition-key metadata. Account association
remains an infrastructure responsibility; database/container names are checked during binding. Custom
query-only envelopes and non-fixed acquisition policies remain on `CosmosEntityQueryBinding` and do not
imply repository write guarantees. Neither path implies a cross-source snapshot.
