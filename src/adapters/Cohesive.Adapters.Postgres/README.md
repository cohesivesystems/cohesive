# Cohesive.Adapters.Postgres

## Instance composition

`PostgresPersistenceBindings.Define(databaseId, configure)` accepts inline or extracted configuration through the existing native builder and freezes the result. `bindings.Entity(entity, mapping => mapping.Table(...).Identity(...).Partition(...))` removes the need for a parallel mapping-property catalog. `Mapping(entity)` exposes a declared immutable mapping and rejects a foreign entity authority. Runtime `Bind` still attaches a caller-owned Npgsql data source and shares the frozen mappings.

`Cohesive.Adapters.Postgres` realizes Cohesive Relations, Storage, materialization, Process durability, and logical
replication semantics on PostgreSQL through explicit bindings and Npgsql-backed runtime ports.

## Synchronous materialized rows

```csharp
var availability = persistence.MaterializeRows(queries.PartitionAvailability, partition, "order_availability");
var byOrder = availability.Lookup(row => row.OrderId);
await availability.ResyncAsync(cancellationToken);
var rows = await byOrder.ReadAsync(orderId, cancellationToken);
```

Bind a flat row query and a fixed input once. Call the same operation at startup, after a settled write, or for operator repair. PostgreSQL creates the table on first use and executes the compiled, parameterized SELECT entirely inside the database. Output columns follow snake_case canonical field names. An absent outer-join value becomes SQL NULL. Readers see committed snapshots and a failed refresh rolls back. Cooperating refreshes serialize per target. An existing table must carry the ownership marker for the same compiled relation and input. Schema or binding changes require an explicit migration. Indexes can be added through ordinary schema setup and survive refresh. The caller owns the freshness boundary. This target implements full replacement independently of the generational rebuild and CDC lifecycle.

## Install

```bash
dotnet add package Cohesive.Adapters.Postgres
```

## Start with safe SQL construction

The standalone builder quotes identifiers and parameterizes values. It is useful on its own and is also shared by
the canonical compiler:

```csharp
var template = new SqlSelectBuilder(
        new SqlQualifiedTable("transport", "loads"),
        "l")
    .Select(SqlExpression.Column("l", "id"), "id")
    .Where(SqlExpression.Binary(
        SqlBinaryOperator.Equal,
        SqlExpression.Column("l", "status"),
        SqlExpression.RuntimeParameter("status")))
    .OrderBy(SqlExpression.Column("l", "id"))
    .Limit(100)
    .BuildTemplate(PostgresSqlDialect.Instance);

var statement = template.Bind(PostgresSqlDialect.Instance, new Dictionary<string, object?>
{
    ["status"] = "Open"
});
```

For canonical Relations, author the relation first, compile its exact demand, place acquired inputs in a PostgreSQL
execution domain, then bind semantic fields to tables and columns. Semantic-path conventions handle ordinary names;
explicit mappings and evidence are required where the physical model differs.

## Implemented interpretations

- Parameterized native SQL compilation for the declared PostgreSQL target profile.
- Npgsql source acquisition for bounded enumeration, identity batches, and predicate batches.
- Exact Relation storage-binding authoring and capability evidence.
- Entity repositories and aggregate storage realization.
- Durable Process aggregate persistence and distribution ledgers.
- Materialization state, generation routing, rebuild, and reconciliation sources.
- Logical replication with exact slot, baseline, checkpoint, and settlement evidence.

## Current boundary

The adapter preserves only semantics proven by its target profiles and binding evidence. Text equality and ordering,
temporal intervals, isolation, pagination, and change-feed assumptions are distinct claims. Missing evidence produces
structured diagnostics before native compilation or execution.

The standalone SQL builder expresses PostgreSQL behavior; using it does not manufacture a canonical Relation plan or
prove equivalence with one.

## Continue

- [Internals](INTERNALS.md) contains Process storage, materialization, SQL construction, exact bindings, acquisition,
  logical replication, end-to-end compilation, and repository details.
- [Relations execution and adapters](../../Cohesive.Relations/docs/EXECUTION_AND_ADAPTERS.md) compares native joins
  with composed reads.
- [Relations capability reference](../../Cohesive.Relations/docs/CAPABILITIES.md) is generated from the target
  profiles.
- [`Cohesive.Storage`](../../Cohesive.Storage/README.md) owns the provider-neutral storage semantics.

## POCO-first entity mappings

Use the canonical entity definition as the field authority and attach physical names with selectors:

```csharp
var mapping = PostgresEntityRepositoryMapping.For<Order>(entity)
    .Table("public", "cohesive_orders")
    .Identity(order => order.Id, "order_id")
    .Partition(order => order.Partition, "partition_key")
    .Build();
```

`Column` maps additional fields. Selectors follow the shared `FieldPath` conventions, including
`JsonPropertyName`; nested paths and computed expressions are rejected. Scalar encodings come from
the supplied canonical definition, not a second CLR type catalog. Identity and partition must be
required non-null text. `Build` reuses repository validation for complete coverage, required fields,
scalar compatibility and key semantics; the mapping constructor rejects duplicate fields/columns.
An immutable mapping snapshot is independent of subsequent builder edits. The builder is invocation-local
and not thread-safe. Custom version columns and batch bounds are optional `Build` arguments.
The existing constructor remains available; neither API owns schema creation or migration.

## Reuse repository mappings for native queries

`PostgresEntityRepositoryMapping.For(domainEntity)` accepts a typed domain handle. Once a canonical
query is compiled and its inputs placed, `.Table(placedInput, repositoryMapping)` projects the existing
physical table and demanded columns into its native binding. No second column catalog is required.
Text columns use explicit C-collation equality; this projection does not assert ordinal ordering,
global identity uniqueness, foreign keys or partition isolation. Those remain explicit query/schema
obligations. The [fulfillment example](../../../eng/examples/aspire-first/README.md) demonstrates the full pipeline.

