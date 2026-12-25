# Cohesive development MCP

A local stdio MCP server for inspecting and checking Cohesive domain semantics while agents edit ordinary
authoring source. It uses the official `ModelContextProtocol.Core` SDK (pinned to 1.3.0) and the shared
[`Cohesive.Semantics`](../../Cohesive.Semantics/README.md) workspace. It adds no runtime application access or source mutation tools.

Start with a topic preview such as `learn(topic: "entity-delivery")`. Request
`learn(topic: "entity-delivery", full: true)` for the complete guide and runnable example.
Search, the capability index and the host guide still return their original content.

By default `workspace` lists 10 identities with `id`, `kind` and `displayName`. A name identical
to the ID is null in the preview. Follow
`nextOffset` for more. Use `resolve` for a specific identity or `workspace(full: true, limit: 20)`
for the previous page format with source and fingerprint. Both modes retain snapshot
identity, freshness, limitations and counts across the whole export.

The `workspace` result begins with a compact `authoringCapabilities` index. Each entry names
a semantic kind and counts all exported subjects of that kind across pages. Consider the provider and table
authoring options. A zero count means there are no such subjects in this export. For an entry
with a non-null `learnTopic`, call `learn` with that `topic` for an overview. Guidance
describes the server's catalog. Check the project's package references and versions before use.
The index does not establish installation or target support and does not affect snapshot identity.

Use `learn(example: "Subjects")` for just the service binding or `learn(example: "AddCohesiveServices")`
for the registration. Example names are case-insensitive. A topic preview lists its available snippets.
An optional topic must match the example. Use search and full-guide requests separately.

Use `workspace(kind: "transition")` to see only transitions. Match the exported kind exactly.
Follow `nextOffset` with the same kind. The page total counts matches, while capability counts
still cover the entire export. An absent kind returns an empty page.

Use `learn(topic: "capabilities")` for the SDK index or `learn(query: "atomic database transaction")` to find a guide by goal.
The standalone `cohesive find` and `cohesive learn` commands use the same catalog.

Use `learn(query: "order children by sequence")` to find `rooted-view`. Start with
`durable-execution` for workflow recovery or `processes` for compensation. Start with
`transition-admission` for rejection or `caller-authorization` for host policy.

Pass an exact definition `id` to `check` with the expected snapshot to validate just that subject.

For an HTTP provider, use `learn(example: "Request")` for typed outcomes and
`learn(example: "BindIdempotentJson")` for transport. For durable delivery from an entity,
use `learn(example: "RequestEffect")` for the declaration and `learn(example: "DeliverFrom")`
for worker binding. Request the full `entity-delivery` guide to run a lost-reply demo.
An `optional: true` lookup hit requires adding the indicated package at the listed version and restoring.

Use `lookup(symbol: "PostgresPersistenceBindings.ReadTables")` to check a method against
the SDK version in this export. A type name also lists its public members. Exact names are
case-sensitive. Use 1–180 characters, an offset starting at zero and a limit of 1–10
(default 6). Follow `nextOffset` for more exact matches. The last page returns `nextOffset: null`. Pages include package versions,
namespaces and available XML summaries.

For exact method hits, `related` lists up to three public methods on the same declaring type.
Names must differ by a trailing s or an additional PascalCase suffix. For example, looking
up `ReadTable` can surface `ReadTables` when installed. These are naming hints, with one
representative overload per method. They do not count toward the page limit or total.
Look up a suggested method by its qualified name to see its overloads.

Use `learn(example: "PostAs")` once for the binding. `IActorCommand`, `ParticipantGrant` and
`PostgresMembershipDirectory` are aliases for the same snippet. Use `learn(example: "ApproveCard")`
for the Process and replay path. The CLI equivalents are `cohesive snippet PostAs` and
`cohesive snippet ApproveCard`.

