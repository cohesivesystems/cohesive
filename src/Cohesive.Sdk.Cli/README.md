# Cohesive SDK discovery

Install the .NET 10 tool with `dotnet tool install --global Cohesive.Sdk.Cli --prerelease`. Use a trusted feed or pin a published version. No MCP server, network connection or workspace export is needed to use the discovery commands.

```sh
cohesive capabilities
cohesive find "durable external HTTP requests"
cohesive learn entity-delivery
cohesive find "order children by sequence"
cohesive learn rooted-view
cohesive learn durable-execution
cohesive learn processes
cohesive learn transition-admission
cohesive learn caller-authorization
cohesive find "transactional entity creation"
cohesive find "handle a rejected transition"
cohesive snippet TryTransition
cohesive find "return a collection with a GET endpoint"
cohesive snippet GetMany
cohesive learn atomic-service
cohesive examples
cohesive example atomic-service
cohesive example entity-delivery
cohesive lookup DeliverFrom --lockfile src/App/packages.lock.json --feed packages --manifest dependency-manifest.json
```

Start with a goal. Search ranks up to five topics by exact word overlap across package, summary and terms. A guide includes the relevant package and any prerequisites. `snippet` shows one API in context. `example` prints the runnable source. Read the guide before running it. The studio example requires a disposable database.

The catalog describes this tool release. Check signatures against the project's dependencies before adopting a capability. `lookup` reads a flat, local .NET 10 package feed and one NuGet lock. Its default paths are `packages` and `packages.lock.json`. Add an explicit release manifest for optional packages. A trusted manifest must contain `packageVersion` and a `packages` array of `file` and `sha256` entries. A lock takes precedence. The lookup command reads metadata only and never downloads or executes package code. An optional hit still needs a reference and restore. JSON includes `total`, `nextOffset`, signatures and related methods. Use `--offset` and `--limit` (1–10) to page.

The [development MCP server](../adapters/Cohesive.Adapters.Mcp.Development/README.md) serves the same guides with `learn`. Its `lookup` uses the verified export. Only MCP inspects live workspace snapshots. Use `check` with an exact exported id to focus validation on a single definition.

## Check an application before startup

Run `cohesive check --project src/Host/Host.csproj` on a trusted, restored, single-target .NET 10 application. The CLI builds with no restore, then runs the opted-in assembly with `--cohesive-check` from its project directory. Build targets and the host execute local code with the caller's permissions. Use an isolated, already migrated database with read-only access. Allow two minutes for the whole command.

Set `<CohesiveCheck>true</CohesiveCheck>` in a property group. In an ASP.NET host, use `Cohesive.Adapters.AspNet.Services` immediately after building the container and before migrations, normal routing or hosted services.

```csharp
if (await app.RunPreflightAsync(args, plan => plan
    .Service<OrdersApi>("orders-api")
    .Validate<PostgresPersistenceRegistration>("storage", (db, ct) => db.ValidateMappingsAsync(ct))
    .Workers<PostgresDeliveryWorker>([Shipping.ClientName, Billing.ClientName],
        (worker, ct) => worker.ValidateSchemaAsync(ct))))
    return;
```