`PostgresQueryRowsReader` implements the shared `IRelationQueryRowsReader` complete-result contract and executes one compiled, unpaged native `QueryRows` branch against an explicitly
attested `PostgresNpgsqlRuntimeBinding`. Prepare it once; concurrent calls own separate commands,
parameter values and result budgets. The caller retains ownership of the data source. Presence markers
reconstruct outer-join absence independently of SQL null. Positive row and decoded-scalar-byte bounds
are mandatory; one overflow row detects truncation and fails the call rather than returning partial data.
Cancellation/provider failures propagate, no retries occur, and ambient transactions are rejected.
Native command timeout still bounds command duration; the result budget is not a database-work budget.

This reader deliberately does not expose a complete canonical evaluation outcome, supplied-root
execution, relation invariants, paging or temporal semantics. Such artifacts/values are rejected;
use the existing source-acquisition path with explicit policies where those contracts are required.

## Register a typed query at host composition

`PostgresPersistenceBindings(databaseId).Entity(domainEntity, mapping).Bind(runtime).Query(query, maximumRows, maximumBytes)`
places all demanded entity sources/traversals in the explicitly selected database, projects the registered
repository mappings and invokes the existing static/placement/feasibility/native compilers. It opens no
connection. Missing mappings and invalid plans fail at registration; static/native compilation failures
retain their result objects in `PostgresQueryPreparationException`, while placement/binding failures retain
the existing artifact-authoring diagnostics. This convenience covers entity-backed inputs on one database;
use the lower-level APIs for custom placement, acquisition or physical bindings.

Keep the returned `PostgresQueryReader<TInput,TResult>` for the host lifetime. HTTP code consumes its
`IRelationQueryReader<TInput,TResult>` contract and exact `Definition`, while native composition can inspect
its PostgreSQL artifact. `ReadAsync` performs no
compilation; it binds the input, reads bounded native rows and invokes the query's local typed result
projection. Its `Artifact` remains inspectable. The builder is registration-local and mutable, while readers
retain immutable prepared artifacts and require concurrency-safe projection callbacks. Native data-source
ownership remains with the caller. PostgreSQL configuration stays outside the semantic query declaration.

The persistence registration is shared: `.Repository(entity)` uses the same attached entity definition,
mapping and runtime as `.Query(...)`. Query dependencies are resolved from the compiled input contract;
unconsumed attachments do not create SQL sources. Missing/duplicate attachments fail before IO. Configure
the mutable registration on one thread during host setup, then retain its prepared readers/repositories;
there is no global result cache or inferred tenant scope. The earlier `PostgresQueryRegistration.Register`
name is replaced by `PostgresPersistenceRegistration.Query` in this unreleased surface.

## Prepared native and composed queries

`PostgresPersistenceRegistration` attaches canonical entities to native repository mappings once.
`Query` prepares a native typed reader. `QueryComposed(query, remote, policy)` infers a closed prefix from
local/remote mappings and fails with `postgres.composed.splitMissing` if none exists.
`QueryComposed(query, projection, remote, policy)` explicitly overrides that choice and prepares a
closed native prefix and the remaining query over one remote PostgreSQL registration, reusing those
same attachments. The policy declares acquisition bounds and a partition scope once. Remaining source
and traversal mappings are selected from the remote registration; missing mappings or mismatched partition
selectors fail during preparation. The native prefix must explicitly enforce the same authorized scope.
This initial recipe uses sequential bounded acquisition, fails on overflow, and makes no distributed-snapshot
claim. It opens no connection during preparation; caller-owned data sources must outlive the readers.

Storage-binding schema v4 includes `SourceScope` in its fingerprint and convention-derived identity.
Null means the full placement, while `ForSource` means exactly the declared source. Reader and compiler
admission check that declared scope; table coverage cannot silently narrow it. Persisted v3 bindings are
rejected and must be regenerated from their declarations. Semantic/native preparation errors retain their
compiler results; cut/physical errors retain `RelationQueryPreparationException` evidence.

`Repository(entity)` preserves the `DomainEntity<T>` type as `IEntityRepository<T>`, using the existing
`TypedEntityRepository<T>` over the native repository. Canonical writes, batching and concurrency fences
continue to delegate unchanged. At registration, the default typed-write identity selector is compiled from
`mapping.IdentityField` using the same `FieldPath.Capture` member naming rules as mapping authoring (including
`JsonPropertyName`). An absent or ambiguous readable property fails before request execution;
there is no Id/Key fallback for a declared field, and warm identity extraction performs no reflection
(see the scoped allocation test in the Storage README). Explicit `selectEntityId` remains an escape for custom
CLR mappings. Semantic versions retain existing Version/zero conventions, or an explicit `selectVersion`.
The registration remains PostgreSQL-specific; application consumers depend on typed repository/read interfaces.


This shared CLR identity conversion does not broaden native key encodings: the PostgreSQL repository
still requires required, non-null TEXT identity and partition mappings. Inferred UUID/native non-text
keys remain rejected by mapping validation, as before this change.

For composed execution, construct `PostgresRelationQueryComposedPolicy(physicalPlanningPolicy, ...)`.
It retains that required planning policy and derives `SourcePolicy.MaximumBatchKeys` from
`MaximumBatchSize`; there is no second batch-size input. `QueryComposed` accepts only this composed
policy type. Standalone readers retain `PostgresRelationQuerySourcePolicy` and its integer batch bound.
The composed policy rejects a null partition scope at construction. Missing remote mappings or
mismatched partition scopes raise `RelationQueryPreparationException`
with a `postgres.composed.*` code and semantic compilation evidence. Identity caching and allocation
boundaries are documented once in the [Storage README](../../Cohesive.Storage/README.md).

## Atomic entity process receipts

