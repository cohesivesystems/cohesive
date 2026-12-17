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

The catalog describes this tool release. Check signatures against the project's dependencies before adopting a capability. `lookup` reads a flat, local .NET 10 package feed and one NuGet lock. Its default paths are `packages` and `packages.lock.json`. Add an explicit release manifest for optional packages. A trusted manifest must contain `packageVersion` and a `packages` array of `file` and `sha256` entries. A lock takes precedence. The tool reads metadata only and never downloads or executes package code. An optional hit still needs a reference and restore. JSON includes `total`, `nextOffset`, signatures and related methods. Use `--offset` and `--limit` (1–10) to page.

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

## Inspect a database export

On a trusted development database run `psql -XAt -v ON_ERROR_STOP=1 -f src/Cohesive.Sdk.Discovery/postgres-inspection.sql > cohesive.database.json`.
Review metadata for sensitive literals and remove unrelated entries. The script exports public schema metadata only.
Optionally populate the top-level `fixtures` object with named arrays of approved synthetic rows, such as
`{"demo":[{"id":"A","units":2}]}`. Set `source` to a short revision label. Everyone with tool access can read the export.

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
