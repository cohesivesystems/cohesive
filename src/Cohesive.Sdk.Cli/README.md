# Cohesive SDK discovery

Install the .NET 10 tool with `dotnet tool install --global Cohesive.Sdk.Cli --prerelease`. Use a trusted feed or pin a published version. No MCP server, network connection or workspace export is needed to use the installed commands.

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