For the complete host use `learn(topic: "atomic-service", full: true)` for the
[library example](../../../eng/examples/atomic-service/Program.cs). It issues a card and debits one credit
atomically. Use `learn(example: "TryTransition")` to see how the Process acknowledges a repeated suspension
and `learn(example: "GetMany")` for a protected list scoped to the caller’s campus. Set `LIBRARY_DB` to a disposable
PostgreSQL database and run `dotnet run --project eng/examples/atomic-service`.

Run the [studio example](../../../eng/examples/entity-delivery/Program.cs) with
`STUDIO_DB` set to a disposable PostgreSQL database and `dotnet run --project eng/examples/entity-delivery`.
It creates and drops a unique table and simulates the provider in memory.

Lookup indexes top-level public types from `lib/net10.0/<package>.dll`. Locked packages rank first.
To include optional libraries, also export the release's root `dependency-manifest.json` with
`packageVersion` and `packages` entries containing `file` and `sha256`. All Cohesive locks must
match that version. Only exported packages matching the manifest hash qualify. A manifest entry
cannot override a NuGet lock. An empty result says nothing about unindexed packages.
Declare `packages.lock.json` and the corresponding local `.nupkg` files as export inputs.
The server verifies export and NuGet hashes, uses Roslyn metadata without executing assemblies,
and neither downloads packages nor reads the global NuGet cache. Application edits still appear
in `changedInputs`. Lookup describes the exported SDK even while source or project files
are dirty. Restore and re-export to inspect a changed dependency set. A changed or missing
declared lock, release manifest or Cohesive package blocks lookup even on a cache hit. An explicit
`expectedSnapshot` still pins the whole export.

Conflicting locks for the same package require separate exports. The package index is keyed
by producer version and declared lock, manifest and Cohesive package digests, with a 64 MiB decoded asset limit and a 16 MiB per-asset limit.

For a real application workflow with client configuration and an isolated source-change exercise, see
[Orders development onboarding](../../../eng/examples/aspire-first/Development/README.md).

## Quickstart: connect a client

Prerequisites: Git, the .NET 10 SDK and package-feed access for the first restore. No database, Docker,
Aspire host or application credentials are needed for this quickstart. Commands below use a POSIX shell.
Use a fixed checkout for reproducibility; keep server, exporter and domain packages on compatible pinned versions.

From a fresh checkout:

```sh
git clone https://github.com/cohesivesystems/cohesive.git
cd cohesive
```

From its repository root:

```sh
dotnet run --project eng/examples/development-mcp -- "$PWD" "$PWD/tmp/development-workspace.json"
dotnet build src/adapters/Cohesive.Adapters.Mcp.Development
```

Configure an MCP client to launch the built server (replace `/absolute/cohesive` with your checkout):

```json
{
  "mcpServers": {
    "cohesive": {
      "command": "dotnet",
      "args": [
        "/absolute/cohesive/src/adapters/Cohesive.Adapters.Mcp.Development/bin/Debug/net10.0/Cohesive.Adapters.Mcp.Development.dll",
        "/absolute/cohesive",
        "tmp/development-workspace.json"
      ]
    }
  }
}
```

Launch the compiled DLL directly so build output cannot contaminate stdio. The server writes only MCP traffic
to stdout. Usage errors go to stderr. The project is configured to pack as a .NET tool named `cohesive-mcp`; this quickstart uses a source build and does not assume a published tool version.
The repository root and export location are selected by the launching host, not by tool calls.

After connecting, confirm that `tools/list` exposes the ten tools below. In a client, ask:

> Use the Cohesive tools to inspect `orders/cancel`. Explain its rule and owning source, then describe how
> you would validate a change. Do not edit the exported JSON.

Call `learn` with `{}`, then `workspace` with `{}`. The fixture exports `orders/cancel`; a successful
workspace response has a nonempty `snapshotId` and empty `changedInputs`. Tool results below are their
MCP structured content, not text extracted from a client display. Exact hashes vary by checkout.

