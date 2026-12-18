# Cohesive.Adapters.Elastic

`Cohesive.Adapters.Elastic` interprets Cohesive Relations as Elasticsearch queries and aggregations and realizes the
Storage materialization lifecycle with generation-isolated indexes.

## Install

```bash
dotnet add package Cohesive.Adapters.Elastic
```

## Bind a placed source

When semantic paths match Elasticsearch `_source` paths, conventions provide the ordinary binding surface:

```csharp
var binding = ElasticRelationQueryBinding.For(placedLoads)
    .Index("loads-read")
    .Identity(load => load.Id)
    .FieldsBySemanticPath()
    .Build()
    .RequireValue();
```

Use explicit field mappings when retrieval paths, keyword fields, nested scope, encodings, ordering evidence, or
special query facilities differ from the semantic paths. The successful binding remains affine to the exact compiled
plan and placement.

## Implemented interpretations

- Native Elasticsearch request compilation for the declared Relation/query capability profile.
- Filters, projections, supported aggregation, ordering, paging, and mapped nested correlation.
- Exact physical field bindings with retrieval and query-channel evidence.
- Durable materialization targets using one isolated index per generation.
- Atomic publication through a stable read alias and hidden ownership fencing.
- Materialization lifecycle telemetry and sanitized transport diagnostics.

## Important boundaries

The adapter supports only semantics justified by the index mapping and target profile. Scalar arrays may participate
in supported membership queries but are not generally projectable result fields. Structured collection correlation
requires an attested Elasticsearch `nested` mapping. Temporal filtering, unrestricted Unicode ordinal ordering, and
mutable multi-request pagination require stronger evidence than Elasticsearch supplies by default.

Offset requests describe one bounded view. `search_after` and composite continuation sequences require a declared
stable search view; point-in-time lifecycle support remains outside the current profile.

## Continue

- [Internals](INTERNALS.md) contains generation materialization, the complete query example, exact mappings,
  aggregation, pagination, and compiler boundaries.
- [Relations getting started](../../Cohesive.Relations/docs/GETTING_STARTED.md) introduces the semantic query first.
- [Relations capability reference](../../Cohesive.Relations/docs/CAPABILITIES.md) records the generated profile.
- [`Cohesive.Storage`](../../Cohesive.Storage/README.md) owns the materialization lifecycle semantics.

## Prepared materialized query reads

`ElasticMaterializationReadSelection.PrepareAsync` admits the exact native rebuild
plan and rooted keyed-query projection and produces bounded typed readers.
`ElasticMaterializationReadBinding` exposes that interpretation to declarative
`SelectMaterializedQuery` composition, which owns comparison-file loading and source/
target admission ordering. Declare the binding with the existing target ID and a
native metadata-admission function. It borrows the host's HttpClient keyed by that
ID and checks the returned target and materialization identities. Client allocation,
template policy and configuration section names remain application concerns; the
shared preparation owns evidence validation, decoding and no-fallback semantics.

For direct item access, `PrepareValueReaderAsync` inspects target publication state at
startup without reconciling or writing it and returns a pinned-generation reader. Each warm read makes exactly three
transport calls: generation control read, exact ownership-alias inspection, and
bounded item multi-get. Retention, provisioning, permanent failure, definition and
ownership checks remain fresh. No target-wide publication reconciliation, index
creation, refresh or alias promotion runs on this path. Promotion of another
generation does not affect the pinned reader; loss of its generation or ownership
fails closed. The existing `ReadValueAsync` remains a standalone admission-plus-read
convenience operation. Operator promotion APIs retain full target reconciliation.

Tests pin the three-call boundary and reject eligibility/ownership changes after
preparation. The optimization deliberately keeps native checks rather than caching
retention or adding a freshness window. It does not promise read-your-writes or
continuous comparison freshness.

### Typed publication documents

When a warehouse already consumes a defined document, use the input key and computed result to construct that public type. Generation creation, isolated replacement and alias promotion have the same behavior as the default page target.

```csharp
var target = new ElasticPerInputDocuments<Pick[], WarehousePage>(
    client, "warehouse-pick-pages", (location, rows) => new(location, rows));
WarehousePage? page = await target.ReadAsync(location, cancellationToken);
```

`ReadAsync` reads the active alias. A missing document returns null. A missing alias or unsuccessful Elasticsearch response reports a transport failure. The standard `ElasticPerInputPages<TRow>` target retains its existing document containing Rows.

### Waiting for publication in tests

Use `await fixture.WaitUntilReadyAsync(ready)` with an asynchronous application state
probe accepting a cancellation token. Connection errors during startup are retried for
up to 30 seconds. After an edit, `await fixture.WaitForDeliveryAsync(expected: 1)`
waits up to five seconds for a cumulative successful collector delivery. Follow it
with `fixture.AssertDelivered(1)` to reject duplicates. After injected collector failures use
`fixture.AssertExportRetries(expected: 1)` to require one failed attempt and a later
204 with the identical body. Other records may arrive first. Repeated failures of
one payload may share a final acknowledgement. The fixture compares decoded body
text ordinally and cannot distinguish two records with identical contents. Pass explicit deadlines when
the application contract differs. See `cohesive snippet ElasticPublicationFixture`.

### Publication test template

Install the source template from this checkout. Run the second command from a
solution whose web application references Cohesive.Adapters.Elastic. The application
path is relative to the generated test project. The template targets .NET 10 and
includes the ASP.NET Core framework reference for offline project restores.

```sh
dotnet new install /path/to/cohesive/eng/templates/publication-test
dotnet new cohesive-publication-test --application ../../src/Orders/Orders.csproj -o tests/Publication.Tests
dotnet run --project tests/Publication.Tests
```

The initial executable verifies the loopback fixture with a synthetic write and
collector retry. Replace its sender block with your host and committed edit to test
application behavior. Wait for delivery, then check the record and monotonic timing.

```csharp
var delivery = fixture.AssertDelivery<Correction>("A",
    row => row.Location == "A" && row.Version == version,
    within: TimeSpan.FromSeconds(5), since: started);
Console.WriteLine(delivery.Delay);
```

Capture started with Stopwatch.GetTimestamp() before editing. The assertion requires
one successful replacement for that key and one matching accepted JSON record in
the window. The delay begins at the successful replacement. For multiple edits
use a fresh window and a unique predicate. JSON uses web defaults. Failed collector
attempts are checked separately with AssertExportRetries.