On a check invocation the helper owns disposal, writes the report and sets the exit code. Otherwise it skips the callback. Declare expected binding types and keys explicitly so missing registrations can fail. Each worker resolves once, then its schema is checked separately. If this worker owns a whole integration, call [`routes.RequireAll(model)`](../adapters/Cohesive.Adapters.Postgres.Integrations/README.md#delivery-preflight) during normal delivery configuration to catch missing routes.

### Check atomic refusals and partition prerequisites

`Service<TBindings>` checks linked atomic subject commands before preparing storage. Suppose a transition returns `true` on success and a guard rejects with `false`.

```csharp
var approved = await process.Transition(domain.Approve, input.Id, input);
if (!approved)
    return Decision.Conflict;
```

`processes.unreachableRejection` identifies the Process, invocation and Transition. A strict call aborts on refusal. Use `TryTransition` or `onRejection: TransitionRejection.ReturnOutcome` to handle a non-writing rejection. If rollback is intended, keep the strict call and remove the dead branch. Standalone models can call `model.ValidateRejectionHandling()`. This check covers direct Boolean refusal tests after a straight-line write with a known opposite outcome. Computed results, indirect branches and receipt calls are outside its scope. Runtime binding and execution are unchanged.

Before startup, each `AddPostgresPartition` contributes a `postgres.partition.N` check
to `WebApplicationPreflight`. It prepares `initialForPartition` and explicit `Ensure` rows
together, without accessing the database. A wrong key reports `postgres.partitionKeyMismatch`,
a repeated mapped identity reports `postgres.partitionDuplicate`, and other binding failures
report `postgres.partitionInvalid`. Use `cohesive snippet initialForPartition` and
`cohesive snippet AddPostgresPartition` for the mapping and host examples.

After bootstrap, check the actual row for each expected partition. Add a named step per required row to the plan, for example

```csharp
.Validate<PostgresPersistenceRegistration>("west-policy", (store, ct) =>
    store.ValidatePartitionRowAsync(domain.Policies, "west", "commitments", ct))
```

A missing row reports `postgres.partitionRowMissing`. The step name distinguishes partitions without echoing keys. The host must identify required rows. An optional read can legitimately miss. The check never starts hosted services or inserts rows. Run it against initialized fixtures, including a partition that joins after schema creation. See [partition lifecycle](../adapters/Cohesive.Adapters.Postgres/README.md#initialize-a-partition-before-serving-requests).

For custom checks use `plan.Checks.Add(name, callback, requires: earlierStep)`. Other hosts can call `Cohesive.Cli.ApplicationPreflight.RunAsync()` directly for `ApplicationPreflight.Argument` and propagate its exit code.

Use the same registration code as the serving path. Include each keyed worker. The host declares coverage and must keep checks free of side effects. No automatic DI enumeration, migrations, HTTP requests or claims are required. Each step reports its first error. Only explicit dependents skip. Keep argument and preparation messages safe for diagnostics. Other tools can call `EvaluateAsync` directly in a trusted host. The read-only MCP workspace check remains limited to exported documents.

The CLI prints JSON. Exit 0 means every declared check passed. Exit 1 means a build error (checks skipped) or failed checks. Exit 2 means incomplete execution, including missing opt-in, timeouts and invalid host reports. A clean preflight says nothing about undeclared checks, runtime authorization decisions or business behavior.

### Check service registration before the host exists

If constructing the service model can fail, wrap registration and host construction in the same preflight boundary. Use this in place of the post-build check above. Ordinary startup still throws on invalid registration.

```csharp
var app = await WebApplicationPreflight.BuildAsync(args, () =>
{
    RegisterServices(builder.Services);
    return builder.Build();
}, checks => checks.Service<OrderApi>("orders"));
if (app is null) return;
// Normal migration and startup follow.
```

Subject commands can share an enum mapping Accepted and NoContent. Registration reports `services.subjectSuccessConflict` when a command mixes 204 with another success, lacks a success mapping or returns a dynamic outcome under a mixed mapping. One operation can return a typed Ok (200) or empty Accepted (202) using explicit enum members. An unbound physical key reports `postgres.mapping.unboundKey` with the table and candidate field names. A registration failure emits one failed step. No host exists on which to run the remaining probes. Unexpected registration exceptions omit the original message.

### Optional PostgreSQL migration check

Keep development export offline. For a separate integration check, opt in with a disposable PostgreSQL database at the required schema version. In the check callback register a step that constructs the same command used by the migration.

```csharp
checks.Checks.Add("policy-migration", async ct =>
{
    await using var command = CreatePolicyCommand();
    await PostgresMigrationPreflight.PrepareAsync(validationDatabase, command, ct);
});
```

Preparation asks PostgreSQL to parse and describe a copy of the text and parameters on the explicit validation connection. It never executes the migration. A positional-parameter insert combined with DDL in one command reports `postgres.migration.42601`. Split the commands and prepare dependent statements against a schema with their prerequisites installed. PostgreSQL class 42 errors retain SQLSTATE without server text. Connectivity failures remain separate. A passing check cannot establish that a migration will execute, preserve data or repeat safely. Exercise those properties on a disposable database.

## Read an exported application

Run in the application root after exporting a semantic workspace. Use `--root` to change
the directory and `--bundle` for a relative path other than `artifacts/development.json`.

```sh
cohesive resolve cancel
cohesive explain orders/cancel
cohesive explain orders/cancel --snapshot "$snapshotId" --offset "$nextOffset" --bytes 4096
```

Pick an exact ID from `resolve`. Each `explain` page includes the snapshot ID, freshness of
declared inputs, direct consumers where known, and facts from the exported definition.
Use the returned snapshot ID and next offset for subsequent pages. The default limit
is 2,048 UTF-8 bytes of compact JSON, adjustable from 1,024 to 16,384. If one fact
cannot fit, repeat its offset with a higher limit. For omitted details use MCP
`inspect` or read the owning source. A nonzero `incompleteReferenceReaders` means
the workspace cannot enumerate all dependencies. Re-export stale inputs before
relying on a summary. Neither command runs the application or verifies its deployment.

### Explain change propagation in a PostgreSQL rooted view

From a trusted exporter, supply the bound view before starting workers. Exporting does
not connect to PostgreSQL. Include every input that can change the view or its bindings.

```csharp
SemanticWorkspaceExport.WriteDocuments(root, "artifacts/development.json", inputs,
    "views-v1", _ => view.ExportInspection());
```

Run `cohesive explain <relation-id>` or call MCP `explain`. The export includes the relation
and a separate maintenance document. Only a matching fingerprint adds view details.
For example, `Line.AccountId owner Account (index)` uses both account IDs on a move.
`Rate.Id via Line.RateCode (current source)` finds owners through the current source
rows. Delayed moves still require delivery. Use `references` for unresolved IDs.

The transaction unit is one adapter call. Separate `ApplyAsync` calls can commit
independently. With `ApplyInTransactionAsync` the caller commits or rolls back the
whole transaction on the bound connection. Source writes, external reads, wrapper
code and actual deployment are outside this contract. Re-export after changing bindings.

For a single transactional endpoint, run `cohesive learn atomic-post` for PostgreSQL setup and HTTP checks.
Extract the same source with `cohesive example atomic-post > Program.cs` in a new .NET 10 Web project.

The catalog describes this tool release. Check signatures against the project's dependencies before adopting a capability. `lookup` reads a flat, local .NET 10 package feed and one NuGet lock. Its default paths are `packages` and `packages.lock.json`. Add an explicit release manifest for optional packages. A trusted manifest must contain `packageVersion` and a `packages` array of `file` and `sha256` entries. A lock takes precedence. The tool reads metadata only and never downloads or executes package code. An optional hit still needs a reference and restore. JSON includes `total`, `nextOffset`, signatures and optional related methods. Use `--offset` and `--limit` (1–10) to page.

The [development MCP server](../adapters/Cohesive.Adapters.Mcp.Development/README.md) serves the same guides with `learn`. Its `lookup` uses the verified export. Only MCP inspects live workspace snapshots. Use `check` with an exact exported id to focus validation on a single definition.

### Trace a registered atomic POST

Run `cohesive trace-post '/orders/{id}/cancel-remainder' --bundle workspace.json`
in the export root. Supply `--snapshot` with a prior snapshotId to pin a follow-up.
Use the exact template. Only one matching atomic POST is accepted. Missing or
mismatched process references fail. Check changedInputs before relying on results.

During trusted export, collect each endpoint's AtomicPostDocuments metadata and
pass it as an IExecutionDocumentSource to SemanticWorkspaceExport.ExecutionCatalog.
Write the selected catalog using SemanticWorkspaceExport.Write. This CLI reader
accepts execution documents. For mixed exports with custom domain readers use
the configured MCP workspace.

## Compact signature lookup

Run `cohesive lookup-many PublicationReceipt,PublicationOutbox,ElasticPublicationFixture`
or call MCP `lookup_many` with a `symbols` array. Supply one to eight distinct names.
Each result contains up to ten exact matches grouped by package, version, namespace
and optional status. Add a reference before using an optional package. Zero hits
remain visible. Read `guidanceIndex` as a zero-based index into the shared guidance array.
For unfinished symbols only, group identical `nextOffset` values and repeat with
`--offset N` (MCP `offset`). Pass the same MCP `expectedSnapshot` when paging.
Split responses above 64 KiB into smaller requests. For summaries and related
members use `cohesive lookup SYMBOL --detailed true --limit 10` or MCP `lookup` with `detailed=true`. Single-symbol lookup defaults to compact signatures.

## Publication development quick start

Use the local Cohesive CLI or equivalent MCP tools. Before building a probe, check the available read-only views.

- `cohesive database` lists the starting schema and any configured fixture overview. Use `--relation NAME` for triggers, indexes and constraints or `--fixture NAME` for a named sample. These are static exports.
- `cohesive publication` shows live generation, queues and sources. Add `--source TABLE --key KEY` to explain a capture route. `cohesive performance --relation TABLE` shows cumulative scan counters. Use `cohesive cloning` or MCP `cloning` with the same performance connection to inspect the configured role’s database creation and template rights, other sessions, prepared transactions and read-only defaults. This snapshot cannot guarantee success. Live tools require host configuration.
- `cohesive snippet NAME` gives a focused example. Start with CaptureContext for source settings, ExecuteTaggedAsync for transactions, PublicationOutbox for delivery or ElasticPublicationFixture for retry and scan assertions. Use `cohesive lookup SYMBOL` for missing signatures.

Use a custom query only for information these views lack, such as current joined rows.

## Inspect a database export

On a trusted development database run `psql -XAt -v ON_ERROR_STOP=1 -f src/Cohesive.Sdk.Discovery/postgres-inspection.sql > cohesive.database.json`.
Review metadata for sensitive literals and remove unrelated entries. The script exports public schema metadata only.
Optionally populate the top-level `fixtures` object with named arrays of approved synthetic rows, such as
`{"demo":[{"id":"A","units":2}]}`. Set `source` to a short revision label. Everyone with tool access can read the export.

To show a compact sample with the first inventory page, add an optional top-level
`"overview": {"fixture":"demo","relations":["public.stock"]}` property to the export.
Both `cohesive database` and MCP `database` return the named rows and related columns
in `detail` alongside the usual names. Use at most 16 rows and eight distinct relation
keys, with a combined summary up to 16 KiB. Explicit selectors still return their
original details. The overview is static and changes the snapshot digest.

Install the same reviewed file beside each CLI and development MCP entry assembly before startup. Use
`cohesive database`, `cohesive database --relation public.stock` or `cohesive database --fixture demo`.
MCP tool `database` accepts the same selectors. Use the returned nextOffset with offset to page.
Pin snapshotId via CLI --snapshot or MCP expectedSnapshot. These tools never connect to a database or accept SQL.
Re-export and restart after changes. Limits are 1 MiB per file, 16 KiB per detail and 24 names per page.

Unique short relation names work too, for example `cohesive database --relation stock`. Qualify ambiguous names explicitly.

## Inspect a running PostgreSQL publication

Set COHESIVE_PUBLICATION_TARGET to one per-input target id (the physical alias for Elasticsearch) and
COHESIVE_PUBLICATION_CONNECTION to a development database connection using a role with SELECT on
the target control, dirty and pending tables. Supply these only to trusted tool hosts. Leave them
unset to disable live access. Do not put credentials in prompts or command arguments.

Run `cohesive publication` or `cohesive publication --id warehouse/picks`. MCP tool `publication`
accepts the same optional id. Each call reads a committed PostgreSQL snapshot. A building generation
can coexist with an active generation. PendingInputs counts dirty page keys, PendingChanges counts
unresolved indirect edits, and neither includes baseline work. Each count stops at 1,000 and has a
truncation flag. The source names describe registered physical dependencies. This does not check
Elasticsearch health, worker liveness or trigger enablement. No application rows or edit payloads
are returned. The database and fixture export remains static.

### Explain a captured key

On a trusted development database, set `COHESIVE_PUBLICATION_EXPLAIN=1` on the tool host
to allow a parent lookup. Grant the read-only role access only to the publication metadata,
queues and required parent key and page columns. Protect the retained configuration against
untrusted writes. Key lookups expose the supplied key and the resulting page identifier.

Read `captureColumns` in the summary first. Use a value of that column, which can differ from
the row ID. For example, on the warehouse fixture the line table captures the order ID.

```sh
cohesive publication --source picking_line --key H0000
cohesive publication --source public.picking_stock --key A
```

MCP accepts the same arguments, for example `publication({"source":"picking_line","key":"H0000"})`.
Use a qualified source when names collide. Supply old and new values separately after a move.

* Direct capture uses the given page key. Fixed routes resolve a parent at write time.
  Mutable routes resolve the current parent when the worker drains the change queue.
* The explanation uses the current snapshot. A missing parent yields no page. A mutable
  queue can be shared by multiple tables. Its pendingChange is null for an inconclusive
  miss beyond the first 1,000 entries. Direct and fixed routes have no such queue.
* pagePending checks the dirty queue only. Replace describes the expected page operation
  if processed. A lookup cannot establish that a source row exists, reconstruct historical
  ownership, predict document contents or prove delivery.

### Inspect table read costs

Set `COHESIVE_PERFORMANCE_CONNECTION` only on a trusted development host with an installed
database export. Use a restricted read-only PostgreSQL role and trusted schemas, indexes and
functions. Leave the setting unset to disable this capability. Only exported ordinary tables
with SELECT permission and without row security are eligible.

```sh
cohesive performance --relation picking_stock
cohesive performance --relation picking_stock --column location
```

The MCP tool `performance` accepts the same relation and optional column. Sequential rows
read and total index entries read are cumulative across sessions. Counters can lag or
reset. Compare snapshots on an isolated database after statistics have settled. The top
16 indexes are shown by entries read. The total includes omitted indexes.

A live text column adds the generic plan for a single equality predicate selecting all
columns on that table only. No SQL or predicate values are accepted. The lookup is never
executed. The estimate can differ from an application's joins, collations or selective
parameters. Planning is limited to 16 nodes and 64K characters, with a 500 ms lock timeout,
two seconds per statement and five seconds for the database request.

## Application navigation

Run `cohesive navigate --query PUT` for route and handler locations or
`cohesive navigate --query publication` for publication bindings and host references.
Try `cohesive navigate --query "stock picking PUT"`. Exact symbols and literal substrings
rank first, followed by distinct keyword hits across symbols, files and dependencies.
Queries containing / stay literal. A single unmatched identifier can locate a method or
property type. Each result includes up to 160 characters of its reviewed source line.
Omit the query for inventory. Pass `--offset` with the returned
nextOffset. Multiword searches without a slash show six entries per page. Other pages show up to 24 entries and all pages include the snapshot digest.

To enable this feature, the operator places reviewed, trusted, flat C# files in
`application-source` beside the tool assembly. This exposes the files to local users.
Use a read-only directory with up to 64 files totaling 1 MiB. Refresh it after edits.
The tool parses source with Roslyn, without running the project. It recognizes conventional
method names and follows local symbols where possible. Calls with similar names may appear,
and generated code, dynamic routes and external dependencies can be absent.