For a Codex configuration example and a real application, use the
[Orders host setup](../../../eng/examples/aspire-first/Development/README.md#build-export-and-connect).
Client configuration syntax varies; the command and arguments above are the portable stdio launch contract.

## Agent loop

1. Call `learn` with `{}` for versioned host guidance. It also works before an export exists.
2. Call `workspace` and retain `snapshotId`. Check `changedInputs` and `limitations`.
3. Call `resolve(query: "cancel", expectedSnapshot)` to find the owning definition.
4. Call `inspect(id: "orders/cancel", expectedSnapshot, pointer: "/definition")` to read its contract and body.
   Inspect `/metadata` for producer attribution; source-map references accompany inspection results.
5. Edit `eng/examples/development-mcp/OrderModel.cs`, for example changing the cancellation outcome text.
   A `workspace` call before re-export reports changed source inputs.
6. Rerun the exporter command. Call `workspace` for the new snapshot, then `check(expectedSnapshot)`.
7. Call `compare(baselineSnapshot: oldSnapshot, expectedSnapshot: newSnapshot)`. Semantic changes appear;
   comment-only changes produce a new input revision with no changed semantic fingerprint.

All tools are read-only and return structured results with output schemas. The adapter registers existing
transition, process, service, hosted-query and native relation document validators. Endpoint inspection artifacts have integrity validation only. It does not run builds, deploy, authorize operations,
or accept application changes. Normal source review remains the acceptance boundary.

`references(id, expectedSnapshot)` projects Process, Service and hosted-query dependencies through their owning domains. Native query and endpoint readers are explicitly partial. It reports
exact, content-only, identity-only, missing and stale evidence and explicit incomplete coverage. Transition documents have no built-in
execution-definition calls; unknown kinds and extensions are not assumed reference-free. `inspect.sourceMappings`
exposes optional compiler-owned portable line spans. See the Orders walkthrough for the combined navigation loop.

`learn` returns an adapter-owned guide or the host's supplied `DevelopmentGuide`, without reading the workspace.
The example remains an executable fixture, rather than a dependency of the server. Package-aware retrieval is future work.

## Tool reference

All nine tools are read-only. Editing, building, exporting and running application tests happen through the
agent's ordinary development tools. `expectedSnapshot` must be the exact ID returned by `workspace`.

| Tool | Required arguments | Result / use |
| --- | --- | --- |
| `cloning` | none | PostgreSQL clone prerequisites for the configured performance connection. No changes. |
| `lookup_many` | symbols | Compact signatures for 1–8 exact names. Ten hits per symbol. Use nextOffset on unfinished names and pass expectedSnapshot. The shared guidance array uses zero-based indices. |
| `lookup` | symbol | Compact SDK signatures for a type, method, or Type.Method. Set detailed=true for summaries and related members. Optional expectedSnapshot, offset and limit (1–10). |
| `learn` | optional topic, query, full, example | Host guidance, search or topic preview. Set full for examples. |
| `workspace` | optional offset, limit, full, kind | Scope, current snapshot, declared-input freshness and subjects. |
| `resolve` | `query`, `expectedSnapshot` | Matching identities; resolve ambiguity before inspecting. |
| `inspect` | `id`, `expectedSnapshot` | Selected JSON, child pointers and source attribution; `pointer` defaults to the root. |
| `references` | `id`, `expectedSnapshot` | Direct consumers with reference evidence and incomplete coverage. |
| `impact` | `id`, `expectedSnapshot` | Bounded transitive consumers; optional `maxDepth` and `limit`. |
| `check` | `expectedSnapshot` | Integrity and available domain validation; inspect `domainValidationAvailable` and diagnostics. |
| `compare` | `baselineSnapshot`, `expectedSnapshot` | Added, removed and changed document fingerprints. |
| `compatibility` | `id`, `baselineSnapshot`, `expectedSnapshot` | Directional API wire findings; optional `direction`. |

For example, after substituting the returned snapshot:

```json
{"query":"orders/cancel","expectedSnapshot":"<snapshotId>"}
```

Pass that to `resolve`, then use its returned identity with `inspect`:

```json
{"id":"orders/cancel","expectedSnapshot":"<snapshotId>","pointer":"/definition"}
```

Workspace operations return an envelope with `snapshotId`, `inputRevision`, `semanticFingerprint`,
`changedInputs`, `limitations` and `result`. `learn` instead returns `version` and `content`.
The same snapshot can become stale relative to edited source: an unchanged `snapshotId` is not a freshness check.

`workspace`, `resolve`, `references`, `check` and `compare` accept `offset`/`limit`; follow the returned
`nextOffset` until null (for `compare`, it is under `result.changes`). `check` also accepts `diagnosticOffset`
for each definition's diagnostics. Inspection children use `offset`/`limit`, and source attribution uses
`sourceOffset`/`sourceLimit`. `impact` is bounded rather than paginated: inspect its truncation flags.
Keep the server session alive across before/after comparisons; it retains only four snapshots in memory.

## Bring your own application

Start with the [minimal exporter](../../../eng/examples/development-mcp/Program.cs) and
[typed source fixture](../../../eng/examples/development-mcp/OrderModel.cs). For a mixed application,
use [OrdersWorkspace.Export](../../../eng/examples/aspire-first/Development/Program.cs) as the composition example.
The minimal fixture demonstrates a transition, not the full API/recovery tool surface.

1. Create a .NET 10 development console project with source `ProjectReference` entries to your application's
   authoring project and `src/adapters/Cohesive.Adapters.Mcp.Development/Cohesive.Adapters.Mcp.Development.csproj`
   in a pinned Cohesive checkout. This is the composition used by the Orders host. The adapter is packaged as a
   .NET tool; do not assume that tool package is an embeddable library PackageReference. Align all domain/exporter
   dependencies with that checkout. Keep runtime startup separate from model construction.
2. In an explicit `export` command, invoke existing typed builders to lower the model. Use
   `SemanticWorkspaceExport.DiscoverInputs` for selected source directories, plus explicit build, configuration,
   lockfile and convention inputs. Use `Write` for execution documents or `WriteDocuments` for mixed domain JSON.
   The library hashes declared inputs and atomically publishes the bundle. Do not hand-author canonical IR.
3. In a separate `serve` command, use the default composition and supply project guidance:

```csharp
using Cohesive.Adapters.Mcp.Development;

var workspace = DevelopmentMcpServer.CreateDefaultWorkspace(
    root: repositoryRoot, bundlePath: "tmp/workspace.json");
await DevelopmentMcpServer.RunAsync(workspace,
    guide: new DevelopmentGuide("my-application-guide/v1", authoringGuidance),
    cancellationToken: cancellationToken);
```

Here `repositoryRoot`, `authoringGuidance` and `cancellationToken` are supplied by your console host.
The guide should name the source entry points, exact rebuild/export command, model scope and unsupported behavior.
The [Orders guide](../../../eng/examples/aspire-first/Development/Guide.md) is a concrete example. Avoid embedding
answers to benchmark tasks or private scoring material in guidance or exports.

4. Build and export before connecting. Configure your client to launch the compiled host's `serve` command.
   Verify discovery, `learn`, a fresh `workspace`, one `inspect` and `check`. Edit source, verify `changedInputs`,
   rebuild/export, then verify a new snapshot and comparison in the same session.

The default composition registers domain-owned validators, reference readers and schema readers for the supported
execution, relation, entity, shape, API and recovery documents. If you introduce another schema, construct
`SemanticWorkspace` explicitly with `documentReaders` keyed by its original schema version and the appropriate
`validators`, `referenceReaders` and `additionalReferences`. See the
[default composition](DevelopmentMcpServer.cs) and [reader contracts](../../Cohesive.Semantics/README.md#direct-consumers-and-portable-source-locations).
Replacing the workspace configuration does not implicitly inherit default readers. Preserve the existing entries
when extending them; a validators-only constructor is insufficient for mixed-domain exports. No server fork or
runtime plug-in loader is required. Custom readers and validators are trusted host code.

For portable API compatibility, export `ApiContractDocument` using the effective serializer configuration.
ASP.NET hosts can use `AspNetApiContract.Lower` for the qualified ProblemDetails interpretation. Version the
serializer profile when its behavior or interpretation changes; old coverage gaps are not retroactively cleared.

## Troubleshooting and interpretation

| Symptom | Action |
| --- | --- |
| Server exits or tools do not appear | Check .NET 10, absolute DLL/root paths and stderr. Build first; do not put build output on the protocol's stdout. Restart the client connection after configuration changes. |
| Missing export | Run the host's export command. `learn` can work before a bundle exists; semantic tools cannot. |
| Nonempty `changedInputs` | Rebuild and re-export. `--no-build` after source edits can export stale compiled source. |
| Expected snapshot rejected | Call `workspace` again and inspect what changed before retrying. Do not silently substitute a new snapshot for an already reviewed one. |
| Baseline unavailable | The server restarted or the four-snapshot cache evicted it. Re-export the intended baseline from its source revision and retain it in the same session before exporting the proposed revision. |
| Null or missing inspection value | Read `valueKind` and `isTruncated`; follow child pages for truncated containers. Oversized scalars need local artifact inspection. See the complete-value reader below. |
| `domainValidationAvailable=false` | Integrity checking is not domain validation. Recovery assessments are integrity-checked reports; run target conformance separately. Register a validator for custom executable kinds. |
| `Unknown` API verdict | Read diagnostic paths and coverage gaps. Align supported exporter/serializer profiles or add qualification; do not count Unknown as a pass. |
| Incomplete references or truncated impact | Inspect `incompleteDefinitions` and every edge's evidence; increase bounds only where allowed. Missing evidence never proves absence. |
| Unsupported schema or malformed replacement | Upgrade matching readers/exporters or repair and regenerate the artifact. The server does not silently serve an older export as current. |

The selected root constrains bundle/input paths; it is not an OS security sandbox for the host or the agent.
For evals, launch with only participant-visible files and keep the oracle outside the process's accessible environment.
Source maps are attribution, not authorization. Builds and custom host code run with the launcher's permissions.

## Diagnostic transport caveat

The current .NET 10 JSON Schema exporter used by SDK 1.3.0 fails on the default `ImmutableArray` constructor
parameters in `DocumentDiagnosticEvidence`. The `check` adapter therefore serializes each existing check result
to `JsonElement` using the shared strict serializer. Its outer revision/page schema remains typed; inner diagnostic
item schemas are open JSON. This local projection preserves the diagnostic wire data and avoids a duplicate
diagnostic model. Remove it when SDK/runtime schema inference supports those defaults.

## Validation

```sh
dotnet test src/Cohesive.Semantics.Tests
```

Tests exercise deterministic export, input freshness, failed refreshes, stale request rejection, ambiguity,
fingerprint integrity, comparison, bounded retention, path containment, JSON pointers, and an official SDK client
calling the workspace tools over a real stdio subprocess. The sample transition is authored through the fluent API,
not hand-constructed IR. The Orders exercise additionally verifies native query-to-endpoint changes and checks the ninth tool, `compatibility`, against real generated JSON payloads.

## Bounded impact

`impact(id, expectedSnapshot, maxDepth: 4, limit: 20)` returns potential transitive consumers with shortest evidence
paths. Inspect each edge and `incompleteDefinitions`; `depthLimitReached` and `resultLimitReached` report omitted
scope. Cycles are suppressed. Bounds are depth 1–16, 1–100 results, 256 exported documents and 4096 indexed edges.
Shape graphs expand into qualified, independently inspectable subjects; each workspace admits at most 4096 distinct subjects. Distinct graph slices retain their own fingerprints. Conflicting qualified members are rejected.

## Directional API compatibility

The portable API document retains HTTP bindings, result variants, serializer profile, qualified core types and execution/service references. Use `compatibility` with an endpoint ID, retained baseline snapshot and fresh expected snapshot. The default direction is existing client to proposed server; the reverse direction tests the proposed client against the existing server. Under `http-json-tolerant-readers/v2`, requests must remain acceptable to the server and responses readable by the client. Findings identify wire paths and return Compatible, Breaking or Unknown. Custom serializer behavior, authorization changes and unsupported type semantics can prevent a proof. This policy does not qualify arbitrary clients, deployed routes, or runtime behavior.

For Orders, resolve `AvailableStock`, call `impact` on the returned field identity, and retain the snapshot before editing. After rebuilding and exporting:

```json
{"id":"api:Order.Details","baselineSnapshot":"<before>","expectedSnapshot":"<after>","direction":"ExistingClientToProposedServer"}
```

Policy v2 retains reader-required evidence independently of writer presence, including optional constructor defaults.
The [API wire policy documentation](../../Cohesive.Api/README.md) describes qualified wrappers, dictionaries and
ASP.NET ProblemDetails. Re-export both source revisions with the qualified producer when historical evidence is
insufficient; a current contract self-comparison is not proof of cross-revision compatibility.

Legacy application endpoint documents remain readable as route/binding projections. They do not carry portable wire types.

Inspection responses include `valueKind` and `isTruncated`, so clients can distinguish selected JSON null from omitted
oversized content and reconstruct objects with numeric property names without mistaking them for arrays.
`Cohesive.Semantics.WorkspaceInspectionReader.ReadAsync` provides bounded complete-value retrieval over an inspection
callback. Pin the same document and `expectedSnapshot` in that callback; the reader follows all child pages and
preserves JSON shape. It requires the updated inspection contract rather than guessing the shape of older responses.

Use `learn(topic: "external-postgres", full: true)` to retrieve the writer schema and a runnable
.NET example that maps existing tables, sums readings per meter and channel, and
left-joins rules on the composite key `(site, channel)`. A typed null check
makes a missing rule fail the meter's all-channel check even for zero units.
Meter 3 qualifies only after site 7 gets its own spare rule. A rule at site 8
cannot cover it. The topic works before a workspace export. Run the [example's PostgreSQL
check](../../../eng/examples/external-postgres/verify.sh) with .NET 10 and Docker.

When running the returned program against a pruned offline web-application feed,
keep the host's existing `Microsoft.AspNetCore.App` framework reference in the
console project. This supplies the shared framework dependencies that such a feed
can omit. The example runs with the published adapter package alone when its full
NuGet dependency closure is available.

## Explain an exported definition

Call `explain(id: "orders/cancel", expectedSnapshot)` after resolving an exact ID.
This uses the same reader as [the CLI](../../Cohesive.Sdk.Cli/README.md#read-an-exported-application).
The 2,048-byte default applies to the compact JSON page, excluding JSON-RPC framing.
Pass `offset: nextOffset` with the same snapshot for more facts, or raise `bytes` up to
16,384 for an oversized fact. Use `inspect` for omitted details and re-export stale
inputs. Unavailable sources and incomplete reference coverage are explicit. A summary
cannot establish what unexported handlers, database bindings or running services do.

### Trace an atomic POST

After registering routes, include both documents in the trusted exporter.

```csharp
var posts = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
    .Select(endpoint => endpoint.Metadata.GetMetadata<AtomicPostDocuments>())
    .OfType<AtomicPostDocuments>();
SemanticWorkspaceExport.Write(root, "workspace.json", inputs, version,
    _ => SemanticWorkspaceExport.ExecutionCatalog(domain, [], posts));
```

Call workspace, then trace_post with its expectedSnapshot and the exact route
template. Check changedInputs. Start at entry and follow next, cases and fallback
by node index. Use inspect on the process ID at /definition/nodes/{index} for
predicates and values. The compact view supports relation reads, transition
invocations, choices, returns and failures up to 16 KiB. It describes possible
paths. It cannot reveal which path a request took or inspect host callback code.

## Starter source navigation

Place the reviewed, read-only `application-source` folder beside the server assembly
to enable `navigate`. See the [CLI guide](../../Cohesive.Sdk.Cli/README.md#application-navigation)
for limits and coverage. Supply an optional ranked keyword or literal route query with single-line excerpts and offset. Compare the snapshot
digest between pages and restart paging on changes. This view is separate from exported IR.