Opt in with `PostgresTransitionReceiptOptions(schema, table, partitionKey)` on the repository or
`persistence.Repository(entity, transitionReceipts: storage)`. Execute `options.SchemaSql` explicitly in your
schema lifecycle, then obtain `storage = await options.BindAsync(dataSource)`. The repository requires this
validated handle and rejects a handle from another data-source instance; unchecked options cannot be passed.
The check rejects incompatible columns or missing immediate primary/creation uniqueness fences without
migrating the table. PostgreSQL 14 and 17 are exercised, including invalid-schema rejection; the optional
PostgreSQL 15+ null-equality metadata is read through a version-tolerant catalog projection. Rebind after
external schema changes: startup validation does not lock out later DDL. Column order is immaterial: the shared SQL builder emits an explicit insert column list. Without options the repository advertises no atomic transition-receipt support.

State and canonical receipt commit in one native transaction. Advisory transaction locks serialize the same
occurrence/subject; the conditional SQL write still fences external writers. Exact replay returns original
evidence even after later entity updates. Receipt size, format, hash, canonical encoding and identity are checked
on read. Oversized receipt writes roll back entity state. No retry is hidden; an ambiguous COMMIT requires exact
receipt resolution. Options choose a trusted physical partition, not an authorization grant. Application schema,
retention and recovery remain explicit. Receipts do not imply an outbox or event-authoritative state.

`Create(..., EntityCreationPolicy.IfAbsent)` uses `INSERT ... ON CONFLICT DO NOTHING` on the configured identity/partition key, independently
of receipt configuration. `Upsert` retains its existing replacement behavior. Typed wrappers forward both the
capability and the operation.

The shared Storage receipt protocol resolves replay only after a conditional native conflict; PostgreSQL supplies the locked native
transaction and conditional SQL writes. Fixed receipt partition evidence is inherited by process bindings.
Receipt validation intentionally retains canonical reserialization and hashing: the warm cost is measured in
`src/Cohesive.Relations.Benchmarks/RESULTS.md`, separately from SQL and network latency.

`PostgresQueryRowsReader` executes a prepared unpaged row artifact through the shared
Npgsql executor. Parameters and the overflow limit have explicit provider types; results
use sequential decoding and one-pass immutable row assembly. Its byte budget counts all
retrieved scalar values, including presence columns and suppressed fields. Raw rows are
bounded and invocation-owned. See [qualification](../../../docs/performance/repeated-representation-work.md).

## Offline infrastructure preparation

`PostgresPersistenceBindings(databaseId).Entity(entity, mapping)` owns offline validated mappings.
`Prepare(query.CompilationRequest)` runs the existing semantic/placement/native compilers without a
connection; `Bind(runtime)` shares the frozen mappings with a `PostgresPersistenceRegistration`.
Offline bindings are created only through `Define`; the mutable public constructor has been removed.
Mapping builders are host-composition objects and must not be mutated concurrently. Runtime parameters,
connections and results remain invocation-scoped; no query-result cache or global registry is added.

Optional [Cohesive.Adapters.Postgres.Infra](../Cohesive.Adapters.Postgres.Infra/README.md) projects prepared
artifacts into exact infrastructure evidence without adding an Infra dependency to the base adapter.


### Heterogeneous composed reads

`QueryComposed(query, EntityRelationQuerySourceCatalog, policy, projection)` accepts canonical remote sources
such as Cosmos. Without an explicit projection, preparation infers a closed nonterminal projection whose
inputs are all local and whose remainder inputs are registered remotely. It selects a unique maximal
supported prefix, validates closure and compiles it as one PostgreSQL statement. Incomparable candidates
require an explicit projection override (`postgres.composed.splitAmbiguous`). With no supported cut,
the physical executor acquires local PostgreSQL and registered remote inputs. A shape cannot be placed both
locally and remotely. Partition identity and source selectors are validated before IO. Both paths prepare
once and enforce complete-result row/scalar-byte bounds; neither asserts a cross-source snapshot.
See `eng/examples/aspire-first/PostgresCosmosWorker` for the running consumer.

At host composition, `bindings.Bind(dataSource, authority: "application/host")` attaches a caller-owned
single-host Npgsql data source using the database identity already declared by those bindings. No wrapper
method or repeated database ID is required. The authority remains explicit and non-secret. This attests an
association without database IO; it does not verify the live database name. The explicit
`Bind(PostgresNpgsqlRuntimeBinding)` overload remains available for advanced configuration, including
logical replication connections, and retains its database-identity mismatch check.

## Entity state authority and delivery

`Cohesive.Adapters.Marten` attaches schema-validated current-state or event authority
to the existing repository through its borrowed-transaction history seam. This package itself
does not reference Marten. `PostgresEntityOutboxOptions.BindAsync` independently attaches direct
transition delivery intents. Both compose with native transition receipts in the same transaction.
See the [PostgreSQL example authority walkthrough](../../../eng/examples/aspire-first/STATE-AUTHORITY.md)
for the replacement-action contract, bounds, concurrency and migration limits.

Receipt schema admission can also be owned by `PostgresPersistenceBindings.TransitionReceipts(options,
initialization: PostgresSchemaInitialization.CreateIfMissing)`. Native and composed service preparation
share `PrepareReceiptsAsync`: create a missing receipt table in an existing schema, then validate it.
The default is `ValidateOnly`; incompatible tables are never altered. Offline model construction performs no IO.
Host preparation runs once before route/worker admission; explicit asynchronous preparation repeats validation.
Synchronous `Bind(dataSource, authority)` constructs a binding and performs no schema IO. Built-in product, receipt
and outbox creation share a transaction-scoped database advisory lock, including concurrent hosts. Native additions or extra validation can be attached using `SchemaPreparation(async (database, token) => ...)`; projected-contract migrations must run separately before preparation.
Native and composed async preparation run that callback after product admission and history preparation, before receipts/outbox. No callback means
no product-schema work; there is no inferred validation, generated schema or create-only promise for arbitrary
SQL. The callback borrows the native source, owns its commands/transactions, and defines native-addition policy.
Host preparation retains failures without retry; explicit asynchronous preparation repeats the callback. `History(configuration)` and `Outbox(options, initialization)`
are optional model-owned attachments. History is prepared by its adapter; PostgreSQL remains independent
of Marten. Outbox initialization follows the same validation-only default and explicit create/validate policy.

