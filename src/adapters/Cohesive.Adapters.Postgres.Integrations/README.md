# Durable provider requests on PostgreSQL

When an external service commits a request but the caller loses the reply, a fresh key can create a second effect. Bind a declared [keyed request](../../../eng/examples/provider-requests/Program.cs) to one durable identity before acknowledging admission.

```csharp
// Explicit deployment step
await PostgresRequest.MigrateAsync(database);

// Keep the HTTP client alive for the worker's lifetime.
var exports = render.PersistInPostgres(database, "studio.exports.v1", decision => decision switch
{
    Decision.Accepted { Receipt.Url: { Length: > 0 } url } => new ExportStatus(url, false),
    Decision.Rejected { Reason.Code: "format" } => new ExportStatus(null, true),
    _ => throw new JsonException("Unknown render decision.")
}, logger);
services.AddHostedService(_ => exports);

// After checking business eligibility
var admission = await exports.AdmitAsync(jobId, new Render("poster", "tiff"), ct);
var intent = await exports.ReadAsync(jobId, ct);
```

- The first admission stores the input and a random provider key. Equal serialized input returns `Replay`, different input returns `Conflict`. The example uses a record `ExportStatus(string? Url, bool Unsupported)`. A missing intent reads as null, a pending intent has a null result.
- The hosted worker claims one due intent at a time. A lease defaults to two seconds and an idle poll to 100 ms. More workers can share the same scope. The database releases its lock before HTTP. A replacement worker reuses the original key and fences out a late response. Use `RunOnceAsync` for manual scheduling.
- Use a provider that deduplicates concurrent submissions and retains dispositions for the entire retry horizon. Set a finite client timeout and size the lease for normal latency. Network failures, unexpected HTTP statuses and invalid JSON leave work pending. The worker logs and retries them after lease expiry. Throw `JsonException` for unknown responses. Invalid arguments and invalid operations park the owned intent at infinity. Manual calls propagate the error. Monitor pending age and intervene on persistent failures.
- Keep scopes, provider account, wire settings and projection semantics stable. A scope pins the request revision, fingerprint and CLR type names. Drain pending work and migrate retained identities before changing semantics. A new scope creates independent keys. Store immutable, round-trippable records with deterministic default JSON serialization. Treat stored inputs and outputs as sensitive. Rows remain until explicitly retired by the operator.
- Admission commits independently and rejects ambient transactions. Check stable prerequisites in the application. Use a transactional outbox when a mutable business update and an external intent must commit together. This adapter handles one keyed interaction per intent.

## Deliver from an existing entity

Use `DeliverFrom` when the business transaction already persists the work, input and provider keys on a mapped entity. For example, a studio admits a render and may request publication. The publication transition requires a nonempty render reference and an empty publication URL. Its state conditions become query predicates. The render receipt becomes the input to publication.

```csharp
var renderJob = jobs.RequestEffect(exports.Render,
    key: j => j.RenderKey, input: j => new(j.Id), record: recordRender,
    receipt: j => j.Rendered, reference: r => r.Reference);
var publishJob = jobs.RequestEffect(exports.Publish,
    key: j => j.PublishKey, input: j => new(j.Rendered), record: recordPublication,
    receipt: j => j.Published, reference: r => r.Reference, outstanding: j => j.Publish);

services.AddHostedService(_ => storage.DeliverFrom(jobs, "studio-a", logger, routes =>
{
    routes.Bind(renderJob, exports.Render.BindIdempotentJson(client, "render", "renders"));
    routes.Bind(publishJob, exports.Publish.BindIdempotentJson(client, "publish", "publications"));
}));
```

- Store non-null text keys and receipts, using the empty string for a missing receipt. Add the three unmapped columns below to the same table. Choose another column with `PostgresDeliveryOptions.DueColumn`. No extra intent table or admission call is needed.
- Selectors name direct mapped fields. The first eligible request in declaration order wins for each due row. Bind each [portable request effect](../../Cohesive.Integrations/README.md#entity-request-effects) to its exact provider contract. The claim query uses the same field tests as offline inspection. The full transition runs under lock with the actual receipt. Supply a trusted worker identity through `context` when required.
- Each pass claims up to `Parallelism` rows (default 32) in the specified partition, skipping locked rows. Startup and the first manual pass validate mapped columns, scheduling metadata and partition plus identity uniqueness. A partition can be empty.
- The first claim pins the provider key before HTTP. A changed selector or stored key that disagrees with the pin parks the row before lookup. A successful transition must retain the exact receipt and key. That same transaction clears the pin and resets the schedule so the next step can run immediately.
- Lookup precedes submission. The lease defaults to two seconds and must exceed the combined lookup and submission timeout (one second by default) by at least 250 ms. Allow additional time for database latency. The first two claims use the base lease. Further claims double it up to 32 times the base. Attempts persist across restarts.
- `RunOnceAsync` counts claims. Use `RunBatchAsync` to distinguish recorded, deferred, parked and superseded work. Invalid rows are parked with `next_attempt = 'infinity'`. After reconciling with the provider, repair the original data and set the due time to `now()`. Preserve the pin. Late replies and parking operations are fenced by the claim version.
- Keep input, obligation, provider and meaning stable. The pin starts at first claim and covers only the outstanding key. Retain pending rows. Providers must deduplicate concurrent attempts and retain results throughout recovery. A lease reduces overlap but cannot guarantee one HTTP request.

### Preparing storage

For a new table, include these columns alongside the mapped fields.

```sql
next_attempt timestamptz NOT NULL DEFAULT now(),
delivery_key text,
delivery_attempts integer NOT NULL DEFAULT 0
```

For an upgrade, drain previous workers, retain the existing due column and add the two delivery columns. In that migration, backfill `delivery_key` for unresolved work using the **original** provider key and route. Reconcile ambiguous rows first. A new worker cannot reconstruct an absent pin from an earlier binary.

Export `worker.KeyBackfillSql` **from the original declarations**, before changing any route. Keep the generated SQL as a reviewed migration artifact. It selects the first eligible route even for leased rows, preserves existing pins and leaves scheduling metadata unchanged. Apply it after adding the columns and before starting the new worker.

```csharp
await using var backfill = database.CreateCommand(await File.ReadAllTextAsync("pin-original-keys.sql"));
backfill.Parameters.AddWithValue(partition);
await backfill.ExecuteNonQueryAsync(ct);
```

Never regenerate that migration from a replacement with changed selectors. The original declarations must describe all outstanding work. If the historical selectors or inputs are unknown, reconcile with the provider before enabling delivery.

### Inspecting a row

`await worker.InspectAsync(id, ct)` reads one row in the bound partition without claiming work or making a provider call. It returns null for a missing row. `Eligible` describes the current guards, independent of the lease. `Parked` means retries are suspended. `KeyMatches` compares the current selector against the outstanding pin and is null without both. A mismatch describes the current data. Consult the worker log for the original parking reason. Keys and payloads stay private.

Index the partition, due time and entity id in that order. For mostly completed workloads consider a partial index restricted to outstanding work. Check the plan against representative data and ensure the predicate covers every bound route.
