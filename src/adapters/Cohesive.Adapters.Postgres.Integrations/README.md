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
