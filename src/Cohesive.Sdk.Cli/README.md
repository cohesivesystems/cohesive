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
