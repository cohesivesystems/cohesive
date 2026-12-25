# Cohesive.Integrations

This experimental block declares bounded ingestion flows and lowers it to canonical
Cohesive.Processes. It is a composition compiler, not an ingestion service or a new execution runtime.
It does **not yet qualify a physical realization**. Do not interpret successful lowering as evidence
that an adapter can atomically publish data and coverage or safely retry an external operation.
Successful lowering emits `integrations.ingestion.realization.unqualified` as a structured warning;
`IsValid` means the declaration can be lowered, not that it is production-ready.

## The declaration

```csharp
// Exact RequestContractReferences resolved from an InteractionContractCatalog.
var definition = new IngestionDefinition(
    Acquire: acquireRequest,
    Publish: publishRequest,
    Settle: settleRequest);
var document = IngestionDefinitionDocuments.Create(
    new("ingestion/prices-to-research-repository"),
    new("revision/1"),
    definition,
    provenance);
var validation = IngestionDefinitionDocuments.TryLower(document, contracts, out var process);
```

The document identity names a stable source-to-destination application binding. Different consumers
or independently advancing destinations need distinct identities. Its revision and fingerprint pin the
meaning of the flow; changing a definition must not silently reset or reuse an incompatible ledger.
Exact Request references pin each operation's identity, revision, and fingerprint.

| Operation | Successful result means | Responsibility of its contract and implementation |
| --- | --- | --- |
| Acquire | One bounded, complete unit of work is available for application | Carry source identity, selected range or opaque continuation, stable work identity, completeness evidence, replayable input or retained artifact references, and eventual settlement information. |
| Publish | Destination effects, application coverage, and original operation evidence have been accepted together | Validate and normalize domain input, enforce scope/order/CAS rules, and retain a receipt for exact retry reconciliation. An existing domain publication operation can implement this boundary. |
| Settle | The source obligation is settled after publication | Acknowledge the source where applicable, or return a declared successful no-op for a pull API with no acknowledgment protocol. Repeating settlement must be safe within the declared recovery horizon. |

Request schemas own application payloads. The ledger contracts below own only progress and receipt metadata. The
successful result **schema and schema revision** must equal the next Request's input schema.
A shape-compatible revision is insufficient; mappings must be explicit inside an operation or its
application Process. Each operation declares exactly one successful result. All other declared terminal
outcomes stop the flow. The graph returns `true` on completion and fails with `false` on a terminal
failure; that Boolean is completion status, never rollback evidence. Detailed outcome bindings and
publication receipts remain part of Process state/evidence and the operation's receipt store.

The compiler requires stable retry identity, ambiguity reconciliation, and reuse of duplicate outcomes
from every Request. These are **requirements on implementations**. It does not invent an exactly-once
guarantee, deduplication retention, completeness evidence, or a source snapshot. In particular, absence
of a receipt under weak visibility is not evidence that publication failed. Unknown publication must
remain unresolved/reconciling; an adapter must not convert it into a terminal rejection or authorize a
fresh differently identified publication.

## Existing authorities

- Core execution documents own persistence, canonical serialization, revisions, fingerprints, and provenance.
- Core Request contracts own payload schemas, response outcomes, and recovery obligations.
- Processes owns durable boundaries, continuation, request identity, dispatch, reply correlation, and recovery.
- The domain publication operation owns destination invariants and application coverage.
- Storage and its adapters own physical commit validation, native boundaries, receipts, and reconciliation.

Atomic-profile lowering produces three existing Request nodes and up to two terminal nodes. It performs no I/O. The derived
Process retains the exact source document reference and maps each Request node to its ingestion role.
Its size is linear in the declared terminal outcomes; no new runtime worker, scheduler, serializer,
transaction manager, or ambient dependency is introduced. Unsupported semantic extensions are rejected.

Direct immutable declarations plus the shared JSON envelope are the initial authoring surface. Agents
can persist, inspect, revise, diff, lower, and validate these documents through the same APIs as humans.
An expression/fluent projection can follow concrete domain uses; it must lower to this authority and
cannot retain executable closures. There is no AI dependency at runtime.

## Deliberate limits and next proof

The original atomic profile is restricted to **atomic publication followed by settlement**. The
separate-ledger profile below models an additional ledger commit. Neither profile models source
acknowledgment before application, fan-out, compensation, long-running
transactions, or automatic loops over pages. It also does not select the next missing range: an
application/source contract selects bounded work from ledger evidence. Range and opaque cursor inputs
pass unchanged through the same composition; their distinct ordering, completeness, expiry, overlap,
and revision semantics remain source-owned. The tests' string payloads are a transport-level example,
not an implementation of those semantics.

The next COH-107 slice must bind a concrete domain publication boundary and qualify target capabilities
and recovery evidence before execution is advertised as ingestion-ready. That includes atomic placement,
scoped idempotency, retention horizons, exact-operation receipts, source completeness, safe advancement,
and unknown-outcome handling. The existing Storage executor cannot automatically enlist arbitrary
pre-existing application tables. Preserve an existing safe domain transaction until an explicit mapping
has been demonstrated. A real bounded provider command can ship independently of this compiler.

COH-108 tracks the recoverable **separate-store** protocol and native crash matrix. The reference contract below begins that work. Physical guarantees require
an explicit realization; they cannot be obtained by weakening this atomic profile or retrying an upsert
that might overwrite newer destination data. Broker-specific adapters and broad Integrations features
remain later work.

## Verification

`Cohesive.Tests/Integrations/IngestionDefinitionTests.cs` exercises canonical reopening and deterministic
lowering, exact schema revisions and contract fingerprints, missing contracts, recovery requirements,
and the existing Process reference interpreter. It verifies request payload propagation, stable
re-evaluation identities, post-publication settlement, and stopping on each stage's failure. It does
not claim database crash recovery or actual external-effect deduplication; those need adapter proofs.

## Separate ingestion ledger profile

A flow may now declare `AdvanceLedger` as an additional exact Request:

```csharp
var definition = new IngestionDefinition(
    Acquire: acquireRequest,
    Publish: publishRequest,
    Settle: settleRequest,
    AdvanceLedger: advanceLedgerRequest);
```

This produces `integration.ingestion.separate-ledger.v1`, lowered through the same compiler to
**acquire → publish → advanceLedger → settle**. The existing atomic kind and its three-step wire remain
unchanged when the optional field is absent. Reinterpreting an old document as a different protocol is
rejected; reauthor a separate definition revision for a deliberate migration. Exact adjacent result/input
contracts still have to match. Acquire owns retaining exact work, expected ledger revision and publication
identity before publication; Publish returns verified original sink evidence; AdvanceLedger commits
progress with its own receipt; Settle acts only after that success. Unknown effects remain unresolved
Requests, not declared terminal failures. A definite ledger conflict stops before source settlement;
it does not roll back sink data or automatically rebase the ledger.

### Ownership and persistence

`IngestionLedgerAddress` scopes progress by flow, source, destination and partition. Two consumers of
the same source and destination use distinct flow identities. Exact definition revision/fingerprint is
retained in the entry rather than made part of its address: a new semantic revision cannot silently
create an empty ledger and restart ingestion. Position and expected revision are captured during work
selection and must not be refreshed because an acknowledgment was lost.

- `IngestionCursorPosition` retains an exact opaque next token, its source format/revision and optional
 expiry. Null token explicitly means source exhaustion. No entry means no committed progress. Values
 are neither trimmed nor sorted; the source handles cycles, token validity, resumption and completeness.
- `IngestionDateRangePosition` records a half-open forward date window. Its exclusive end is the next
 forward boundary. Successive windows must abut; calendar coverage, confirmed gaps, source date-range
 conversion, overlap reads and historical backfill are not inferred. Use a separately scoped flow for
 a backfill. This first range representation uses dates, not arbitrary intraday timestamp windows.
- The sink retains acquired evidence, domain coverage and original publication receipts. The ingestion
 ledger records source progress. The Process owns outstanding work and recovery. These contracts do
 not require separate physical databases.

`IngestionLedgerAdvance` is immutable control data, not a second envelope for application payloads.
It binds the ledger address, exact flow definition, original expected revision, next position and
`IngestionPublicationReceipt`. A receipt declares the original publication identity, prepared-content
fingerprint and receipt locator. The publisher owns the fingerprint algorithm and the receipt's native
representation. Trusted adapters must verify this binding and scope before calling the ledger. Merely
constructing this record does not prove that any sink committed; unknown outcomes cannot be promoted
to this evidence.

`IngestionLedgerDocuments` uses the existing execution document envelope, canonicalization, strict
projection, fingerprints and provenance. No serializer or patch system is added. Its document identity
encodes all four scope components independently; its revision identifies the publication. Persist the
original work/expected revision before sink dispatch, and the completed advancement document before
ledger dispatch. A publication handler's retained result can carry this document to the next Request.
Direct C# records are draft producers; `Create`/`TryRead` validate the materialized document. An expression
DSL is deliberately deferred because this surface currently consists only of immutable data.

### Reference contract and crash behavior

`IIngestionLedger` provides current progress observation and exact `AdvanceAsync`. Each advance must
commit the new entry **and an independent original-result receipt atomically**. `IngestionLedgerReduction`
owns the decision rules so adapters need not independently implement another replay/CAS algorithm:

1. Check the original receipt under `(ledger address, publication ID)` **before** inspecting current
  progress. Exact input returns that receipt, even after later work; different input is identity conflict.
2. Require the originally captured revision (zero means initial absence).
3. Require the pinned definition and supported position transition; no implicit migration, skipped date
  windows, cursor-format change or reset after source exhaustion.
4. Propose the next revision and original result. A physical interpreter must atomically persist both
  before exposing `Advanced`. It must never apply that result on `Replayed` or `Conflict`.

The reducer requires a definitive, atomic view. Weak visibility with an absent receipt is inconclusive:
return `Unknown` without treating it as a precondition conflict. The storage adapter must serialize the
read/evaluate/write boundary or supply equivalent native CAS/transaction semantics. Arbitrary constructor
values, current snapshots or an in-memory lock are not evidence of physical qualification.

| Interruption | Required recovery |
| --- | --- |
| After acquisition, before publication | Resume retained exact work and identity. |
| Sink committed, acknowledgment lost | Reconcile/retry the same sink operation; advance no ledger while unknown. |
| Sink confirmed, before ledger commit | Retry the exact retained advancement; do not republish with a new identity. |
| Ledger committed, acknowledgment lost | Recover the original ledger receipt before current revision checks. |
| Later work advances the ledger before an old retry | Return the old original receipt without regressing current progress. |
| Ledger conflict after publication | Preserve the sink result and stop; require explicit recovery/replanning, not compensation by default. |
| Source settlement interrupted | Retry its stable Request only after confirmed ledger success. |