## Product schema projection

`bindings.Schema()` opts into validation of the schema derived from the canonical field contracts and
native entity mappings. `Schema(PostgresSchemaInitialization.CreateIfMissing, schema => ...)` additionally
creates missing tables in existing schemas. `bindings.ProductSchema.CreateSql` is deterministic, inspectable
initial DDL, prepared once with the mappings. It does not generate migrations or backfills.

Use `schema.ForeignKey(domain.Reference)` to explicitly enforce a direct observation-identity relationship
within the same database and partition. Cross-database endpoints, cyclic FK graphs and mismatched source/target
key types or collations (including partition columns) are rejected offline. Unspecified collation means the
database default; it is not silently treated as equivalent to an explicit `C` collation.
Query correlation alone does not select a database constraint. `schema.Collation(entity, x => x.Field, "C")`
attaches a native collation without repeating physical column names. Scalar type names come from the existing
PostgreSQL scalar catalog; a single metadata row owns each type's semantic kind, native name/OIDs, encoding,
parameter type and TOAST policy. Domain nullability and mapping key selections remain authoritative.

Declare simple native checks without repeating physical names or policy values:

```csharp
schema.Check(domain.Inventory, item => item.Partition, SqlBinaryOperator.Equal, StoragePolicy.LocalPartition)
      .Check(domain.Inventory, item => item.Available, SqlBinaryOperator.GreaterThanOrEqual, 0);
```

This first slice supports direct text/Int32 field comparisons with fixed, typed values. Values are captured
once, not evaluated on requests. SQL CHECK permits null; semantic nullability is enforced separately.
Compound predicates and other scalar types remain native migration concerns. Generated checks are validated
against PostgreSQL's deparsed predicate, not just the constraint name. Equivalent custom rewrites may fail
closed; this is deliberately not a general SQL equivalence prover.

Admission checks exact mapped columns/types/nullability, explicit collations, immediate non-partial unique
partition/identity keys, validated non-deferrable selected FKs with NO ACTION semantics, and declared checks. Drift raises
`PostgresSchemaValidationException` with a stable code and native table/column context. Existing objects are
never altered to force a match. Missing tables use `postgres.schema.tableMissing`; existing tables with
incompatible or missing columns use `postgres.schema.columnMismatch`, and check drift uses
`postgres.schema.checkMismatch`. Additional undeclared CHECKs, undeclared defaults and native indexes remain explicit native SQL,
may be applied in `SchemaPreparation` afterward, and are outside generated validation. Do not interpret a
successful projected-schema check as full native schema equivalence. Keep external migrations coordinated
and revalidate after DDL changes; admission evidence does not lock schema against later changes.

### Adding a counter to populated orders

The old mapping has no cancellation counter. Map the new non-nullable Int32 field to
`cancelled_units`, then declare its native insert default and constraint on the same entity.

```csharp
schema.Default(domain.Orders, order => order.CancelledUnits, 0)
      .Check(domain.Orders, order => order.CancelledUnits, SqlBinaryOperator.GreaterThanOrEqual, 0);
```

For a fresh database, explicitly select `CreateIfMissing`. For a populated v1 database, stop old hosts
(their exact column validation rejects v2), validate the v1 mapping and execute this reviewed step before
starting the new host. A retry on an already-upgraded database starts with v2 validation.

```sql
BEGIN;
SELECT pg_advisory_xact_lock(71261591088300481);
ALTER TABLE public.cohesive_orders ADD COLUMN IF NOT EXISTS cancelled_units integer NOT NULL
    DEFAULT 0 CHECK (cancelled_units >= 0);
COMMIT;
```

Always gate startup on v2 `ProductSchema.ValidateAsync(database)`. A skipped column addition alone
does not prove compatibility. The validator checks the stored constant without evaluating its expression.
A missing or different default reports `postgres.schema.defaultMismatch`. Existing values, including
nonzero counters and observation versions, are preserved on retry. A mismatched existing column or
constraint requires a separately reviewed correction. Native defaults apply to inserts that omit the column.

Catalog validation submits one Npgsql batch per pass, with error barriers disabled, rather than awaiting
one network exchange per table/key/reference. A native `SchemaPreparation` hook deliberately keeps admission
checks both before and after it: do not mutate an incompatible schema, and do not admit a hook that damages
the contract. Those are two batches, not duplicate preparation accidentally performed per repository.

### Native initialization boundaries

`SchemaPreparation(assembly, "Exact.Resource.sql")` rejects a missing resource at model definition and executes
the embedded SQL atomically under the same advisory lock as built-in creation during preparation. `SchemaPreparation((services, database, token) => ...)` allows a post-admission native
callback to borrow host logging/configuration; direct preparation can supply `PrepareSchemaAsync(services, database, ct)`. The database-only overload supplies an empty provider. Custom callbacks
own transactions and multi-host coordination; the embedded-SQL wrapper supplies both. Product admission runs before any schema writer, including under `CreateIfMissing` for existing tables. History preparation then checks
native identity/configuration before initializing/validating its schema.
Product preparation and receipt/outbox admission follow in both single-store and composed preparation.
Explicit `CreateIfMissing` bootstrap allows absent product tables and retains its create/validate lifecycle.
A later migration or bootstrap failure can leave earlier prepared objects; no cross-phase rollback is implied. Projected schema validation runs before
and after a native callback: these are distinct admission checks, each one batched round trip, because the callback
can change the schema. In validation-only mode without a callback it runs once; creation also requires post-creation validation.

Both service compositions use the same attachment lifecycle. Runtime authority defaults to `di/` followed by the declared database
identity and can be supplied explicitly. `PrepareComposedService` returns offline `PostgresComposedServicePreparation` for evidence and explicit binding.
`ComposeServices` returns `PostgresComposedStorageComposition` with immutable native source contributions and
its offline `Preparation`. Only the latter implements the storage-composition contract required by model/DI registration. `MapServicesAsync<T>()` is required
before host start; forgetting it fails startup before resolving storage rather than serving an empty API.

