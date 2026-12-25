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
- Use a provider that deduplicates concurrent submissions and retains dispositions for the entire retry horizon. Set a finite client timeout and size the lease for normal latency. Network failures, unexpected HTTP statuses and invalid JSON leave work pending. The worker logs and retries them after lease expiry. Throw `JsonException` for unknown responses. Unexpected row errors trigger a fenced attempt to park the owned intent at infinity. Manual calls propagate the error. Monitor pending age and intervene on persistent failures.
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
- Selectors name direct mapped fields. The first eligible request in declaration order wins for each due row. Bind each [portable request effect](../../Cohesive.Integrations/README.md#entity-request-effects) to its exact provider contract. The claim query uses the same field tests as offline inspection. Equality labels for enum or text fields must contain only ASCII letters, digits or underscores. The full transition runs under lock with the actual receipt. Supply a trusted worker identity through `context` when required.
- Each pass claims up to `Parallelism` rows (default 32) in the specified partition, skipping locked rows. Startup and the first manual pass validate mapped columns, scheduling metadata and partition plus identity uniqueness. A partition can be empty.
- The first claim pins the provider key before HTTP. A changed selector or stored key that disagrees with the pin parks the row before lookup. By default a successful transition must retain the exact receipt and key. A decision can explicitly consume its key as described below. That same transaction clears the pin and resets the schedule so the next step can run immediately.
- Lookup precedes submission for providers with a lookup route. POST-only bindings repeat the original submission. Set only `RequestTimeout` for automatic scheduling. Its default is one second across lookup and submission. The default `RetryAfter` is the greater of two seconds and `RequestTimeout + 250 ms`. A two-second timeout gives a 2.25-second lease. An explicit lease must leave at least 250 ms for recording. Remove both lease overrides when increasing the timeout or raise both to cover it. Allow additional time for database latency. The first two claims use the base lease. Further claims double it up to 32 times the base. Set `MaximumRetryDelay` to cap the delay further, or set it equal to `RetryAfter` for a fixed lease. A smaller cap fails registration. This limits time to eligibility, not end-to-end latency. Attempts persist across restarts.
- `RunOnceAsync` counts claims. Use `RunBatchAsync` to distinguish recorded, deferred, parked and superseded work. Invalid rows are parked with `next_attempt = 'infinity'`. After reconciliation, reset both the due time and the attempt count as shown below. Preserve the pin. Late replies and parking operations are fenced by the claim version.
- Keep input, obligation, provider and meaning stable. The pin starts at first claim and covers only the outstanding key. Retain pending rows. Providers must deduplicate concurrent attempts and retain results throughout recovery. A lease reduces overlap but cannot guarantee one HTTP request.

Startup configuration and schema errors prevent admission. A host with independent reads
can opt into `PostgresDeliveryOptions.RetryTransientStartup` for transient database failures.
The worker retries schema validation with capped backoff before its first claim, outside the
batch error handler. `IsSchemaValidated` records successful admission, not ongoing health.
Manual calls still report failures directly. See [partition startup](../Cohesive.Adapters.Postgres/README.md).
After startup, the hosted loop logs a failed scan and waits before trying again. An unexpected callback failure triggers a parking attempt for that row. If the parking write fails, the worker reports the claim as deferred and logs the failure. Inspect the database before intervening. The existing lease allows recovery if the write did not commit. Shutdown cancellation and fatal runtime errors propagate.

### Diagnosing parked rows

Workers log a structured `ParkReason` without provider keys or receipt contents. To keep that reason across restarts, add a nullable text column before setting `PostgresDeliveryOptions.PersistParkReason = true` on every worker for the table.

```sql
ALTER TABLE jobs ADD COLUMN IF NOT EXISTS delivery_park_reason text;
```

Read `(await worker.InspectAsync(id))?.ParkReason`. An `OutstandingKeyChanged` row disagreed with its pin before dispatch. A `CompletionKeyMismatch`, `ReceiptMismatch` or `DecisionMismatch` means the provider may have committed but the local transition failed its retention check. Reconcile before retrying. The fenced parking update writes the reason atomically. A fresh claim clears it. Inspection returns null for an unparked row, missing history or disabled persistence, and `Unknown` for an unfamiliar code. Existing tables need no change with the default options.

### Preparing storage

When the SDK owns the table schema, declare the scheduling columns alongside the entity mapping.
Use the same options for the worker and schema if you customize the due column or persist park reasons.

```csharp
bindings.Schema(PostgresSchemaInitialization.CreateIfMissing,
    schema => schema.Delivery(jobs, options));
```

This creates missing tables and validates the columns on reopen. Existing tables need a reviewed
migration. For example, the default settings require these columns alongside the mapped fields.

```sql
next_attempt timestamptz NOT NULL DEFAULT now(),
delivery_key text,
delivery_attempts integer NOT NULL DEFAULT 0
```

### Upgrading an existing worker

Suppose V1 selects `job.RenderKey` and V2 selects `job.NewRenderKey`. A provider may already have accepted a V1 request. Use the V1 routes **and their original order** for the export, even if the V2 worker will run the migration.

1. Check out V1. If its SDK predates export, update only the SDK in a temporary V1 checkout. Build the worker using the old declarations, mapping and route order. Export once without starting it.

   ```csharp
   await File.WriteAllTextAsync("pin-v1.sql", originalWorker.KeyBackfillSql, ct);
   ```

2. Review and keep `pin-v1.sql` with the V2 migration. Only the export build needs V1 code. The deployed V2 application needs the frozen SQL and its own routes. If the old selectors or provider inputs cannot be recovered, reconcile outstanding requests before proceeding.
3. Drain old workers and pause admissions. Keep the due column and add the two delivery columns. Apply the saved SQL once per partition before starting V2. Use the current export format, which returns one row with `missing_keys` and `pinned_rows`. Replace older uncounted exports from the same V1 source.

   ```csharp
   await using var backfill = database.CreateCommand(await File.ReadAllTextAsync("pin-v1.sql", ct));
   backfill.Parameters.AddWithValue(partition);
   if (await backfill.ExecuteScalarAsync(ct) is not 0L)
       throw new InvalidOperationException("Reconcile missing original keys before starting V2.");
   ```

The first matching route determines the key, including for leased work. A null or space-only selected key prevents **all** updates to that partition. Repair the original data and rerun the same migration. Success preserves existing pins, due times and attempts. If V2 selects a different key, the worker parks the claim before contacting the provider.

### Inspecting a row

`await worker.InspectAsync(id, ct)` reads one row in the bound partition without claiming work or making a provider call. It returns null for a missing row. `Eligible` describes the current guards, independent of the lease. `Parked` means retries are suspended. `KeyMatches` compares the current selector against the outstanding pin and is null without both. A mismatch describes the current data. Consult the worker log for the original parking reason. Keys and payloads stay private.

After confirming the original key and input with the provider, correct the underlying fault. Reset the backoff and make the row due in the same transaction as the repair. For example, for the studio table with its default due column, bind the partition, job identity and reconciled key. Require exactly one updated row. Keep `delivery_key` unchanged.

```sql
UPDATE studio_jobs
SET delivery_attempts = 0, next_attempt = now()
WHERE tenant = $1 AND job_id = $2
  AND delivery_key = $3 AND next_attempt = 'infinity';
```

A row without a known pin needs manual reconciliation before it can be requeued.

Index the partition, due time and entity id in that order. For mostly completed workloads consider a partial index restricted to outstanding work. Check the plan against representative data and ensure the predicate covers every bound route.

### Terminal decisions without a receipt

Use a decision effect when a provider declares one terminal failure alongside success.
For example, a renderer may decline a job. An empty reference alone cannot identify pending work.

```csharp
var effect = jobs.DecisionEffect(render,
    key: j => j.Key, input: j => new Input(j.Id), record: complete,
    retained: j => new Disposition(j.State, j.Reference));
routes.Bind(effect, provider, result => result switch
{
    ProviderDecision<Receipt, Refusal>.Accepted ok =>
        new Disposition(DecisionState.Accepted, ok.Receipt.Reference),
    ProviderDecision<Receipt, Refusal>.Rejected { Reason.Code: "declined" } =>
        new Disposition(DecisionState.Refused, ""),
    _ => throw new JsonException()
});
```

Guard the transition with a pending condition such as `j.State == DecisionState.Pending`.
PostgreSQL supports direct text labels consisting of ASCII letters, digits and underscores,
including string-serialized enums. All state guards determine eligibility. After applying
the transition the worker checks that the key is unchanged, the row left the pending state
and the retained projection equals the entire decision by value. Use a record with value
equality and validate provider fields in the projection. Unknown replies must never be
translated to a refusal. The same leases, lookup, key pinning and version fencing apply.

### Consuming an outstanding key

A repeatable operation may clear its outstanding key as part of the completion transition.
Use a fresh identity for the next operation, even after a refusal. For a renderer that replaces
a document reference, the provider returns only the new reference. The transition can also
require the original reference and the pinned key.

```csharp
var effect = jobs.DecisionEffect(render,
    key: j => j.Key, input: j => new Input(j.Reference), record: complete,
    consumed: (j, key, input) => new Resolution(key, input.Source, j.State, j.Reference));
var provider = render.BindIdempotentPost(client, "render", "refused",
    HttpStatusCode.UnprocessableEntity, new Refusal("declined"));
routes.Bind(effect, provider, (key, input, decision) => decision switch
{
    ProviderDecision<Receipt, Refusal>.Accepted ok =>
        new Resolution(key, input.Source, DecisionState.Accepted, ok.Receipt.Reference),
    ProviderDecision<Receipt, Refusal>.Rejected =>
        new Resolution(key, input.Source, DecisionState.Refused, input.Source),
    _ => throw new JsonException()
});
```

The key and typed input come from the versioned claim. Treat the input as immutable.
The worker fences late replies before applying the transition. Under the same lock it checks
that the key became the empty string, the pending guard no longer holds and the reconstructed
decision equals the projected one. Read outcome fields from the resulting entity. Use the
original key and input only for correlation. A mismatch rolls back completion and triggers
a fenced parking attempt. The reconstruction function is application code and is trusted
to represent persisted state accurately. The provider still needs to deduplicate submissions.

### Retaining provider selection

For a [provider catalog](../../Cohesive.Integrations/README.md#pin-a-destination-at-admission),
store the pinned identity on the entity at creation and call
`routes.Bind(effect, providers)`. The existing claim, migration and
completion fences compare the entire identity. A different destination
after a claim parks the row even if the original wire key is unchanged.
A missing binding also parks the row. Restore the original account before
releasing it. The worker never reads an admission default.

### Checkpointing provider refusals

Only workers binding a `RequestProviderFallback` require this additional
unmapped, nullable column. Apply the migration before starting those workers.

```sql
ALTER TABLE jobs ADD COLUMN IF NOT EXISTS delivery_fallback text;
```

The worker runs a specialized executor for the compiled Request-only Process.
The existing claim schedules one account at a time. A validated intermediate
refusal updates the checkpoint under the partition, row, pinned key and
post-claim `xmin` fence. It resets backoff and makes the row due immediately.
The next claim can reconcile the alternate even if the first account goes
offline. HTTP never holds a transaction open. Completion clears the checkpoint
and pin inside the fenced entity transition transaction.

`DeliveryBatch.Advanced` counts intermediate commits separately from
recorded terminal outcomes. `InspectAsync` exposes `HasFallbackCheckpoint`
without disclosing the key. An incompatible checkpoint parks the row before
any network attempt. Keep the checkpoint intact during repair. Stop older
workers before switching versions. Legacy null checkpoints resume at the
first account and require all earlier refusals to remain available.

### Checkpointing provider prices

For a mix of quoted and ordinary deliveries, use
`routes.Bind(effect, fallback, quotes, accepted, exhausted, noOffer)`.
Use `PinForQuotes` at admission for work requiring price comparison.
Declare the observation contract alongside the existing request.
Set the delivery request timeout above the shared quote window.
The same fenced progress column stores the chosen offers and any subsequent
refusals. No extra table or worker is needed. Keep retained provider bindings
available across upgrades. Protect stored prices like other business data.

### Durable provider limits

Create a `PostgresProviderSpendLedger` with the primary data source and await
`ledger.MigrateAsync(ct)` before starting delivery. Pass it to
[ProviderAdmission](../../Cohesive.Integrations/README.md#bound-priced-delivery-by-account).
The ledger serializes new charges against one current balance per resource.
It retains one debit per resource and wire key across periods and restarts.
No connection is held during provider I/O. A refusal credits only its own
period and can be replayed. Keep the debit table private and retain rows for
the entire retry horizon. There is no automatic pruning.

Quota and spend are shared through PostgreSQL. Concurrency is per admission
instance. If running several hosts, divide the concurrency budget among them
or use a single active host. This does not bound server work after a disconnect.
Deferred claims use the existing retry schedule. Set MaximumRetryDelay to a
bounded value at least as large as RetryAfter when prompt refill matters.
A stale clock cannot reopen an old period. An incompatible policy or changed
price raises an error and can park the affected delivery.

### Delivery preflight

Use `RequireAll` inside `DeliverFrom` when one worker owns every request in an integration.

```csharp
routes =>
{
    routes.RequireAll(studio);
    routes.Bind(render, renderProvider);
    routes.Bind(publish, publishProvider);
}
```

The integration's request contracts are independent of the route list. At worker construction the SDK checks the exact identity, revision and fingerprint of every required request. A missing route raises `delivery.missingHandler` with all missing contracts, even for an empty route list. Extra routes remain valid. This check runs on ordinary startup and during preflight without issuing requests.

This is per-worker coverage. When the model mixes providers, read-only requests or multiple workers, leave the requirement off or split the model by ownership. Unchecked subsets get the existing binding and duplicate checks only. Removing a request from the model itself removes its obligation.

Resolve each registered worker to validate its bindings. Duplicate receipt targets name both operations and the mapped column. Call `PostgresDeliveryWorker.ValidateSchemaAsync(ct)` to inspect the current catalog without starting delivery, claiming work or suppressing the normal startup check. See [CLI preflight](../../Cohesive.Sdk.Cli/README.md#check-an-application-before-startup).

## Resume a cursor feed

If the host stops after publishing a reading but before saving the page,
the next host must resume from the previous cursor. Install the ledger in
the destination database before starting workers.

```csharp
await PostgresIngestionLedger.MigrateAsync(database);
services.AddSingleton<IIngestionLedger>(new PostgresIngestionLedger(database));
```

Use `ledger: sp => sp.GetRequiredService<IIngestionLedger>()` in
[`AddCursorFeed`](../../Cohesive.Integrations/README.md#run-live-and-backfill-consumers).
Live and archive consumers can share the instance. Keep their flow names
distinct and their source, destination, partition and definition stable.

- Each committed advance appends one canonical document. The latest revision
  is the checkpoint. Looking up the publication ID returns the original
  receipt even after later advances. A terminal cursor suppresses further GETs.
- A short PostgreSQL transaction serializes advances per address, including
  the first insert. Read from the primary. Preserve all receipts. There is no
  automatic pruning. Invalid evidence or a database error stops processing.
  If commit confirmation is lost, read the checkpoint again or reconcile the
  exact proposal. Never infer a rollback from a broken connection.
- Keep one source owner per address. The lock protects the ledger only.
  Publication precedes progress in a separate commit. Deduplicate each
  record at the destination, including the committed prefix of a partial
  page. The feed sends no separate remote acknowledgement.

### Durable record issues

With a primary `NpgsqlDataSource` registered, add persistence once.
The host resolves both stores from DI and preserves explicit registrations.

```csharp
services.AddPostgresIngestion();
services.AddCohesiveAuthorization().AddPolicy("readings.review",
    p => p.RequireAuthenticatedUser().RequireClaim("role", "operator"));
// Declare the feeds and build the app.
await app.Services.MigratePostgresIngestionAsync();
app.UseAuthentication();
app.UseAuthorization();
app.MapIngestionIssues();
```

Run the migration with a privileged connection before starting consumers.
Use the application's authentication scheme for the named review policy.
The runtime requires SELECT, INSERT and UPDATE on
`public.cohesive_ingestion_issues`.

[Record isolation](../../Cohesive.Integrations/README.md#isolate-identifiable-input-errors)
retains the first reason and a terminal resolution flag per consumer,
record ID and revision. Use `FindAsync` with an `IngestionIssueKey` after
checking reader access. No raw payload is retained. Every valid record
attempts a conditional update, including those without an issue. Invalid
repeats check the prior receipt. Preserve the table across worker replacement.

A [cursor command migration](../../Cohesive.Integrations/README.md#change-the-command-behind-a-cursor-feed)
uses the ordinary ledger transaction and receipt lock. No table rewrite or
receipt deletion is required. The extra revision records metadata only.

### Read coverage without polling

`AddPostgresIngestion()` also supplies an `ICursorCoverageReader` for
[bounded source manifests](../../Cohesive.Integrations/README.md#inspect-coverage-of-a-cursor-feed).
With both standard stores on one data source it reads the validated
latest receipt and performs at most one batched issue query in a
repeatable-read transaction. The query joins exact record and revision
pairs within the full consumer scope. The snapshot covers those stored
facts. It cannot make publication, issue resolution and page advancement
one commit. Prepare both tables before serving reports.

A custom reader registration takes precedence. With separate data sources
or custom stores the default uses their point reads. A caller requiring a
consistent snapshot across such stores must provide an appropriate reader.

## Deliver committed entity events to a webhook

Declare an event once and use the same handle for emission and subscription.
The command below emits with `.Emit(recorded.Contract, ...)`. The subscription checks that the command declares the event,
then consumes that contract across all commands on the bound entity.

```csharp
using Cohesive.Integrations.Authoring;
using Cohesive.Adapters.Postgres.Integrations;

var webhook = change.Subscribe("meter-readings", recorded)
    .ToWebhook(destination, (eventId, reading) => new { eventId, reading.Delta });

services.AddPostgresWebhook(webhook, sp => sp.GetRequiredService<PostgresCommandStore>());
```

Supply the same prepared direct-command store that commits the state and outbox.
The equivalent non-HTTP binding is `store.SubscribeAsync(subscription, deliver, cancellationToken)`.
By default a consumer starts at the first retained commit and resumes by name and subject.
Each active consumer uses one dedicated PostgreSQL session for an advisory lock and
cursor writes. Use session-affine PostgreSQL connections. A competing reader fails
at startup even in a different process. Different subjects can deliver concurrently.
Other revisions are skipped. A matching revision with incompatible contract evidence stops the reader.

Use a trusted, configured destination. Delivery sends JSON with the emission ID as
`Idempotency-Key`. It follows no redirects. The default deadline is two seconds and
only HTTP 204 acknowledges a delivery. Both are configurable in `ToWebhook`.
A failed attempt leaves the entire commit pending for retry, including earlier acknowledged
events in that commit. Keep projections deterministic across deployments and deduplicate
at the receiver. A persistently unacknowledged event blocks later commits for that subject.

### Rebuild from retained facts

Use the typed event handle for an internal projection. The store reads the original
emission IDs and facts in commit order. A read does not register a subscriber, send
webhooks, or read or advance delivery checkpoints.

```csharp
var snapshot = await store.ReadHistoryAsync(recorded)
    .Select(e => new { EventId = e.Id.Value, e.Fact.Start, e.Fact.Delta })
    .ToListAsync(cancellationToken);
```

Pass an existing subscription to reuse its exact contract, exclusive `After` position
and `Where` filters. Its name can belong to a running worker.

```csharp
await foreach (var (id, fact) in store.ReadHistoryAsync(readings, cancellationToken))
    await staging.AddAsync(id, fact, cancellationToken);
```

Authorize the read in the application. Each enumeration captures a finite upper
bound before reading its first page. Later commits become visible on the next
enumeration. The reader releases the database connection between pages and checks
the same authority, partition, integrity and payload constraints as live delivery.
This relies on the command store's ordered, append-only log. Keep the required
history available throughout the read. It covers retained direct-command emissions
only. Use a bounded list or stage larger builds privately and replace the visible
snapshot only after successful enumeration.

### Start after an authorized event

```csharp
var readings = change.Subscribe("meter-export", recorded)
    .After(new EmissionId(authorizedEventId))
    .Where(reading => reading.Delta > 0);
```

Authorize the requested interval in the application before binding the reader.
Use the original event ID from `Cohesive.Execution.EmissionId`. The position
is exclusive across this source. Delivery includes later events in the same
commit and continues with live commits. The boundary itself need not satisfy
the predicate. Either order of `After` and `Where` has the same meaning.
Only the reader interprets position. `TryRead` on an isolated envelope checks
its contract and filter.

The PostgreSQL reader looks up the indexed emission on each start, verifies
the retained commit, authority, partition and exact event contract, then
pins the position to the consumer name. Missing or mismatched events fail
startup before delivery. Keep the boundary retained for the reader's lifetime.
Per-subject acknowledgements resume beyond the boundary without initializing
a cursor for every earlier subject. Changing, adding or removing the position
on an already bound consumer requires a new consumer identity. Consumers
without a position keep their existing binding.

### Filter on the committed fact

```csharp
var increases = change.Subscribe("meter-increases", recorded)
    .Where(reading => reading.Delta > 0);
```

Each `Where` adds a portable predicate to a new subscription. Multiple predicates
must all match. The reader checks the recorded payload before projecting a webhook
or invoking a typed handler. It never fetches current entity state. Excluded events
advance the cursor without a delivery. A decoding or evaluation error leaves the
commit pending. Unsupported expressions fail during declaration.

The consumer binding includes the filter fingerprint. Changing or removing a filter
requires a new consumer name and replays retained history. Unfiltered subscriptions
keep their existing binding identity.

### Change a live recipient set and retire earlier rules

Use one stable policy name and event contract across deployments. Declare only
the current targets, including an empty set to stop new deliveries and drain old ones.

```csharp
var readings = new WebhookPolicy<Meter, Recorded>("reading-alerts", recorded,
    [(change.Subscribe("desk", recorded).Where(e => e.Delta > 1), destination)]);
var predicted = readings.Recipients(proposal);
services.AddPostgresWebhookPolicy(readings, sp => sp.GetRequiredService<PostgresCommandStore>(),
    (eventId, reading) => new { eventId, reading.Delta });
```

The first activation starts after the current head. Each different set of names,
portable filters or destination URLs opens a new interval under the same gate
as appends. Declaration order is immaterial. Reverting to a previous set after
a change opens another interval. One host owns the policy, so stop the previous
owner before starting its replacement. Treat startup configuration as authoritative.
Use a dedicated policy name, and drain any pre-existing standalone subscriptions
separately before switching.

Delivery stays ordered per recipient and subject across intervals. A crash can
repeat an uncheckpointed send with the original emission ID. The old filter
and destination stay in trusted storage until all commits through the cutover
have cleared. An unavailable destination can keep an earlier interval pending.
Keep the webhook body projection deterministic and stable across deployments.
Policies use JSON POST, a two-second deadline and HTTP 204 acknowledgement.
Use non-secret destinations without query strings. Signing and targeted replay
remain features of standalone webhook bindings.

After startup, `await store.ReadPolicyVersionsAsync("reading-alerts")` returns
the retained intervals in order. Only the active revision has a null upper
bound. Draining removes old configurations and keeps delivery watermarks.
With validate-only schema initialization provision the store's `_policies`
table with non-null `subscriber text`, `revision bigint`, `start_after bigint`,
`snapshot text` and primary key `(subscriber, revision)`.

### Consumer identity and failure handling

The first reader reserves the consumer name in `<prefix>_subscribers`. A binding
digest covers the authority, partition, entity, exact event contract and, for
webhooks, the absolute URL and acknowledgement status. The destination itself is
not stored there. Raw handlers, typed handlers and webhooks cannot exchange a
cursor. Projection code and manual callbacks have no portable fingerprint. Keep
their semantics stable. A new name starts from retained history and can replay effects.

Drain earlier readers before upgrading. Older versions do not participate in
the lease. With `CreateIfMissing`, opening the store adds the binding table without
resetting existing positions. With `ValidateOnly`, provision it first with
`subscriber text PRIMARY KEY, binding text NOT NULL`. Legacy positions have no
contract evidence. Verify the original destination and event before the first upgraded
reader binds the name.

The hosted reader waits for ownership before reporting startup. Transient database
errors log a warning and retry after one second from durable progress. A permanent
fault after binding logs the subscriber and failure code and stops that reader.
Fix the fault and restart the reader with the same binding. Manual subscriptions
propagate errors to their callers. The lock protects checkpoint writes but cannot
recall an HTTP request already sent during a disconnect.

### Authenticate a webhook

Bind each recipient's credential at startup. A signed binding uses the same subscription and cursor on a drained restart, including when the key changes.

```csharp
var signed = command.Subscribe(consumer, fact)
    .ToWebhook(destination, (id, value) => new { eventId = id, value })
    .SignWith(new WebhookSigningKey(keyId, Convert.FromBase64String(secret)));
services.AddPostgresWebhook(signed, sp => sp.GetRequiredService<PostgresCommandStore>());
```

The sender sets `X-Webhook-Key-Id` and `X-Webhook-Signature` (v1= followed by lowercase hexadecimal HMAC-SHA256 over the exact body). Use a distinct random 32-byte key per destination. The receiver should verify the original bytes with its own active key, compare the signed event ID with Idempotency-Key and deduplicate before acknowledging. Headers and delivery time are outside the signed body.

The credential belongs to the host. Keep secrets out of projections and consumer names. Drain old readers before changing keys and require the configured credential on every replica. Unsigned bindings remain available for existing deployments. Cursor ownership does not enforce a signing policy or synchronize rolling updates.

### Retained attempts and targeted redelivery

For an operator who needs to resend a previously acknowledged notification, bind one history per deployment and give each recipient a stable ID. Use the same recipient across distinct event subscriptions. One event can have only one route to a given recipient.

```csharp
services.AddSingleton(sp => new PostgresWebhookHistory(sp.GetRequiredService<NpgsqlDataSource>()));
services.AddPostgresWebhook(signed, sp => sp.GetRequiredService<PostgresCommandStore>(),
    historyRecipient: "dispatch");
```

Resolve the singleton and call `await history.InitializeAsync(ct)` before starting the host. After startup, authorize the operator and the recipient before calling `ReadAsync(recipient, emissionId, ct)` or `RedeliverAsync(recipient, emissionId, ct)`. Only a currently registered route with the original binding and an automatic acknowledgement can resend. A manual operation makes one attempt with the original bytes, original identity and current credential, independently of the automatic cursor. A failed manual attempt requires a new operator request.

The journal commits intent before HTTP and outcome after HTTP. Unknown means either step of dispatch or reply recording could have been interrupted. The receiver must still deduplicate by emission ID. Retention begins when enabled. This facility keeps exact payloads and all attempts indefinitely, so restrict access to the schema and plan retention before deployment. It stores no signing keys. Use a separate journal schema for each deployment and remove access when retiring a subscription.

## Activate an atomic Process from an event

A live subscription can admit a durable work item after the source transaction
commits. Use an atomic Process returning true for an admitted item or an exact
replay, and false when admission should retry.

```csharp
var reaction = change.Subscribe("start-export")
    .Where(f => f.IsReady)
    .Start(exports.Open, routing, static (id, fact, rules) =>
        new ExportRequest(id.Value, fact.Id, rules[fact.Region]));

services.AddPostgresProcessSubscription(reaction,
    sp => sp.GetRequiredService<PostgresCommandStore>(),
    sp => sp.GetRequiredService<PreparedAtomicProcess<ExportRequest, bool>>());
```

The simpler overload accepts just the Process model and a projection of
`(id, fact)`. Prepare the exact model for the source authority and partition
with its own resource grant. Each call receives a new worker context. The
producer's identity confers no permission. Use the original emission ID as
the target's deduplication key and compare retained intent before accepting
a replay. Multiple subscriptions to the same target need distinct key scopes.

The first activation begins at the live head. Historical `After` boundaries
are rejected. The consumer name pins the source filter and target definition.
Routing settings are versioned under the outbox append lock, just like live
webhook destinations. Supply immutable JSON-round-trippable, non-secret data
and keep the projector deterministic across releases. Changing captured
variables in a lambda is outside that guarantee. Old settings are retained
until all earlier admissions clear. Inspect via `ReadPolicyVersionsAsync`.

Delivery is at least once, in source order per subject. The target commits
separately from the producer and cursor. A crash can repeat the invocation.
A false return still commits an atomic Process, so decide to defer before
writing. Unhandled rejections or permanent errors stop the reader and leave
progress pending for operator recovery. Keep external effects outside the
atomic transaction, for example by binding request effects to the admitted
entity. This binding does not drive long-running Process continuations.

### Durable request reactions

Use `Subscribe(name).StartDurable(process, requests, settings, project)` and
`services.AddPostgresDurableProcessSubscription(reaction, sp => store)` for a
sequence of recoverable external requests. Use the existing atomic subscription
when the entire target is one local admission. Each durable reaction starts at
the live boundary. Settings are retained as non-secret JSON per publication
interval. The read-only projector may run more than once before admission.
The winner's input is persisted before any external dispatch. The source
cursor advances on semantic completion or failure, including a handled refusal.
An unresolved operation keeps that subject pending.

Bind each declared integration request with `DurableProcessRequests.Bind`,
a lookup-capable JSON transport and an explicit refusal predicate. The resulting
protocols and `requests.Bindings` feed ordinary `process.Scope` and `scope.Effect`.
The provider must deduplicate by emission ID plus a hyphen and local request
name, retain results across restarts, and report authoritative lookup misses.
Use a separate provider key namespace for independent consumers. Keep provider
bindings and key semantics stable across host replacements. A Process cannot
reuse an operation on the same path. Only sequential, continue-attempt
request graphs with choices, matches and terminal results are supported.

The PostgreSQL store retains native checkpoints and a latest-admission index
in `cohesive.subscription_process_heads`. Provision both using CreateIfMissing
before switching to ValidateOnly. Keep checkpoint history while the source
can replay. Resolve `PostgresProcessMonitor<TInput,TResult>` keyed by subscriber
name and call `ReadAsync(context, subject)` behind application authorization.
It exposes the original input, current pending request contract and terminal
outcome. Project only safe fields to clients.

### Shared JSON operations and required inputs

In an `IntegrationModel`, declare a group when operations share a request,
response mapping, lookup path and recovery policy. Use one protocol per
operation in the Process and call `Bind()` after all declarations.

```csharp
var api = DurableJson<Adjustment, Reply, Adjustment>(
    client, "receipts", (input, reply) => input with { Token = reply.Token },
    refused: r => r.Token == "Denied", retainFor: TimeSpan.FromDays(1));
Hold = api.Operation("hold", r => !string.IsNullOrWhiteSpace(r.Token));
Commit = api.Operation("commit", r => r.Token == "Committed", path: "v2/commit");
Undo = api.Operation("undo", r => r.Token == "Undone");
Requests = api.Bind();
```

Refusal is checked first on submission and lookup. Unexpected replies cannot
authorize success or compensation. Each operation retains its name as the
provider key suffix, even with a path override. The shared profile uses
`receipt` and `refused` as terminal identities. Set `failure` to preserve
a different refusal name. Providers with other protocol shapes can still
use explicit `Request` and `DurableProcessRequests.Bind` declarations.

```csharp
var reaction = changed.Subscribe("adjustment").StartDurable(
    process, gateway.Requests, rates,
    required: domain.Accounts, key: fact => fact.AccountId,
    input: (_, fact, account, pinned) =>
        new Adjustment(account.Id, fact.Amount, pinned[account.Region], ""));
services.AddPostgresDurableProcessSubscription(reaction, _ => storage.Publications(changed));
```

The publication's exact persistence registration owns both mappings and
supplies the partition. A standalone command store or unregistered entity
fails at binding. A missing row leaves that subject pending. The key
selector and projection must be pure. A read observes admission-time state
and is not atomic with either publication or Process initialization. Put
event-time values in the event itself. After a start commits, replacement
workers never re-read the row. The application remains responsible for
access policy and keeping projection semantics stable for pending events.

### Withdraw a pending reaction

After authorizing the caller, use the keyed monitor's
`CancelIfPendingAsync(context, subject, eventId, reserve.Request, actor, policyEvidence)`.
The subscription checks the current subject and exact emission. The native runtime
checks the observed request under the worker lease. A later step cannot be cancelled
by the earlier request. The worker settles the outstanding outcome, unwinds confirmed
receipts and acknowledges a cancelled terminal. Keep the original event ID on retry.
A changed Process definition requires a distinct deployment or a drained migration.

### Reserve the subject at publication

A monitor can still report the previous success between a new source commit
and the reader's first durable start. For a move that must exclude another
move during this interval, use the same declaration on both sides.

```csharp
var policy = Reaction.Exclusive(routes,
    (Move move, Route r) => move.Account == r.Account && move.To == r.Destination,
    releaseOn: "Transferred");
var transfer = moves.Subscribe("stock-transfer").StartDurable(process, gateway.Requests,
    admission: policy, input: (id, move, route) => new Transfer(move.OrderId, route.Provider));

bindings.PublishChanges(orders, moves, "local", required: transfer);
services.AddPostgresDurableProcessSubscription(transfer, _ => storage.Publications(moves));
var assign = storage.PrepareAtomic(moves.Transition, edit => edit.Id,
    new("shop", "local"), authorize, TimeSpan.FromSeconds(5));
```

The last line derives a regular Process through `ServiceMutation.Apply`.
The PostgreSQL binding locks and authorizes the mapped subject. A change
passing the event filter must match a route. The adapter then inserts
its emission ID under the subscription authority and publishing
subject. The claim, source write and outbox entry commit together.
`IsAdmissionRejected` means the entire command rolled back. A missing row
sets `IsSubjectMissing`. Owner-only edits that emit nothing need no claim.

The committed outbox entry is the durable intent. Process initialization,
any declared input read and provider calls still happen asynchronously.
The worker resolves the event against the retained route table for its
publication interval. The binding pins the symbolic join and release result.
Changing route data creates a new edition. Quiesce the old publishers before
rotating settings. A different join requires migration. Use event fields
for values needed at publication time. The worker releases only the matching
emission after
durable completion with the configured value, before acknowledging the
event. Failure, cancellation and other outcomes retain the claim for
explicit intervention. Recovery can repeat a release safely.

This profile supports one required reaction on a single publishing
transition per event and partition. Initialize its reader before accepting
writes. The release value participates in the consumer binding fingerprint.
Start with a new subscription before the first event. To upgrade an existing
consumer, quiesce writers, drain or reconcile outstanding work and provision
a new subscription identity. There is no automatic import of old claims.
All publishers must use the same registration. Raw writes bypass this policy.

### Select one provider for a required reaction

Use a named channel from the final transition and a finite provider catalog.
The same policy explains a proposed event and compiles the admission table.

```csharp
var moves = assignment.Channel<SiteChanged>("site-changes");
var routing = new ProviderRouting<SiteChanged>(e => e.Account, e => e.To,
    profiles: [new("buyer", ["cold"], "express")],
    pools: [new("east", [new("standard", ["cold"], "stock"), new("express", [], "stock")])]);
var transfer = moves.Subscribe("stock-transfer").StartDurable(process, gateway.Requests,
    admission: routing.Exclusive(releaseOn: "Transferred"),
    input: (id, move, route) => new Transfer(move.OrderId, route.Provider));
bindings.UsePostgresOutbox(orders, moves, "local", required: transfer);
services.AddPostgresDurableProcessSubscription(transfer, _ => storage.Publications(moves));
```

For a buyer moving east, `routing.Choose(proposal.Fact)` reports that
express lacks cold service. The first eligible account in pool order wins
unless an eligible preferred provider exists. Missing keys or no winner
deny the transfer. Compilation visits every profile and pool pair once
and retains the winners. Use explicit sparse `Reaction.Exclusive` rows for
large sparse catalogs. Neither form retries a different account after an
uncertain request. The retained winner includes the connection name.
