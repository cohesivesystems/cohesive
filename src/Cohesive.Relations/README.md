# Cohesive.Relations

## SDK capability index

- Join related rows with `Optional`, `Children` and `On`.
- Select effective versions and expiration boundaries with `AsOf`.
- Filter and order nested collections with `Where`, `Select` and `OrderBy`.
- Map records and DTOs with `Project` and `BuildRelation`.
- Maintain grouped counts over replacements with `IncrementalGroups`, `CountDistinct`, `CountWhere`, `CountOwners` and `CountDistinctByOwnerThreshold`. Share membership across levels with `Values(...).CountByMinimumOwners(2, 3, 4)`. Scope a measure to matching rows with `Where(...)`. Filter all measures before grouping with `where:`. Group with owner metadata via `WithContext` and order composite keys via `GroupOrder.By` and `ThenBy`.
- Preview sample data and trace changes with `RootedSamples`, `PreviewAsync` and `AffectedRoots`.
- Bind PostgreSQL sources and custom readers with `PostgresRootedView` and `Input`.
- Maintain a published view with `BackfillAsync`, `ApplyAsync` and `GetAsync`.

See the [rooted view examples](rooted-view.md) for relationship and maintenance
patterns. [Incremental grouped counts](rooted-view.md#incremental-grouped-counts-over-published-rows)
run in memory over rows supplied by the caller. PostgreSQL bindings require
the PostgreSQL adapter. For execution placement and provider support, see
the [target capability reference](docs/CAPABILITIES.md).

[Order nested children and move them between roots](rooted-view.md)

[Discover and export typed queries](query-export.md)

## Maintaining a nested document index

Start with [the Load Search binding](../../eng/examples/load-search/LoadSearch.cs) for paginated backfill and incremental changes across stores. Declare a `RootedRelation<T>`, bind batched readers with `RootedPageSources`, and use the PostgreSQL adapter's `PostgresRootedView<TRoot, TDocument>`. Call `InitializeAsync` and `BackfillAsync` before `GetAsync` or `ApplyAsync(before, after)`. The [example and recovery guide](../../eng/examples/load-search/README.md) covers page limits, safe reader concurrency, recovery and plan changes.

For a page with several independent child collections, `ReadPageAsync` can assemble each
collection directly from admitted rows. For example, two stops and three notes require five
child projections instead of six combinations with two projections each. This applies to
optional left traversals with direct field mappings and one root-owned inverse per collection.
Forward lookups can extend a branch. A missing forward target, a field that reads a sibling,
a filter, tight execution bounds or active evaluation telemetry can require the general evaluator.
Both paths use the same reads, dependency keys, identity checks and collection ordering.
`EvaluateInMemoryAsync` continues to return the full flat result and evidence.

## Try a projection locally

In a .NET 10 console project with `Cohesive.Relations` installed, replace `Program.cs` with
the first [DTO projection](docs/GETTING_STARTED.md#common-local-dto-projection) and run
`dotnet run`. The guide ships in the package. It maps one load without a database
and prints the summary for `load-42`.

## Typed filters and constructor results

Use a two-parameter predicate to declare a row and an invocation input. The second parameter
supplies the input name and type. Give each query a stable ID. Each terminal owns a fresh
authoring session and lowers through the same canonical builders as an explicit query.

```csharp
var page = RelationQuery.Where((Header o, int cursor) => o.Tenant == "local" && o.Number > cursor)
    .Array("page", rows => rows.OrderBy(o => o.Number).Take(8));
```

For entity sources, import `Cohesive.Transitions.Authoring` and use the domain's existing
references. For example, an order has lines and notes, each carrying an `OrderId`.
The parent and child DTOs expose their string identities and the parent receives
`IReadOnlyList<Item>` and `IReadOnlyList<Comment>` collections.

```csharp
var items = lines.References(l => l.OrderId, orders).Project(l => new Item(l.Id, l.Units));
var comments = notes.References(n => n.OrderId, orders).Project(n => new Comment(n.Id));
var byId = orders.Where((Header o, string id) => o.Id == id && o.Tenant == "local");

var basket = byId.SingleOrDefault("basket", o => new Basket(o.Id, items.For(o)));
var details = byId.SingleOrDefault("details", o => new Detail(o.Id, items.For(o), comments.For(o)));
```

Keep each child projection in a local variable. `For(o)` marks a left traversal from the
current root inside a result constructor. All sibling collections share the same query.
A missing parent yields null. Missing children yield an empty list. The assembler groups
and orders each collection by ordinal identity. Declare tenant predicates explicitly.

Use direct, value-preserving constructors. Include the source's single string identity
exactly once per constructor. The existing identity convention prefers a declared identity,
then an unambiguous `Id` or `id` field. Destination names can differ. Missing identities,
captured property getters and unsupported expressions fail during authoring. Use the explicit
builder for hidden keys, custom child order or more complex traversals. Register a completed
query in a catalog with `QueryModelBuilder.Include`.

## Instance composition

`QueryModel` optionally groups instance-owned typed queries. Its `Queries` property exposes the same
`QueryModelBuilder` available for standalone composition. `Queries.WithInput<T>("name").Array(id, recipe)`
and `.SingleOrDefault(id, recipe)` own the isolated authoring session, parameter, finalization and registration.
The array recipe returns result rows. The nested recipe receives `(query, input, output)` and returns
`output.From(rows).Key(...)` mappings; only the outer `SingleOrDefault<TResult>` declares cardinality
and result type. Recipes perform no runtime work. Stable IDs remain
explicit; an optional display name defaults to the exact ID. `Query(existingTypedQuery)` (or builder
`Include`) still supports separately authored queries. `Definition` freezes the ordered canonical requests.
Failed recipes contribute nothing; duplicate/frozen registrations fail before invoking the recipe. A recipe
cannot reentrantly modify or freeze its model. None of this compiles queries or chooses database placement.

For nested results, `.SingleOrDefault<Detail>().From(joinedRows).Key(parent, p => p.Id, d => d.Id)`
selects the rowset separately and declares both sides of its key mapping together. The keyed collection
overload likewise takes the source key and child destination before the remaining field mappings. These
forms lower through the existing identity slots and canonical assembly, preserving null-parent behavior,
absent children, distinct children ordered by ordinal key, and conflict detection. The existing separate
`From(..., key)` / `Identity(...)` forms remain available when the grouping key is not exposed in the result.

`Cohesive.Relations` lets applications describe relationships, projections, filters, and queries in typed C# while
leaving storage placement and execution strategy to compilers and adapters.

Portable [relation drafts](docs/internals/RELATIONS_AND_QUERIES.md#portable-relation-drafts) support
explicit nested fields, statically keyed object construction, explicit `coalesce` defaults, bounded code-conditionals, key-based collection `join` and collection `select` with shape-aware
acceptance. Selectors preserve item scope and each target child's contract; source collections must
be present and non-null. Explicit `single` requires exactly one selected item, and explicit `parseInt32`/`parseInt64` convert in-range integer text. `parseDecimal` converts
invariant text without rounding. Named enum literals are checked in their owning graph. Implicit
element traversal and undeclared conversions remain unsupported.

Typed imports accept named and inline string enums only when their serialized member sets match.
Core `EnumTypeRef.IsWireEquivalentTo` owns this structural wire rule: enum names and member order are
ignored, but ordinal values must match exactly. It does not change nominal equality or fingerprints.
The comparison uses allocation-free scans intended for small closed enum sets at preparation time.
Nested result projections retain enum declarations in their row graph; enum fields remain closed
contracts through compilation and result assembly. Explicit text operations may consume enum wire
values, but an arbitrary string or a different member set does not satisfy an enum result contract.

Canonical execution IR declares `IImmutableExecutionDefinition`, so repeated typed reads share
document-owned immutable decoding. Integrity, canonical-wire, contextual semantics, and deployment
admission remain independently validated. See [immutable execution preparation](../../docs/performance/immutable-execution-preparation.md).

Hosted typed handlers retain fresh portable-value admission while delegating CLR decoding to
Core’s pooled UTF-8 boundary. Typed row, nested-result and transition projections prepare
plain JSON interpretation at binding construction; customized contracts retain JSON decoding. See [qualification](../../docs/performance/hosted-value-projection.md).

`HostedQuery<TInput, TResult>.AsObservation()` binds handlers to admitted observation storage
while retaining the original canonical contracts. Use captured `FieldPath` selectors for sparse reads
and `ObservationValue.WithFields` for immutable batch updates; unchanged subtrees can be returned
without CLR materialization. This does not turn a partial datasource projection into a complete value.
See [schema-bound observation handlers](../../docs/performance/schema-bound-observation-handlers.md).

Relation and realization fingerprints retain their existing binary profiles while streaming temporary output.
See [performance qualification](../../docs/performance/realization-fingerprints.md). Canonical immutable identity sets are reused during
query metadata construction and fingerprint encoding; see [qualification](../../docs/performance/query-identity-preparation/README.md).

## Install

```bash
dotnet add package Cohesive.Relations
```

## Author a relation

A complete `Load -> LoadDto` relation needs no hand-authored node IDs, binding names, source placement, or adapter
configuration:

<!-- docs-sync:relations-basic:start -->
```csharp
var author = RelationQuery.Expression();
var loads = author.Source<Load>();

var loadDtos = author.Project(
    loads,
    (Load load) => new LoadDto
    {
        Id = load.Id,
        Status = load.Status
    });

var relation = loadDtos.BuildRelation(dto => dto.Id);
```
<!-- docs-sync:relations-basic:end -->

The authoring session derives the logical nodes, bindings, shapes, field assignments, relation identity, display name,
and provenance. `relation` contains the canonical definition and structured validation diagnostics.

Add a relationship when the result needs another fact:

<!-- docs-sync:relations-traverse:start -->
```csharp
var author = RelationQuery.Expression();
var loads = author.Source<Load>();

var customers = author.Traverse<Load, Customer>(
    loads,
    load => load.CustomerId);

var searchDocuments = author.Project(
    customers,
    (Load load, Customer customer) => new LoadSearchDto
    {
        Id = load.Id,
        CustomerName = customer.Name
    });

var loadSearch = searchDocuments.BuildRelation(dto => dto.Id);
```
<!-- docs-sync:relations-traverse:end -->

The same traversal may become an in-memory lookup, a PostgreSQL join, bounded source reads followed by local
correlation, or another capability-compatible realization. The relation itself does not change.

## Author a single-extent schema mapping

`Cohesive.Relations.Migrations.SchemaMapping` interprets a summary extent over an operational schema. Supply two exact `ClrShapeGraphBuildResult` snapshots and the operational `RelationshipCatalog`. Each mapped extent declares one required string field with `FieldRole.Identity`. The mapping derives its identity assignment from these fields.

```csharp
var mapping = SchemaMapping.Define<OrderSummary, Order>(
    new RelationId("order-summary-over-sales"), summarySchema, salesSchema, relationships,
    (summary, order) =>
    {
        var region = order.Via(orderCustomer).Via(customerRegion);
        summary.Field(s => s.RegionCode, region, r => r.Code);
    });

var relation = mapping.Pullback();
```

The mapping document embeds the exact graphs and catalog and fingerprints their canonical JSON with the field clauses. The pullback produces an ordinary `RelationDefinition` through the structural core. Each distinct path prefix contributes one required forward traversal. This first profile admits direct, exact scalar assignments reached through required, non-null, single-valued acyclic paths. Runtime evidence of reference resolution, source-cut coverage, and destination parity belongs to migration execution. [Design and qualification plan](../../docs/design/relation-data-migrations.md)

## Use it for

- DTO mapping and enrichment.
- Independently invoked row and aggregation queries.
- Application read models, API results, integration payloads, and reports.
- Field-demand, dependency, lineage, and missing-input analysis.
- Relation-derived materialized views and targeted rebuild planning.
- Portable execution across supplied objects and registered physical sources.

## How execution stays honest

The canonical relation/query document, lowered from source, is the semantic authority that every interpretation
consumes. An invocation selects results and parameters;
compilation derives the exact fields and operations it needs. A target must prove those requirements against its
capabilities and operating boundaries. Unsupported semantics and incomplete source evidence produce structured
diagnostics rather than a weakened query or a misleading empty result.

The expression API is the normal application surface, and the structural core (`RelationQueryAuthoringCore`) is its
escape hatch. There is one core with two entry points: `RelationQuery.Structural()` starts a standalone structural
definition, and `author.Structural` exposes the core underneath an expression session, so expression authoring can
resume over structural nodes. Both are source:
they are what people and agents edit and review, and both lower to the same canonical document, which is never edited
by hand. Constructing the document directly is reserved for the lowering pipeline, document serialization and
persistence (`RelationQueryJsonSerializer`), and compiler tests.
The COHIR001 analyzer reports direct construction of marked types outside their declaring assembly and
explicitly declared producer assemblies. Importers and generators emit source through either
API, so their output is reviewed like any other change. Draft producers, such as inference, author a draft through the
structural core and finish with `BuildDraft`, which derives the draft's projection, slot, and candidate identities and
returns a `RelationDraft` for review and later acceptance. `CanonicalEnrichedRelationConformanceTests` checks that
expression and structural authoring of the same relation produce identical serialized documents and fingerprints.
A canonical projection from the document back to C#, and a dedicated Cohesive syntax, do not exist yet.

## Continue

- [Getting started](docs/GETTING_STARTED.md) builds, evaluates, and enriches a relation.
- [Execution and adapters](docs/EXECUTION_AND_ADAPTERS.md) covers supplied facts, acquisition, placement, and native
  compilation.
- [Diagnostics](docs/DIAGNOSTICS.md) explains incomplete evidence and requirement gaps.
- [Capability reference](docs/CAPABILITIES.md) is generated from the implemented target profiles.
- [Migration](docs/MIGRATION.md) covers the retired relation-query stack.
- [Internals](INTERNALS.md) retains the complete semantic model, compiler architecture, use cases, and design
  rationale.

Adapter-specific guides are available for
[`Cohesive.Adapters.Postgres`](../adapters/Cohesive.Adapters.Postgres/README.md),
[`Cohesive.Adapters.Cosmos`](../adapters/Cohesive.Adapters.Cosmos/README.md), and
[`Cohesive.Adapters.Elastic`](../adapters/Cohesive.Adapters.Elastic/README.md).

## Typed row-query results

Expression authoring can retain a typed input and public application result with
`BuildQuery(id, name, rows, parameter, result: values => ...)`. The returned
`RelationQuery<TInput,TResult>` captures the existing canonical query, shape documents and relationship
catalog without compiling or selecting a backend. Its row type is inferred and can be anonymous;
constructor projections still require verified direct field initialization/getters. `Where` retains a
focused binding for the existing typed traversal/projection overloads.

The `result` callback is a local presentation projection of complete typed rows. It explicitly handles
empty results and nesting; it is not serialized as portable query semantics. The shared boundary performs
observation decoding, so consumers invoke a typed prepared query instead of maintaining intermediary
DTO conversions. This convenience currently requires one exact invocation parameter and one row result;
additional or foreign parameters fail closed. Existing structural query and HostedQuery APIs retain their
separate responsibilities. See the [fulfillment example](../../eng/examples/aspire-first/README.md) for
backend registration and fluent API binding.

Prepared typed readers implement `IRelationQueryReader<TInput,TResult>` and retain the exact authored
`Definition`; HTTP bindings can accept that object without taking a dependency on its backend. The narrower
`IRelationQueryRowsReader` contract describes complete bounded rows before typed projection, including
missing-field versus null semantics. Neither contract silently discards partiality or adds retry.
These convenience contracts do not replace `IRelationQueryEvaluator`: the existing composed execution path
supports cross-source joins and retains phase artifacts, requirement gaps and source-read traces. Native
PostgreSQL selection remains explicit; no automatic native-versus-federated dispatcher is introduced.

### Preparation exception migration (unreleased PR405)

`RelationQueryPreparationException` now derives from `PreparationException`, which derives from
`InvalidOperationException`; it no longer derives from `ArgumentException`. Callers previously using
`catch (ArgumentException)` for preparation must catch `RelationQueryPreparationException` or the shared
`PreparationException` instead. Argument validation errors remain separate. The previous default
`relationQuery.preparation.invalid` code is replaced by `relationQuery.preparation.semantic` or
`relationQuery.preparation.physical`, based on the failed preparation phase. Update code-based handlers
accordingly. Explicit `relationQuery.subplan.*` codes retain their meanings, including `resultUnsupported`
for a successfully compiled query whose result contract is not supported by subplans. Original semantic
and physical compiler evidence stays available. No compatibility catch or code alias is introduced.


### Fluent query rows and array results

Focused nodes use `Where` and `Select`; joined nodes retain both bindings for a two-argument `Select`.
`Join` means inner join and `LeftJoin` preserves unmatched left rows. Typed `Traverse` and
`TraverseInverse` optionally accept a result selector over the starting and related rows, so application
code need not manually carry `.Binding` values into a session-level projection.

```csharp
var demand = orders.TraverseInverse(reservationOrder,
    (order, reservation) => new Demand(order.Id, reservation.Sku));
var definition = demand
    .LeftJoin(inventory, (row, item) => row.Sku == item.Sku)
    .Select((row, item) => new Availability(row.OrderId, item.Available))
    .BuildArrayQuery(id: new("availability"), name: new("Availability"), parameter: orderId);
```

Use `orders.Join(ticketTotals, (o, t) => o.Id == t.OrderId && o.Remaining == t.Units).Left`
when the next operation needs the existing order row. The left row appears once per matching
pair. A left outer join also retains an unmatched left row.


This is expression authoring, not `IQueryable` or deferred backend execution. `BuildArrayQuery` captures a
`RelationQuery<TInput, TRow[]>`; adapters still own compilation and execution. It returns an empty array
for no complete rows and preserves declared ordering only. No allocation or throughput guarantee is
claimed for result assembly. Traversal retains existing left/missing-value semantics; selectors lower to canonical IR
rather than executing arbitrary CLR callbacks. Existing session ownership and visibility checks apply.

Result assembly is explicitly named `RelationQuery<TInput,TResult>.AssembleResult(rowsOrOutcome)`.
It consumes already acquired complete rows/outcomes and performs no IO. Session `Project` still authors
canonical projection nodes; fluent `Select` is its typed row-chain surface. `BuildArrayQuery` constructs
a definition, making the declaration/execution boundary visible at the call site.

Consumer migration (Ari/Ito included when adopting a release containing this change): update fluent
`Project` to `Select`, fluent left joins to `LeftJoin`, and typed-query `Project` to `AssembleResult`.
Explicit session `Project`/`Join` remain available for structural/multi-binding work.
The unshipped PR408 terminal `ToArray` is now `BuildArrayQuery`. These are source-breaking renames;
no compatibility aliases are retained. Alpha.132 contains the previous surface (as does alpha.131 for
APIs present there); publishing this PR and upgrading downstream consumers are separate steps. This PR
updates in-repository consumers only and does not claim Ari or Ito have adopted the changes.

### Reader consistency and reusable physical preparation

`IRelationQueryReader<TInput,TResult>.Consistency` describes all reads contributing to one result.
`SingleSnapshot` requires one shared observation snapshot; `IndependentSources` permits independent
observations, including multiple reads from one database. Native PostgreSQL statement readers report the
former; composed and subplan readers report the latter. Service/API binding checks the declared requirement
before publishing routes, and rechecks it when reusing a cached reader. This is a guarantee contract,
not an automatic downgrade based on the number of databases.

`RelationQueryPhysicalPreparation` retains validated interpreter and physical planning evidence for reuse
at runtime binding. Affinity checks preserve the exact semantic compilation, placement and policy; this
never caches parameters, source observations or results.

Evaluator-owned preparation must not retain the evaluator through a cache value: a shared request can
outlive tenant-scoped evaluators and their source readers. Static compilation remains request-scoped;
discarding an evaluator releases its physical context. The [lifetime qualification](../../docs/performance/relation-evaluator-lifetime/README.md)
records the retaining cycle, collectability regressions and matched X12 heap measurements.

### Hosted typed query admission

Hosted typed Query admission prepares the framework CLR contract once and reads ordinary envelopes directly
from observation fields. Customized members retain their owning JSON converters; explicitly immutable
projections can be reused without rebuilding their graph. Portable contract admission still runs per decode.
See [prepared observation projections](../../docs/performance/prepared-observation-projections.md) for scope
and qualification.

## One rooted nested relation for live reads and materialization

Finish a parameter-free nested mapping with `BuildRelation(new("orders/details/relation"))`.
The returned `RootedRelation<OrderDetails>` retains one canonical relation request, including its
field and child-collection assembly. `relation.ReadById(new("orders/details"))` derives a typed
live query by inserting a string identity predicate at the root source. Joins, partition filters,
result mappings and child ordering are retained; the generated query cites the exact relation
fingerprint in its provenance. No provider is chosen or query compiled during authoring.

The first supported rooted nested form is one root source, filters, relationship traversals and
projections. Parameters and cross-root operators (paging, aggregation, distinct selection and
independent source joins) are rejected at definition validation. Supporting those requires an
explicit per-root interpretation rather than silently changing their meaning during keyed reads.
The identity mapping must be a direct root string field and must match the supplied root identity
when materialization executes.

The raw relation still returns flat rows (`ManyPerRoot`). Its optional canonical `Assembly` describes
the nested value independently of that raw shape. Both live reads and the existing materialization
hydration pipeline apply the same assembly. Materialization groups complete rows by root, preserves
contributing occurrences, emits at most one nested object per root, and rejects conflicting copies
or incomplete evidence. `MaterializationRelationReference.ValueShape` identifies the assembled
value; `Output.Shape` continues to describe the raw Relations output. Existing relations without an
assembly keep their previous behavior and fingerprints.

Grouping and child dictionaries consume memory proportional to the bounded hydrated row batch;
this is not a streaming or zero-allocation claim. Existing physical read/row limits still apply,
and target write limits must also account for the assembled object's size. The mechanism does not
add snapshot isolation across stores, activate a feed, choose a target, or publish a generation.

### Live and materialized read selection

`RelationQueryReadPolicy` is a per-query host selection, not part of the portable API
contract. Its default `Source` is `Live`; `ConsistencyFor(liveRequirement)` preserves
the caller's explicit live guarantee. Selecting `Materialized` requires
`AcceptEventualConsistency=true` and yields `Eventual`. Unknown source/consistency
values fail at admission. It does not assume PostgreSQL, a particular API endpoint,
a configuration section name, or a default live snapshot guarantee. Applications can
bind the record with ordinary `IConfiguration` and share that selection between
infrastructure admission, endpoint binding and storage composition. It is neither
generation-readiness evidence nor automatic fallback policy.

### Reusable local DTO mapping

```csharp
var mapping = RelationDtoMapping.Create(
    (Load load) => new LoadSummaryDto(load.Id, load.Status, load.Amount));
var dto = await mapping.MapAsync(load);
var batch = await mapping.MapManyAsync(loads);
```

Import `Cohesive.Relations.Mapping`. This prepares one canonical supplied-only relation and DTO mapper;
source admission, semantic execution and validation remain the existing authorities. Batches preserve order
and repeated inputs, with an explicit complete-input bound. DTOs need no identity member. The facade retains
inspectable compilation artifacts and an explicitly identified `EvaluateAsync` path for detailed outcomes.
It inherits the scalar DTO mapper boundary and does not execute the projection as a direct CLR delegate.
See [the complete quickstart](docs/GETTING_STARTED.md#common-local-dto-projection) for the example, provenance,
ownership, bounds, failures and the expanded authoring path.

### Composed DTO relations

Focused branches support `Aggregate<TDto>(g => g.Group(...).Sum(...))` and
`Join(right, predicate, projection)` / `LeftJoin(right, predicate, projection)`. These delegate to the existing
canonical aggregate, join and projection operations. Prepare a composed mapping with
`RelationDtoMapping.Create(root, output, mode: RelationOutputMode.ZeroOrOnePerRoot)` and pass an explicitly
configured evaluator and invocation to `MapAsync`. Source acquisition, unique-key evidence, completeness,
missing values, cardinality, numeric rules and provenance retain their existing authorities.
See the [three-source example](docs/GETTING_STARTED.md#compact-joins-and-grouped-totals) for the complete
load/customer/line-item declaration, result, binding requirements and exact equivalence to expanded authoring.

For a composed mapping's common complete-root invocation, use
`await mapping.MapAsync(evaluator, loadValues, load => load.Id)`. Optional `evaluation:` supplies a caller-owned
invocation identity; the default is operation-local. `EvaluateAsync` accepts the same inputs for retained phase
results. These overloads delegate to the existing evaluation builder and Supply admission; parameters, partial
root evidence and explicit partitions use the full builder. Source identities, evaluator binding and resource
limits are explicit, with cancellation checked before enumeration and between roots.

### Reading a relation with no input

For a whole collection, capture the rows with `rows.BuildArrayQuery(id, name)`.
Prepare the query with the same row and byte bounds as a parameterized query.
With `Cohesive.Relations.Execution` in scope, `await reader.ReadAsync(ct)` returns
the complete typed array. An empty collection returns an empty array. Capture
rejects a query that declares an invocation parameter when this overload is used.

## Grouped sums

Project scalar or composite grouping keys and one or more exact sums into records or anonymous rows:

```csharp
var demand = lines.GroupBy(line => new { line.OrderId, line.Sku })
    .Select(g => new { g.Key.OrderId, g.Key.Sku, Units = g.Sum(line => line.Quantity) });
```

Include every key component in the constructor (or project the entire key). Aliases and reordered
fields are supported. Use a subsequent row projection to hide keys. The selector lowers to the
same aggregate as explicit `Aggregate` authoring, with the same numeric and placement checks.

### Integer totals and grouped predicates

Widen the selector to sum Int32 fields into Int64. The next group can sum those
totals directly. For example, given a quota per device and channel, keep devices
whose total matches the expected reading and whose channels all stay within quota.

```csharp
var channels = readings.GroupBy(r => new { r.Device, r.Channel, r.Expected, r.Quota })
    .Select(g => new { g.Key.Device, g.Key.Channel, g.Key.Expected, g.Key.Quota,
        Units = g.Sum(r => (long)r.Units) });
var devices = channels.GroupBy(c => new { c.Device, c.Expected })
    .Where(g => g.Sum(c => c.Units) == g.Key.Expected && g.All(c => c.Units <= c.Quota))
    .Select(g => new { g.Key.Device });
```

Built-in integer widening also works in projections and guarded left joins.
For example, `required <= (stock == null ? 0L : (long)stock.Units)` keeps the
comparison in the relation. Byte and Int16 values use the portable Int32 domain.
Widening into Int64 uses the explicit `widenInt64` capability, including inside
a conditional. Both checked and unchecked widening preserve the value. Narrowing,
lifted numeric conversions and user-defined conversions remain unsupported.

In memory and on PostgreSQL, Int32 and Int64 sums accumulate exactly and check
the result width at each group boundary. A total outside the declared range fails.
Since groups are unordered, an intermediate prefix can exceed that width if the
group total fits. An empty sum is zero. Integer sums need no decimal range
declaration. Decimal aggregates retain their existing evidence requirements.

A grouped filter and the following projection share one distinct `Sum` and
one distinct `All`. The projection can request a total the filter did not use.

```csharp
var usage = channels.GroupBy(c => c.Device)
    .Where(g => g.All(c => c.Units <= c.Quota))
    .Select(g => new { Device = g.Key, Total = g.Sum(c => c.Units) });
```

Both measures belong to one aggregate node before the filter. Repeating
a selector in both clauses reuses its value. The declared numeric width
still applies at that node, so choose a width that also fits rejected groups.
For multiple distinct sums or checks, use grouped `Select` first and filter
the projected fields.

### Grouped stock coverage

A grouped projection can return the key, `g.Sum(x => x.Quantity)` and
`g.All(x => x.Covered)` together. To preserve an unmatched right row, use a
left join and project a fallback such as `stock == null ? 0 : stock.Units`.
The right shape needs a required, non-null scalar member to prove row presence.
A matched row can still carry null in its other fields.

For direct PostgreSQL reads, declare a compound primary key with
`table.Identity(s => new { s.Location, s.Sku })`. Neither component is
individually unique. For offline execution, bind the writer rows with
`sources.BindRows(shape, stocks, s => new { s.Location, s.Sku })`.
The offline key encoding accepts integer and text components and rejects
duplicate tuples. Operations that require scalar observation-identity
evidence still require a scalar identity mapping.

### Active intervals for incremental groups

Use one logical clock to feed one or several measures. For example, count
booked vehicles by depot as reservations start and expire.

```csharp
var groups = new IncrementalGroups<string, string, string>(depot => depot);
var vehicles = groups.CountOwners();
var bookings = new IncrementalWindow<string, string[]>(groups.Replace);
bookings.Replace("truck-7", ["north"], from: 10, until: 20);
bookings.AdvanceTo(10);
var counts = groups.Snapshot((depot, g) => (depot, g[vehicles]));
bookings.AdvanceTo(20); // north disappears without another source write
```

Each owner has one interval, inclusive at the start and exclusive at the
end. Replace supersedes it immediately. Null cancels regardless of bounds.
The clock starts at zero unless initialTick is supplied. It cannot rewind.
Only membership at the requested tick matters, so jumping over an entire
interval emits nothing. Owner equality must be stable.

Omit the capture callback to detach input when replacing an owner. For
example, a caller can reuse the depot array before tick 10 without
changing which depot receives the vehicle. The SDK compiles a copier
once per value type from inferred CLR result shape metadata. It copies
stored properties recursively, skips computed getters at every depth and preserves
nulls. The consumer receives its own mutable snapshot.

Supported inputs include scalar leaves, one-dimensional arrays, List,
IList and IReadOnlyList, and ordinary DTOs with automatic properties
and a matching public constructor or public setters. The copier handles
trees of values. It does not preserve reference identity or private
state. Unsupported shapes, cycles in the declared types and polymorphic
rows require an explicit capture callback. Use `capture: row => row` only
for immutable values. A failed copy leaves the previous interval intact.

Use a single serial consumer. The window holds one sorted boundary per
owner and retains captured values only until activation. Edits and due
boundaries cost logarithmic time plus capture and consumer work. Reads
use the aggregate directly. Callbacks must not reenter. If a consumer
throws, discard both window and aggregate because external mutations
cannot be undone. The window is in memory and provides no durable replay.

### Select among overlapping intervals

For each store, show the newest active promotion to staff. Shoppers
see the newest approved promotion. Both feeds share one captured row
and one clock. The callbacks receive null when no offer qualifies.

```csharp
var staff = new Dictionary<int, Offer?>();
var shop = new Dictionary<int, Offer?>();
var offers = new LatestWindow<int, string, Offer>(StringComparer.Ordinal)
    .Select((store, offer) => staff[store] = offer)
    .Select((store, offer) => shop[store] = offer, where: o => o.Approved);
offers.Replace(7, "spring", new Offer("sale", true), 0, 20);
offers.Replace(7, "flash", new Offer("preview", false), 5, 10);
offers.AdvanceTo(5);  // staff see preview, shoppers see sale
offers.AdvanceTo(10); // both see sale

sealed record Offer(string Label, bool Approved);
```

The group and id together identify a replaceable interval. Pass null
to cancel it. Each selection filters active rows before choosing the
greatest start tick, breaking ties by lowest id under the supplied
total order. Use stable keys and an order consistent with id equality.
A correction can reveal an earlier winner. Advancing the clock emits
only the final winner per changed group and selection. An edit replacing
the winning row counts as a change even if its fields compare equal.

Register selections before use. Each maintains a sorted set per active
group. Updates touch only changed or due rows and their group indexes.
Use pure predicates and treat shared snapshots as read-only. Supply
a custom capture for unsupported types. As with IncrementalWindow,
serialize calls and rebuild all consumers after callback failure.

### Derive membership from a relation clock

A source row can declare its own validity interval. Given a record
`Booking(long From, long Until, string Depot)`, describe active bookings
once and compile the filter for incremental execution.

```csharp
var query = RelationQuery.Expression();
var now = query.Clock("dispatch");
var active = query.Source<Booking>()
    .Where(b => b.From <= now.Value && now.Value < b.Until);
var plan = active.CompileWindow(now);

var depots = new IncrementalGroups<string, Booking, string>(b => b.Depot);
var vehicles = depots.CountOwners();
var live = plan.Open<string>(
    (id, booking) => depots.Replace(id, booking is null ? null : [booking]));
live.Replace("truck-7", new Booking(10, 20, "north"));
live.AdvanceTo(10);
var report = depots.Snapshot((depot, counts) => (depot, counts[vehicles]));
live.AdvanceTo(20);
```

The clock is a required signed 64-bit query parameter. A point query
binds its value through `now.Parameter`. The window compiler interprets
the same canonical filter as a point-in-interval match, exposed on
`plan.Match`. Each Open creates independent clock state. The durable
query carries the parameter and predicate. Monotonic advancement is
a property of this in-memory execution mode.

The compiler accepts a single direct source, two direct long properties
and one clock with inclusive start and exclusive end. Operand reversal
and conjunct order are immaterial. A different clock, an additional
filter or unsupported bound fails at compilation. Replace reads the two
bounds when ingesting a row. Pass null to remove it. The same snapshot,
error and single-consumer rules as IncrementalWindow apply.

### Differentiate a grouped report

A clock-filtered source can drive several reports. Declare the key of
the replaceable source row and the aggregate expressions. For example,
assume Booking has Id, From, Until, Confirmed, Depot and an array of
Items with Sku and Damaged fields.

```csharp
var query = RelationQuery.Expression();
var clock = query.Clock();
var bookings = query.Source<Booking>()
    .Where(b => b.From <= clock.Value && clock.Value < b.Until)
    .Differentiate(clock, b => b.Id);
var available = bookings.Rows
    .Where(b => b.Confirmed)
    .SelectMany(b => b.Items)
    .Where(i => !i.Damaged)
    .GroupBy((b, i) => b.Depot);
var coverage = available.Select((depot, g) => new
{
    Depot = depot,
    Bookings = g.CountOwners(),
    Skus = g.CountDistinct(i => i.Sku),
    Shared = g.CountShared(i => i.Sku)
}, 2, 3);

bookings.Replace(booking);
bookings.AdvanceTo(10);
var sharedByTwo = coverage.Snapshot(2);
bookings.Remove(booking.Id);
```

For an unclocked source use query.Source&lt;Booking&gt;().Differentiate(b => b.Id).
Rows.Select projects a required reference and Rows.GroupBy groups single
rows directly. SelectMany accepts a list per owner. Reuse the grouping
for multiple Select calls. Count counts rows, CountWhere counts matches
within each group, and CountOwners counts each owner once. CountDistinct
and CountShared skip null values. A shared value needs the requested
number of distinct owners, regardless of duplicates within each owner.

The clock filter uses the canonical interval plan. The rest of this
in-memory pipeline compiles typed CLR expressions, including the aggregate
projection, into owner contributions and counter reads. An edit evaluates
the old and new membership via the retained contribution and a fresh
capture. Only the edited owner's new children are enumerated. Clock
changes consume captured contributions without rerunning selectors.
Snapshots sort and project groups. Report declarations close on first use.

Use pure, total selectors with immutable keys and selected values.
Capture runs on ingestion even for a future activation. A failure during
capture preserves the previous state across reports. A failure during
publication requires rebuilding the entire instance. This serial operator
does not persist plans or state and does not differentiate arbitrary joins,
nested collections or user-defined aggregate functions.

### Save a differentiated report definition

For owner replacements with one child collection, use the versioned
`DifferentialPlan` in `Cohesive.Relations.IR`. The serialized document
contains the source, owner, optional logical clock and filter, expansion,
branch predicates, ordered group keys, named counts and supported minima.
For example, a depot needs to know how many SKUs are shared by two or
three confirmed bookings at a given tick.

```csharp
var q = new DifferentialQuery<Booking, Line>();
var plan = q.Define(b => b.Id, b => b.Items, [
    new([new(q.Row(b => b.Depot))], [
        new("coverage", [new("shared", CountDomain.Shared, q.Item(i => i.Sku))], [2, 3])
    ], q.Row(b => b.Confirmed), Expr.Not(q.Item(i => i.Damaged)))
], clock => b => b.From <= clock.Value && clock.Value < b.Until);

var saved = plan.Serialize();
var live = new DifferentialExecution<string, Booking, Line>(DifferentialPlan.Deserialize(saved));
var report = live.Report<(string Depot, int Shared)>("coverage");
live.Replace(booking);
live.AdvanceTo(10);
var sharedByTwo = report.Snapshot(2);
```

Use standard relation JSON and matching CLR shapes at the receiver.
Deserialization checks the wire version. Opening binds fields, checks
the graph and compiles all reports before accepting edits. The constructor
of each result takes the key columns followed by the counts in declaration
order. Opening registers reductions even if a consumer binds after the
first edit. Bind each result type once to compile its constructor against
the typed key and maintained counts. Single keys retain their scalar type.
Composite keys use nested value pairs. Snapshots construct the requested
result directly without allocating intermediate column arrays per group.
Snapshot order follows the key vector, with
ordinal string comparison and explicit null placement.

This execution profile accepts required property paths, string, Int32,
Int64, Boolean and Guid identities and keys (including null string groups),
Boolean fields, negation, conjunction, null equality and minimum list
cardinality. Row and distinct-value counts can carry an item predicate,
including shared-value counts. Owner counts use the entire eligible group.
Use a branch filter to exclude contributions from every measure. The
document carries the definition only. Restore the current owner rows and
clock separately. The interpreter is serial and in memory. It does not
translate arbitrary CLR callbacks, joins or custom aggregates.

Canonical reports share one sorted array of live bucket references per
grouping. Counts can change without changing that order. Creating or
removing any group drops the array, even if a replacement immediately
recreates the same key. The next read sorts again. Each snapshot still
returns fresh results. Caller-supplied comparers are evaluated on each
read because their behavior can change independently of the data.

For up to eight input children, owner-aware measures check earlier
captured values in the same group and column. Larger inputs use a
temporary hash set to bound the work on high fan-out owners.

### Differentiate overlapping candidates

Suppose each store has several offers. The public report counts products
from the latest approved offer for each store. A hidden winner contributes
nothing, even if an older offer is visible.

```csharp
var q = new DifferentialQuery<Offer, Product>();
var plan = q.DefineLatest(o => o.Store, o => o.Id, o => o.Products,
[
    new([new(q.Item(p => p.Category))],
        [new("public", [new("stores", CountDomain.Owners)], [])],
        ParentFilter: q.Row(o => o.Visible))
        { Eligible = q.Row(o => o.Approved) }
], clock => o => o.From <= clock.Value && clock.Value < o.Until);

var live = new LatestDifferentialExecution<int, string, Offer, Product>(
    DifferentialPlan.Deserialize(plan.Serialize()));
var report = live.Report<(string Category, int Stores)>("public");
live.Replace(new Offer(7, "A", 0, 12, true, true, [new("fruit")]));
live.Replace(new Offer(7, "B", 5, 10, true, false, [new("tea")]));
live.AdvanceTo(5);
var hidden = report.Snapshot(); // empty
live.Remove(7, "B");
var restored = report.Snapshot(); // ("fruit", 1)

sealed record Product(string Category);
sealed record Offer(int Store, string Id, long From, long Until,
    bool Approved, bool Visible, Product[] Products);
```

The version 2 plan records the candidate id and tie direction in LatestBy.
A replacement addresses the pair (owner, candidate id). Use non-null scalar
keys. Moving an identity requires removing the old pair. The clock filter
defines active rows. Each group applies Eligible, takes the greatest start
per owner and breaks ties by candidate id (ascending by default, ordinal
for strings). ParentFilter, expansion, ItemFilter and counts follow selection.
Omitting Eligible admits every active row. Share a group across reports
that use the same ranking and filters.

One LatestWindow captures rows and maintains the ordered indexes. The
existing differential grouping compiler receives winner changes only.
Use snapshot-compatible DTOs and total selectors. A caller must discard
the execution after a callback failure. The plan round-trips without
carrying clock state, scheduled rows or aggregates. Existing version 1
plans keep their previous wire format and execution entry point.

### Share report definitions across source policies

Define a fragment over the business row. Use its plan directly for current
rows or bind the same definition to a nested property on a timed source.

```csharp
var stores = new DifferentialQuery<Store, Product>();
var count = new DifferentialCount("stores", CountDomain.Owners);
var coverage = stores.Fragment(s => s.Id, s => s.Products,
[
    new([new(stores.Item(p => p.Category))],
        [new("preview", [count], []), new("public", [count], [])])
]);

var offers = new DifferentialQuery<Promotion, Product>();
var scheduled = offers.Define(coverage, o => o.Store,
    clock => o => o.From <= clock.Value && clock.Value < o.Until);
var latest = offers.DefineLatest(coverage, o => o.Store, o => o.Id,
    clock => o => o.From <= clock.Value && clock.Value < o.Until,
    eligible: new Dictionary<string, Expression<Func<Promotion, bool>>> { ["public"] = o => o.Approved });

var current = new DifferentialExecution<int, Store, Product>(coverage.Plan);
var timed = new DifferentialExecution<int, Promotion, Product>(scheduled);
var ranked = new LatestDifferentialExecution<int, string, Promotion, Product>(latest);
static IncrementalReport<(string Category, int Stores)> Public(IDifferentialReports reports)
    => reports.Report<(string, int)>("public");

sealed record Store(int Id, Product[] Products);
sealed record Product(string Category);
sealed record Promotion(string Id, Store Store, long From, long Until, bool Approved);
```

Binding prefixes the owner, collection and parent fields with the source
path. Item fields stay relative to the expanded item. Eligibility applies
to the outer row before selection. Supply typed predicates over the outer
row using System.Linq.Expressions. To test a nested flag, select its path
explicitly, for example `o => o.Store.Published` if Store declares Published.
Fragment creation requires unique ordinal report names. Binding rejects
unsupported predicates such as constants before opening the execution. Unspecified
reports admit every candidate and unknown names are rejected. The compiler
separates reports with different eligibility into independent groups.
Each resulting plan is ordinary v1 or v2 IR and can be serialized on its
own. The fragment has no clock or runtime state.

### Filter winners and apply effective corrections

Use `eligible` to remove candidates **before** selection. Use
`afterSelection` to hide a winner without falling back. Both dictionaries
take outer-row predicates by report name. The compiler combines the
second predicate with the fragment's parent filter and splits groups
where policies differ. Both filters survive version 2 plan serialization.

For example, the public report below ranks approved promotions. A
temporarily hidden promotion still wins but contributes no products.
The preview report has no such restrictions. Reuse the Store, Product
and coverage fragment from the previous example.

```csharp
var query = new DifferentialQuery<Listing, Product>();
var plan = query.DefineLatest(coverage, x => x.Store, x => x.Id,
    clock => x => x.From <= clock.Value && clock.Value < x.Until,
    eligible: new Dictionary<string, Expression<Func<Listing, bool>>>
        { ["public"] = x => x.Approved },
    afterSelection: new Dictionary<string, Expression<Func<Listing, bool>>>
        { ["public"] = x => !x.Hidden });
var run = new LatestDifferentialExecution<int, string, Listing, Product>(plan);
var edits = run.Corrections<string, Review>(StringComparer.Ordinal,
    (basis, edit) => basis with { Approved = edit.Approved, Hidden = edit.Hidden });
edits.Replace(7, "sale", "audit", new Review(true, true), 3, 6);
run.Replace(new Listing("sale", new Store(7, [new Product("fruit")]), 0, 10, true, false));
run.AdvanceTo(4);
edits.Remove(7, "sale", "audit");

sealed record Listing(string Id, Store Store, long From, long Until, bool Approved, bool Hidden);
sealed record Review(bool Approved, bool Hidden);
```

Imperative windows expose the same correction API. Each selection has
its own candidate and winner predicates.

```csharp
var window = new LatestWindow<int, string, Listing>(StringComparer.Ordinal)
    .Select((store, winner) => Console.WriteLine(winner?.Id),
        where: x => x.Approved, afterSelection: x => !x.Hidden);
var edits = window.Corrections<string, Review>(StringComparer.Ordinal,
    (basis, edit) => basis with { Approved = edit.Approved, Hidden = edit.Hidden });
```

Register layers before the first write or advance. Within each layer,
`Replace(group, candidateId, revisionId, edit, from, until)` addresses one
revision. Use null or Remove to retract it. Active revisions use half-open
intervals. Latest start wins, then lowest revision by the supplied comparer.
Revisions can precede the base and survive its removal. Only an active
base contributes. Advance the parent clock alone. A jump resolves all
layers before publishing at most one visible change per group and selection.

Each layer merges its winning edit in registration order, starting from
the original captured base. The result enters selection at the original
rank. Differential merges must preserve the owner, candidate id and
interval. Use pure total functions over immutable snapshots. Default
capture copies supported DTOs, or pass a custom capture. Discard the
execution after merge or consumer failure. Corrections and merge delegates
are runtime state. Register them again when opening a serialized plan.

## Rank distinct child keys across selected owners

### Portable rankings

A catalog selects the latest published listing per shop. When two shops
list the same product, its placement goes to the earliest selected start,
then the lowest shop ID. Add the ranking to the source plan before export.
Here q is the DifferentialQuery<Listing, Product> used to build a latest
selection plan whose catalog report already filters unavailable items.

```csharp
var portable = plan.WithRanking(q.RankByKey(
    "placement", "catalog", product => product.Code, listing => listing.From));
var restored = DifferentialPlan.Deserialize(portable.Serialize());
var run = new LatestDifferentialExecution<string, string, Listing, Product>(restored);
var placement = run.Ranked<string>("placement");
var owners = placement.Winners();
var displaced = placement.LossCounts();
```

Inspect restored.Rankings to see each name, source report, child key,
parent rank, rank direction and owner tie direction. Rankings share
the selected report input before grouping, count filters and thresholds.
Each owner contributes once per distinct key. A change to the winner
updates the loss count of a promoted competitor even without an edit to
that competitor. A descending tie direction also orders loss rows by
descending owner. Key snapshots use ascending order.

WithRanking returns a version 3 plan. Both plain DifferentialExecution
and LatestDifferentialExecution bind these outputs at open, even if the
caller first reads them after edits. Version 1 and 2 plans keep their wire
format. Older readers reject version 3. Only the definition travels.
Register application correction callbacks and replay state on a fresh
execution. Portable rankings require a non-null scalar key, Int64 rank and
built-in ordering. Use the execution-time operators below for custom
comparers or arbitrary computed selectors.

### Execution-time rankings

Suppose a catalog selects the latest published listing per shop. Each
visible product belongs to the shop with the earliest selected listing
start, then the lowest shop ID. A shop can lose some products and keep
others. Continue a named DefineLatest branch before the first write.

```csharp
// run is LatestDifferentialExecution<string, string, Listing, Product>.
// Listing.From is the original start. Product.Code is a string.
IRankedKeys<string, string> placement = run.SelectedItems("catalog")
    .RankByKey(product => product.Code, listing => listing.From);

// After replacements, correction edits or a clock advance:
var owners = placement.Winners();       // (Key, Owner), ordered by key
var displaced = placement.LossCounts(); // (Owner, Count), positive counts only
```

SelectedItems reuses the named report's eligibility, selected parent,
post-selection and parent filters, collection expansion and item filter.
It runs before grouping, measure filters and thresholds. SelectedRows
returns the same filtered parents for a different SelectMany projection.
These downstream operators are registered at execution time. Reattach
them after opening a serialized plan. Neither path needs another clock.

For a LatestWindow use SelectWithStart to receive the selected value and
original start after corrections, including null on loss. Attach it to
the existing window before writes, alongside other selections.

```csharp
var placement = new RankedKeys<string, string>();
window.SelectWithStart((shop, listing, start) =>
{
    if (listing == null) placement.Remove(shop);
    else placement.Replace(shop, start,
        listing.Products.Where(p => p.Visible).Select(p => p.Code));
}, where: listing => listing.Published);
```

RankedKeys.Replace takes the owner's complete current key set. Empty
input retracts all claims. Repetitions count once per owner. Lowest long
rank wins, then lowest owner. Optional rankOrder, ownerOrder and keyOrder
comparers control priority and output ordering. Strings default to ordinal.
Use immutable non-null keys, pure selectors and total orders consistent
with equality. Each update visits the old and new keys, updating ordered
competitors and transferring credits to promoted owners. Reads sort only
output rows. Serialize access and rebuild after a publication failure.

## Observe selected parents from a compiled latest report

When a downstream index needs changes to individual winners, register
once on LatestDifferentialExecution before the first edit or clock advance.

```csharp
run.ObserveSelected("catalog", (shop, listing, start) =>
{
    if (listing is null) index.Remove(shop);
    else index.Replace(shop, listing, start);
});
```

The report supplies the corrected winner after eligibility, post-selection
and parent filters. The start is the original interval start. A hidden
or lost owner sends null and zero. Accept repeated removals. The parent
contains its complete collection before child filters and grouping.
All corrections and clock changes flow through the same selection.
Treat rows as immutable. Update consumer state synchronously without
reentering the execution. Rebuild both after a callback failure.
This is a runtime subscription. Reattach it after opening a serialized plan.

## Allocate limited capacity across owners

Use CapacityAllocation instead of independent rankings when owners can
choose alternatives and keys can accept multiple owners. For a compiled
latest catalog, reuse the selected parent and filtered child rows before
grouping. Register before writing and reattach after opening a serialized plan.

```csharp
ICapacityAllocation<string, string> placement = run.SelectedItems("catalog")
    .AllocateByKey(product => product.Code, listing => listing.From);
placement.SetCapacity("camera", 3);
placement.SetDemand("shop", priority: 5, maximumUnits: 2);
var assignments = placement.Awards();   // (Key, Owner), key then owner
var missing = placement.Shortages();    // (Owner, Missing), positive only
```

For independent updates or a LatestWindow, use the standalone form with
the same settings and snapshot methods.

```csharp
var placement = new CapacityAllocation<string, string>();
window.SelectWithStart((shop, listing, start) =>
{
    if (listing is null) placement.Remove(shop);
    else placement.Replace(shop, start,
        listing.Products.Where(p => p.Visible).Select(p => p.Code));
}, where: listing => listing.Published);
```

Owners choose in descending signed priority, ascending long rank, then
ascending owner order. Each takes available distinct keys in ascending
order up to its ceiling. Unserved choices count toward demand even when
disabled. Demand is capped by the distinct choice count. Default settings
are one slot per key, priority zero and unlimited demand. Negative capacity
or demand throws ArgumentOutOfRangeException. Zero is valid. Settings
survive removal. String ordering is ordinal. Use immutable comparable
IDs and serialize operations. Edits revisit affected connected components,
including losing claims. One connected graph can require a full pass.
Snapshots sort only output rows. This execution-time operator keeps
settings in memory. Restore them when rebuilding the execution.

## Compose allocation policies

Both standalone CapacityAllocation and the ICapacityAllocation returned by
AllocateByKey support per-owner rules. For example, a shop needs at least
two products and prefers specific models.

```csharp
var policy = AllocationPolicy<string>.Default
    .Prefer(new[] { "camera", "lens" })
    .RequireAtLeast(2);
placement.SetPolicy("shop", policy);
```

Each method returns an immutable policy and replaces only its own rule.
Prefer captures distinct keys in first-listed order. It never adds claims.
Unlisted choices follow in ascending order. RequireAtLeast rejects a negative
minimum with ArgumentOutOfRangeException. If fewer choices are available
than required, even because of a demand ceiling, the owner takes nothing.
Later owners can use every released slot. Shortages count unmet demand,
independent of the minimum. Award snapshots retain key and owner ordering.

SetPolicy replaces both rules immediately and survives owner removal.
Pass AllocationPolicy<string>.Default to reset them. Restore policies
alongside capacities and demand after reopening a compiled plan.

## Shared resources and atomic proposals

Both CapacityAllocation and the ICapacityAllocation returned by AllocateByKey
support these settings independently of SetPolicy, SetDemand and SetCapacity.

```csharp
placement.SetEligible("shop", "drone", false);
placement.SetResources("camera", ["technician", "studio"]);
placement.SetResources("lens", ["technician"]);
placement.SetResourceCapacity("technician", 2);
placement.SetAtomicProposals("shop", [["camera", "lens"]]);
```

Eligibility defaults to true. Blocking an owner/key pair affects awards only,
never the number of claims used for demand. Each key award uses one key
slot plus one slot of each distinct resource. Resource IDs use the key type
in a separate namespace. Limits default to unlimited. Negative limits throw
ArgumentOutOfRangeException before mutation.

Each owner can have several disjoint proposals. Each proposal is a distinct
set tried once at the first claimed member in preference order. All members
must be claimed, eligible and fit remaining demand and capacities together.
Failure skips the whole set and allows later alternatives. Other keys are
singleton attempts. The owner minimum applies last and releases all slots
on rejection. Overlapping proposals throw ArgumentException.

SetResources and SetAtomicProposals snapshot and replace their lists.
Pass [] to clear. Settings survive withdrawal. Updates reallocate connected
claims, including competitors on both sides of a resource move. Restore
settings when rebuilding an execution.

## Composing allocation strategies

SetStrategy works on both CapacityAllocation and the ICapacityAllocation
returned by AllocateByKey. It is independent of SetPolicy (order and minimum),
demand, eligibility and shared resources.

```csharp
var strategy = AllocationStrategy<string>.Default
    .FirstFeasible([["camera", "lens"], ["compact"]], required: true)
    .FirstFeasible([["tripod"], ["stand"]])
    .Require(keys => keys.Count <= 4);
placement.SetStrategy("shop", strategy);
```

Each FirstFeasible captures an ordered list of nonempty sets. Members
can overlap within one choice. At the first claimed member of the union
in preference order, try sets in supplied order until one fits. Skip
remaining members of that union. Separate choices must have disjoint
domains. Unmentioned claims are tried individually. Required choices
must succeed even if never reached. An empty outer list adds no rule.
Require adds a final predicate. All predicates and the minimum must pass
or all tentative awards are released. There is no backtracking.

Explicit choices or a custom selector supersede standing SetAtomicProposals.
The standing groups can still be updated. SetStrategy(owner,
AllocationStrategy<string>.Default) restores the latest standing groups.
Settings survive owner withdrawal. Restore them when rebuilding.

For other policies, supply a deterministic synchronous C# function.

```csharp
placement.SetStrategy("shop", AllocationStrategy<string>.Custom(turn =>
{
    if (!turn.TryTake("camera", "lens")) return turn.TryTake("compact");
    if (turn.Taken.Count < turn.Need) turn.TryTake("tripod");
    return true;
}));
```

The callback replaces selection. It can use turn.Keys in preference order
and call TryTake with a key or array. Each attempt is atomic. Empty attempts,
unclaimed, ineligible, previously awarded or unavailable keys and exceeding
Need fail without consuming slots. Duplicates within an attempt count once.
Returning false releases this owner's entire turn. The SDK still enforces
minimums, resource accounting and connected-component reassignment.
Use only the current turn and immutable captures. Replace the strategy
when external inputs change. Do not retain the turn or reenter execution.
A thrown callback invalidates the execution and requires a rebuild.