Internal preparation caching reuses Core's WeakPreparationCache/PreparationSlot through the Postgres friend
assembly. The mechanism stays internal and is compiled once, without adapter-specific namespaces or compiler
symbols in Core. Schema unit tests check ordinal scalar coverage through the guarded slot lookup; the hot
catalog has no explicit static constructor. No benchmarked speedup is claimed for the indexed representation.

### Ordered storage preparation

`bindings.PrepareAsync(services, database, authority)` is the shared native/composed host and direct-caller
entry point for product schema, history, receipts and outbox. The bindings own admission before preparation:
existing product tables must satisfy the contract before any history DDL or native callback runs.
`CreateIfMissing` tolerates absent tables, but still checks every existing table and its constraints first;
it cannot repair an incompatible table. Missing source tables have their constraints checked after creation.
An existing source missing a required foreign key still requires migration, even if its target is absent.

Validation-only preparation uses one product catalog batch. Creating missing tables adds post-creation
validation; a custom schema callback adds post-callback validation. When no tables are missing, CreateIfMissing skips both locked creation and post-creation validation. `PrepareSchemaAsync` uses the same
admission/preparation stages for schema-only callers. Neither caches admission across explicit invocations.
This is ordered admission, not a cross-attachment DDL transaction: later failures can leave completed objects,
and callers must coordinate external migrations. Native clients remain caller/DI-owned.

`SchemaPreparation` cannot repair drift in a projected contract: admission rejects that drift before the
callback runs. Use it for native additions (indexes/defaults) or extra validation after projected tables
exist. Run a reviewed drift-repair migration separately **before** host/storage preparation, as in the
legacy migration example. The callback is not a migration-before-admission hook. Its transaction policy
still governs its additions, and post-validation prevents them from invalidating the projected contract.

Receipt and outbox preparation also admit existing objects before creation. With `CreateIfMissing`, a fully
valid attachment returns its validated binding without a creation lock or DDL. Missing tables trigger locked
creation and a complete validation pass; incompatible existing tables fail before creation. A valid commits
table with absent emissions is supported, but an existing emissions table without its required commit foreign
key needs migration. Missing attachment tables in ValidateOnly report `postgres.schema.tableMissing`.
Product and attachment requirements use one catalog validator and one Npgsql batch per admission pass.
An unchanged receipt or outbox startup uses one batch and zero standalone commands, verified by tracing.
Columns, immediate keys, generated identity, foreign keys and checks report structured `postgres.schema.*`
diagnostics with table/column context. Receipt fences retain their exact index names for conflict handling, including standalone unique indexes.
This does not combine product, receipt and outbox admission into a single global batch or transaction.

The Services adapter supplies `bindings.PrepareAsync(services, authority)` to resolve the native data source
once using the declared database identity. Explicit native-source preparation remains available without DI.

`PostgresSchemaValidationException` remains an `InvalidOperationException`: existing catch blocks still
work. The move to structured attachment diagnostics changes exact-type assertions, not that catch contract.
Each diagnostic includes a remedy; missing tables mention reviewed creation or explicit `CreateIfMissing`.
Receipt admission still requires the declared primary and unique constraint kinds. Conflict recognition also
retains redundant immediate unique indexes over the same columns and NULL semantics, whether or not
a pg_constraint row exists, since PostgreSQL reports the violated index name. A redundant unique constraint or standalone index cannot replace the required primary key.

Schema diagnostics are closed, typed definitions pairing each stable code with its remedy. Failure sites
select a definition directly; there is no string lookup or throwing fallback that can replace schema drift
with an unrelated error. Tests specify expected code/remedy pairs as independent case data.

Consumers can branch on `PostgresSchemaDiagnosticCodes.TableMissing`, `.ColumnMismatch`, `.KeyMismatch`
and the other documented constants instead of spelling codes. The exception's string Code remains the
serialized diagnostic contract; the public constants are also used by the internal typed definitions.

Receipt conflict conformance includes an actual standalone-index violation: the schema retains its required
primary/creation constraints, a valid conditional write reaches the duplicate receipt insert, and PostgreSQL
reports the standalone index name. The test observes that native error and verifies structured identity-conflict
resolution, preserved replay evidence, and rollback of entity state and its concurrency token.

Offline explanation reads `PostgresPersistenceBindings.HistoryDeclaration` through the portable
`IStorageHistoryBinding` contract. It projects the existing database identity and the declared
`IPostgresEntityHistoryConfiguration.Authority` and `Reconstitution`; it does not resolve a native
client or claim live validation. Custom history configurations must expose these two policy getters.

### Unreleased migration: history explanation

`IPostgresEntityHistoryConfiguration` now requires `Authority` and `Reconstitution`.
Custom implementations must expose the same policies used by their history preparation;
the built-in Marten configuration already does so. Conflicting policies for the same
resource are rejected during offline service storage admission, before native preparation.

### Rooted shadow materialization

`PostgresMaterializationRelation` derives hydration, baseline and inverse-impact
read bindings from an existing rooted relation and persistence mappings.
`PostgresMaterializationImpactSource` combines preflighted pgoutput delivery with
the capabilities of actual same-partition readers; optional current-state root
enrichment is explicit and does not imply snapshot reconstruction. See the
[Aspire shadow example](../../../eng/examples/aspire-first/OrderMaterialization/README.md).

Materialization baseline continuation uses one native `C` text ordering for both
SQL ordering and exclusive keyset predicates. It does not require or advertise
CLR ordinal equivalence for arbitrary Unicode strings. Semantic query sorting
continues to require its own declared ordering evidence.

Durable ledger content uses `sha256-canonical-v2` over canonical JSON object order,
exact decimal values and sequence-preserving arrays. PostgreSQL `jsonb` may
reorder properties without breaking integrity. Valid legacy `sha256-v1` rows are
verified with their original algorithm and upgraded on write; an already-invalid
legacy row requires explicit recovery and is never silently re-signed.

### Storage-owned materialization

