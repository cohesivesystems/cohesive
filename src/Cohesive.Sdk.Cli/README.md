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

For custom checks use `plan.Checks.Add(name, callback, requires: earlierStep)`. Other hosts can call `Cohesive.Cli.ApplicationPreflight.RunAsync()` directly for `ApplicationPreflight.Argument` and propagate its exit code.

Use the same registration code as the serving path. Include each keyed worker. The host declares coverage and must keep checks free of side effects. No automatic DI enumeration, migrations, HTTP requests or claims are required. Each step reports its first error. Only explicit dependents skip. Keep argument and preparation messages safe for diagnostics. Other tools can call `EvaluateAsync` directly in a trusted host. The read-only MCP workspace check remains limited to exported documents.

The CLI prints JSON. Exit 0 means every declared check passed. Exit 1 means a build error (checks skipped) or failed checks. Exit 2 means incomplete execution, including missing opt-in, timeouts and invalid host reports. A clean preflight says nothing about undeclared checks, runtime authorization decisions or business behavior.