`InMemoryIngestionLedger` is a thread-safe reference interpreter retaining receipts for its lifetime.
It is **not process-durable**, has no retention eviction, and must not be used as a production ledger.
Tests model both acknowledgment-loss boundaries and reference Process sequencing; native database
crash recovery is deferred to the next SQLite adoption slice. The per-advance cost includes canonical
projection/validation; it is intended for bounded acquisition units, not individual market ticks. Identity
fields are limited to 1024 UTF-8 bytes and cursor tokens to 16384. Retained receipt growth is explicit.

`IngestionRecoveryCapabilities.Validate` emits stable diagnostics for missing prepared input, unsafe
publication retry, non-atomic ledger/receipt writes, unsafe receipt visibility, and insufficient or unknown
input/sink/ledger retention horizons. It validates declared evidence for those obligations, not the
complete physical realization. Source completeness, settlement and native adapter conformance remain
required; successful lowering still emits `integrations.ingestion.realization.unqualified`.

Storage's generic commit executor can eventually realize a ledger transaction, but does not own source
position semantics or automatically enlist pre-existing domain tables. The next adoption step is an
explicit SQLite mapping and Process binding, preserving domain publication receipts and keeping
combined atomic sink/ledger transactions as a separate optional realization. Cosmos, generic UoW,
compensation, scheduling and native broker transports are outside this PR.

## Retained acquisition and prepared work (ITO-27, first extraction)

`IngestionWorkDocuments` defines `integration.ingestion.work.v1` in the existing canonical execution
container. It separates three immutable facts:

1. `IngestionAcquisitionRequest`: flow scope, original operation and attempt, exact flow and transformation
  references, source-selection content, original optional ledger revision, and selection observation.
2. `IngestionAcquisitionReceipt`: exact request reference, acquired content and receipt observation time.
3. `IngestionPreparedPublication`: exact acquisition and transformation references, authoritative sink
  input, proposed optional source position, and preparation observation.

`IngestionContentReference` binds an opaque locator, exact SHA-256, byte length and media type. `Describe`
does not store bytes. `Matches` checks exact bytes after resolution; it does not infer metadata, parse
payloads, fetch a locator, or establish source completeness. Descriptors are bounded, but adapters must
apply their own payload/manifest limits **before allocation**. Secrets and expiring signed URLs do not
belong in locators or retained requests. An acquired manifest must close over separately verified source
payloads; validating only the manifest does not validate its children.

`Create` / `TryRead` / `TryDeserialize` use the existing canonical serializer, fingerprint and structured
diagnostics. `ValidateChain` verifies exact lineage, chronology, the pinned transformation, and agreement
between the ledger expectation and proposed position. Its input is a retained prefix; a missing acquisition
receipt is **not** permission to reissue a possibly completed source operation. A source adapter must
reconcile ambiguous acquisition with the same identity or surface uncertainty. Once preparation is
retained, the host must reuse its exact bytes and skip acquisition and transformation. Fingerprints detect
inconsistent evidence, not malicious replacement of a whole trusted store; store ownership and write-once
admission remain physical obligations.

After a trusted sink handler confirms the original receipt, `CreateLedgerAdvance` binds its publication
identity and exact prepared-byte digest to the frozen request and proposed position. It invokes the existing
ledger document authority; no second CAS or receipt-before-revision algorithm is introduced. Inconclusive
publication cannot supply that receipt. Atomic-profile work has no separate ledger advancement. The
application's native atomic publication can still include its own domain coverage guard in prepared bytes.

This is the contract extraction, **not completion of ITO-27**. It adds no scheduler or parallel Process
state machine. Bounded inline write-once retention is available through `SqliteIngestionWorkStore`. Durable dispatch,
ambiguous acquisition reconciliation and application recovery parity still need the Ito conformance proof described in
[the extraction plan](../../docs/architecture/ingestion-acquisition-extraction.md). The existing unqualified
realization diagnostic remains in force. Records are draft producers; their persisted, validated documents
are the inspectable authority. A fluent projection is unnecessary for these data-only boundaries.

## Authoring contract properties and provider bindings