A `StorageModel` can register `PostgresMaterializationStorage` through the existing
`Storage.Define` builder. Supply a `PreparedMaterialization`, existing persistence
bindings and `PostgresMaterializationStorageOptions`: explicit partition, planning,
read and rebuild bounds, publication/slot naming, checkpoint store, provenance and
capacity evidence. Construction prepares offline plans and freezes slot names;
it performs no native IO. The same API works without a StorageModel subclass.

`InitializeSourcesAsync` is explicit opt-in publication/slot/checkpoint setup using
derived source tables. It does not initialize product tables or the external target.
`BindAsync` accepts a borrowed pool and replication factory, derives database identity
and authority from the declaration, admits an attached target, and returns
`BoundMaterialization`. No DDL, client disposal, promotion or live route changes
are implicit in binding. Host/client ownership and target-specific configuration
remain at their existing native boundaries.

Settlement succeeds when PostgreSQL confirms a flush position at or beyond the requested LSN. The adapter waits up to `PostgresLogicalReplicationSourcePolicy.SettlementDrainTimeout` (default two seconds) for cleanup. A pending read keeps its iterator and session until it finishes. A slow close preserves confirmed progress, caller cancellation and the original classification of any failure.

When PostgreSQL still reports the slot active, or starting replication races with another reader (SQLSTATE `55006`), the adapter reports `SlotBusy`. Binding and source operations recheck availability using `MaximumReconnectAttempts` and `ReconnectDelay`. An active slot prevents a second stream from opening. An incompatible or missing slot still fails with `SlotUnavailable`.

Startup requires a successful initial pass. After startup, if the source exhausts its retries on a busy slot, the rows worker releases its lease and waits one second before polling again. Consecutive busy passes double that delay up to 30 seconds. A successful pass resets it. Check `pg_replication_slots.active_pid` if contention persists. The adapter does not terminate another backend.

The source's `Reads.PartitionScope.CanonicalValue` also determines the physical
placement subject; there is no independent Partition option to drift. Database
identity and checkpoint authority are likewise supplied once by the declaration.
The public native binding seam is `PostgresMaterializationStorage.BindAsync(pool,
replicationFactory, target, key, slotGeneration, ct)`; relation-level reader binding
is internal. Native preflight checks that the pool and replication factory address the same
physical host, port and database before opening a connection. The logical database
ID is not a physical database-name assertion: configuring both native connections
for the same unintended database cannot be detected from that ID alone.

`PostgresMaterializationStorage.BindAsync(IServiceProvider, target, key, slotGeneration)`
resolves the host-owned `NpgsqlDataSource` and `PostgresLogicalReplicationConnectionFactory`
under the declaration's existing database identity. It delegates to the same native
preflight as direct-client binding; missing keyed resources fail before native IO,
and client ownership stays with the host. Callers need not repeat the database ID
or construct another resource catalog.

For declarative materialized query selection, call `ForReads(configurationSection)`
on that storage declaration. This returns an offline source binding; `Prepare`
loads the section's base64 `PositionKey` and explicit `SlotGeneration` without
resolving native clients or doing IO. Native admission later delegates to the same
DI-backed BindAsync path. Secrets are not retained in offline explanation, and
configuration is not read until the selection is used by the host.

`ForReads` exposes its configuration keys as `PositionKeyConfigurationKey` (base64 authentication key)
and `SlotGenerationConfigurationKey` (required nonempty slot incarnation). Both are validated before native
client resolution; the returned `PreparedMaterializationReadSource` admits the source when invoked.

### Query rows with exact join contributors and ordinal admission

Compile a query-row branch with `RelationQueryResultObservability.ExactContributors`.
The PostgreSQL compiler retains hidden source identities and outer-join presence columns through
projections and joins. Contributor metadata names the canonical binding, qualified shape and physical
placement; artifact serialization and fingerprints include it. Binding-qualified SQL aliases distinguish
self-joins even when both sources have the same shape.

Bind the resulting artifact to its exact compiled plan, including retained shape revisions:

```csharp
var reader = new PostgresQueryRowsReader(
    artifact, runtime, plan, maximumRows: 10_000, maximumBytes: 32_000_000);
var rows = await reader.ReadRowsAsync(parameters, cancellationToken);
```

`ReadRowsAsync` reads provider columns directly into owned ordinal storage and returns
`RelationQueryOutputRow` values with all contributing source occurrences. `reader.Layout` can prebind
hot reads or the core DTO materializer. No provider buffers escape. A left join's absent right binding
contributes no occurrence; a present right row with a null or missing optional field still contributes its
identity. Fan-out retains the exact contributor combination for each result row. Occurrence IDs are
deterministically scoped by physical placement, source binding and canonical source identity.

The semantic plan and core `Observation` admission remain authoritative. Decoded scalars are checked
against compiled contracts, then the complete output shape is admitted. Every required output field must
be demanded. SQL null becomes missing only for optional nonnullable fields; outer absence is tracked
separately. The shared scalar catalog supplies all provider decoding and identity formatting.

This reader supports unpaged, non-temporal scalar outputs with direct top-level fields. Exact contributor
compilation currently supports row-preserving query-row topologies. Aggregation, duplicate elimination,
relation/aggregate terminals and nested output paths fail with explicit diagnostics; projecting an entire
optionally absent terminal binding also requires an explicit present output object. Physical source
bindings must supply nonnull unique identity evidence. Temporal identities require a future explicit
policy. These are declared limitations, not silent fallbacks. The value-only `ReadAsync` API refuses
contributor-bearing artifacts so provenance cannot be discarded accidentally.

One parameterized statement provides statement-local snapshot consistency. There are no retries,
ambient transaction enlistment, partial result publication or implicit paging. Row bounds apply to the
complete result; cumulative scalar byte bounds include hidden identity and presence columns. Provider
failure, cancellation, inconsistent hidden metadata or validation failure aborts the operation. Byte
bounds exclude managed object overhead and do not constrain server CPU.

