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
- Use a provider that deduplicates concurrent submissions and retains dispositions for the entire retry horizon. Set a finite client timeout and size the lease for normal latency. Network failures, unexpected HTTP statuses and invalid JSON leave work pending. The worker logs and retries them after lease expiry. Throw `JsonException` for unknown responses. Other projection errors propagate. Monitor pending age and intervene on persistent failures.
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

- Store non-null text keys and receipts, using the empty string for a missing receipt. Keep a separate unmapped `next_attempt timestamptz NOT NULL DEFAULT now()` on the same table. Choose another column with `PostgresDeliveryOptions.DueColumn`. No extra intent table or admission call is needed.
- Selectors name direct mapped fields. The first eligible request in declaration order wins for each due row. Bind each [portable request effect](../../Cohesive.Integrations/README.md#entity-request-effects) to its exact provider contract. The claim query uses the same field tests as offline inspection. The full transition runs under lock with the actual receipt. Supply a trusted worker identity through `context` when required.
- Each pass claims up to `Parallelism` rows (default 32) in the specified partition, skipping locked rows. The claim advances only the due time. It commits before HTTP. Choose `RetryAfter` to cover lookup, submission and receipt recording. A second step can run when the row is due again. `RunOnceAsync` counts claims, including deferred attempts.
- Lookup precedes submission. Network errors, timeouts and invalid responses leave work pending. A replacement reuses the stored key. The worker checks the claim's row version under lock before applying the transition. A superseded reply is ignored. Failure to retain the exact key and receipt rolls the transition back and raises an error.
- The application must keep each request's key, input, provider and meaning stable across retries and upgrades. Retain pending rows. The provider must deduplicate concurrent attempts and retain results throughout recovery. These guarantees allow repeated delivery attempts. They do not make HTTP atomic with PostgreSQL.
