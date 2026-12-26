# Cohesive

Cohesive is a library suite for semantic system definition and orchestration of existing infrastructure. It favors defining the meaning of a system first, then attaching interpretations for storage, APIs, presentation, workflows, AI, training, and provider-specific infrastructure.

System-wide architectural documentation starts at the [Cohesive documentation index](docs/index.md).
For the Lean SDK and Rust runtime, see the [architecture](docs/architecture/lean-rust.md), [C# parity matrix](lean/PARITY.md) and [roadmap](lean/ROADMAP.md).

For coding agents, start with the [development MCP quickstart](src/adapters/Cohesive.Adapters.Mcp.Development/README.md): connect a client, inspect exported models, edit source and validate a rebuilt revision.

Detailed package docs live beside each package under `src/*/README.md` and are included in the corresponding NuGet package.

For a concise account of the adoption cost, incremental entry points, and compounding benefits across blocks, see [Why Use Cohesive Blocks?](docs/WHY_COHESIVE.md).

The [Execution Kernel compatibility inventory](docs/EXECUTION_KERNEL_COMPATIBILITY.md) records the current Transitions and Processes behavior against the normative EK-01 through EK-09 scenarios.

The [Execution Kernel adoption and migration guide](docs/EXECUTION_KERNEL_GUIDE.md) maps package ownership, the canonical execution lifecycle, executable examples, and replacements for retired execution surfaces.

## Core Packages

| Package | Purpose |
| --- | --- |
| `Cohesive` | Core shape model, domain primitives, code generation abstractions, and prelude helpers. |
| `Cohesive.Configuration` | Configuration profiles, projection, and dependency selection. |
| `Cohesive.Relations` | Canonical relationship, relation/query authoring, realization, execution, mapping, and diagnostics. |
| `Cohesive.Relations.Contracts` | Contract assembly for relation-oriented generated surfaces. |
| `Cohesive.Transitions` | Canonical entity-transition IR, typed authoring, validation, compilation, decisions, and reference interpretation. |
| `Cohesive.Processes` | Canonical multistep Process IR, typed authoring, validation, compilation, continuations, and reference interpretation. |
| [`Cohesive.Integrations`](src/Cohesive.Integrations/README.md) | Experimental bounded ingestion declarations and lowering to Processes; physical realization qualification remains pending. |
| `Cohesive.Processes.Contracts` | Code-generation roots for canonical Process documents and closed construct inventories. |
| [`Cohesive.Infra`](src/Cohesive.Infra/README.md) | Portable infrastructure requirements, bindings, exact realizations, and lifecycle ownership. |
| `Cohesive.Processes.Distribution` | Optional portable worker pools, durable competing-consumer claims, capacity, leases, fencing, and recovery for canonical Process work. |
| `Cohesive.Presentation` | Backend-declared presentation IR for navigation, views, actions, forms, and flows. |
| `Cohesive.Api` | Semantic API declarations and endpoint metadata. |
| `Cohesive.Api.Execution` | Optional execution-control API catalog, safe result projections, and declared service invocation runtime. |
| `Cohesive.Storage` | Entity repository, durable Process state, materialization, Control, and storage adapter contracts. |
| `Cohesive.AI` | Inference, training, text, vector, ontology, and model registry contracts. |
| [`Cohesive.Simulation`](src/Cohesive.Simulation/README.md) | Provider-neutral deterministic generation, property cases, replayable worlds and scenarios, portable artifacts, and bounded provisioning. |
| `Cohesive.Simulation.Relations` | Optional relationship-complete worlds with portable inter-population entity references. |
| `Cohesive.Simulation.Storage` | Optional deterministic world provisioning into Cohesive entity repositories. |
| `Cohesive.Simulation.Transitions` | Optional execution of scenario actions through exact canonical Transition plans. |
| `Cohesive.Simulation.Xunit` | Optional xUnit assertion adapter for deterministic property-case results and replayable counterexamples. |
| `Cohesive.Simulation.Cli` | `cohesive-sim` tool for retained manifests, portable JSONL provisioning, and independent verification. |
| `Cohesive.Simulation.ExternalProcess` | Optional bounded imports of finite generation catalogs from another runtime. |
| `Cohesive.Identity` | Identity context and scope resolution helpers. |
| `Cohesive.Cli` | Reusable typed command composition, configuration binding, validation, invocation, and testing helpers. |
| `Cohesive.Application` | Offline application model composition, activation, validation and typed explanation. |
| `Cohesive.Application.Cli` | Optional CLI explanation commands, without CLI dependencies in offline models. |
| `Cohesive.Adapters.Aspire.Application` | One admitted configuration path for Aspire run and explain. |
| `Cohesive.Host` | Generic-host lifecycle, dependency-injection scope, and runtime binding helpers. |
| `Cohesive.CodeGen.Cli` | Build-facing code generation for shapes, APIs, OpenAPI, GraphQL, and TypeScript artifacts. |
| `Cohesive.Analyzers` | Roslyn analyzers and source generators for Cohesive authoring patterns. |

## Adapter Packages

| Package | Purpose |
| --- | --- |
| `Cohesive.Adapters.AspNet` | ASP.NET Core endpoints and request binding for Cohesive APIs, entities, relations, processes, and identity. |
| `Cohesive.Adapters.AzureAppConfiguration` | Azure App Configuration integration for Cohesive configuration. |
| [`Cohesive.Adapters.Azure.Infra`](src/adapters/Cohesive.Adapters.Azure.Infra/README.md) | Exact Azure evidence admission plus bounded ARM provisioning and platform-health collection; application admission and live qualification remain follow-ups. |
| [`Cohesive.Adapters.Pulumi`](src/adapters/Cohesive.Adapters.Pulumi/README.md) | Graph-driven native factory traversal, complete declaration coverage and typed native associations without provider-option wrappers. |
| [`Cohesive.Adapters.Pulumi.Azure`](src/adapters/Cohesive.Adapters.Pulumi.Azure/README.md) | Exact Infra Durable Task, Cosmos and shared Blob Storage construction; native Key Vault, telemetry, Entra, App Service and ML binding seams; connection outputs and explicit data-plane grants through Pulumi. |
| `Cohesive.Adapters.AzureML` | Azure Machine Learning model training and dataset registry integration. |
| `Cohesive.Adapters.AzureStorage` | Azure Blob Storage training artifacts, dataset streams, and target resolution. |
| [`Cohesive.Adapters.Bogus`](src/adapters/Cohesive.Adapters.Bogus/README.md) | Finite locally seeded Bogus imports into exact portable simulation catalogs. |
| [`Cohesive.Adapters.AspNet.Azure.Infra`](src/adapters/Cohesive.Adapters.AspNet.Azure.Infra/README.md) | Protected, explicitly attributed ASP.NET workload-admission evidence producers. |
| `Cohesive.Adapters.Cosmos` | Cosmos DB storage, Relations acquisition, materialization change-feed sources, entity outbox, target-deduplicating domain-event inbox, and vector adapters. |
| `Cohesive.Adapters.DurableTask` | Durable Task monitoring, capability planning, and exact-plan sequential Process execution. |
| `Cohesive.Adapters.Elastic` | Elasticsearch query and aggregation compilers plus generation-isolated materialization and promotion targets. |
| `Cohesive.Adapters.GitHub` | GitHub App authentication and repository access for code workflows. |
| `Cohesive.Adapters.GraphQL` | GraphQL schema emission from Cohesive API declarations. |
| `Cohesive.Adapters.Json` | JSON Schema helpers and validators for Cohesive shape graph documents. |
| `Cohesive.Adapters.MicrosoftML` | Microsoft ML tokenizer integration. |
| [`Cohesive.Adapters.Mimesis`](src/adapters/Cohesive.Adapters.Mimesis/README.md) | Typed finite Mimesis imports through the bounded Python provider process. |
| `Cohesive.Adapters.ONNX` | ONNX Runtime inference adapters. |
| `Cohesive.Adapters.OpenApi` | OpenAPI document emission from Cohesive API declarations. |
| [`Cohesive.Adapters.OpenTelemetry`](src/adapters/Cohesive.Adapters.OpenTelemetry/README.md) | Optional native OpenTelemetry builder registration for existing Cohesive tracing and metric scopes. |
| `Cohesive.Adapters.Parquet` | Parquet row and column writing helpers. |
| [`Cohesive.Adapters.Marten`](src/adapters/Cohesive.Adapters.Marten/README.md) | Optional PostgreSQL event history using Marten streams, enlisted atomically with existing entity state, receipts and outbox contracts. |
| [`Cohesive.Adapters.Postgres.Infra`](src/adapters/Cohesive.Adapters.Postgres.Infra/README.md) | Plan-specific infrastructure evidence derived from prepared native PostgreSQL query bindings. |
| [`Cohesive.Adapters.Postgres.Services`](src/adapters/Cohesive.Adapters.Postgres.Services/README.md) | Shared service query selections for native readers and infrastructure evidence. |
| [`Cohesive.Relations.Infra`](src/Cohesive.Relations.Infra/README.md) | Provider-neutral versioned query snapshot requirements. |
| [`Cohesive.Adapters.Aspire.Postgres`](src/adapters/Cohesive.Adapters.Aspire.Postgres/README.md) | Native database affinity checks for prepared query evidence. |
| [`Cohesive.Adapters.Aspire.Cosmos`](src/adapters/Cohesive.Adapters.Aspire.Cosmos/README.md) | Native container and partition affinity checks for prepared Cosmos source evidence. |
| `Cohesive.Adapters.Postgres` | PostgreSQL relation/query and materialization integrations plus a durable Process distribution ledger. |
| [`Cohesive.Adapters.SQLite`](src/adapters/Cohesive.Adapters.SQLite/README.md) | SQLite entity repositories with optimistic concurrency and atomic batches, exact scalar encodings, and module migrations. |
| `Cohesive.Adapters.TypeScript` | TypeScript emitters for shapes, API clients, constants, and test mocks. |

## Frontend Packages

TypeScript packages live under `src/frontend/*` and publish under the `@cohesivesystems/*` npm scope. See `src/frontend/README.md` for package details.

## Prerequisites

- .NET SDK 10 (`net10.0`)
- Node.js 24
- pnpm 11 through Corepack

## Build and Test

```bash
dotnet restore Cohesive.sln
dotnet build Cohesive.sln -c Release
dotnet test Cohesive.sln

corepack enable
corepack prepare pnpm@11.1.3 --activate
corepack pnpm install --frozen-lockfile
corepack pnpm frontend:build
corepack pnpm frontend:test
```

## Local Package Iteration

Create local NuGet packages for downstream applications:

```bash
./eng/pack-local.sh
```

The script writes a uniquely versioned `0.1.0-dev.<timestamp>` package set to
the shared sibling feed at `.feeds/nuget/cohesive-local`. Pass an explicit
version as the first argument when needed. Local packages include portable PDBs
beside their assemblies, allowing IDE navigation to resolve back to the editable
files in this checkout.

Point downstream applications at the local NuGet feed:

```bash
dotnet nuget add source ../.feeds/nuget/cohesive-local --name cohesive-local
```

Reference Cohesive packages with the floating development version
`0.1.0-dev.*`. After changing Cohesive, package it again and force downstream
restore evaluation so NuGet selects the new immutable package version:

```bash
./eng/pack-local.sh
dotnet restore /path/to/Consumer.sln --force-evaluate
```

Do not overwrite an existing local package version. NuGet caches restored
packages by ID and version, so a new version is required for source and binary
changes to propagate reliably.

Start a local npm feed in one terminal:

```bash
corepack pnpm npm:feed
```

Publish local npm packages from another terminal:

```bash
corepack pnpm npm:publish-local 0.1.0-dev.local
```

Point the downstream app at the local npm feed:

```ini
@cohesivesystems:registry=http://localhost:4873/
```

The public package repository itself should keep `.npmrc` pointed at `https://registry.npmjs.org/`. Local feed routing belongs in consuming app repositories.

## Versioning

Use one repo-wide version for NuGet and npm packages until the package graph needs independent release lines.

```bash
corepack pnpm version:set 0.1.0-alpha.2
```

Version conventions:

| Stage | Example | Notes |
| --- | --- | --- |
| Local iteration | `0.1.0-dev.local.1` | Publish to local feeds only; do not commit. |
| Alpha | `0.1.0-alpha.2` | Public prerelease; breaking changes are allowed. |
| Preview | `0.1.0-preview.1` | More stable public preview. |
| RC | `0.1.0-rc.1` | Release candidate. |
| Stable | `0.1.0` | Stable package version. |
| Next breaking wave before 1.0 | `0.2.0-alpha.1` | Use minor bumps for larger breaking waves while pre-1.0. |

## Public Publishing

The `release-packages` workflow publishes packages from a tag such as `v0.1.0-alpha.2` or from a manual workflow run with the version input `0.1.0-alpha.2`.

For a targeted npm release, use `release_scope=all` and set `npm_package` to one exact
`@cohesivesystems/*` package. The workflow still builds, tests and packs both families and runs
package-consumer checks, but publication and availability preflight cover only the selected npm
artifact. NuGet login and publication are skipped. An empty selector preserves the ordinary
all-family release; `release_scope=dotnet` remains NuGet-only.

For example, if NuGet and presentation packages publish but npm rejects the processes package,
repair that package's trusted publisher first. Then dispatch the same version with its exact npm
selector from source matching the original release. Repeat for other unpublished packages. Check
registry availability first and retain the original run/artifacts as provenance. Targeted recovery
still rejects an already-published selected version; it does not overwrite or silently skip it.


- NuGet packages publish with NuGet trusted publishing through `NuGet/login`.
- npm packages are packed with pnpm, then published to npmjs.org with npm trusted publishing.
- Release runs are serialized and verify every requested NuGet and npm coordinate before publishing. Transport failures and transient HTTP 429/5xx responses receive at most three attempts, with 500 ms and 1 s delays. HTTP 200/404 and permanent errors are not retried. If any coordinate already exists or availability remains unverified, the run fails before publishing begins.
- Public versions are immutable coherent release sets. Do not retry a partially published version; select a new repo-wide version so a successful workflow cannot silently combine artifacts from different commits.
- npm prerelease dist-tags map as follows: `alpha.*` to `alpha`, `preview.*` to `preview`, `rc.*` to `rc`, and other prereleases to `next`.
- Stable npm versions publish with the `latest` dist-tag.

Required GitHub secret:

```text
NUGET_USER=<nuget.org trusted-publishing policy creator username>
```

The NuGet trusted publishing policy should use repository owner `cohesivesystems`, repository `cohesive`, workflow file `release-packages.yml`, and a blank environment unless the workflow later adds an explicit GitHub environment.

Before the first npm trusted-publishing release, each `@cohesivesystems/*` package must already exist on npmjs.com. Bootstrap each package once with a temporary/manual publish, then configure npm trusted publishing for the `cohesivesystems/cohesive` repository and `release-packages.yml` workflow.

## License

Apache-2.0

### Explicit runtime qualification

[`Cohesive.Adapters.Azure.Qualification`](src/adapters/Cohesive.Adapters.Azure.Qualification/README.md) supplies optional bounded Cosmos/Blob write checks and a dedicated scheduler challenge. It requires reviewed targets and explicit invocation; it does not establish full infrastructure readiness.

For incremental infrastructure adoption, the [Aspire-first order example](eng/examples/aspire-first/README.md) attaches Cohesive requirements to resources in an existing native AppHost, then composes canonical order/inventory/reservation entities with PostgreSQL persistence, relationships, a joined query and typed HTTP bindings.

See [connected application composition](docs/design/application-composition.md) for instance-owned domain, query, API and generated-process authoring, its Aspire-first example, and remaining service composition boundaries.