This changes native artifact schema to v5, fingerprint canonicalization to v5-c14n/v1, and compiler/target
profiles to v3. Recompile older artifacts. The generated capability reference and TypeScript contracts
project the new row-preserving contributor boundary from the canonical profile.

`PostgresContributingRowsBenchmarks` measures native inner/left SQL execution, pool checkout, bounded
provider reads, strict admission, contributor reconstruction and retained DTO output for 1, 32 and 1024
left source rows. Both variants share all behavior and return the same owned rows; only dictionary versus
ordinal storage differs. Compilation, fixture setup, population and serialization are excluded. These
results concern attributed query rows, separately from entity snapshot metadata and value-only ingestion.


## Fenced process effect commits

For a process and its entities sharing one `NpgsqlDataSource`, bind the snapshot supplied to the durable runtime's
activation-host factory with `PostgresProcessDurableStore.BindWorkerFence`. Scope each native receipted repository
with `WithWorkerFence` before composing its transition host. This shares preparation and receipt storage; no second
receipt or lease table is introduced. Ordinary CRUD remains outside this process-operation guarantee.

Fresh receipt commits lock the existing process root with `FOR UPDATE`, reconstruct the canonical paged aggregate,
and verify the continuation, control revision, owner, fence and database-clock expiry. The root lock is held through
the entity write and receipt commit. Lease takeover CAS updates serialize against this transaction. Replacement
workers restore the same checkpoint and receipt occurrences; they do not start a different logical process.

Configure `MaximumAggregateBytes` on the process store to bound reconstruction. Each fresh effect performs this
reconstruction, so the guarantee adds reads and serializes effects within one process instance. No optimization
copies lease authority into another projection. External writers, other databases, fixed hosts and external
orchestration runtimes are not fenced automatically by this opt-in profile.

Use `CreateFencedRuntime(hostFactory, options)` with a plan compiled using the desired `RequiredGuarantees` to connect
this composition to recovery admission. `PostgresProcessRecoveryProfile.Fenced` is a recovery-only capability profile;
its same-data-source/fenced-receipt boundary remains mandatory. The supplied host factory receives the acquired fence
and must apply it to every transition repository. The shared cancellation conformance scenarios qualify receipt replay
and stale-owner rejection; native tests additionally verify root-lock/takeover linearization. The profile does not
advertise complete Process construct support or arbitrary external-effect fencing.

Native Transition receipts for `AdmissionRejected`, `DomainRejected`, and `NoChange` validate the
expected concurrency token and exact unchanged candidate under the existing authority lock, then
retain only the receipt. State authority uses a parameterized `SELECT ... FOR UPDATE`; event authority
uses its existing history-subject lock and reconstitution. These outcomes preserve the entity token
and do not append replacement history, fire update triggers, or generate entity CDC updates. A stale
fence still conflicts, and a purported non-applied outcome carrying changed state is rejected. The
row/history lock lasts through receipt commit, preserving atomic decision evidence. `Applied` outcomes
continue through the ordinary state/history write path even when their field values happen to match.

## Asynchronous rows by root

Declare the flat row fields and their owning root with `RowsByRoot<TRow>().From(...).Key(...).Field(...).BuildRows(...)`.
The mapped root identity is shared by typed reads, affected-root discovery and keyed publication. A second impact relation is unnecessary.
The rows worker can use a pooled data source for ordinary reads and checkpoints. Pass a separately configured `PostgresAsyncRowsOptions.OperatorDataSource` with `Pooling=false` and `Enlist=false` for its lease. The operator source must reach the same database and effective role. Keep it alive through worker shutdown. If the registration already uses an unpooled, non-enlisting source, the worker can use it directly. `PostgresSessionLease.AcquireAsync` enforces the same settings.

For a PostgreSQL partition, select asynchronous maintenance explicitly:

```csharp
var rows = persistence.MaterializeAsyncRows(projection, "order_availability", partition,
    new() { OperatorDataSource = operators });
await rows.InitializeAsync();
var worker = await rows.BindWorkerAsync(replicationConnectionFactory, positionKey);
services.AddHostedService(_ => worker);
```

`rows.ReadAsync(orderId)` reads the persisted target. `rows.Schedule.RequestResyncAsync()` queues a complete repair.
The default profile admits 5,000 affected roots, pages of 100, a 2 MB read budget, and one worker.
Use `PostgresAsyncRowsOptions` to override these bounds, polling, the schedule name or native storage settings.
Baseline, repair and keyed refresh constrain every physical source scan to the declared partition before joining. Changing that scope through a storage override fails at binding.
Default slot names include the connected database identity because slots share a cluster namespace. Reuse requires a permanent logical pgoutput slot owned by the current database. Supply deployment-owned credentials and a stable position key. When adopting an existing
deployment, preserve its storage identifiers and slot incarnation, or bootstrap a new schedule and checkpoint set with a full resync.

### Ordered pages with grouped eligibility

For a paged, ordered projection of candidate fields, the compiler can evaluate eligibility
with a correlated `EXISTS`. Each grouping must retain a non-null, stable unique candidate
key. The final grouping must produce at most one row per candidate, even after joins.
Derived outputs, unsupported join shapes and exact contributor requests use the ordinary
relational lowering. The rewrite keeps filters and aggregates inside the eligibility check
and applies the requested page after it. With a compatible priority index, PostgreSQL can
visit candidates in rank order and stop once it has filled the page. PostgreSQL still
chooses the physical access path from the indexes and statistics.

### Preparing queries over existing tables and views

Use `PostgresPersistenceBindings.Define` to register read-only shapes alongside entity mappings.
`ReadTable<T>` uses the default CLR shape, the public schema and snake_case names for top-level
fields. Its shape overload accepts an imported CLR mapping. Declare the identity once. Use
`Column` for physical name overrides, text semantics, ordering guarantees and numeric evidence.
Native `Prepare(query)` selects the demanded inputs and fields for each direct row-array query,
uses the existing placement and compilation diagnostics, and caches preparation by request.
Read table declarations do not create tables or verify their contents.