`Cohesive.Contracts` implements the structural property coordinates from the
[System Model §§3.5–3.5.1](https://app.notion.com/p/4098cf7881f981aeb90acf6750031641).
A `ContractPropertyDefinition` declares kind, overlapping predicate classifications,
exact domain predicate, structured scope, parameters and assumptions. A quantitative
bound can reference an application context describing its limit, units, measurement
interval and time basis. Property and context interpretation belongs to the declaring
language and its qualified interpreters.

`ContractProperty` supplies a role and an exact assertion reference. Requires, Provides,
Effects, Coeffects, Guarantees, Assumptions and Evidence reuse this one assertion model.
Property kinds use an open stable vocabulary. The built-in vocabulary includes temporal,
resource, authority, epistemic and data-integrity kinds. Classifications support Safety,
Liveness, Invariant, Aggregate and Hyperproperty. Invariants also declare Safety.

```csharp
var coverage = ContractPropertyDocuments.Declare(new("historical/accepted-coverage"), revision,
    new(Kind: ContractPropertyKinds.DataIntegrity,
        Classification: [ContractPredicateClassification.Safety, ContractPredicateClassification.Invariant],
        Predicate: coveragePredicate.Reference,
        Scope: new(["instrument/SPY"], "instrument/session-date", "publication-commit",
            interval.Reference, "exchange-session valid time"),
        Parameters: selection.Reference,
        Assumptions: assumptions.Reference), provenance);

var contract = new IngestionContract(ingestion.Reference,
    [new(ContractRole.Requires, coverage.Reference)]);
var source = contract.Bind(provider.Reference, resource: "tiingo/research-account",
    consumer: new("research/eod", "tiingo", "research/bars", "SPY"));
var binding = IngestionProviderBindingDocuments.DeclareBinding(
    new("research/spy"), revision, source, provenance);
```

`DeclarePredicate` materializes a domain-owned structural predicate. `DeclareContext`
materializes parameters, intervals, assumptions or bound annotations. `Declare` normalizes
subject and classification ordering and persists source maps through the shared execution
document envelope. Inspection resolves every exact reference and validates classification,
role and scope structure. Domain predicate evaluation, implication between differing
assertions, evidence admissibility and contract discharge require subsequent interpreters.

The provider profile's `Properties` uses the same `ContractProperty` references. The example
requires both accepted coverage and retained response bytes. Its acquisition handler offers
retained bytes. The publication Request owns the coverage obligation. The binding's inspected
properties retain these roles and the source predicate references for explanation and planning.

The consumer address scopes independent progress. The resource identifies the external
account and quota binding. Canonical documents carry all declared semantics across reopening.
Physical runtime qualification remains explicit in the ingestion inspection diagnostics.
This draft replaces the earlier coverage-specific binding schema; existing retained draft
bindings require their original interpreter or an explicit migration.

### Executable historical-data example

[HistoricalMarketDataExamples](../Cohesive.Examples/Integrations/HistoricalMarketDataExamples.cs)
authors a two-session SPY scope, the acquire/publish/ledger/settle Requests, the two properties,
and a Tiingo binding shared by independent consumers. It persists and reopens the entire
dependency closure, then inspects the exact property uses. The calendar, normalizer and
predicate declarations are illustrative domain fixtures. The example exercises structural
inspection and leaves predicate execution and physical qualification to domain interpreters.

```sh
dotnet test src/Cohesive.Examples/Cohesive.Examples.csproj \
 --filter FullyQualifiedName~HistoricalMarketDataExamples
```

### Fluent application authoring

`Cohesive.Integrations.Authoring.IntegrationModel<TSelection>` is the C# source surface.
An application subclasses it, declares typed Requests, properties and an ingestion interaction
in its constructor, and exposes the handles it wants callers to bind. The historical example's
`HistoricalMarketData` class demonstrates the full declaration without manually assembling
execution documents, reference catalogs or fingerprints.

```csharp
var model = new HistoricalMarketData();
var tiingo = model.Collect
    .Provider("tiingo-daily", operation: "GET /tiingo/daily/{symbol}/prices", medium: "HTTPS")
    .Provides(model.RetainedResponse);

var compiled = model.Collect.For(selection)
    .Use(tiingo)
    .WithAccount("tiingo/research-account")
    .ForConsumer(new("research/eod", "tiingo", "research/bars", "SPY"))
    .Compile();
```

Inside the model the composition is:

```csharp
Collect = Ingestion("collect")
    .Acquire(acquire).Publish(publish).AdvanceProgress(advance).Settle(settle)
    .Requires(AcceptedCoverage).Requires(RetainedResponse);
```

The base class owns source identity and lifecycle. Existing Request authoring, Contract property
documents, binding inspection and ingestion-to-Process lowering remain the semantic authorities.
`Compile()` returns the complete canonical document closure and structured diagnostics. Applications
should check `IsSuccessful` and inspect `Validation` before using its binding or Process.

The model is authored on one thread. `For(selection)` snapshots the selection and freezes all model
builders. Predicate and assumption values are snapshotted when declared. Provider and consumer
refinements return independent immutable source values. A frozen instance can be compiled repeatedly
or concurrently, with identical documents for identical inputs. Agents can inspect persisted documents,
compare exact references and fingerprints, and revise the C# source. A separate portable unbound
source projection or patch protocol is not implemented yet.

Conventions are deliberately small and explicit:

- Declaration identities are model-relative; semantic revision comes from the base constructor.
- Payload schema identities default to the CLR full name and model revision. `Payload<T>(id, revision)`
 supplies stable application-owned identities; the historical example uses these overrides.
- Selection-scoped property and provider identities incorporate the selection fingerprint. The full
 selection becomes property parameters, retaining calendar, normalizer and expected-session evidence.
- Direct and nested property selectors use the canonical JSON naming convention and `JsonPropertyName`.
 Selectors lower to field paths and resolved values; executable selector expressions are rejected.
- The current interval convenience supports `DateOnly` boundaries, with explicit end inclusion.
 `Boundary(request)` identifies that exact Request's successful result.
- The bounded Request profile observes late results, rejects stale results, escalates unresolved
 outcomes and does not declare timeout or cancellation outcomes. Stable retry identity, ambiguity
 reconciliation, duplicate disposition reuse and positive retention are explicit required choices.

`.Requires(...)` and `.Provides(...)` retain distinct contract roles. Account/provider choices and
naming conventions cannot remove requirements. This increment uses explicit provider selection;
hierarchical defaults and enforced selection policy resolution remain separate future work.

This first fluent surface supports the existing bounded ingestion profile. It performs structural
validation and preserves the physical-realization warning. Predicate evaluation, offer implication,
adapter execution and evidence qualification still require their owning interpreters. In particular,
`.Provides(...)` records a claim; it does not establish that the provider has satisfied it.

### Scope a property to one cursor page

For a selection with a stable site and a nullable continuation, declare the
request boundary and the input cursor on the property.

```csharp
var coverage = Property("coverage").Kind(ContractPropertyKinds.DataIntegrity).Invariant()
    .Predicate(new AccountForEachRecord()).Assume(new StableRevisions())
    .Scope(s => s.Subject(p => p.Site).KeyDomain("site/page").Boundary(publish)
        .Cursor(p => p.After, format: "partner/v1"));
var pages = Ingestion("pages").Acquire(read).Publish(publish).Settle(settle).Requires(coverage);
```

`Scope.Interval` references an `IntegrationCursorPage` context containing the
format and exact token before URL encoding. The default time basis is
`source cursor`. A null `After` selects the first page. Supply an opaque
nonempty token of at most 16,384 UTF-8 bytes for subsequent pages. Use a
stable subject even on the first page. A property accepts either a cursor
or a date interval. Tokens enter the canonical selection, so keep credentials
in connection configuration.

The selection describes requested work. A null token in a committed
`IngestionCursorPosition` still means exhaustion. For a live feed that
repeats its token on empty pages, retain the current position and poll later.
The source owns ordering, page completeness and overlap. Only advance after
durable publication. See [the executable binding tests](../Cohesive.Tests/Integrations/CursorPropertyTests.cs).

### Execute a live cursor feed

For an HTTP GET that returns an ordered JSON page and a next token, register
a worker with `Cohesive.Host.Services` and `Cohesive.Integrations.Authoring`.
Each registration owns an independent timer. Supply a configured client with
a base address and a writer that can safely accept the same record again.

```csharp
services.AddCursorIngestion(TimeSpan.FromSeconds(5), sp =>
{
    var usage = sp.GetRequiredService<UsageWriter>();
    return new HttpCursorIngestion<MeterPage, Reading>(
        new("readings", "site-a", "usage", "local"),
        sp.GetRequiredService<HttpClient>(), "/readings", "site/v1",
        records: page => page.Rows,
        nextCursor: page => page.Next,
        publish: usage.AcceptAsync,
        ledger: sp.GetRequiredService<IIngestionLedger>());
});
```

`Compile(after)` exposes the exact selection, property, provider binding and
lowered Process. The interpreter dispatches the declared acquire, publish,
advance and settle Requests. `PollAsync` executes one page. `RunAsync` polls
immediately and retries transient GET errors at the next tick. The first GET
omits the cursor. Subsequent requests encode the exact token in `?cursor=`.
An empty page repeating the token is idle. A nonempty page must move forward
to a different token. This live profile has no terminal page.

Publishers receive records in order by default. Set `maxConcurrency` above
one only for independent records. A completed callback confirms a committed
record or an idempotent replay. No progress is submitted until every callback
succeeds. A failed write can leave earlier records committed. The source must
support replay and the sink must deduplicate. Cancellation, invalid input,
publication failure and unconfirmed advances propagate to the host. A replacement
reads the ledger again. Settlement is local confirmation, with no remote ACK.

Use one active worker per address. Compare-and-swap protects progress only.
`InMemoryIngestionLedger` lasts for its instance lifetime. Retaining the
ledger across restarts requires a persistent implementation. The interpreter
does not persist its continuation, retained pages or per-record evidence.
The declaration's recovery and retention obligations still need separate
qualification before claiming durable execution. Use a new revision or flow
when changing the source or publication semantics. See the
[executable tests](../Cohesive.Tests/Integrations/HttpCursorIngestionTests.cs).

### Publish to a prepared atomic command

Use `Cohesive.Api.Execution.Services` to bind a background worker to a
prepared command. A scheduled job or queue consumer can call
`command.ExecuteAsync(trustedSource, reading, ct)` directly. Only the adapter
in `Cohesive.Host.Services` depends on the ingestion protocol.

```csharp
var command = recordReading.BindSource(
    executeAs: meterWorker,
    scopeKind: "tenant", capability: "reading.write", auditSource: "meter",
    operation: (Reading row) => row.Revision == 1 ? "record" : "correct",
    input: (site, row) => new RecordReading(site, row.Id, row.Revision, row.Value));

var feed = new HttpCursorIngestion<MeterPage, Reading>(
    new("readings", "site-a", "usage", "local"), client, "/readings", "site/v1",
    records: page => page.Rows, nextCursor: page => page.Next,
    publish: command.AsPublication(
        accept: [Status.Applied, Status.Replay], reject: [Status.Conflict]),
    ledger: ledger);
```

The host supplies the worker's fixed identity. Its explicit grant, scope,
partition and expiration are checked on every call. This binding does not
consult a membership directory. The ledger address supplies the audit actor
and the input's site. Keep both out of untrusted records. The SDK creates
a fresh operation context and change ID per attempt. Keep the same business
key across attempts and enforce resource ownership in the prepared command.

Classify each enum member once. The ingestion document carries the target
Process reference and sorted outcome names. Inspection requires the exact
Process document. A domain refusal or strict transition rejection takes
the failure branch and raises `IngestionRejectedException`. Earlier commits
can survive the failed page. Grant errors, execution faults and cancellation
propagate separately. None confirms the page.
See [binding and replay tests](../Cohesive.Tests/Integrations/ProcessPublicationTests.cs).

### Run live and backfill consumers

Declare one page contract and publication policy. Each consumer gets a
separate hosted worker, HTTP client binding and checkpoint address. The
same ledger can serve both. With the prepared command above, register
the feed at startup using `Cohesive.Host.Services`.

```csharp
var readings = services.AddCursorFeed<MeterPage, Reading>(
    new("readings", "site-a", "usage", "local"),
    client: sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient("meters"),
    format: "site/v1",
    records: page => page.Rows,
    nextCursor: page => page.Next,
    publish: _ => command.AsPublication(
        accept: [Status.Applied, Status.Replay], reject: [Status.Conflict]),
    ledger: sp => sp.GetRequiredService<IIngestionLedger>());

readings.Live("/readings", every: TimeSpan.FromSeconds(5))
        .Backfill("/history", until: CursorEnd.EmptyPage);
```

Some providers only accept a read-only JSON POST. For that source, use
a separate feed address and the same command binding. Project the wire records
to the command's input type in `records`. Choose the read protocol per endpoint.

```csharp
otherReadings.Live(new CursorPost("/query", "after"), every: TimeSpan.FromSeconds(5))
             .Backfill(new CursorPost("/export", "pageKey"), until: CursorEnd.NullCursor);
```

The first live request sends `{"after":null}`. Later requests use the exact
opaque token as the value of that field. The source must allow repeat reads
without side effects and return 200 with a complete JSON page. Idle polls may
return new data later. Do not use this with a POST that consumes records or
executes commands. Supply a client configured for the trusted site.

The POST path and case-sensitive member name are part of the ingestion
definition. Changing either or switching between POST and GET requires a new
ledger address or a deliberate migration. Existing GET definitions omit the
new field. Keep the source identity stable and revise the feed when the
meaning of the record mapping changes.

| Policy | What the source sends | What the worker does |
|---|---|---|
| `Live` | Empty page with the same token | Leave progress alone and poll on the next tick |
| `Backfill` with `CursorEnd.EmptyPage` | Empty page with the same token, including an initial null token | Confirm exhaustion and exit |
| `Backfill` with `CursorEnd.NullCursor` | Null next token, with or without records | Publish the last records, confirm exhaustion and exit |

All three follow an empty page with a **new non-null** token. A nonempty
page repeating a non-null token is invalid. A missing continuation on a
nonempty page is valid only with `NullCursor`. Use `RunBackfillAsync` on a
finite `HttpCursorIngestion` outside a hosted service. The record count
returned by `PollAsync` alone cannot establish completion.

The live worker uses the declared flow. Backfill defaults to that flow with
`-backfill` appended. Pass `flow:` for a stable custom name or a new import.
Duplicate consumer addresses within these registrations fail at setup.
Cadence and `maxConcurrency` are per-worker settings. Each worker defaults
to one record at a time. Select a larger bound only for independent records.
Separate consumers can write concurrently even at the default. The command
must enforce revision ordering, idempotency and resource authorization.

The compiled protocol records the end rule. Switching rules requires an
independent flow or a checkpoint migration. Exhaustion is a confirmed null
cursor. A worker using the same retained ledger will not fetch again after
completion. In-memory progress disappears with the ledger. Backfill drains
without a timer and surfaces acquisition or publication errors to the host.
Live acquisition retries transient failures on the next tick. Neither policy
makes per-record writes and checkpoint advancement a single transaction.
See the [host and replacement tests](../Cohesive.Tests/Integrations/CursorBackfillTests.cs).

### Referencing an existing ingestion protocol

An `IntegrationModel<TSelection>` may call `Ingestion(name, definition, dependencies)` to declare
properties and provider bindings around a pinned protocol. The original Request/Reply documents and
Process identities are preserved, and protocol-step mutation on this handle is rejected. Its
`AcquisitionRequest` and `PublicationRequest` handles identify exact property boundaries.

This supports incremental adoption by durable applications such as Ito, whose existing Requests
carry retained-work locators while the model selection carries domain configuration. The dependency
closure must validate under the existing ingestion compiler. It is a reference to existing authority,
not a second reconstruction of its protocol. Requirements and binding are authored normally.

Subject selectors accept custom scalar identity types whose canonical JSON representation is a
string. Select the identity itself (for example `s => s.InstrumentId`); CLR members hidden by a
custom JSON converter do not become portable nested field paths.

### Offline coverage and evidence walkthrough

[TiingoCoverageEvidenceExamples](../Cohesive.Examples/Integrations/TiingoCoverageEvidenceExamples.cs)
reuses the fluent historical-data model and demonstrates source coverage, retained-byte integrity,
publication receipt attribution and replayable ledger advancement. Complete, partial, empty and
invalid responses are executable cases. See the [examples guide](../Cohesive.Examples/Integrations/README.md)
for the run command and the explicit simulated source/sink boundaries.

### Operation profiles, connections and runtime implementations

`ProviderOperationProfile` describes a versioned provider operation and its medium, supported
authentication, required entitlements, batch default and hard batch bound. `IntegrationConnection`
describes configured access: provider, shared resource/account identity, endpoint, authentication
reference, declared entitlements and hard connection bound. A resource can have several connections;
one connection can serve several compatible profiles. These are immutable authoring sources lowering
to exact canonical documents, with source maps and fingerprints. Secret values never belong in them.

```csharp
var logical = ConnectionReference.Named("market-data");
var connections = new ConnectionBindings().Bind(logical, connection);
var compiled = model.Collect.For(selection)
    .Use(model.Collect.Provider(profile).Provides(model.RetainedResponse))
    .Through(logical)
    .ForConsumer(consumer)
    .Compile(connections);

// Host composition: the adapter constructs its client from the configured connection.
var runtime = new IntegrationRuntime().Register(profile, connection, handler);
var selectedHandler = runtime.Resolve<IMarketDataProvider>(compiled);
```

`IMarketDataProvider` above denotes an application-owned port. See the executable
[HTTP runtime example](../Cohesive.Examples/Integrations/ConnectionRuntimeExamples.cs) for a concrete
client and offline request. The host owns clients, lifetimes and secret resolution. The registry
returns an implementation; Requests and Processes still own interaction execution and recovery.
Registration is an explicit implementation claim, not automatic proof of adapter conformance.

Compilation checks provider and medium identity, authentication compatibility, entitlement inclusion,
and both batch bounds. `.WithBatchSize(n)` overrides the profile default but cannot exceed either
hard limit. No clamping or provider fallback occurs. The resolution retains the exact profile and
connection plus whether the effective batch value came from an explicit choice or the profile default.
Hosts/interpreters must realize that admitted value; the registry itself does not batch requests.

Runtime lookup uses exact references from the validated canonical closure, never a new lookup of the
logical name. A changed connection requires a new admission; retained work needs its original binding
or explicit migration. Rotating a secret value behind an unchanged reference does not alter semantic
configuration. Host authorization/revocation checks remain separate from semantic fingerprinting.

Explicit binding remains available. The scoped resolver below adds bounded hierarchical defaults and
enforced policy checks. COH-135 owns broader offer qualification and physical capability proof.
Authentication and medium names are open adapter identifiers, compared ordinally. Declaring FTP, Kafka,
RPC or OAuth does not install an interpreter. The current concrete application path is Tiingo HTTPS
with an API-key locator. Entitlements are host assertions; a matching label is not remote attestation.
Legacy account-only declarations remain supported, without connection-backed runtime resolution.

The source builders are the edit surface and canonical IR is derived. Agents can inspect and compare
persisted revisions and structured diagnostics; a portable unbound authoring/patch surface remains
explicitly deferred. Shared Configuration factories contain executable host behavior and are not copied
into this semantic model. Contract properties continue to own behavioral requirements and evidence.

### Scoped defaults and mandatory policy

See [ScopedHistoricalDataExamples](../Cohesive.Examples/Integrations/ScopedHistoricalDataExamples.cs).
The example starts with a system default, adds a tenant premium connection and an analyst preference,
and keeps inherited provider, account, entitlement and batch restrictions enforced throughout.

```csharp
using Layer = Cohesive.Configuration.SelectionLayer<IntegrationChoice, IntegrationSelectionPolicy>;

var system = Layer.Define("system/market-data", "v1", "platform-admin", new())
    .Prefer(IntegrationChoice.Select(profile, standardConnection))
    .Enforce(new(AllowedProviders: ["tiingo"], MaximumBatchSize: 8));
var tenant = Layer.Define("research/market-data", "v1", "research-admin", new("research"))
    .Prefer(IntegrationChoice.Select(profile, premiumConnection, batchSize: 4))
    .Enforce(new(MaximumBatchSize: 6));

var selected = IntegrationSelection.Resolve(logical, new("research", "analyst"),
    [system.Document, tenant.Document], authenticatedGrants, profiles, connections);
// Check selected.Resolution.Validation before using the selected source.
var compiled = model.Collect.For(selection)
    .Use(model.Collect.Provider(selected.Profile!).Provides(model.RetainedResponse))
    .Through(logical).ForConsumer(consumer).Compile(selected.Bindings!);
```

The canonical connection resolution references the admitted configuration snapshot, and its dependency
closure retains applicable layers and available profile/connection documents. Changing the profile or
batch after scoped admission fails; express a different local choice through an authorized Local layer.
Allowed sets intersect by conjunction, required entitlements accumulate, and every numeric bound holds.
Null allowed sets are unrestricted; an empty set denies all choices. Sets normalize deterministically.
A disallowed preference fails rather than falling back to a different provider. Contract requirements
remain independent; entitlement labels are not evidence that historical coverage has been satisfied.

At each new external-effect boundary use `runtime.ResolveForDispatch<THandler>(compiled, currentLayers,
grants)`. It validates the original binding and current restrictions before returning the original
handler. The host owns policy freshness and synchronization with actual dispatch. Ordinary `Resolve`
is available for composition and reconciliation; it does not grant permission for new effects.
Later defaults never select a replacement connection for retained work. Revocation can block new effects
without invalidating the identity needed to reconcile prior outcomes.

The policy vocabulary is deliberately bounded: provider/resource allow-lists, required entitlements and
batch bounds. Authentication, medium and profile/connection physical limits still use the original
eligibility validator. No authorized policy-exception mechanism is implemented; all ordinary local
choices remain subject to policy. Hosts supply authenticated publication grants rather than allowing
an untrusted request to grant itself permission. No secret values enter contribution or snapshot data.

### Capability qualification and runtime evidence

`IntegrationQualification.Qualify` consumes an existing configured compilation, an exact resource offer,
a versioned domain interpreter and an explicit UTC assessment time. It reuses binding inspection,
Contract properties and the existing ingestion-to-Process compiler. It does not discover providers,
reconstruct Requests, or invent another workflow engine.

```csharp
var admission = IntegrationQualification.Qualify(compiled, resourceOffer, evaluator, atUtc);
if (!admission.IsAdmissible)
    return; // Report admission.Validation and its per-property Decisions.

var plan = admission.Compilation!;
var handler = runtime.ResolveQualifiedForDispatch<IMarketDataProvider>(plan, dispatchAtUtc);
```

For a scoped configuration use `ResolveForDispatch(plan, currentPolicies, grants, dispatchAtUtc)` instead;
that path requires both current mandatory policy and fresh qualification. Reconciliation can resolve
an original handler after an offer expires; that does not authorize a new effect. The host remains
responsible for clock/policy freshness and synchronizing checks with actual dispatch.

An offer pins the actual profile and connection, a domain capability schema and declaration, supporting
evidence, and a half-open UTC validity interval. Capability data and evidence remain attributable source
artifacts. Missing/expired evidence, a changed connection, an unknown schema, incomplete decisions or
unsupported requirements prevent admission. Interpreter implementation stays outside IR; its exact
semantic identity/revision is retained. Hosts must trust the selected interpreter and evidence issuer.
A structurally valid evidence document is not automatically a remote attestation or proof.

The admission plan references the original binding and Process, exact offer/evidence and evaluator
revision, and every required Contract property. It is attached to `IntegrationCompilation.Qualification`
and retained in that compilation's canonical closure. The original binding stays unchanged, avoiding a
circular reference between binding and qualification. Native/composed/constrained classification reuses
`CapabilityRealizationKind`. Status separately distinguishes Supported, RequiresRuntimeEvidence and
Unsupported. Plans preserve existing physical-realization warnings. Structural reopening validates
lineage and complete decisions; it does not reconstruct unavailable interpreter code or certify an
arbitrarily supplied evaluator's correctness.

`IntegrationCandidateSelection` implements Exactly, ExactlyOne and All over explicitly supplied,
already configured candidates. Exactly never substitutes another binding. ExactlyOne diagnoses zero
or multiple admissible candidates. All preserves every result and fails if any instance is unsupported;
it does not silently drop failures. No preference ranking or authorization is inferred by the selector.

The [historical qualification example](../Cohesive.Examples/Integrations/HistoricalQualificationExamples.cs)
uses two offline resource offers for the same scoped predicates, including an incompatible adjusted-only
fixture. Its bounded evaluator checks instrument/symbol, venue, currency, date envelope, raw/adjusted
basis, exact calendar/normalizer, Request evidence retention, complete-response support and recovery.
Both accepted coverage and retained-response properties remain RequiresRuntimeEvidence. The existing
coverage example now starts from this admission and still blocks partial/empty results and requires a
confirmed publication receipt before ledger progress.

The capability and evidence records in the example belong to that domain fixture, not to the reusable
Integrations vocabulary. The fixture's availability interval, 400-day limit and conformance evidence
are declared test inputs, not live Tiingo service/account guarantees. Production resource discovery,
remote evidence adapters and evidence trust policy remain follow-up work. Ito's durable Tiingo path
now supplies an adapter-owned offer/evaluator from its actual client and normalizer, retaining the
qualification closure at original admission. Its existing acquisition handler checks freshness before
HTTP and retains a local rejection on expiry; reconciliation reuses original results after expiry.
This is implementation qualification, not a live access or physical durability attestation. See
[COH-135](https://linear.app/cohesive-ari/issue/COH-135) for cross-repository validation.

## Local lifecycle admission and draining (COH-136 first slice)

`InMemoryIntegrationLifecycle` controls admission for one stable `IngestionLedgerAddress`. It starts
Paused. Active permits new sessions; Paused stops them and drains existing work. There is no separate
Deactivated state until a distinct behavior requires one. Commands include a stable identity, expected
revision, UTC observation and host-authenticated authorization evidence. The host callback authenticates
and authorizes each lifecycle action; `ProcessControlAuthorizationContext` records that decision.

Bind each immutable compilation once. The resulting controller-owned token is reused across admissions
and cannot be used with another controller. A rejected binding throws `IntegrationBindingException`;
its `Validation` property preserves every diagnostic from the failing validation stage (including
locations and evidence), and its message includes all reported codes and messages. Multiple validated bindings can share one consumer's lifecycle,
so new coverage scopes or provider revisions do not reset the admission fence or history.

```csharp
var control = new InMemoryIntegrationLifecycleScope().CreateConsumer(consumer, authorizeLifecycleAction).Receipt;
var binding = control.Bind(compiled); // Validate catalogs, exact binding and Process lowering once.
var activated = control.Change(new(
    "activate/1", ExpectedRevision: 0, IntegrationDesiredState.Active, authorization, now));
if (!activated.IsAccepted) return;

var request = new IntegrationAdmissionRequest(
    binding, continuation, activated.Receipt.Revision, authorization, now);
var admitted = control.Admit(request);
switch (admitted.Outcome)
{
    case IntegrationAdmissionOutcome.RevisionConflict:
        // Inspect current control revision and reconcile intent before retrying.
        return;
    case IntegrationAdmissionOutcome.AdmissionStopped:
        // A fresh revision alone is insufficient; await an authorized resume.
        return;
}
if (!admitted.IsAccepted) return;
var admission = admitted.Receipt;
// Start/resume the exact Process; still check current policy and qualification at new effects.
// After a trusted successful Process decision:
var completed = control.Complete(new(admission, decision, authorization));
```

All lifecycle methods take one request and return `IntegrationLifecycleResult<TOutcome, TReceipt>`.
Change, Admit and Complete use `IntegrationChangeOutcome`, `IntegrationAdmissionOutcome` and
`IntegrationCompletionOutcome` respectively; each enum contains only that operation's reachable cases. Applied and
replay outcomes carry a non-null `Receipt`; rejection has a typed outcome. Accessing Receipt on rejection
throws rather than returning null. Change receipts contain only original command and resulting revision;
call `Inspect()` separately for a current pending-work snapshot. Exact command retries return their
original receipt, never a historical pending array. Changed intent under the same identity is rejected.

Admission and pause use the same lock. A race either retains an already-admitted session or rejects the
new one. Admission uses the bound token and constant-time identity/fence checks, with no catalog rebuilding
or lowering. Retrieving an existing admission after pause or completion returns the original receipt and
never permits repeating external effects. Pause stops **new sessions**, not steps of an admitted Process.
Existing work drains and remains subject to dispatch policy. Individual Process suspension/cancellation
still belongs to the existing Process control APIs. A new Process attempt needs a new admission.

`Inspect()` visits and sorts only pending sessions, independent of completed history. Completion moves an
admission from the pending index into retained completion history. `InspectCompletion` returns original
execution and authorization evidence. A second authorized recorder receives
`ReplayedWithOriginalRecorder` and the original receipt; attribution is never overwritten. Neither Active
nor Draining claims execution liveness, provider health or complete data coverage. Failure, cancellation
or ambiguity remains pending because terminal status alone cannot prove external effects are resolved.
Explicit failed-session resolution is described below; cancellation remains pending.

This is a **local reference controller**, not a durable/distributed fence. Hosts must route new sessions
through it and protect inspection at their API boundary. Authorization freshness remains host-owned.
Binding tokens are local validated handles, not portable authoring documents. Runtime lifecycle intent
and observations remain separate from immutable integration/Process IR. Original change, completion and failed-session resolution
receipts are retained for the controller lifetime: memory is linear in changes + admissions, not changes
× pending sessions. Persistent storage, cleanup, cancelled-session resolution, bounded
backfill and API/CLI projection remain follow-up work. Do not reset forward progress for backfill.

Runbook: inspect → issue an authorized revision-checked pause → inspect pending sessions → let their
Processes finish/reconcile → record exact successful completion or verify and explicitly resolve a failed
session → inspect until Draining is false.
Leave unresolved work visible; do not clear it or blindly retry. Resume with an authorized Active command
at the current revision.

## Evidence-based health inspection (COH-136)

The prevalidated binding owns inspection: `binding.Inspect(now, evidence)` reads its own controller's
lifecycle snapshot. Callers cannot pair a binding with another lifecycle or pass arbitrary pending data.
No public consumer accessor or repeated validation of already-admitted sessions is needed.

```csharp
var evidence = new IntegrationHealthEvidence(
    binding.Binding, adapterObservation, validUntilUtc: expiresAt);
var view = binding.Inspect(now, evidence);
// ProviderHealth/ProviderReadiness describe current provider evidence only.
// Lifecycle.Accepting/Draining describe admission control, not provider health.
// ConsumerPendingWork describes the whole consumer; BindingPendingWork describes only this exact binding.
```

`IntegrationInspectionHost` is an **internal experiment**, accessible only to this assembly and its
friend test/example assemblies. It exercises evidence-store reads, TimeProvider and cancellable JSON
export, but has no production consumer yet and is not a supported public hosting API. The historical
example uses it to test composition rather than prescribing setup for an external application.

The current binding owns a concrete `InMemoryIntegrationLifecycle`. Neither public bound inspection nor
the experimental host supports a durable lifecycle store. A real durable adapter/host must establish the
snapshot, ownership and storage contract before a corresponding abstraction is introduced. No speculative
lifecycle-store interface is added by this slice; Ito remains out of scope.

The experimental reader returns null for missing evidence and propagates failures rather than disguising
them as health. Cancellation is passed through and output streams remain caller-owned. Its clock is sampled
after evidence retrieval. A future real host must authenticate its evidence source and authorize inspection
access; the experiment installs no route or access policy. Public inspection remains `binding.Inspect(...)`.

Evidence belongs to the exact binding (scope/revision/fingerprint), reuses `ExecutionHealthObservation`
and shared health/readiness enums, and is current only in `[ObservedAtUtc, ValidUntilUtc)`. Missing,
future or expired evidence gives Unknown while retaining the original evidence. Host policy selects the
current observation and expiry. Authentication/capability failures stay in the original structured
provider diagnostics, without a parallel failure enum. Expired unhealthy evidence means Unknown, not
recovered/healthy. Health does not authorize an operation or establish accepted coverage.

Clock skew is an observation, not an inspection failure. Future pending timestamps remain visible and
produce `integrations.inspection.admission-clock-skew`; each pending summary's `OldestAdmissionAge` clamps a negative age to zero.
Future provider evidence produces `integrations.inspection.provider-clock-skew` and remains Unknown.
Original admission and provider timestamps are never rewritten. Missing UTC offsets or foreign-binding
evidence remain invalid caller input. Pending timestamps are scanned once to compute age/skew, not
revalidated as independent caller-supplied admissions.

`IntegrationHealthEvidence` deliberately uses reference identity (a sealed class, not a record).
The shared observation contains collection-bearing nested evidence, so object equality must not be used
for content deduplication across deserialization. When comparing persisted content, serialize both complete
evidence objects under the same `InteractionEnvelopeJsonSerializer.CreateOptions()` conventions. The
round-trip tests compare the whole wire representation, including diagnostics and provenance. This slice
documents that boundary instead of introducing a second structural comparer for shared execution types.

Provider readiness and lifecycle acceptance remain independent. A paused integration may have a healthy
provider; an active integration may have unknown/unhealthy evidence. Pending work has two explicit scopes:

- `ConsumerPendingWork`: all unresolved sessions for `Lifecycle.Consumer`, including other providers,
  connection revisions and requested scopes. Do not attribute this population to the inspected provider.
- `BindingPendingWork`: only admissions whose exact binding reference equals `Binding`. Its population
  matches the scope of `ProviderEvidence`; an empty population has count zero and null time/age.

Each object reports SessionCount, OldestAdmissionAtUtc and OldestAdmissionAge. Both are computed in one
pass over the same controller snapshot, and the JSON export keeps them as separate named objects. The
old ambiguous top-level pending fields are removed. Neither population counts queued jobs or ambiguous
effects, and even binding-specific pending work does not prove its provider caused the delay. Determining
a session's cause still requires Process/effect inspection.

Coverage stays domain-owned: the historical view reports source rows and unresolved expected sessions,
accepted sessions from digest-checked published bytes, publication receipt and source ledger progress
independently. Healthy-but-empty or partial responses do not establish acceptance. Expiring health does
not erase publication/ledger evidence. Source and sink remain deterministic local fixtures.

Use bounded enum dimensions for metrics, such as health/readiness and desired lifecycle state. Report
pending count/age as values. Binding fingerprints, symbols, sessions, actors and evidence references belong
in inspection/traces, not labels. Deployment wiring, cancelled-session resolution, bounded backfill and
history cleanup remain follow-up work; no durable or distributed store is introduced here.


### Explicit failed-session resolution

`ResolveFailure` closes lifecycle pending work after a host proves the exact admitted Process attempt
failed and **every dispatched effect is accounted for**. A failed Process, missing acknowledgement,
healthy provider or empty destination alone cannot establish this. The host supplies a trusted
`verifyFailureResolution` callback when creating `InMemoryIntegrationLifecycle`; without it the
operation returns `EvidenceRejected`. The callback resolves an immutable evidence reference and
returns the authoritative failed decision only when effect accounting is complete. The controller
checks the exact Process definition and continuation as well as its failed disposition. Authenticity,
terminal-state freshness and domain-specific effect accounting remain the verifier's responsibility.

```csharp
var command = new IntegrationFailureResolutionRequest(
    Id: "resolve/session-1",
    Admission: admission,
    ExpectedRevision: control.Inspect().Revision,
    EvidenceReference: "evidence/coverage-failure/1",
    Authorization: operatorAuthorization,
    AtUtc: now);
var result = control.ResolveFailure(command);
if (result.IsAccepted)
{
    var originalEvidence = result.Receipt.Command.EvidenceReference;
    var failedDecision = result.Receipt.Decision;
}
```

The verifier runs outside the lock, after authorization and cheap command/admission checks. It may
be called concurrently, must not dispatch effects, and must fail closed for missing or ambiguous
evidence. Exceptions propagate without controller mutation. The controller rechecks the revision
and admission after verification, so a concurrent pause/resume, completion or resolution cannot be
silently overwritten. Host policy freshness is the same host-owned boundary as other lifecycle actions.

Accepted resolution increments the shared **control revision**, as does a desired-state change.
Admission and successful-completion recording do not increment it. `LastChange` remains the last
desired-state command; `InspectFailureResolution` supplies resolution attribution. Resolution is
allowed while paused and does not change the desired state. It neither grants redispatch permission
nor advances coverage or the ledger. Successful completion and verified failed resolution are
separate retained facts; `InspectCompletion` remains null for a resolved failure. Cancelled or still
running decisions cannot be resolved by this operation.

Exact command retry—including a serialized/reopened command—rechecks authorization and returns
the original receipt without another verifier call, even after subsequent control changes. Changed
intent or attribution under the same command identity is rejected. An admission retry still returns
its original receipt after resolution; it cannot create new pending work or authorize another effect.
Receipts remain in memory without automatic eviction to preserve these guarantees. This does not add
durable/distributed storage, a production endpoint or an IR authoring surface; these are explicit
runtime commands over an already-derived binding, not a second integration definition language.

The historical example proves complete effect accounting for a coverage rejection: the source read
returned, the Process followed its failure edge before publication, and no ledger advance occurred.
It also tests stale/unauthorized/forged commands, unavailable or invalid evidence, exact concurrent
replay, and a lifecycle change during verification. Trustworthy host evidence is a prerequisite;
these local tests do not qualify a production evidence issuer.


### Checking progress before new work

Before dispatching a new acquisition or publication, read the intended consumer's ledger and call
`IngestionLedgerReduction.ValidateSelection(current, retainedRequest, selectedPosition)` before acquisition.
Before publication use `ValidatePublication(current, retainedRequest, retainedAcquisition, retainedPreparation)`.
The request owns the address, definition and frozen revision; the linked preparation owns `NextPosition`.
The five-scalar helper is internal. Invalid documents/identities/revisions/positions and progress conflicts
all return diagnostics. Publication validation also checks lineage, so callers cannot silently substitute
a preparation from another acquisition. Freeze the request before acquisition and reuse the selected
position when preparing the publication; do not rebuild it separately at dispatch.
An older, overlapping or skipped forward window, stale revision, foreign scope or changed definition
produces the same progress diagnostic as commit evaluation. The returned validation is not a reservation:
concurrent changes still require commit CAS and target-specific fencing. Unknown ledger reads must
fail closed rather than be represented as an absent entry. Proposed progress is distinct from acquisition
lookback scope; backfill uses a separate flow. Original retained-result reconciliation continues to use
receipt-before-CAS semantics and must not be rejected by a new-work precheck.

The historical backfill example checks before acquisition and again before publication. Tests prove
known rewinds cause zero provider calls and zero publications, and that progress changing after
acquisition rejects publication without silently refreshing the selected revision. The local cross-flow group
pause below implements the initial [COH-163](https://linear.app/cohesive-ari/issue/COH-163) control scope.


These methods are explicit host dispatch boundaries, not automatic interception of arbitrary clients.
The reference example consumes them for new effects and retains separate acquisition/publication validation
results. Retained-result reconciliation bypasses new-dispatch checks. Automatic integration with a general
Process runtime is not claimed by this API; that runtime does not own domain request handlers or ledger I/O.


### Group admission across forward and backfill consumers

`InMemoryIntegrationAdmissionGroup` supplies one local control scope for independently progressing
consumers. Create grouped members through `Register`; do not create separate standalone controllers
for those consumers. Both the group and each new member start Paused. One authorization policy receives null for group commands and a consumer identity for member actions.
Registration requires approval for both targets. A consumer may be registered once; exact registration replay
returns the original controller and attribution. Changing registration intent cannot replace it.

```csharp
var ownership = new InMemoryIntegrationLifecycleScope();
var group = ownership.CreateGroup(
    "research/tiingo/SPY", authorize); // authorize(consumerOrNull, action, actor)
var forward = group.Register(new(forwardAddress, 0, actor, now)).Receipt.Controller;
var backfill = group.Register(new(backfillAddress, 1, actor, now)).Receipt.Controller;
forward.Change(new("forward-active", 0, IntegrationDesiredState.Active, actor, now));
backfill.Change(new("backfill-active", 0, IntegrationDesiredState.Active, actor, now));
group.Change(new("partition-active", 2, IntegrationDesiredState.Active, actor, now));

var intent = new IntegrationAdmissionRequest(
    forward.Bind(forwardCompilation), session,
    ExpectedRevision: 1, Authorization: actor, AtUtc: now);
var admitted = forward.Admit(intent);
group.Change(new("partition-pause", 3, IntegrationDesiredState.Paused, actor, now));
```

Group desired-state changes, registration and every member admission linearize on one shared lock.
New membership increments the operator control revision, but does not invalidate member admission requests.
Registration during a pause is allowed, but its controller remains governed by that pause even after
local activation or binding a new provider. Local resume cannot bypass group pause; group resume does
not override a local pause. Authorize callbacks run outside the lock; hosts own authentication and
policy freshness and must authorize membership for the intended tenant/source/partition.

Admission requires only the local expected revision. Under the shared admission lock the member reads
current group policy itself; a paused group returns `GroupAdmissionStopped`. Registration of unrelated
members cannot invalidate an in-flight admission request. The accepted receipt retains one optional `IntegrationAdmissionGroupReference` containing the group ID and
revision actually observed at admission. Group and membership commands remain revision-fenced
for operators. Exact admission replay remains available after group changes and rechecks consumer
authorization; replay retrieves evidence and never authorizes repeated effects.

Member inspection atomically returns local desired state plus a compact Group snapshot. `Accepting`
requires both Active; `Draining` also reflects a group pause. Group inspection returns a cached immutable snapshot via a volatile read. A snapshot is allocated only
when group state or membership changes; member inspection reuses it. Member ledger addresses and accepted coverage remain independent.
Successful completion, verified failure resolution and retained-result reconciliation remain available
while the group is paused; pause gates new sessions, not execution of already-admitted sessions.

The implementation retains membership and replay receipts for its lifetime. Membership is append-only:
no detach, controller transfer, nested groups or distributed/durable coordination is implemented.
Public construction is through `InMemoryIntegrationLifecycleScope.CreateConsumer/CreateGroup`; controller
constructors are internal. The scope rejects duplicate standalone creation and cross-group membership,
including concurrent attempts. `CreateConsumer` and `Register` both return `AlreadyOwned` when another
controller owns the consumer; `IdentityConflict` remains reserved for changed replay intent. Successful
`CreateConsumer` returns an `Applied` result whose `Receipt` is the controller. A grouped consumer cannot acquire a second unfenced controller in that
host scope. Use one scope per host control namespace; independent scopes intentionally represent separate
authorities. No process-global registry or cross-host exclusivity is claimed.
This is runtime control intent over existing canonical bindings, not a new integration authoring IR.
The new internal desired-state helper centralizes Change semantics for groups and members.


Concurrency/performance boundary: member Admit, Complete, ResolveFailure and Inspect still share the
group lock. This reference deliberately retains a simple atomic pause/admission order. It is not the
locking blueprint for a durable adapter, and no contention/throughput benchmark has been established.
Cached group snapshots remove repeated group-snapshot allocation but do not remove member-lock contention.
Replay returns one small `IntegrationLifecycleResult` class; it is not a
zero-allocation API. The group regression ceiling is now 64 bytes/call, allowing object-layout headroom
while ruling out an additional snapshot, and is exercised with zero and 1,000 other members.

### Outbound HTTP requests with stable identity

A declared Request with stable retry identity, ambiguity reconciliation, duplicate-result reuse
and a retention horizon can bind to an HTTP provider with keyed lookup and idempotent JSON POST.

```csharp
var reservation = model.Reserve.BindIdempotentJson(partnerClient, "reservations", "reservations/by-key");
var receipt = await reservation.ExecuteAsync(stored.ProviderKey, stored.Intent, ct);
```

The host persists an immutable key and payload before the first call. Lookup returning 200 reuses
the original typed receipt. A 404 permits a single POST with that key. Other statuses, connection
errors and unreadable replies leave recovery to the caller. A restarted host can invoke the binding
with the same persisted key. The provider must preserve key identity across the recovery horizon.
A caller that owns multiple intents must prevent reuse of a key with a different payload. The
host remains responsible for committing the receipt together with its local business effect.

A provider can also retain a terminal business failure. Declare its payload with
`Failure<Decline>("declined")`, then bind the physical protocol with
`BindIdempotentJson<Decline>(client, "authorizations", "authorizations/by-key", "declined", HttpStatusCode.UnprocessableEntity)`.
Either submit or lookup can return the declared failure. Pattern matching the resulting
`ProviderDecision<Receipt, Decline>` gives the application the typed receipt or reason.
Other HTTP errors and unreadable outcomes propagate for reconciliation.

For a deterministic external computation such as inference on an immutable feature snapshot with a pinned model,
`request.BindRepeatableJsonQuery(client, "predict")` binds the declared Request to a single JSON POST.
Recompute with the same input to reconcile an ambiguous reply. The provider must have no externally visible
business side effects from duplicate calls. The application owns revision selection, concurrent calls, stale-result
suppression and local result retention. A non-200 response or invalid JSON cannot become a successful score.

When the provider replays a keyed POST and exposes a status-only terminal failure, bind the request with `BindIdempotentPost(client, "replacements", "no-stock", HttpStatusCode.UnprocessableEntity, new ReplacementFailure("NoStock"))`. The model declares `Failure<ReplacementFailure>("no-stock")` with the portable record `ReplacementFailure(string Reason)`. A retry sends the original key and payload again. A successful receipt is decoded as JSON and the named failure requires an empty response. The host retains the key across restart.

For a provider calculation whose answer can vary between calls, declare the Request with
`Request<Prompt>("sample").Result<Answer>("answer").SingleAttempt(responseHorizon)`.
Bind the provider's typed SDK method with `BindSingleAttempt(client.SampleAsync)`.
Each explicit invocation makes one attempt. Configure the provider client with retries disabled.
Cancellation before dispatch skips the call, and a lost reply propagates to the caller; the host decides
whether a new proposal is appropriate. The surrounding service owns the declared response horizon.

### Pin a destination at admission

If two accounts accept the same key independently, sending a retry to a
new default account could create a second reservation. Bind each account
once. Select from trusted configuration for **new** admissions only.

```csharp
var providers = new RequestProviders<Intent, Receipt>(
    ("North", "account1", reserve.BindIdempotentJson(north, "holds", "holds/by-key")),
    ("South", "account2", reserve.BindIdempotentJson(south, "holds", "holds/by-key")));
var destination = providers.Select(configuredProvider);
var identity = destination.Pin(originalKey);
```

Save `identity` with the immutable intent in one create-if-absent write.
The local format is `route1:<provider>:<connection>:<original key>`.
Names use ASCII letters, digits, dots, underscores and hyphens. The key
can contain colons. A migration from one known legacy provider must pin
the original keys once, before dispatch resumes. Keep the entire value
in the entity's request key field. Use `providers.ExecuteAsync(identity,
input, ct)` or pass the catalog to `DeliverFrom` via
`routes.Bind(effect, providers)`. Only the original key is transmitted.
An absent destination stops recovery before any HTTP call.

Provider and connection names are stable, case-sensitive identities
assigned by the host. Keep old bindings through the recovery window.
When adding a second account for the same provider use
`providers.Select("North", "account2")` for new work. Never repoint
an existing name to another account. The SDK cannot verify the remote
account behind credentials or redirects. Disable automatic redirects.
This binding consumes the host's authorized choice. It does not grant
access, evaluate revocation or choose a fallback after a timeout.

### Select by required services

Build one policy per trusted permission scope. Offer order defines the default
and fallbacks. For live admission each offer must resolve to a distinct bound account. An empty
list denies all. The host supplies only authorized accounts and remains
responsible for access checks.

```csharp
var policy = providers.Selection([
    new("North", ["sealed"]),
    new("South", ["sealed", "chilled"])
]);
var decision = policy.Choose(["chilled", "sealed"], preferred: "North");
// South qualifies. North is missing "chilled".
var identityForNewWork = decision.Destination?.Pin(originalKey);
```

Choose compares service names ordinally and ignores duplicates. The first
permitted account of the preferred provider satisfying every requirement
wins, otherwise the first qualifying account wins. Inspect
`decision.Candidates` for the missing services per account without making
network calls. If the destination is null, refuse a **new** admission.
Resolve an existing intent before acting on a refusal. Recovery always uses
the original pinned identity, even after a change to the policy.

### Preview routing and subscriber eligibility

For a preview without a provider catalog, supply the exact connection
on each offer. Both forms of selection use the same eligibility rules.
The standalone policy cannot verify a live binding, authorize an account
or determine current availability. At admission use the bound catalog.

```csharp
RequestProviderOffer[] offers = [
    new("North", ["sealed"], "primary"),
    new("South", ["sealed", "chilled"], "backup")
];
var preview = new RequestProviderSelection(offers);
var choice = preview.Choose(["sealed", "chilled"], preferred: "North");
// South qualifies. North lacks chilled handling.
```

Use a bound scalar in a subscription when configuration supplies its
value. The SDK lowers it once as a literal, so the same value and field
produce the same fingerprint as a literal equality in `Where`. Omit the
filter for an unrestricted field.

```csharp
var local = publish.Subscribe("regional", routed)
    .WhereEquals(fact => fact.Site, configuredSite);
var forecast = OfflineTransition.Prepare(publish.Transition);
var proposed = forecast.Execute(before, input, new("preview"));
var wouldMatch = proposed.Decision.Emissions.Any(local.Matches);
```

Call `Matches` on each staged emission from the subscription's source
entity. It shares event revision, fingerprint, payload and predicate
checks with `TryRead`. No message identity, envelope or transport is
needed. Check grants separately. A matching proposal says nothing about
commit, subscriber position, retries or receipt of a delivery.

### Preview and publish the same field change

Declare the watched field and event on the transition. The expression
reads the original and final values, including any normalization.

```csharp
var assignment = assign.EmitWhenChanged(
    order => order.Site, orders.Event<SiteChanged>(),
    (before, after) => new SiteChanged(before.Site, after.Site));
var move = assignment.Channel<SiteChanged>("site-changes");
var regional = move.Subscribe("regional").WhereEquals(e => e.To, configuredSite);
var (result, change) = move.Execute(order, edit, new("review"));
var wouldMatch = regional.MatchesPreview(change);
```

An owner-only edit can succeed while `change` is null. Rejections and
edits that normalize to the original site also produce no proposal.
The caller still checks authorization and the business outcome.
Offline evaluation never assigns an emission ID or writes a cursor.

For PostgreSQL, register the change after mapping the entity, then call
`BindAsync`. The default validates existing tables. Use
`PostgresSchemaInitialization.CreateIfMissing` to provision a new log.

```csharp
storage.UsePostgresOutbox(orders, move, tenant);
```

Use `await process.Transition(assignment, edit.Id, edit)` in the
sequential atomic Process. Each accepted step that changes the field
stages one event. A later failure rolls back every write and event.
After commit, `persistence.Publications(move)` exposes the command store
for history and subscription readers, including the same regional filter.
Delivery requires a separately configured consumer.

Chain `EmitWhenChanged` once per event identity. The returned transition
retains its CLR type. The event contract, field and projection participate
in its canonical fingerprint. Select each feed on the final transition.
Supply the event ID when two facts share a payload type. Each named feed
has a dedicated retained log with independent per-subject subscriber
progress. Keep channel names stable. Changing a name, including moving
from an unnamed log, creates a separate history and requires an explicit
cutover if the old log contains work.

Prepare a sequential atomic Process on existing rows with all feeds
bound to the same authority and partition. Raw writes and unrelated
transitions bypass the rule. The older `assign.WhenChanged(...)` form
attaches one external projection to an unchanged transition reference
and retains its original unnamed log through `PublishChanges`.
For an existing emitting command, inspect
its staged emissions directly.

### Fall back only after an irrevocable refusal

Some partners retain a negative decision as well as a receipt. Use this
protocol only when a refusal permanently rules out accepting that key on
the account, and lookup replays the exact outcome for the full recovery
window. A 422 alone does not establish that guarantee.

```csharp
var request = reserve.Failure<Refusal>("unavailable");
var accounts = new RequestProviders<Intent, ProviderDecision<Receipt, Refusal>>(
    ("North", "one", request.BindIdempotentJson<Refusal>(north, "holds", "holds/by-key",
        "unavailable", HttpStatusCode.UnprocessableEntity)),
    ("South", "two", request.BindIdempotentJson<Refusal>(south, "holds", "holds/by-key",
        "unavailable", HttpStatusCode.UnprocessableEntity)));
var decision = accounts.Selection([new("North", []), new("South", [])]).Choose([]);
var plan = decision.PinFallback(originalKey);
var fallback = new RequestProviderFallback<Intent, Receipt, Refusal>(accounts,
    (key, refusal) => refusal.Key == key && refusal.Code == "NotAccepted");
```

Persist the plan with the immutable intent before execution. Only the
original key goes to each account. The selected account comes first, then
the remaining eligible accounts in declaration order. No destination means
there is no plan to pin. Existing single-account identities stay single.

A lookup miss permits submission to the same account. Only a validated
typed refusal permits a different account. A disconnect, timeout, unknown
reply or missing binding interrupts the attempt. Keep the input, account
namespaces, request contract and refusal predicate stable for retained work.

`fallback.Describe(plan)` returns the canonical Process document. Every
account has a Request node with the same input. Success returns immediately.
A confirmed refusal follows its declared edge to another account or ends in
failure on exhaustion. The wire key stays out of the graph.

For durable delivery, bind the entity decision to the
[PostgreSQL worker](../adapters/Cohesive.Adapters.Postgres.Integrations/README.md#checkpointing-provider-refusals).
Store the winning identity with its receipt for subsequent work.

```csharp
routes.Bind(effect, fallback,
    accepted: won => new Settlement(won.Receipt.Reference, won.Identity, false),
    exhausted: _ => new Settlement("", "", true));
```

For another store, call `fallback.AdvanceAsync(plan, input, checkpoint, ct)`
once per claim. Start with null. On `Continue`, commit its checkpoint under
the current claim fence before claiming the next step. On `Complete`, commit
the terminal decision and clear the checkpoint atomically. Treat checkpoints
as private, trusted storage. The SDK checks the exact plan, Process fingerprint
and path of refused nodes. It does not authenticate operator edits or persist
the original response bodies. A crash before saving a refusal still requires
the refusing account to replay it. The convenience `ExecuteAsync` keeps
progress only for the lifetime of the call and starts over on each retry.

### Compare read-only offers before reserving

Use a separate single-attempt observation contract for providers that can
price the same request without committing it. Bind each exact account.
The application defines comparable units and checks response correlation.

```csharp
var quotes = new ProviderQuoteRound<Intent, Estimate>(
    TimeSpan.FromMilliseconds(650),
    (input, offer) => offer.Id == input.Id && offer.Cents > 0 ? offer.Cents : null,
    (providers.Select("a"), estimate.BindSingleAttemptJson(clientA, "quotes")),
    (providers.Select("b"), estimate.BindSingleAttemptJson(clientB, "quotes")));
var identity = decision.PinForQuotes(key);
var step = await quotes.AdvanceAsync(fallback, identity, input, checkpoint,
    accepted: Receipt, exhausted: Declined, noOffer: NoOffers, cancellationToken: ct);
```

Persist the identity at admission. Commit each Continue checkpoint under the
delivery fence before advancing. A round may be repeated after interruption
before the first checkpoint. Only use side-effect-free offers. The window
covers concurrent observations together. A timeout, transport error, invalid
JSON or null price discards that offer. Caller cancellation abandons the round.
Use asynchronous bindings that return promptly and honor cancellation.

Selection sorts by ascending price, breaking ties by pinned eligibility order.
An empty round yields noOffer. Otherwise only the first ranked provider receives
a keyed request. The existing Process advances to another valid offer only on
a confirmed refusal. Recovery retains prices and progress, including the
original account versions. Pre-existing unquoted plans bypass observation.

### Bound priced delivery by account

Attach limits to the quote binding before binding it to the existing fallback Process.

```csharp
var limits = new ProviderAdmission(ledger, CurrentBillingPeriod,
    (accounts.Select("A"), "supplier-a", new ProviderAllowance(quota: 2, concurrency: 1, spend: 100)),
    (accounts.Select("B"), "supplier-b", new ProviderAllowance(quota: 6, concurrency: 2, spend: 60)));
routes.Bind(reserve, fallback, quotes.WithLimits(limits), Accepted, Declined, NoOffer);
```

A third distinct key at A waits even if the first two orders cost only 10
each. B can serve two orders at 30 before it runs out of spend. Never
substitute another account solely because a limit was reached.

Use one shared admission instance per host. Its local slots cover lookup
through submission and disposal on any exit, including cancellation. Share
a stable external resource and key namespace across connection aliases.
The ledger atomically charges each distinct resource/key once, before I/O.
Only verified permanent non-acceptance credits the original price. Quota
remains consumed. A timeout can leave a charge with no provider response.
Keep the same key, period history, price units and retained provider decisions
through the full replay horizon. A crash before recording a refusal can
require another lookup of the refused key.

The host supplies a positive monotone billing period. Zero defers work.
Positive prices must fit a fresh allowance. Direct callers must keep the
current checkpoint and retry later on `ProviderFallbackStep<T>.Deferred`.
Only priced reservation attempts participate. Ordinary plans, estimates and
compensations remain independent. Keep all workers on the same configuration
and do not remove limits from an active deployment.

## Entity request effects

An entity can carry a durable obligation to make a keyed request. Declare the request on the entity and bind the transport and worker separately. For a publishing job, admission creates a render obligation. The user can request publication before rendering completes.

```csharp
var publish = jobs.RequestEffect(exports.Publish,
    key: j => j.PublishKey, input: j => new(j.Rendered),
    record: recordPublication, receipt: j => j.Published,
    reference: r => r.Reference, outstanding: j => j.Publish);

var status = publish.Definition.Inspect(ObservationValue.FromObject(job));
```

Use `outstanding: j => j.Publish` only to select a separate stored Boolean intent flag. Omit it when the transition guards already describe eligible work. Put predicates in `Requires` once. An unset flag reports `NotRequested`, while an unmet prerequisite reports `Waiting`. The receipt is empty until completion. A transition guard such as `j.Publish && j.Rendered != "" && j.Published == ""` supplies the state conditions. A guard on the incoming receipt runs at completion. The definition retains the request and transition references, input field assignments, and guard origins. It contains no provider client, polling configuration or physical column names.

- **Inspection** distinguishes no request, waiting for prerequisites, eligible to try, and locally recorded. A ready row may already have a result at the provider. Inspecting a snapshot never authorizes a commit.
- **Scope** is existing entities, stable keyed requests with one result, direct field projections, Boolean flags, empty or nonempty text and equality to a text label or declared enum member. Request and decision effects use the same tests. For example, `j.State == JobState.Pending && j.Key != "" && j.Reference == ""` limits delivery to pending jobs with a key and no recorded reference. Write dispatch requirements as independent AND terms. Only state conditions determine eligibility. Direct comparisons between state and receipt fields (equality, inequality and ordering) run when the receipt arrives, along with the full transition. Except for the same-receipt guard below, mixed ORs, conditional expressions combining both sources, unknown roots, unsupported state predicates and machine-bound transitions fail during setup.
- **Recovery** requires latched intent and stable request inputs once eligible. Retain the key and provider disposition across worker replacement. A completion that removes a retained key or sets it to a constant fails registration, even in a branch. Computed assignments are checked against the actual key before commit. Clear a retained key when starting the next operation. Decisions that explicitly consume their keys follow their declared policy. For revocable work, retain attempted identities separately and reconcile with the bound provider's `LookupAsync` even after eligibility changes. A lookup miss never triggers a POST in that method. The application must resolve conflicts or escalate unknown outcomes. The polling worker alone does not support revocation.

For example, a publication must be requested, have a rendered source and lack a URL. A provider receipt must identify the same source.

```csharp
.Requires((job, receipt) => job.Publish && job.Rendered != "" &&
    job.Published == "" && job.Rendered == receipt.Source, (_, _) => false)
```

The first three terms determine whether to send. The last compares the response with the current state on completion. A rejected response cannot record the URL. A mixed comparison alone does not require that the source exists. Declare that prerequisite explicitly.

For idempotent completion, allow the same reference to be recorded again.

```csharp
.Requires((job, receipt) => job.Publish && job.Rendered != "" &&
    receipt.Reference != "" &&
    (job.Published == "" || job.Published == receipt.Reference), (_, _) => false)
```

With `receipt: job => job.Published` and `reference: receipt => receipt.Reference`, the worker still requires an empty `Published` field before dispatch. The transition accepts an identical replay and rejects a different reference. Either equality and the OR can be written in either order. An OR involving another field, a computed expression or inequality fails at registration. General transition analysis has no declared receipt pair and still rejects this mixed OR.

If the provider returns only a URL, use the original immutable request to construct the declared receipt. Preserve any source returned by the provider so a mismatch reaches the guard.

```csharp
var delivery = exports.Publish.BindIdempotentJson<ProviderReply>(
    client, "publish", "publications",
    (input, reply) => new Receipt(reply.Url, reply.Source ?? input.Source));
```

Both a new POST and a retained GET use the same projection. For reconciliation without a POST, use `delivery.LookupForInputAsync(key, originalInput, ct)`. A projected binding rejects key-only lookup before sending HTTP. The host must retain the original input and its key together.

See the [PostgreSQL realization](../adapters/Cohesive.Adapters.Postgres.Integrations/README.md#deliver-from-an-existing-entity) for worker configuration.

### Isolate identifiable input errors

A meter may send an impossible reading between two usable ones. Normalize
the record to a stable identifier, revision and optional reason code.
Declare the public properties on the typed registration from `AddCursorFeed`.

```csharp
feed.IsolateInvalid(row => row.MeterId, row => row.Revision, row => row.Issue)
    .Live("/samples", TimeSpan.FromMinutes(1))
    .ExposeIssues("/meters/{source}/issues", require: "readings.review",
        project: (key, issue) => new { key.RecordId, key.Revision, issue.Reason, issue.Resolved });
```

The optional ASP.NET lookup requires a named authorization policy and
`app.MapIngestionIssues()`. It only reads the registered live consumer.
A different source returns 404. See [PostgreSQL registration](../adapters/Cohesive.Adapters.Postgres.Integrations/README.md#durable-record-issues).

For direct polling, pass an `IngestionRecordIsolation<TRecord>` constructed
with the issue store and `IngestionIsolationPolicy.For<TRecord>(...)`.
The host binds the trusted ledger address. Keep normalization deterministic.
Throw for unidentified input and never include raw data in a reason code.

| Normalized record | Before the next record or checkpoint |
|---|---|
| Invalid | Commit the first reason under the address, ID and revision. Skip the command. |
| Valid | Publish as usual. On confirmed acceptance or replay resolve an existing issue at that exact key. |
| Refused by the Process | Stop the page. Keep the issue open. |
| Classification or storage failure | Propagate the failure. Resume at the prior checkpoint. |

The provider corrects a bad record under the **same revision**. A resolved
receipt is terminal. A late bad copy cannot reopen it. Keep receipts for as
long as replays are possible. The store tracks reported errors, not the set
of all accepted records. This profile assumes the invalid record arrives
before its correction and requires sequential publication. Poll counts
include isolated records. Raw payload retention and manual resubmission are
outside this profile.

Publication, issue storage and checkpointing commit separately. A crash can
repeat any of them. The command must enforce idempotency. Identical source
keys on separate flows have separate receipts. Ordinary publication
conflicts, authorization errors and undecodable pages still stop progress.

The provider binding exposes the three field names in
`IngestionContract.Isolation`. The application still defines normalization.
An existing cursor adopts the mapping on its first successful advance.
Subsequent polls and advances reject changed or removed mappings. Keep one
owner per address. Use a fresh flow and explicit backfill for changes to
the meaning of those fields, which the field names alone cannot detect.

### Change the command behind a cursor feed

Save the old prepared command's `Document.Reference` before deploying the new revision.
Supply that exact reference from a trusted release artifact, never from a failing checkpoint.

```csharp
var change = new CursorCommandMigration(previousCommand, new("3"));
// Pass migration: change to AddCursorFeed, or set Migration = change
// on a typed HttpCursorIngestion instance.
```

The binding must name the same Process and the specified new revision. A mismatched
checkpoint must match the old protocol reconstructed by replacing just the command
reference. The host appends a fenced migration receipt before source I/O, preserving
the address, exact cursor (including expiry or exhaustion) and any pinned isolation
policy. The ledger revision increases by one without counting a page. Earlier receipts
remain replayable. New and already upgraded feeds skip the append. Without opt-in,
a changed definition still fails closed.

Drain old workers first. A stale checkpoint cannot advance, but in-flight external
work cannot be recalled. Keep the same source, endpoint, cursor semantics and record
mapping, and ensure the successor tolerates replay of the last unconfirmed page.
The SDK checks recorded protocol identities, not the meaning of CLR delegates or
physical endpoint configuration. A legacy feed without isolation may still adopt
a policy on its next page. Do not use this to reset progress or switch sources.

If an additive wire change also changes the page type, export both compiled
`IngestionDefinition` values for each affected feed. After verifying compatibility
with recorded cursors and historical payloads, opt in per pair:

```csharp
var change = new CursorCommandMigration(previousCommand, new("3"))
{
    Pages = [CursorPageUpgrade.Between(oldLive, live), CursorPageUpgrade.Between(oldArchive, archive)]
};
```

This permits only the named changes to acquisition and publication fingerprints.
The ledger reconstructs the previous protocol, including request identities,
settlement, checkpoint, outcome classification, POST parameters and termination.
It retains the selected pair with the migration. A pair is an operator assertion
of compatibility. The SDK does not infer wire compatibility from two CLR types.

### Inspect coverage of a cursor feed

A cursor records which page committed. That page can include an isolated
failure, and a later page can contain a retry. To report coverage, supply
a trusted, bounded dispatch manifest in page order. Include dispatches
that the consumer has yet to receive. Prepare it once per authorized flow,
source, destination and partition. Refresh it when the source announces
new work.

```csharp
var address = new IngestionLedgerAddress("live", "catalog", "search", "west");
var manifest = new CursorCoverage(address, "catalog/v1", [
    new("next+2", [new("a", 1, 100), new("b", 1, 110), new("c", 1, 120)]),
    new("next+1", [new("b", 1, 150)])]);

// Resolve ICursorCoverageReader from the host or use new CursorCoverageReader(ledger, issues).
var report = await reader.ReadAsync(manifest, DateTimeOffset.FromUnixTimeSeconds(160), ct);
```

At the first cursor, an open issue for b leaves three processed, two
covered and a contiguous prefix of one. Lag is 50 seconds. Once b is
corrected, the retry keeps the same position and original dispatch time.
The report observes the stored resolution. It never fetches a source
page, retries work, changes a receipt or emits an acknowledgement.

Cursor equality is ordinal. Ledger revision counts can include migrations.
An absent checkpoint yields zero processed. A committed null cursor
requires a final page marked with a null continuation. An unmatched
cursor or format returns a null report so callers can report unavailable
coverage. Storage errors propagate. Coverage depends on the accuracy of
the complete manifest and on the publisher's issue recording. It does
not prove physical destination integrity or include undisclosed work.

The portable reader makes one sequential issue lookup per processed
revision. Use it at stable boundaries with small manifests. For offline
inspection, supply a checkpoint and all its issue evidence to
`manifest.Evaluate(entry, issues, asOf)`. Reports compare issues by value
in first-dispatch order, including their ages.

Both built-in readers reject an `asOf` earlier than any revision's first
dispatch before they access storage. Later retries leave that boundary
unchanged. The instant determines ages. To reproduce past coverage,
retain the matching dispatch, progress and issue evidence. Authorize
access before resolving a manifest.

### Require a route before publishing a change

Use a reaction when an event implies mandatory work. For example, a change
of destination must have a carrier, and a second change must wait until
the first transfer succeeds.

```csharp
var policy = Reaction.Exclusive(routes,
    (Move e, Route r) => e.Account == r.Account && e.To == r.Destination,
    releaseOn: "Transferred");
var transfer = changes.Subscribe("transfer").StartDurable(process, gateway.Requests,
    admission: policy, required: orders, key: e => e.OrderId,
    input: (id, e, order, route) => new Transfer(e.OrderId, route.Provider, order.Units));
```

The same policy can serve several subscriptions. Each retains its own claims.
The symbolic join accepts conjunctions of field equalities. Use immutable,
non-secret JSON records and unique non-null route keys. A subscription filter
skips work. A selected event with no route rejects the entire source transaction.
The optional required row is read at first durable start. Recovery reuses the
committed input. Use the overload without a row when the fact is sufficient.

`policy.TryResolve(fact, out var route)` previews routing without consulting
claims. Use `RequireExclusiveAdmission` on a regular durable subscription
when all selected facts are eligible. The
[PostgreSQL binding](../adapters/Cohesive.Adapters.Postgres.Integrations/README.md#reserve-the-subject-at-publication)
must register the same subscription for publication and activation.
