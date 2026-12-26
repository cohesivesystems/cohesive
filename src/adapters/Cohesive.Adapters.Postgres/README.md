# Cohesive.Adapters.Postgres

## Offline recovery

Pass a [recoverable runtime](../../Cohesive.Storage/README.md#recover-missing-current-state)
to `storage.Entity(runtime, mapping)`. Await `BindAsync` before admitting writes.
It takes a write lock to enroll existing rows and installs an append-only
`__recovery` table and triggers alongside any audit policy. Each distinct row image
is retained in the writer transaction, including prepared local transitions, inventory
credits on other tables in that transaction and changes through direct SQL. Multiple
writes to one row in one transaction can produce several positions. A failed commit
leaves none. Inventory needs its own declaration to be recoverable.

Run `await registration.Recovery(items).RestoreAsync(tenant, ids, ct)` as the table
owner with traffic stopped. The operation takes an exclusive table lock, checks every
requested stream, then suspends only Cohesive capture triggers during insertion.
Keep ordinary writers from modifying the private table. Use schema-qualified tables
with stable text keys, JSONB-round-trippable rows, no generated columns or other
side-effecting triggers. The entire physical row is retained. Plan storage and grant
DDL privileges only for setup and maintenance. This table-backed recovery convention
works with local transitions. The separate history attachment for event-authoritative
repository reads is mutually exclusive with it.

[Atomic changes across mapped PostgreSQL rows](postgres-transactions.md)

For an existing-row change on a registration that also declares transition receipts,
choose `storage.PrepareStateOnlyTransition(entity, transition)` only if this command
needs no receipt or replay. Keep the existing repository for receipt-backed operations.
Call `ApplyAsync(tx, context, partition: partition, id: id, input: input, invocation: activation)`.
See the runnable mixed-registration example in [postgres-transactions.md](postgres-transactions.md).

## Transactional entity audit

Declare visible fields on the entity runtime. Bind after the mapped schema exists, before admitting writes.

```csharp
var runtime = EntityRuntime.For(items).Audit(a => a
    .Field(x => x.Units, "In stock", name: "units")
    .Field(x => x.Enabled, "Active", name: "active")
    .Format(" → ", " · "));
var bindings = PostgresPersistenceBindings.Define(new("warehouse"), b => b.Entity(runtime, mapping));
var storage = await bindings.BindAsync(database, "warehouse", ct);
var audit = storage.Audit(items);
var history = await audit.ReadAsync(trustedPartition, itemId, cancellationToken: ct);
```

`PrepareAsync` also installs capture after preparing the declared schema and attachments.
Synchronous `Bind` rejects mappings that require audit. All audit installations on the registration
share one transaction, so a failure on a later table rolls back earlier installs. Other schema
preparation retains its own commit boundaries. Repeat binding checks every enrolled table.

The portable `Cohesive.Storage` policy renders the opening values and ordered before/after changes. Labels and separators can change without rewriting history. Omitted fields never enter snapshots. Partition and subject are retained as lookup keys. Authorize the requested subject and supply the partition from the host.

The PostgreSQL installation takes a write lock for the initial copy and trigger installation. It requires a schema-qualified table and DDL permissions. Repeating it validates the layout and capture function. Field or mapping changes require explicit migration. Reserve the source name with a `__audit` suffix for the history table and function. Give writers permission to insert and update history and protect it like the source.

Each transaction records its final visible state per subject, including writes through repositories, local transactions, atomic processes and direct SQL. Rollback removes provisional changes. Creation establishes the opening state. Returning to the same values produces no public change. Storage uses PostgreSQL JSON scalar encodings and UTC for timestamps. Reads reject histories above the requested snapshot limit (default 1,000, including opening and net no-ops).

Use stable identities and logical deletion. The trigger rejects row deletion and key moves. Prohibit truncation and trigger bypass operationally. The timeline is a display projection. Use the separate repository history attachment for state reconstruction.

## Build a paged document view

Start with the [PostgresRootedView quickstart](https://github.com/cohesivesystems/cohesive/blob/main/eng/examples/rooted-view/PostgresRootedView.cs), also included at `docs/PostgresRootedView.cs` in the NuGet package. It maps playlists to ordered tracks and batches an optional creator lookup. Use `Rooted<T>` to define the projection and `PostgresRootedView.For<T>` to bind its sources. After initialization and backfill, read the published documents with `GetAsync` and deliver committed changes with `ApplyAsync`.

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

## Initialize a partition before serving requests

A new campus can open after the tables have been migrated. A point read on an absent
row cannot lock it. For required settings, declare an initial row on the entity mapping.

```csharp
storage.Entity(domain.Policies, policyMapping,
    initialForPartition: campus => new LibraryPolicy("loans", campus, Enabled: true));

// Register one PostgresPersistenceRegistration and opt in for this trusted key.
builder.Services.AddPostgresPartition(campus);
```

Startup normally fails if PostgreSQL is unavailable. If a host can serve an independent
published index during an outage, use `AddPostgresPartition(campus, retryTransientStartup: true)`.
ASP.NET Core hosts can use [startup read policies](../Cohesive.Adapters.AspNet/README.md#startup-read-policies)
to include every hosted partition and entity delivery worker automatically. Otherwise keep
dependent operations closed until `app.Services.IsPostgresPartitionReady(campus)` is true.
This flag records a committed startup transaction only. It cannot authorize a request or detect
a later outage. Other hosted services have their own dependencies. For entity delivery,
set `PostgresDeliveryOptions.RetryTransientStartup` on every affected worker.

The first attempt still runs before listening. Only transient Npgsql failures defer work.
A background service retries after 1, 2, 4, 8, 16 and then 30 seconds until success or shutdown.
Invalid declarations fail immediately. Permanent errors found on reconnect fault the background
service and stop the host under the default .NET policy.

The factory is host configuration. Keep it deterministic and free of I/O. It runs once
per hosted plan and must return the mapped partition key. Registration alone never
creates a table. A host that does not register a partition does not run its defaults.

`WebApplicationPreflight` prepares registered partition plans without a connection or writes.
It checks the store, mapping, key and duplicate initial identities, including any extra
`p.Ensure(...)` rows. It cannot verify database contents. After startup use
`await store.ValidatePartitionRowAsync(domain.Policies, campus, "loans", ct)` for that.

The generic host awaits initialization during `StartingAsync`, before workers and HTTP
listeners enter `StartAsync`. Complete migrations before starting the host. A migration-only
process that never starts the host does not run this declaration. For explicit bootstrap or
multiple stores use the chosen registration directly. Both paths include mapping defaults.
An optional callback adds rows to the same transaction.

```csharp
var created = await store.InitializePartitionAsync(campus, p =>
    p.Ensure(domain.Policies, new LibraryPolicy("renewals", p.Key, Enabled: false)), ct);
```

Use trusted host configuration for the partition and identical defaults on every replica.
The mapped identity and partition form the conflict key. One read-committed transaction
creates absent rows at observation version 1 and checks the stored keys. A concurrent
winner or an existing policy keeps its state and version, even if defaults change.
A failure rolls back the group and prevents startup. Different partition declarations
commit independently. This uses the repository's create-only SQL and requires ordinary
mapped tables with a matching unique key. PostgreSQL insert triggers can still run.

This API initializes configuration data without invoking a command. Do not use it for
business actions that need authorization, creation transitions or emitted effects.
History, receipt and outbox attachments are rejected. No DDL runs here.

## Reuse repository mappings for native queries

`PostgresEntityRepositoryMapping.For(domainEntity)` accepts a typed domain handle. Once a canonical
query is compiled and its inputs placed, `.Table(placedInput, repositoryMapping)` projects the existing
physical table and demanded columns into its native binding. No second column catalog is required.
Standalone repository bindings keep explicit C-collation equality. For direct, non-null text
equality against a parameter or literal, the compiler also compares using the column's own
collation. This allows an ordinary index scan even without catalog access. For example, a
case-insensitive index may return both `abc` and `ABC` as candidates. The explicit comparison
still admits only the exact spelling. Inequality cannot use this prefilter. Both tests reuse one parameter for
the same text operand. Separately authored literals retain independent slots, even for equal values.
The compiler emits a fixed true predicate inside the nullable side of an outer join. It becomes
NULL when the join misses and consumes no parameter. Recompilation can change statement text,
parameter positions and artifact fingerprints. Previously stored templates retain their own slots.
When persistence bindings select a product schema,
direct text equality and inequality against a parameter or literal inherit the column's collation.
This lets PostgreSQL match ordinary indexes on both database-default and explicitly collated columns.
Schema preparation checks `pg_collation.collisdeterministic` on every mapped text column, including
non-key fields. A case-insensitive nondeterministic collation fails with `ColumnMismatch`. Prepare
the schema before serving queries. Offline compilation and synchronous `Bind` do no catalog IO.
Joins and computed expressions keep an explicit common collation because their inputs may disagree.
For an inverse traversal with an ordinary product-schema index on the reference field
(e.g. `schema.Index(lines, l => l.OrderId, "line_ref")`), both text join operands use
`COLLATE "default"`. PostgreSQL's deterministic database default compares equal strings by
bytes and allows that B-tree to serve the join. Include columns do not count. For a
pre-existing column with C collation, declare `schema.Collation(lines, l => l.OrderId, "C")`
so the compiler retains the ordinal comparison. Without a matching declaration a different
physical collation may prevent index use. No query-time catalog scan or migration is added.
Ordering still requires independent collation and domain evidence.

This projection does not assert ordinal ordering,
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

At registration, the relation compiler folds chains of simple column renames into the
underlying SELECT. It preserves final aliases and ordinals, keeps filters and joins in their
original scope, and stops at computed expressions, DISTINCT, grouping, ordering, paging and
locking. In particular, a presence marker stays inside the nullable side of a left join.
Intermediate SQL aliases may disappear. Use the artifact's result field bindings for decoding.

Keep the returned `PostgresQueryReader<TInput,TResult>` for the host lifetime. HTTP code consumes its
`IRelationQueryReader<TInput,TResult>` contract and exact `Definition`, while native composition can inspect
its PostgreSQL artifact. `ReadAsync` performs no
compilation; it binds the input, reads bounded native rows and invokes the query's local typed result
projection. Its `Artifact` remains inspectable. The builder is registration-local and mutable, while readers
retain immutable prepared artifacts and require concurrency-safe projection callbacks. Native data-source
ownership remains with the caller. PostgreSQL configuration stays outside the semantic query declaration.

For a direct `BuildArrayQuery` returning simple DTOs, the prepared reader can bind
columns by their serialized field names and construct the result array directly from
the checked provider buffer. This includes ordered pages. The factory supports ordinary
string, Int32, Int64 and Boolean fields. It preserves row order and duplicates and
validates the entire result before invoking any constructors. Custom result callbacks,
outer-join presence flags, custom JSON policies and unsupported types retain canonical
assembly. The byte and row limits apply to both paths, including transaction reads.

For a canonical single-parent query with one or more sibling collections, registration can bind the
projected column ordinals and outer-join presence flags directly to CLR constructors.
`HasCompiledProjection` reports whether the reader prepared this factory. It supports
unconstrained structural DTOs with ordinary string, Int32, Int64, Boolean and supported
string-enum properties. The default JSON constructor rules still apply. Custom result callbacks,
unsupported layouts, explicit child ordering and constrained shapes retain generic assembly.

Both ordinary and transaction-bound reads use the same bounded provider decoder.
By default all rows are buffered and checked before invoking user constructors. Rejected
rows go to the canonical assembler on the same snapshot. The factory sorts each collection independently by
ordinal identity and collapses equal copies from joined rows. Conflicting copies fail the read.

For a short sequence of independent typed reads within one trust boundary, use
`OpenReadSessionAsync` to retain one pool connection and command. For example,
a caller processing two pages can write

```csharp
await using var session = await reader.OpenReadSessionAsync(token);
var first = await session.ReadAsync(startCursor, token);
var next = await session.ReadAsync(nextCursor, token);
```

Each call rebinds the parameters, checks the original row and byte limits and
uses the same projection policy. Internal operations can reuse suspended async
state. Each public task remains safe to await again and each page owns its data.

Native direct arrays with a single text, Boolean, Int32 or Int64 input and
immutable constants share a prepared command description. Each read validates
its own input and supplies it separately when binding the provider command.
Independent sessions can use the same reader with different inputs. Raw
executors still receive a complete snapshot of the parameters.

Compiled direct arrays retain at most one cleared workspace per projection.
The cache holds up to 1,024 slots including list capacity. Each cell uses two
slots for a reference and a signed number. Concurrent reads use independent
storage. Larger pages still follow the declared query limits and discard
their workspace after use.

For finite budgets, native direct arrays use a 128-byte scratch buffer shared
by successive scalar reads in one exclusive workspace. For a positioned,
non-null text, varchar or bpchar column mapped to string on a UTF-8 data
source, the reader checks the column stream's byte length before copying
any payload. When fewer bytes remain than the scratch capacity, a resumable
length check first rejects an oversized value without opening the stream.

For short UTF-8 and fixed-width integer fields, the positioned decoder
reads directly into the exact range of the shared scratch buffer. When the
asynchronous read completes in full, it disposes the stream and decodes
that range inline. A pending or partial read transfers the stream to a
continuation that fills the remaining range before decoding. Neither path
reads padding left by a longer field.

A short field can reuse the previous row's string at the same ordinal only
when the bytes match that string exactly as ASCII. Every occurrence counts
against the limit. Reuse ends at the page boundary. The reader clears the
scratch buffer on workspace return. Text above 128 bytes through 8 KiB uses
a temporary pooled buffer cleared on return. For larger fields, the reader
checks the entire wire length against the remaining limit before reading.
It reads exactly that many bytes asynchronously in chunks of at most 8 KiB.
A strict UTF-8 decoder carries partial scalars between chunks and fills
pooled character segments. The reader charges the length once after decoding,
builds the result string and clears the temporary arrays on return. A leading
U+FEFF remains data. All three paths reject malformed UTF-8 and zero bytes.

Other encodings and borrowed transactions keep the positioned Npgsql text
reader and its cumulative decoded UTF-8 limit. Values spanning provider
buffers can still be read asynchronously. Finite limits never require
whole-row buffering.

The sequential decoder charges the budget before asynchronously reading a
binary PostgreSQL `integer`. Other physical types keep Npgsql's conversion
path. Direct arrays retain 32-bit and 64-bit integers in typed cells through
validation and DTO construction. All rows pass admission before the first
constructor runs. On rejection, the reader boxes the integers at their
original widths when copying the rows for canonical fallback.

A later call can observe a concurrent commit.
Use a transaction at the appropriate isolation level when a stable snapshot is
required. Ambient transactions are rejected. Finish the active read before
another call or disposal. Do not share a lease across users, since server
session state persists. Keep capacity for other pool users, dispose before the
data source and replace a failed connection by opening a new session. The SDK
never retries a failed statement. Regular reads keep the pool's reset policy.


### Reuse command text across reads

Direct equality and inequality comparisons use ordinary SQL operators when both the
semantic and mapped operands are required, non-null and independent of outer presence.
The compiler retains null-safe comparisons when a value can be absent or null and
rejects incompatible null meanings. The selected ordinal collation remains explicit.

Preparing an unpaged row reader fixes its SQL, result column order and overflow bound.
The validated integer maximum plus one is emitted once as a decimal literal so a
generic PostgreSQL plan sees the bound. Runtime inputs still use typed parameters.
A paged query retains its own SQL and ordering. A contributor-bearing query places
presence and contributor columns before the visible fields. Each invocation still
owns its parameter values, command and result budget. This reuse is independent
of Npgsql auto-prepare and does not retain a connection or cache query results.

For a single text, Boolean, Int32 or Int64 parameter, the reader can bind directly
at its compiled position. It applies the canonical default, value and ordering checks
and validates the provider encoding. Buffered typed reads and direct arrays can
supply the scalar override during binding without copying the command template.
Executors that can retain their inputs receive a fully bound command. Other inputs,
including byte-array constants, retain general binding.

For ordinary buffered typed reads and direct arrays, each reader keeps at most one
idle data-source command. It clears parameter values and detaches connector-specific
preparation state before reuse. Overlapping calls take independent commands and
failed calls discard their commands. Each execution still acquires and releases
a connection with the configured reset policy. Sessions and transactions never
borrow this spare.

A compiled buffered nested projection also keeps at most one small, cleared
workspace for decoded rows and sort references. The retention cap is 1,024
slots, independent of the query's row and byte limits. Larger results grow
on demand and their workspace is discarded. Overlapping calls own separate
storage. DTOs and lists belong to the caller. A rejected projection transfers
its original rows to canonical assembly, including all duplicates in provider
order. No constructor runs until the complete result has passed admission.

### Construct children while decoding

When child DTO constructors are pure, total and preserve every supplied property value,
the caller can opt into early construction at registration.

```csharp
var reader = registration.QueryWithStreamingProjection(
    query, maximumRows: 1_000, maximumBytes: 8_000_000);
var details = await reader.ReadAsync(orderId, cancellationToken);
```

`UsesStreamingProjection` indicates whether the compiler selected this path. It requires
one collection with a projected string child identity and reversible scalar child fields. Enum properties on
the parent are supported. Other shapes keep buffered execution. The reader constructs
children in provider order, potentially including duplicates and rows later rejected by a
limit. Use `Query` for effectful or normalizing constructors.

With `maximumBytes: long.MaxValue` and only supported text, Boolean, Int32 and Int64
columns, Npgsql fetches each complete row asynchronously. The adapter then reads its fields
with typed getters. Other budgets retain sequential access so oversized values can fail
during decoding. Both paths charge UTF-8 payloads and presence flags to the result budget.
For bounded text, the sequential reader awaits the column header with `IsDBNullAsync`
before opening the text reader. Npgsql 10.0.3 exposes unbuffered text as a
`StreamReader`. These fields keep incremental, cancellable reads. The other
provider reader already holds a decoded string, so the adapter reuses it directly
without another length lookup or asynchronous operation. SQL text validation
returns the exact UTF-8 byte charge even when the wire encoding differs.
Recheck the provider's reader types before upgrading Npgsql.

Each call reuses a single scratch row, retains one parent row and sorts the final child list
in place. A late admission failure reconstructs the mapped values of previously accepted
children for canonical processing without another SQL command. The provider enforces
row and byte limits on the entire input before returning a result, including duplicates,
absence markers and rejected rows. HTTP response size limits remain application policy.
When the declared query result already matches the response contract, returning it directly
also avoids a second sort and DTO copy.

### Require compiled assembly

Call `var strict = reader.RequireCompiledProjection();` to exclude canonical assembly.
This fails immediately with `NotSupportedException` if no compiled direct-array or nested projection exists.
If a later row cannot be admitted, the read throws `PostgresProjectionRejectedException`
before calling the canonical assembler. This also applies to transaction reads and Web JSON
delegates prepared from `strict`. The original reader keeps its fallback behavior. This
option leaves SQL placement, keyed decoding and other optimizations independent.

Inspect `PostgresProjectionRejectedException.Reason` for the rejected identity, field or
conflict category. Nullable parent and child strings accept explicit SQL NULL in both modes.
Missing join bindings remain distinct from explicit nulls. Identical repeated children collapse to one item.
Conflicting children go to canonical validation in ordinary mode and produce
`ConflictingChild` in strict mode, including JSON reads.

Enable the `Cohesive-Postgres-Projection` EventSource at Informational level to observe
unavailable strategies (`Declined`) and row admission failures (`Rejected`). Events omit
parameters, SQL and row values.

Row and byte overruns throw `PostgresNpgsqlResultRowLimitExceededException` and
`PostgresNpgsqlResultByteLimitExceededException` respectively. Both extend
`InvalidOperationException` and expose the configured bound.

### Prepare an optional Web JSON projection

When the HTTP body is exactly the query DTO under `JsonSerializerOptions.Web`, prepare a
writer once on a streaming reader. The normal `ReadAsync` path stays available.

```csharp
var readJson = reader.PrepareWebJson();
var payload = await readJson(orderId, cancellationToken);
```

A missing parent returns null. Check the returned `ChildCount` and `Bytes.Length` against
application limits before sending the complete UTF-8 body. The writer buffers the body
to allow validation before any response bytes leave the server. Each prepared plan can
reuse one 4 KiB scratch writer for small bodies. The caller owns the returned bytes
even after later reads. Large bodies and calls that overlap serialization write to
independent buffers. A growing buffer leaves the cache with its response.

This opt-in contract requires pure, value-preserving constructors for the parent and
children. The fast path constructs a parent with an empty list and skips child constructors.
It supports one collection with a string key and up to seven scalar fields of type string,
Int32, Int64 or Boolean. Unsupported projections fail at preparation. Serialization callbacks
and application-specific serializer options are outside this contract.

The first row uses normal provider decoding. On fully buffered rows with a repeated text
parent and present child fields, typed getters can supply the sort tuple directly. Other
rows use the checked scratch decoder, including all rows with a finite byte budget. The
writer preserves ordinal ordering, duplicate checks and canonical fallback. For 32
through 65,536 children it can sort pooled 64-bit entries instead of moving tuples.
Each entry stores the original position and up to six one-byte code units after the
common key prefix. If a selected code unit exceeds 255 or two prefixes tie, the
writer uses the full ordinal comparison and duplicate checks. This routine choice emits
`CompactOrderUnavailable` only at Verbose level. Distinct prefixes
prove uniqueness, so the writer can emit tuples in index order without compacting
the list. The pooled span is cleared on return. A reader can reuse one cleared
sort list of at most 4,096 entries.
Each output buffer belongs to its invocation. Measure this path on the target workload
before enabling it. It trades additional preparation for potential allocation savings.

For single-parent lookups, `PrepareKeyedWebJson(omitRepeatedFields: false)`
keeps the flat query and decodes the parent once. Passing `true` also suppresses
the parent payload after the first row. All rows share a parent, so any child can carry
the header. The outer query orders by the unique row number used to choose that header.
The provider uses identical SQL and checks for missing or misplaced headers with or
without a transaction. Ordinary transaction-bound DTO reads do not request header
suppression. The returned children always use ordinal key order.

Both keyed strategies rely on PostgreSQL enforcing the mapped primary key on
partition and identity. Preparation inspects the mapping and canonical query
without querying the live catalog. Use them only with an enforced key. The
current proof accepts a source with both fields fixed by conjunctive equalities,
followed by zero or more inner or left relationship traversals and a projection
whose parent fields refer directly to that source. Unproven shapes and finite
byte budgets use the regular Web JSON reader. All strategies retain the original
row limit and the writer's checks on child values and duplicates.

The keyed reader can also omit redundant left-join columns when the projected
product schema enforces the relevant NOT NULL constraints.

```csharp
var read = reader.PrepareKeyedWebJson(omitRepeatedFields: false, inferPresence: true);
```

The example keeps the original parent columns and decodes them once. For each
outer join, preparation looks for a selected, unmodified NOT NULL field from
that binding alone. A null value on that field means the join missed. If every
join qualifies, the terminal projection omits the hidden presence columns.
The decoder restores the original logical slots for the first row, incomplete
children and canonical fallback. An unproven join or a mapping without a
projected product schema keeps all markers. Apply and validate the schema
before using this optimization. Preparation itself performs no catalog I/O.

The two-argument overload above now requests one SELECT over eligible joins.
Use the explicit overload to keep the nested SQL for comparison.

```csharp
var read = reader.PrepareKeyedWebJson(
    omitRepeatedFields: false, inferPresence: true, flattenJoins: false);
```

The adapter can inline direct column projections from a chain of inner and
left joins. It preserves the key and partition filters, collation, join order,
result ordinals and the extra row for overflow detection. It drops only proven presence
markers. All parameter slots must match the original binder exactly. A filtered right side, a repeated physical alias,
a computed projection or an unsupported predicate keeps the original query.
The optimization uses SQL syntax retained on eligible in-memory artifacts.
Rehydrated artifacts use their persisted statement. The persisted format and
artifact fingerprint are unchanged. Benchmark separately with auto-prepare
because prepared requests already amortize SQL parsing.

For a bounded sequence of independent reads within one trust boundary, a
session can avoid renting and returning a connection for every command.

```csharp
await using var session = await reader.OpenKeyedWebJsonSessionAsync(
    omitRepeatedFields: false, inferPresence: true, cancellationToken: token);
foreach (var id in ids)
{
    var value = await session.ReadAsync(id, token);
    // Consume the owned JSON before reading the next item.
}
```

A session takes one pool slot until disposal. Each slot keeps one command and
its typed positional parameters for the prepared SQL. A read owns the slot
exclusively, validates and binds every value, and reads a fresh statement
snapshot. After reader disposal the session clears the values before handing
the slot to another caller, including on failure or cancellation. The session
retains the command metadata until disposal. Server state persists between
calls. A server error on the execution that first auto-prepares a statement
can leave Npgsql 10.0.3 unable to read the next result on that connection.
This also occurs with a new command per call. Do not retry on that session.
Finish each read before another read or disposal. Dispose the session on
provider failure. For concurrent requests or unrelated callers, use the
ordinary pooled delegate. It continues to lease per invocation.

The experimental `PrepareWebJson(factorParent: true)` lowers a bounded query to
one row per distinct parent tuple in each block of 1,024 source rows. It requires
an exposed parent identity, unconditional parent slots and supported buffered
scalar types. Grouping uses all parent fields, with C collation for text. Ordered
child arrays retain nulls and presence flags. The reader counts logical rows before
deduplication and checks each group against the first parent. With a finite provider
byte budget the reader retains the ordinary sequential path.

Factoring trades server sorting and aggregation for fewer repeated parent fields
on the wire. The block size limits array cardinality only. The database can still
sort the entire bounded result and a single large array can exceed PostgreSQL's
field size limit. Use the default flat reader unless measurements on the target
database justify the tradeoff.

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
Npgsql executor. Parameters have explicit provider types. Results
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
key types or collations (including partition columns) are rejected offline. New columns including text partitions inherit the
database default unless explicitly configured. An existing deterministic collation is accepted for
an unspecified field. An explicit mapping must match the catalog exactly.
Query correlation alone does not select a database constraint. `schema.Collation(entity, x => x.Field, "C")`
attaches a native collation without repeating physical column names. Scalar type names come from the existing
PostgreSQL scalar catalog; a single metadata row owns each type's semantic kind, native name/OIDs, encoding,
parameter type and TOAST policy. Domain nullability and mapping key selections remain authoritative.

Use `schema.Index(domain.Reservations, r => r.OrderId, "reservations_by_order")` to request a
non-unique B-tree on a mapped column in the initial DDL. The column inherits its configured
collation. Catalog admission checks the table, name, validity, access method, key, ordering,
collation, operator class and ordered payload. A missing or incompatible declaration raises
`PostgresSchemaDiagnosticCodes.IndexMismatch`. Undeclared indexes are ignored. Apply a reviewed
migration before adding an index declaration to an existing table.

For a read-heavy workload, `schema.Index(domain.Reservations, r => r.OrderId, "reservations_by_order",
r => r.Id, r => r.Sku, r => r.Quantity)` adds the three mapped columns as `INCLUDE` payload.
Only the order ID is a search key. Payload increases index size and maintenance cost, and
recently updated pages may still require heap visits. Check the plan under representative writes.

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

### Ordered updates to a rooted view

By default, `ApplyAsync` treats changes as invalidations and reads current rows.
Declare ordering once when binding a worker to a stream that delivers complete,
immutable before and after images in commit order across **all** inputs.
Ordering within each partition alone is insufficient. The declaration is a
promise by the caller. The SDK cannot detect skipped or reordered events.

```csharp
var view = PostgresRootedView.For<Load>(sql, "loads", l => l.Id, limits)
    .ChangesFrom(RootedChangeSource.Ordered(maxCachedRoots: 256))
    .Table<Stop>("stops", s => s.LoadId)
    .Open(name, plan, d => d.Id, operators);

await view.ApplyAsync(previousStop, updatedStop, cancellationToken);
var stats = view.CacheStatistics;
```

Keep the worker on a dedicated open connection, process one delivery at a time
after source commit and acknowledge only on success. Each instance retains up to
the declared number of single-root pages in least-recently-used order. During
a delivery it can stage up to that many additional pages. This limits root
count, not bytes. Size it for the working set and child fanout. Inspect
`Roots`, `Patched`, `Reacquired` and `Evicted` after deliveries. Only committed
ordered single-root pages contribute to the activity counters.

A change to the stop's
sequence can reuse its facility while its facility ID stays equal. A carrier
rename can likewise preserve its profile. The adapter still finds affected
roots through the configured reverse lookup and writes the whole document.
When the owner, key, membership or projection requires fresh input it uses
the existing page reader and replaces dependencies in the same transaction.
Pages with multiple roots use normal refresh.

Each patch runs under the existing write gate and records any pending build
invalidation. The update checks the published generation and the document's
PostgreSQL row version (`xmin`) against the transaction that populated the
cache. A full transaction-ID distance check prevents reuse across wraparound.
The cache advances only after commit. A restart, version mismatch or new
generation falls back to acquisition. The durable state remains the published
documents and their dependencies. There is no new schema or durable event
checkpoint. Use PostgreSQL 13 or later for `pg_current_xact_id()`.

For caller-owned transactions, `ApplyInTransactionAsync` always refreshes from
source so the checkpoint can commit with publication. The explicit
`ApplyOrderedAsync` API remains available and retains one root when no capacity
was declared.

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


## Durable page writes

New page tables prefer LZ4 compression for the content column when PostgreSQL supports it.
Set `PreferLz4PageCompression = false` on `PostgresProcessDurableStoreOptions` to inherit the database
default. Existing tables keep their settings. [Page boundaries and batching](INTERNALS.md#process-durability-authority)
reduce repeated writes while preserving atomic publication, canonical evidence and older manifests.

## Repeated durable process reads

Each PostgreSQL store keeps readers for up to 16 process instances, evicting the oldest admitted reader
when another instance needs a slot. Each reader keeps a weak reference to its last verified aggregate and
privately owned canonical bytes. Every operation reads the current root and pages, enforces size limits and checks all fingerprints.
A byte-for-byte match can reuse the complete immutable document. When a lease changes or one new commit
arrives, the reader can also [reuse identical receipt snapshots](INTERNALS.md#process-durability-authority).
The complete history must still pass aggregate validation. Collection, restart or a different history
shape falls back to a full decode. Worker lease and fence checks use the current transaction and provider clock.

A load or replay with unchanged aggregate storage revision and terminal flag skips replacement paging.
Every published mutation advances that revision. Changes and repairs to the terminal discovery flag
still use the physical root compare-and-swap. The page format and recovery evidence are unchanged.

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

For a direct array with a final `Take`, preparation can use the page size as its row limit.
The byte budget stays explicit. In this example `number` is a unique integer column and the
read mapping uses ordinal text equality.

```csharp
var bindings = PostgresPersistenceBindings.Define(new("orders"), b => b.ReadTables(t =>
{
    t.UseOrdinalTextEquality();
    t.Table<Header>("orders").OrderedIdentity(o => o.Number);
}));
var page = RelationQuery.Where((Header o, int cursor) => o.Tenant == "local" && o.Number > cursor)
    .Array("page", rows => rows.OrderBy(o => o.Number).Take(8));
var reader = bindings.Bind(db, "orders").Query(page, maximumBytes: 65536);
Header[] result = await reader.ReadAsync(after);
```

`OrderedIdentity` declares exact, stable and unique ordering on a single identity column.
Only use it when the database provides those guarantees. Use `Identity` with explicit options
for other keys. A nested result or a query without a final page still needs an explicit
row budget. A single parent may require many joined rows.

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
For required non-null keys independent of outer joins, the compiler emits PostgreSQL’s
default B-tree order (`ASC NULLS LAST` or `DESC NULLS FIRST`). This lets an ordinary index
satisfy a page limit directly. Nullable keys and keyset continuation comparisons retain
the declared null placement.

### Local transactions across mapped entities

By default a completed PostgreSQL process commits, including when its terminal
value is a business refusal. For a Read Committed binding whose locked reads have
no effects requiring commit, opt into releasing unused locks by rolling back:

```csharp
var binding = storage.BindAtomic(place.Definition, scope, place.Dependencies, authorize,
    completionMode: PostgresAtomicCompletionMode.RollbackIfUnwritten,
    writeMode: PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations);
```

For example, finding a duplicate order with a different quantity can return a
completed conflict with its full evidence. If the process has only locked rows
and evaluated transitions without writes, the adapter awaits rollback before
returning. A previous debit, even if staged, still commits when a later transition
returns a handled refusal. A creation, batch or general relation query also
requires commit for the remainder of that session. Failed executions still abort.

Use this only when database policies, functions and other effects of point reads
do not require commit and no observer relies on a physical commit for a read.
Revisit that guarantee after schema or policy changes. Transaction admission
callbacks and stronger isolation are excluded. In particular a Serializable
transaction can fail at commit. The provider cannot safely report success by
skipping that check. The policy changes no process definition or receipt semantics.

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

For independent tables, opt in with
`storage.BindAtomic(model.Definition, scope, model.Dependencies, authorize, batchIndependentCreations: true)`.
For example, a stock debit can determine whether to create an order, reservation and
outbox row. The debit and decision stay separate. Adjacent creations on distinct
tables with the same input and subject field can share a single PostgreSQL statement.
Each insert consumes its predecessor's returned row. A reservation collision leaves
the order provisional, suppresses the outbox insert and fails at the reservation node.
The executor retains the completed prefix and rolls the transaction back.
The reducer still consumes each result in process order and produces its ordinary trace.

Only opt in when the creates can share one statement snapshot. Keep the default
for tables with interdependent visibility, statement triggers, rules, or constraints
whose behavior depends on separate statements. Authorization must be pure and
repeatable because preflight may inspect later candidates before a conflict or
repeat checks during sequential fallback. A physical SQL error aborts the whole
statement, with the first undelivered operation in flight and no successful
results from that statement. There is no retry after dispatch.

To include a locked update, use the explicit write policy on the binding.

```csharp
var binding = storage.BindAtomic(place.Definition, scope, place.Dependencies, authorize,
    writeMode: PostgresAtomicWriteMode.LockedUpdateAndCreations);
var executor = EphemeralProcessExecutor.BindAtomic(binding);
```

The same independence and preflight requirements apply to **all** combined tables.
For example, the reducer can use a validated stock debit to choose between returning
a rejection and creating the order, reservation and outbox row. Only an applied
update to a previously read, still-locked row can be staged. Its original partition,
key, observation version and `xmin` fence are retained. The first insert consumes
the updated row's `RETURNING` output, so a lost update cannot create any children.
The reducer still advances once per logical operation.

A read, another update, an incompatible create or the end of reduction flushes the
staged write separately. A SQL fault leaves the first unconfirmed operation in flight
and excludes it from completed evidence. A creation conflict still reports the
successful provisional prefix and rolls back the transaction. The ephemeral executor
handles flushing. Direct users of `IStagedAtomicProcessSession` must flush a remaining
write before committing. Use `IndependentCreations` to keep the update separate,
or leave batching off to execute each write independently.

For stable schemas with infrequent conflicts, opt into
`PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations` to use ordinary
inserts in the same dependent chain. This avoids speculative insertion and its
extra unique-index probes. On first use of each batch the adapter checks the
creation tables inside the transaction and caches their actual key names for
the binding lifetime. Use schema-qualified ordinary tables with an immediate
primary key on the mapped partition and identity, no other unique or exclusion
indexes, no rules or user triggers, and no partition routing. Incompatible
creation keys fail admission. Keep all mappings, constraints and tables stable
across the data source. Drain and rebind around schema changes. Use the preceding
policy instead when that lifetime cannot be guaranteed.

The last insert consumes its predecessor's returned row and reports its affected
row count directly. One affected row confirms every preceding operation. With
the verified keys and no triggers or rules on the creation tables, only a lost
update fence can supply an empty source. Unexpected counts abort the attempt.
The `ON CONFLICT` policy still needs the exact prefix count because any of
its inserts can silently skip a duplicate.

For example, an existing reservation raises PostgreSQL 23505. Only a direct
violation naming the verified schema, table and key is a creation conflict.
The dependency chain proves that the debit and order produced rows before
the reservation was attempted. The transaction is aborted, the reducer
receives that provisional prefix and the reservation conflict, and the outbox
cannot commit. Other database faults interrupt the attempt. The ordinary
single-write fallback and sequential default are unchanged.

Use `PipelinedPrimaryKeyWrites` to keep the lock pipeline and send a staged
update followed by independent projected creations in one ordered Npgsql batch.
This reduces planning of the dependent insert chain after plan invalidation.
The primary-key admission and authorization requirements above still apply.
Each statement can see a fresh snapshot under Read Committed. Choose this mode
only when separate statement visibility is safe. Use `PipelinedLockedUpdates`
when the combined final write must share a single statement snapshot.

A compatible staged update can carry up to 32 independent creations in
this mode. For example, the header, 15 reservations and event for a 15-item
order can follow the stock update in one dispatch. The adapter still bounds
dependent SQL chains to 16 creations. If the update is absent or incompatible
with the longer group, the ordinary group remains available. The parameter
limit, process edges, authorization and primary-key checks still apply.
The larger dispatch can prepare more candidates before an early conflict.
Only the completed prefix and the failing operation enter the evidence.

Use `BatchedIndependentUpdates` for a sequence of independent changes to
distinct rows of one mapping. This opt-in includes the requirements of
`PipelinedPrimaryKeyWrites`. The caller must allow the transaction to lock
later rows before earlier decisions or authorizations, even if a rejection
will roll everything back. Use a consistent lock order across competing
transactions. Extra locks can block or deadlock. Authorization must be pure
and repeatable. Row policies, triggers, constraints and other database logic
must not depend on seeing each earlier update before the next locking read
or affect another row in the group. Use the ordinary pipeline when these
conditions do not hold.

After the first transition applies, the adapter can combine its fenced
update with the next 3–16 locking reads in continuation order. These must
repeat the same transition with subjects and inputs projected directly from
immutable process input. The adapter validates each locked snapshot, checks
authorization and runs the ordinary transition interpreter. The next
dispatch writes all but the final row, which can share the following
creation batch. Each update keeps its own version fence and confirmation.
The reducer consumes one result per original node. An interrupted write
retains the confirmed prefix and the transaction rolls back.

Repeated keys within the group, missing projections, receipts, guarded
participants and handled rejections keep the ordinary pipeline. A missing
row or a declined transition during preparation resumes normal reduction
under the locks already acquired. No failed write is retried.

The first statement checks the exact fenced update count on the server. It
uses a negative OFFSET on mismatch to abort the batch before any INSERT.
The adapter reserves SQLSTATE 2201X on that statement for a lost update.
Avoid policies or expressions which can independently raise that error.
Every INSERT confirms one result, so a direct primary-key violation identifies
the exact failing node even with repeated table names. A failed batch never
returns to the pool. All work still belongs to one transaction.

Prepare state-only transitions once using `storage.PrepareTransition(entity, transition)`.
Inside `storage.InTransactionAsync(async tx => ...)`, call
`prepared.ApplyAsync(tx, context, new PostgresRowAddress(partition, new EntityId(id)), input, invocation)`.
The existing string overload takes `partition:` first and `id:` second. Reversing two valid
strings can address a different partition. See [local transactions](postgres-transactions.md).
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

### Check create mappings on an existing database

An inherited `orders` table can have a global primary key on `order_id` while the atomic insert
requires `ON CONFLICT (tenant, order_id)`. Use the existing conventions with canonical field names
and override just the exception.

```csharp
var rows = new PostgresEntityMappingConvention(JsonNamingPolicy.SnakeCaseLower, "Id", "Tenant");
bindings.Entity(orders, rows.For(orders, "public", "orders").Identity(x => x.Id, "order_id").Build());
bindings.Entity(lines, rows.For(lines, "public", "lines").Build());

// After migrations, on a command from registration.PrepareAtomic(...)
await command.ValidateCreateMappingsAsync(cancellationToken);
```

Preparation remains offline. Staged imports run this check at startup before creating the job table.
Other hosts opt in after their migrations. Only creation transitions contribute tables. The catalog
check covers mapped column types, required inputs and the exact conflict columns. Key order and
included columns may differ. A partial, expression or deferred key cannot supply the required
immediate uniqueness. A matching deferred key also conflicts with a valid immediate one.

On `postgres.schema.keyMismatch`, inspect the table and conflict columns in the diagnostic.
Review a scoped unique index with the schema owner. The SDK never substitutes an ID-only conflict
target or installs an index. A global primary key can still reject another tenant's duplicate ID.
The check describes one catalog snapshot. Permissions, other constraints, triggers and later schema
changes can still reject writes.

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

Use `WatchThrough` for a proven equality with a fixed parent. For a changing owner behind a
view, first watch the physical owner directly. Explicitly name each table whose changes can
affect the page through the same owner key, including dependencies of other views.

```csharp
index.Watch<Ticket>(new("public", "picking_assignment"))
    .Watch<Stock>(new("public", "picking_stock"))
    .WatchThroughMutable<Line, Ticket>(new("public", "picking_line"), "order_id", "order_id",
        new SqlQualifiedTable("public", "cohesive_orders"));
```

Here the ticket query reads a join of orders and assignments. Both line and order writes
can change a location page. The writer appends old and new order IDs to the publication's
PostgreSQL queue in the same transaction. Each worker step resolves up to 256 entries per
route against committed assignments, promotes distinct locations to the ordinary dirty queue
and acknowledges the input records in the same transaction. A missing assignment has no
current page. Its later insert queues the new location directly. Moves queue both locations.
Promotion locks every declared writer and checks both queues. Queue size can grow while
publication is idle or the target is unavailable. Monitor the pending tables as well as dirty keys.

This is an explicit physical dependency contract. The application must cover every use and
prove the same one-hop equality suffices for all declared tables. The SDK checks non-null
deterministic text columns, a unique parent key, distinct tables and a directly watched owner.
Composite keys, nullable routes and additional lookup hops are outside this contract. Keep
capture triggers enabled and the publisher's read scope complete. Reattach checks the retained
configuration and triggers. Changing the binding or losing capture requires a fresh publication
and baseline. A trigger check cannot detect historical gaps after a trigger is re-enabled.

### Infer capture from the prepared PostgreSQL reader

When the index and its PostgreSQL query reader use the same data source, reuse the reader's
frozen `ReadTable` declarations. `WatchMappedThrough` registers both the owner and its child.

```csharp
index.WatchMapped<Stock>()
    .WatchMappedThrough<Line, Ticket>(line => line.OrderId, parentKeyColumn: "order_id");
```

Here the ticket view exposes `Id` from `order_id`. The physical override names the assignment key.
A repeated line source needs the explicit selector. For a single proven inner join on the mapped
identity, `WatchMappedThrough<Line, Ticket>()` can infer the selector too. The existing direct page
route supplies the location field.

Startup locks the mapped relations, reads PostgreSQL rewrite dependencies and validates the writers
before installing triggers. The direct view must have one writer. One parent writer must reference
both the page and identity columns. Other writers behind the parent view and every child writer
must reference the mapped foreign key. The SDK checks physical names and types. The caller remains
responsible for value-preserving projections and the assertion that every use routes through this
equality. Catalog dependencies alone cannot prove query semantics.

Use ordinary tables or one layer of views. Nested views, inheritance, partitioned writers, row
security on writers, catalog-visible function dependencies and ambiguous paths require review.
For incompatible mappings, supply explicit physical watches and establish coverage independently.
Configuration includes the resolved feeds, mappings and view definition fingerprints. Changing
a retained definition or switching from explicit watches requires a fresh baseline. Keep view
definitions stable while publication runs.

### Retiring source-backed generations

`UseSourceLookups(separateDocuments: true)` places documents in
`cohesive_root_source_documents` when every traversal uses source lookups.
The generation foreign key still cascades on retirement and abort. PostgreSQL
can delete the generation's documents without probing the dependency table
for each root. Any stored traversal keeps the whole view on the standard
tables with the existing document and dependency foreign keys.

A newly registered source-only generation inserts its first scan pages
directly. Registration must return the proposed generation ID. A resumed
scan, replay or live update can revisit a root and still uses an upsert.
Page writes and checkpoint advancement commit together. A duplicate on a
fresh scan fails the page and leaves the previous checkpoint intact.

The parameterless call retains existing storage. To switch, run
`InitializeAsync` on the new binding to install the additional table, then
`BackfillAsync`. Keep serving the published revision until cutover and rebind
readers and writers on publication. The first switch still retires the old
table's rows. Switching back also requires a rebuild.

### Bind physical sources once

Use one `Input<T>` per physical type. The same registrations work for direct
traversals and for inputs consumed by filters or composite joins. For example,
if a stop belongs to an order and refers to a site stored in MongoDB, write

```csharp
var view = PostgresRootedView.ForIndexedSources<Order>(sql, "orders", roots: 50)
    .Input<Stop>("stops")
    .Input<Site>("sites", db.Lookup)
    .Open("routes", relation, d => d.Id, operators);
```

Import `Cohesive.Adapters.MongoDB` for `db.Lookup`. At Open the root identity
selects the paging column. A forward traversal uses the target identity and an
inverse traversal uses the child owner reference. SQL pairs use both columns
from the relation. External providers receive the collection name and the
inferred string selector once, then receive bounded requests. Filtered inputs
and composite key lookups require SQL. A direct table remains eligible for
batching and indexed reverse queries, including in a mixed plan.

Keep `d => d.Id` for the output document key. Manual `Compose` needs the
explicit root selector because it binds before Open.

Use `Input<T>("name")` for SQL and `Input<T>("name", provider)` for external reads.
`Table` and `Bind` register in the same per-type registry. Adding a filter or
composite join to a relation does not require replacing existing registrations.
At Open, a single-key table selector must agree with the relation. For a pair,
the relation supplies both lookup columns and supersedes the single selector.

A derived `Bind` callback uses the unique traversal ID for persisted dependencies.
Use a named `Input` when the physical source has no unique traversal, such as
an intermediate source in a manual graph. Named providers and inferred callbacks
have separate dependency identities. Rebuild when switching between them.
External readers still require one key and cannot apply SQL exclusions.

### Delivering one change stream to several views

Use the `Cohesive.Relations.Execution.IMaterializedView<TDocument>` interface when the
stream includes types the view does not consume. For example, a product change can
update order search while a shipping-only view ignores it without opening a transaction.

```csharp
IMaterializedView<OrderDocument> search = PostgresRootedView
    .ForIndexedSources<Order>(sql, "orders", roots: 50)
    .Input<Product>("products")
    .Open("orders", relation, d => d.Id, operators);
await search.InitializeAsync(ct);
await search.BackfillAsync(ct);
await search.ApplyAsync(previousProduct, currentProduct, ct);
var order = await search.GetAsync(orderId, ct);
```

Dispatch uses the generic physical type. Pass typed images, including the old image
of a move. Cancellation still applies to unrelated changes. Both concrete and interface writers return zero for unrelated changes.
Use HandlesChange<T>() to enforce strict routing in a caller. The concrete writer also supports batches and operator APIs.
Use one session at a time per connection. The caller owns connections and data sources.

`ForIndexedSources` opts into grouped dependency storage and indexed reverse lookups.
Use it only with a compatible grouped schema, indexed source keys and reliable change
delivery. Migrate existing flat stores offline and rebuild before switching writers.
Defaults are 100 rows per source, four concurrent reads and a dependency budget
of 32 times the larger of the root and source limits. Override these with
`sourceRows`, `concurrentReads` and `dependencies`. Use `For` for other layouts or
custom execution limits. The separate `Cohesive.Adapters.MongoDB` package provides
bounded string ID lookups for external sources.

### Composing inputs on a rooted page

Use a normal table binding for a single edge. Use `Compose` when the keys for one
read depend on several other rows or more than one path reaches the same table.
For example, this page reads the primary and additional units together. The
relation projects `UnitLabel` children keyed by assignment ID.

```csharp
var tables = PostgresRootedView.For<Order>(sql, "orders", r => r.Id, limits);
var plan = tables.Compose("unit-labels-v1");
var links = plan.Table<Assignment>("assignments", a => a.OrderId, exclude: a => a.Cancelled);
var units = plan.Table<Unit>("units", u => u.Id);
plan.Read(async page =>
{
    var assignments = await page.Children(links, r => [r.Id]);
    var byId = await page.Lookup(units, r =>
        assignments[r.Id].Select(a => a.UnitId).Append(r.PrimaryUnitId));
    page.Bind(page.Roots.SelectMany(r => assignments[r.Id].Select(a =>
        new UnitLabel(a.Id, r.Id, byId.GetValueOrDefault(a.UnitId)?.Name))));
    page.Bind(page.Roots.Select(r =>
        new PrimaryLabel(r.Id, r.PrimaryUnitId is { } key ? byId.GetValueOrDefault(key)?.Name : null)));
});
var view = tables.Open("orders", relation, d => d.Id, operators);
```

Declare one physical input per change type. For an external provider use
`plan.External<T>(stableName, key, read)` and honor the supplied take including
the overflow probe. For a pair use `plan.Pairs<T>("labels", t => t.AccountId, t => t.SiteId)`
and request exact tuples. Passing no tuples for an owner expresses a condition.
SQL filters the exclusion flag before the limit. The same predicate filters
each change image, so cancellation still reaches the old owner.

Await each registered input exactly once per page, in dependency order.
Request all distinct paths together. Empty sets skip I/O. The SDK keeps an
owner for each requested key, even on a miss, and replaces those memberships
in the document transaction. For nested children request the intermediate
IDs under their current root. Reparenting the intermediate then moves the
dependencies on the next refresh. Deliver the original physical changes via
`ApplyAsync` or `ApplyBatchAsync`. No hand-authored reverse queries are needed.

Use immutable records and keep the page function local to its invocation.
The SDK enforces source bounds per physical input and per supplied traversal.
Allow for both physical and traversal keys in the dependency budget.
Composed inputs use stored dependencies alongside ordinary source lookups.
Change the composition version for changes in application logic or external
provider semantics. Same-revision rebuilds replay live changes. Quiesce
deliveries for a cross-revision rebuild with composition, then rebind and
retry after cutover. Arbitrary application selectors cannot be translated
between revisions. Older writers must also be stopped for this transition.

### Sharing a target across rooted paths

Follow each relationship from its parent binding. You can revisit a binding
after declaring siblings. Each traversal appends to the same rooted plan.
The original overloads that take an explicit parent remain available.

```csharp
var primary = loads.Optional<Equipment>(l => l.EquipmentId);
var links = loads.Children<EquipmentAssignment>(a => a.LoadId);
var assigned = links.Optional<Equipment>(a => a.EquipmentId);
tables.Table<Equipment>("equipment").Table<EquipmentAssignment>("equipment_assignments");
```

At Open the relation supplies the target identity and inverse owner column.
The page waits for both key sets and reads their union once under one source
row limit. Each path sees only its own matches. A missing ID still creates
a dependency. Even with UseSourceLookups, shared targets retain stored
memberships so a change refreshes every owner once. This requires one
physical source per type and acyclic lookup order after grouping.
Repeated inverse paths and multiple stores for one type are unsupported.

### Children of children and composite lookups

An inverse path can feed a second collection on the same document. For example,
`shipments.Children<Note>(n => n.ShipmentId)` requests notes by
shipment ID. Each note stays grouped under the load. Empty shipments retain a
membership for a future insert. Bind both tables with `Table<T>(name)`.

A composite lookup joins a row. The projection independently selects its
fields and specifies what to use when an optional value is absent.

```csharp
var buyer = loads.Optional<Customer>(l => l.CustomerId);
var stops = loads.Children<Stop>(s => s.LoadId).Where(s => !s.Cancelled);
var sites = stops.Optional<Facility>(s => s.FacilityId);
var aliases = loads.Optional<Alias>()
    .On(buyer, c => c.Id, a => a.CustomerId)
    .On(sites, f => f.Id, a => a.FacilityId)
    .For(stops, s => s.Id);
// Inside the child projection
child.Field(i => i.FacilityName, aliases, sites, (a, f) => a.Name ?? f.Name);
```

Register these four physical sources with `Input<T>`. Open derives bounded
reads and change routes from the typed relation. The two On clauses select
direct string fields on the root and child respectively, or on an optional
target one hop from each. Missing components skip the pair. For identifies
the child occurrence, so two stops can project the same alias, including its
original ID. Duplicate target pairs fail the page. The first present value
wins even when empty, false or zero. For example, a numeric projection can
use `(rate, line) => rate.Amount ?? line.Amount`.

Where takes a Boolean SQL child property or its negation and also works
without a composite lookup. It filters before the limit and applies to both
change images. Use distinct physical types and one filter per source. The
typed relation carries the acquisition operations. The exported projection
contains the fallback expression and expects admitted, correlated inputs.
Do not combine these operations with Compose or Derive. Pause changes across
incompatible revisions as for derived inputs.

### Deriving a read plan from rooted relationships

Declare typed paths once in Cohesive.Relations. In this example an order has a
preferred product and many lines. Each line also references a product. The
result relation consumes Preferred and LineLabel as ordinary traversal inputs.

```csharp
var graph = new RootedInputs<Order>("products-v1");
var products = graph.One<Product>(p => p.Id);
var lines = graph.Many<Line>(l => l.OrderId, exclude: l => l.Voided);
graph.Supply(graph.Root.Optional(products, r => r.ProductId,
    (r, p) => new Preferred(r.Id, p?.Name)));
graph.Supply(graph.Root.Children(lines, r => r.Id, (_, line) => line)
    .Optional(products, line => line.ProductId,
        (line, p) => new LineLabel(line.Id, line.OrderId, p?.Name)));

var view = tables.Input<Product>("products").Input<Line>("lines")
    .Derive(graph).Open("orders", relation, d => d.Id, operators);
```

Calling `graph.Plan()` freezes the paths and shows Lines before Products even
though the preferred product was declared first. All paths to Products share
one lookup. A repeated product still produces a label for each line. To read
an exact pair declare `graph.Pair<Label>(a => a.BuyerId, a => a.SiteId)` and
pass a tuple selector to Optional. A null component skips that edge. Supply a
source directly to expose its fetched rows independently of path multiplicity.

Register physical providers with Input before or after Derive. Derive fixes
the paths and Open checks provider coverage, traversal outputs and row
identities. Each projected row needs a string Id or a declared string
identity. For LineLabel above use the line ID, even if the output collection
also selects a separate business key. Registering Product alone supplies
neither Preferred nor LineLabel.

With manual composition, a single product read can cover both paths while
a forward traversal needs only the preferred products. Use the dictionary
keyed by product ID to scope that traversal.

```csharp
var items = await page.Children(lines, order => [order.Id]);
var all = await page.Lookup(products, order =>
    items[order.Id].Select(line => line.ProductId).Append(order.ProductId));
page.BindLookup(all);
page.Bind(items.SelectMany(group => group.Select(line =>
    new LineLabel(line.Id, line.OrderId, all.GetValueOrDefault(line.ProductId)?.Name))));
```

This variant assumes the preferred traversal consumes Product directly.
BindLookup snapshots the dictionary and exposes only requested identities.
The physical reader still rejects unrequested keys. Every requested product,
including missing line products, remains a dependency. Ordinary Bind expects
exact traversal rows and rejects extra rows.

Use one source per physical CLR type. Each source and each expanded path is
bounded by SourceRows. Cycles requiring another read of the same source fail
at plan construction. Steps run serially on the page session. Use Input with
a reader for single-key external sources. HandlesChange reports the bound
physical sources, including the root, so narrower views can skip unrelated
deliveries. Composed rebuild and version rules above apply. Selectors are
local CLR functions, so change the version for selector edits even when
the read topology stays the same. The inspectable schedule describes
acquisition and does not serialize those functions into the portable query IR.

### Observe active publication

Call `ObservePublication<T>(readSource, enqueue)` before initialization on each publisher for the target.
See `cohesive snippet ObservePublication` or the compiled [venue example](../../Cohesive.Tests/Postgres/VenueCapture.cs).
The source transaction records one pending edit for the input with a unique immutable ID and UTC start time.
For that example the application owns these tables.

```sql
CREATE TABLE venue_edit (venue text PRIMARY KEY, id text NOT NULL, started_at timestamptz NOT NULL, origin text NOT NULL);
CREATE TABLE venue_outbox (venue text, id text, origin text, lag_ms double precision, retries integer, PRIMARY KEY (venue,id));
```

The worker locks the dirty key, then reads the context and page once on a second connection in the same
read-only repeatable-read snapshot. Leave pool capacity for both connections. Return null for ordinary edits.
Coalescing is per input. The application chooses which edit is represented, for example the latest pending version.
A newer source ID resets the failure count. Use a fresh ID even when a writer repeats the same value.
Store IDs suitable for database diagnostics and keep sensitive trace metadata in the context.

Only active realtime replacements produce receipts. A baseline or shadow copy cannot produce a second one.
Retries count committed failures of the active replacement classified transient by `PublishOnDemand`.
The worker retains the dirty key with the ID and count and releases locks before sleeping. Failed reads,
transport-internal retries, process loss before recording failure and outbox retries are outside that count.
Lag uses wall clocks, so clock skew can produce a negative interval.

The enqueue callback borrows the claim transaction after target acknowledgement. Write an idempotent
outbox record and consume only the matching edit. Avoid locking a pending edit before updating the watched
row in a competing writer. Consistent lock ordering prevents a writer and the worker blocking each other.
A failed callback rolls back local writes and the claim. The external replacement can replay.
During a rebuild the worker commits the observed replacement and receipt before claiming an
unrelated baseline key. A baseline failure retries that key independently.
Dispatch exports separately after commit. Configure every worker consistently before enabling telemetry.
Unobserved workers remain compatible with the two added dirty columns but cannot emit receipts.

### Check a migrated database

Call `PostgresPersistenceRegistration.ValidateMappingsAsync(ct)` before startup to read catalog metadata without applying DDL. An owned schema uses its existing validation policy. For ordinary entity registrations this checks projected columns, version and keys while allowing extra columns. Check external read tables and worker attachments separately. See [CLI preflight](../../Cohesive.Sdk.Cli/README.md#check-an-application-before-startup).

## Transactional relation queries in an atomic process

Attach a bounded `ProcessQuery<TInput, TResult>` and use
`var rows = await process.Query(balance, sku);` in the async block.
The [atomic example](../../Cohesive.Tests/Postgres/AtomicLambdaTests.cs) reads the
updated stock before commit. Bind the generated model with an explicit grant
for the exact projection, including its revision and acquisition bounds.

```csharp
var read = commands.ReserveAndRead;
var binding = storage.BindAtomic(read.Definition, scope, read.Dependencies,
    authorizeResource, authorizeQuery: (context, reference, input) =>
        ValueTask.FromResult(reference == commands.Balance.Reference &&
            CanReadStock(context, scope, input.Value!.GetRequiredString())));
```

The host supplies the stock access policy. Only approve declarations whose
source filters enforce the trusted partition for every projected row.
The adapter cannot infer per-row authorization from a joined result.
Omitting the grant fails binding. A denied invocation aborts the transaction.
The query uses the existing transaction and enforces its declared row and
byte limits. ReadCommitted gives a snapshot per statement. Use PointRead to
lock mutable inputs before deciding a write, or select stronger isolation.

### Tag an API write

Pass one traceparent and one opaque source version to
`PublicationTag.FromHeaders("venue", traceparent, version, "api", startedAt)`.
Invalid or absent context yields a null tag. Pass the result to
`PublicationContext.ExecuteTaggedAsync` and bind parameters on the supplied command.
Use `SetAsync` when the caller already owns the transaction. A valid unsampled edit
still produces a receipt. Check `receipt.Source.Context.IsSampled()` before exporting
trace fields. This publication profile accepts version 00 with flags 00 or 01 and
nonzero lowercase hexadecimal identifiers. If an external writer sets a malformed or
infinite `started_at`, capture uses the statement timestamp. See `cohesive snippet ExecuteTaggedAsync`.

In an isolated test database use `Cohesive.Adapters.Postgres.Testing.PublicationScanMeter.StartAsync(db)`
after setup. Stop the host and close its connections before awaiting `meter.ReadAsync()`.
The result includes sequential rows and index entries across all user tables, including
other sessions. Statistics can lag. Reset or lost counters invalidate the measurement.

When inspecting a publication, `CaptureColumns` lists tables with a single capture column.
`SharedCaptureColumns` lists all distinct columns for tables watched through multiple keys.
A key explanation requires a unique route. Identical routes count once.

### Send JSON after an active page replacement

Register one PublicationOutbox instance per stable queue and trusted collector address.
Host it before the index. Call InitializeAsync during explicit migrations, including
when the endpoint is absent. With a configured endpoint, StartAsync also ensures storage.
The database role needs DDL permission in public for setup.

```csharp
services.AddSingleton(sp => new PublicationOutbox(
    sp.GetRequiredService<NpgsqlDataSource>(), "venues", collectorUrl,
    sp.GetRequiredService<ILogger<PublicationOutbox>>()));
services.AddHostedService(sp => sp.GetRequiredService<PublicationOutbox>());

// In index setup, after CaptureContext, using the injected singleton
index.ObservePublication("venue", "terminal", (tx, receipt, ct) =>
    outbox.StageAsync(tx, new { receipt.Source.Id, receipt.Input, receipt.Retries }, ct));
```

The application chooses the payload. StageAsync serializes it once with web JSON defaults.
A rollback removes the pending send. A missing endpoint skips new deliveries and leaves old
records queued. Each worker commits a 30-second lease and releases the database connection
before a two-second POST. A crashed worker's lease expires automatically. Only the current
lease can acknowledge the row. HTTP 204 deletes it. HTTP 4xx responses except 408, 425
and 429 park the record for operator review. After fixing the rejection, requeue that ID
with `UPDATE public.cohesive_delivery_venues SET due=clock_timestamp(), failures=0 WHERE id=$1 AND due='infinity'`.
Other responses and transport failures retry with backoff from 100 ms to 51.2 seconds.
Database errors during dispatch back off up to 30 seconds. Startup still requires a usable
queue. Monitor parked records and queue growth. Delivery is at least once and can reorder. Include
a stable event identity when the recipient needs deduplication after ambiguous success.

For a test budget and per-relation diagnostics from the same sample, use
`var rows = await meter.ReadByTableAsync();` and `rows.Sum(row => row.Total)`.
The meter returns only changed tables with schema, name, sequential and index counts.

### Authoritative change and business events

Pass the [event runtime](../../Cohesive.Storage/README.md#authoritative-entity-events)
to `bindings.Entity(runtime, mapping)`. Run `BindAsync` during a maintenance window. This
locks the mapped table and enrolls existing rows once into a private sibling
`<table>__events`. New subjects get an opening on creation. Use the bound repository,
prepared local transitions or sequential atomic processes. The transaction locks the
subject, folds the stream, fences the expected position and checks the current row before
appending and projecting. Receipts, stock changes and audit rows commit together. Bulk
SQL and arbitrary replacement updates are unsupported. Restrict table privileges to trusted
writers. The trigger is a guard against accidental direct updates, not an access boundary.

Partitioned point reads fold the stream. Relations still query the synchronous projection.
If projections are lost, stop writes and call `registration.Recovery(items).RestoreAsync(partition, ids)`.
Repair validates the batch and restores only missing rows under an exclusive table lock.
It does not run commands or publish effects. A divergent existing row requires investigation.
Replay is bounded to 10,000 entries and 16 MiB per subject. No snapshots beyond the opening,
compaction or independent suffix-loss detection are provided. A digest detects accidental
corruption, with no protection against an administrator replacing both data and digest.

## Event totals

Start with the [typed event relation](../../Cohesive.Storage/README.md#typed-event-relations).
Bind the entity runtime as usual and await `MaterializeAsync` before serving requests.
The name selects tables in the entity's schema. Keep event bodies and contribution tables
private. Authorize each requested partition in the host.

```csharp
var additions = runtime.EventsOf(added);
var daily = additions.SumByUtcDay(fact => fact.Units);
var target = await persistence.MaterializeAsync(daily, "stock_daily", undatedDay: certifiedDay);
var rows = await target.ReadAsync(partition, cancellationToken: ct);
await target.CatchUpAsync(ct); // safe to repeat
await target.RebuildAsync(ct); // reset all partitions, then catch up
```

The stream records the database statement instant at insertion, independent of the
payload and session time zone. Migration leaves existing timestamps unknown. Supply
a day only if the earlier matching facts belong to one certified UTC day. Without it,
an undated contribution aborts installation. A different selector, evolution or
date policy needs a separate target. Installation acquires a write lock on the stream
while enrolling existing facts. Subsequent binds verify ownership and the live trigger.

A trigger on the stream and an explicit replay use the same contribution statement.
Only the first receipt per partition, subject and position increments the stored total.
A write fault rolls back both. Rebuild clears the target and receipts together, then
scans while live appends continue. Reads fail closed while incomplete. If interrupted,
call `CatchUpAsync` or bind again. The scan checks interior stream gaps. Detecting a
lost suffix still needs separate evidence. Trigger-backed totals assume the retained
stream is trusted and protected against operator writes.

For inspection, `ReadEventsAsync` returns one partition in subject and position order.
`QueryEventsAsync` reads that bounded relation (default 1,000 events, 16 MiB) before
evaluating the typed query locally. Both reject truncation. These limits do not cap
the server-side aggregate scan. Example with a named `AddedRow(string Subject, int Units)`

```csharp
var query = RelationQuery.Expression().Source<RecordedEvent<StockAdded>>()
    .Where(e => e.Position > 2)
    .Select(e => new AddedRow(e.Subject, e.Payload.Units))
    .BuildArrayQuery(new("stock-events"), new("StockEvents"));
var selected = await persistence.QueryEventsAsync(additions, partition, query);
```

### Attributed event history

Bind `persistence.History(runtime)` on a runtime with `EventSourced()` and
`WithAttribution()`. See the [typed historical read](../../Cohesive.Storage/README.md#correlating-an-audited-field-with-its-event).
The adapter uses the trusted operation's change ID on the existing append transaction.
Actor and source remain in the protected audit data. Public timeline and event
payload shapes stay unchanged.

At bind, the first attributed writer installs a nullable UUID column and a partial
index on partition, subject and change ID. Allow a maintenance window for DDL.
No identity is backfilled. The private envelope covers the ID with its existing
digest. Older strict readers may reject envelopes containing the new member.
Upgrade all stream readers before enabling new attributed writes.

The audit read covers one subject (default 1,000 stored snapshots including the
opening). The event lookup filters in PostgreSQL by the indexed identity and
exact evolution, reads at most two rows to detect ambiguity and verifies the
envelope and payload contract. It never loads the entire partition into memory.
A missing row cannot be distinguished from a legacy change without a recorded
fact. As with recovery, the retained tables and index must stay intact.