For a group of existing tables, configure local defaults in one callback.

```csharp
storage.ReadTables(tables =>
{
    tables.UseOrdinalTextEquality();
    tables.Table<SiteMeter>().Identity(m => m.MeterId).Column(m => m.MeterId, column: "code");
    tables.Table<SiteRule>().Identity(r => new { r.Site, r.MeterId });
}, schema: "telemetry");
```

Table names default to snake_case CLR names, here `site_meter` and `site_rule`. Pass
`Table<SiteRule>("limits", schema: "shared")` for a physical override. The group defaults to
`public`. Ordinal text equality opts top-level string fields into C collation for equality only.
Individual text settings override the group. Other groups and entity mappings are unaffected.
For both scalar and composite keys, declare `Identity` and per-field `Column` in either order.
A scalar key cannot have conflicting explicit names or options. Composite key defaults admit
individual component overrides. Repeated column declarations fail at setup.

Grouped `Where(g => g.All(row => predicate))` accepts a scalar key or a constructor key and
projects `g.Key` or its members with `Select`. A group exists only when it contains input rows.
A global `Aggregate` with `All` returns true on empty input. PostgreSQL uses BOOL_AND on a
required Boolean and supplies true when the aggregate input is empty. Ordering and tie-breakers
lower into one order node. A positive `Take` uses the existing stable paging requirements.

### Local transactions across mapped entities

An atomic Process bound with `BindAtomic` can create a mapped entity inside the same
transaction as its point reads and updates. Declare creation once on the transition
with `CreatesFrom`. For example, after checking that a locked source row exists:

```csharp
var created = await process.Transition(Create, input, process.RequireValue(source.Entity));
var confirmed = await process.Transition(Confirm, input);
```

The adapter validates the candidate identity and partition and authorizes the proposed
version-zero snapshot before inserting it. Its concurrency token is default until persistence.
Later operations see the insert and a later failure rolls it back. An existing subject or
a competing insert fails the operation with `processes.atomic.conflict` under Read Committed.
Higher isolation can also produce serialization failures. To accept matching replays,
lock a stable parent first and check for an existing child in the Process. The insert
never replaces an existing row or infers replay from a duplicate key. Only state-only
mappings without history, receipt or outbox attachments are supported.

Prepare state-only transitions once using `storage.PrepareTransition(entity, transition)`.
Inside `storage.InTransactionAsync(async tx => ...)`, call
`prepared.ApplyAsync(tx, context, partition, id, input, invocation)`.
The operation locks the existing row, executes the compiled model and saves the
projected state with the original concurrency fence. A missing row returns null.
A rejected decision preserves its observation version. A typed query can use
`query.ReadAsync(tx, input)` to see preceding changes on that connection.

An application with an existing Npgsql transaction can call `query.ReadAsync(transaction, input)` to share a snapshot with its own SQL. The application supplies the mapped database connection and owns commit or rollback.

All calls in the callback run sequentially. A successful callback requests commit,
and an exception rolls back the entire unit. A rejected domain decision is a value,
so throw if it must undo earlier changes. Results inside the callback are provisional.
The host supplies authorization, the partition and any application-level replay policy.
The scope belongs to one registration and expires when the callback returns.
This realization is for existing state-authoritative entities without configured
history, receipt or outbox attachments, and admits no emitted interactions.

Typed row queries can read finite dates and instants using the same temporal domain evidence as a source reader.
When the host has disabled Npgsql infinity conversions at process startup, pass
`PostgresNpgsqlTemporalSemantics.InfinityConversionsDisabledBeforeInitialization` to `Query`.
Temporal values remain opt-in. Use `InTransactionAsync(IsolationLevel.RepeatableRead, ...)` to read
several prepared relations at a single PostgreSQL snapshot, including during concurrent writer commits.

## Convention-based entity columns

```csharp
var tables = new PostgresEntityMappingConvention(JsonNamingPolicy.SnakeCaseLower, partitionColumn: "partition_key");
var orders = tables.For(domain.Orders, "public", "cohesive_orders").Identity(x => x.Id, "order_id").Build();
```

The naming policy receives canonical serialized field names. Defaults use exact `id` and `partition`
fields. Override either in the policy or use `Identity`, `Partition` and `Column` on an individual table.
Build checks scalar encodings, complete coverage and collisions including the version column. Keep
collations, foreign keys, checks and schema initialization in the storage declaration. No migration is inferred.
Declare `TransitionReceipts` there, then share `registration.ForServices(await bindings.PrepareReceiptsAsync(database))`
across typed repository lookups. The registration retains the host's explicit authority.

### Publish a per-input index on request

By default the hosted worker finishes the first generation before startup returns. For a service
that can keep answering from its source, configure the same worker before hosting it.

```csharp
var index = new PostgresPerInputIndex<Page[]>(database, binding)
    .Watch<Stock>(stockTable)
    .PublishOnDemand(error => error is ElasticMaterializationTransportException { Retryable: true }
                              or NpgsqlException { IsTransient: true });
services.AddHostedService(_ => index);
// In the publication endpoint
await index.RequestPublicationAsync(ct);
```

Startup installs transactional capture and pins the mode in the definition. Use a fresh target
namespace when changing modes. Before a request, Active is zero and Building is null. The request
commits the intent to build generation 1 without scanning inputs or contacting the target. On
repeated requests the same generation remains scheduled or active. BeginAsync is for later rebuilds.

The hosted loop retries classified failures at a fixed interval (one second by default). The
predicate can log the exception. Other errors propagate, as do failures from manual RunOnceAsync.
After a restart the worker reattaches to pending or active work. A failed preparation can repeat the
key scan. A lost replacement acknowledgment can repeat a complete document write and increment
its physical version. This is at-least-once delivery.

Serve from the source until StatusAsync reports a nonzero Active. Applications that support reads
during source outages should retain the active routing decision or read the published alias directly.
A fixed parent is still required for WatchThrough. A changing assignment table needs its own
invalidation strategy.
