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
