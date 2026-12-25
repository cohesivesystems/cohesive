# Cohesive.Api.Execution

Transport-neutral execution-control API composition for canonical Cohesive execution semantics.

## Install

```bash
dotnet add package Cohesive.Api.Execution
```

## Use When

- You need the canonical Process start, inspection, explanation, retained-trace, lifecycle-control, or limit-update
  API catalog.
- You want an in-memory reference binding for the same declared operation and result contracts.
- You are building an HTTP, CLI, generated-client, test, or presentation interpretation of execution control.

Applications that only declare general semantic APIs should reference `Cohesive.Api` instead.

## Ownership Boundary

`Cohesive.Api.Execution` is a composition package, not another execution semantic authority:

- `Cohesive.Api` owns generic operation, endpoint, authorization, result, and semantic-reference declarations.
- `Cohesive`, `Cohesive.Processes`, and `Cohesive.Storage` own execution identity, commands, status, trace,
  explanation, Control, and Process runtime semantics.
- This package binds those authorities into one stable execution-control catalog and safe reference result
  projections.
- Concrete transports such as ASP.NET remain in `Cohesive.Adapters.*`.

The dependency direction is acyclic: `Cohesive.Api.Execution` depends on `Cohesive.Api`, `Cohesive.Processes`,
`Cohesive.Storage`, and the `Cohesive` foundation; the complete generic `Cohesive.Api` project-reference closure
does not acquire `Cohesive.Processes`.

## Entry Points

`ExecutionControlApiCatalog.Create()` returns the complete immutable route-neutral operation inventory in stable
order. `InMemoryExecutionControlApiAdapter` is a linearizable reference integration for tests and local composition;
canonical reducers remain responsible for lifecycle, replay, fencing, and admission semantics.

```csharp
using Cohesive.Api.Execution;

var catalog = ExecutionControlApiCatalog.Create();
var traces = catalog.Definition.GetOperation(catalog.Traces);
```

Production runtimes can supply authoritative asynchronous dispatchers for Process start, the five lifecycle
mutations, and Control-limit updates. When one is supplied, the adapter authorizes against the canonical endpoint,
does not consult its local registry for that operation, and projects only the authoritative result. A lifecycle
dispatcher receives the untrusted portable command separately from `ExecutionApiInvocationContext`; it resolves the
Process using the trusted authority scope, rebinds first-occurrence evidence, restores retained occurrence evidence
for exact replay, and returns only after the safe canonical result is recoverable. Provider message admission alone
is not lifecycle success. `ExecutionProcessControlCommandAdmission` provides the shared trusted rebinding rule.

The `explain` and `traces` queries return `ExecutionExplainArtifact` and `ProcessExecutionTraceArtifact` directly.
Adapters must not translate them into parallel response models. Opaque `ExecutionApiProblem` values intentionally
exclude physical identities, authorization evidence, payloads, and provider history.

## Invariants and Failure Boundaries

- Endpoint handles, operation order, authorization requirements, result variants, and semantic references come only
  from `ExecutionControlApiCatalog`.
- Trusted authorization, issuance, provenance, and tenant evidence is supplied by an adapter, never deserialized
  from an API caller.
- Authoritative lifecycle lookup uses trusted authority scope plus canonical logical Process identity. Missing and
  unauthorized targets remain opaque, and exact command or idempotency replay restores the retained occurrence.
- Repository availability and lifecycle dispositions map to declared result variants; unspecified or incoherent
  states fail closed.
- The in-memory adapter accepts only handles owned by its exact catalog and checks returned evidence affinity before
  projection.
- The complete `Cohesive.Api` project-reference closure must remain free of `Cohesive.Processes`.

## Transport Interpretation

`Cohesive.Adapters.AspNet` maps the catalog's Process observation handles through
`MapProcessExecutionInspectApi`, `MapProcessExecutionExplainApi`, and `MapProcessExecutionTracesApi`. OpenAPI,
GraphQL, TypeScript, CLI, and future hosts consume the same generic `ApiDefinition` without acquiring transport
behavior from this package.

## Migration from Cohesive.Api

Execution-control types moved from the `Cohesive.Api` assembly into this package. Add a package or project reference
to `Cohesive.Api.Execution` and import `Cohesive.Api.Execution`. Wire authorities, schema version v4, operation order,
endpoint identities, contracts, and canonical JSON are unchanged.

## Testing

Catalog, result, in-memory integration, generated-client, and ASP.NET conformance tests live under
`src/Cohesive.Tests/Api`. `ExecutionApiPackageBoundaryTests` guards the assembly dependency direction and ownership
of the execution-specific public surface.

## Related Packages

- `Cohesive.Api` for generic semantic API declarations.
- `Cohesive.Processes` for canonical Process semantics and execution evidence.
- `Cohesive.Storage` for canonical Control contracts used by the execution-control surface.
- `Cohesive.Adapters.AspNet` for ASP.NET endpoint projection.
- `Cohesive.Adapters.OpenApi`, `Cohesive.Adapters.GraphQL`, and `Cohesive.Adapters.TypeScript` for derived API artifacts.

## Declared service invocation

`Services.ServiceRuntime` binds a validated `Cohesive.Api.Services.ServiceDefinition` document
to exact Transition/entity/repository, canonical query/evaluator and Process/start-or-control-dispatcher associations. Direct calls and
`Cohesive.Adapters.AspNet.Services.MapServiceTransition` share authoritative loading, mandatory authority,
decision and conditional commit. API CLR types are checked projections of the Transition contracts.

`IdentityServiceInvocationAuthorization` interprets declared requirements as explicit capabilities in
normalized identity grants and checks logical entity ownership independently of physical placement.
When binding a protected read or PostgreSQL atomic command, each resource must expose the
policy's exact logical field as a single string. For example, `Tenant` and `tenant` can map to
the same database column yet fail binding with `services.binding.ownershipFieldInvalid`.
Check JSON aliases on every loaded entity and creation target. Binding validates the shape.
A missing value or a different owner still denies access at invocation.
See `cohesive learn atomic-service` and run the sample with `--existing-host` to add a
service to an existing ASP.NET host using `ForServices()`.
It adds the existing `Cohesive.Identity` dependency to this optional composition package. Generic API
consumers still do not acquire storage, identity or Process runtime dependencies through `Cohesive.Api`.

Transition invocation supports existing subjects without emissions; unsupported creation, emission and
extension requirements fail binding. `EvaluateAsync` binds the declared query scope parameter from
trusted identity, and `StartAsync` delegates admission/replay to the existing Process dispatcher.
`ControlAsync` derives its request type and result semantics from the native control API catalog; it binds
trusted authority and an exact Process-definition restriction before native admission or receipt replay.
The lifecycle profile supports Pause, Continue, RestartAttempt, Cancel and Terminate; inspection and Signal
ingress require distinct qualified bindings. The
service itself adds no durable receipt store or stronger permission-revocation guarantee. Returned service and Transition traces are payload-free inspection evidence; internal snapshots and
decision inputs/observations are not invocation results. See [the design and qualification boundary](../../docs/decisions/declarative-service-runtime.md)
and `ServiceRuntimeTests`, `ServiceQueryRuntimeTests` and `ServiceProcessRuntimeTests` for executable
examples. `ServiceCompositionTests` qualifies acquisition/computation followed by durable multi-entity
recovery. Query source qualification currently covers native in-memory acquisition; remote-provider
filtering and query HTTP projection remain in progress. `ProjectProcess<TRequest>` derives Process entry/control
API contracts from the native catalog. ASP.NET `MapServiceProcessStart` and `MapServiceProcessControl<TCommand>`
use those projections and the shared runtime, retaining native results and existing admission problems.


`ServiceProcessResultOperation` exposes the exact Process terminal value when the result is not an
entity receipt (for example compilation diagnostics and provenance). Bind it with
`ServiceProcessResultBinding` and use `ReadProcessResultAsync`; the existing native `PortableValue`
retains the Process-owned contract and value states. Result requirements authorize the complete output
within the admitted logical scope. Terminal and entity result readers share admission, bounded waiting,
reauthorization and payload-free evidence; entity reads additionally check their retained receipt and
resource. `ServiceApiProjection.ProjectProcessResult<TResponse>` derives medium metadata without
resolving the provider. See the design note for failure behavior and qualification boundaries.

`ServiceApiProjection.ProjectProcessEntityCommand<TRequest, TResponse, TPending>` projects a medium
command combining a declared Process start with a committed-entity result operation. Both operations
must reference the same exact Process definition, revision and fingerprint. For example, `approve`
may return a committed proposal or a pending execution response; it cannot accidentally read a result
from a different approval revision. Endpoint admission uses the start requirements; result disclosure
still requires the independently declared read authorization. Projection resolves no runtime and does
not itself execute the start, bounded wait or result read. `MapServiceProcessEntityCommand` executes this composition using native admission and result reading.
Its pure medium delegates bind retry identities/input and project committed or pending responses.
The optional positive bounded wait belongs to the runtime result reader. A pending response includes
a path-base-aware Location with the escaped instance identity and Retry-After: 1. The result route
must be local with exactly one `{instanceId}` parameter. Admission denial performs no start; result
denial after admission discloses no receipt or repository snapshot. Cancellation and unexpected failures
propagate without adapter retries. Ari adoption remains follow-up work in the same change.


### Binding preparation lifetime

The ordinary `ServiceRuntime` constructor validates all supplied bindings immediately.
`ServiceRuntime.CreateDeferred` is an explicit alternative for services combining independently used
capabilities. It validates the declaration and complete operation/factory coverage immediately, then
prepares and validates each exact binding once, thread-safely, on first use. Factory and validation
failures are retained for that runtime's lifetime. Factories perform immutable preparation only; they
must not capture invocation scope or perform backend I/O. Repository/evaluator resolution, authorization
and results retain their invocation lifetime. Binding preparation can precede caller authorization.

For example, reading a compilation source can prepare only its query binding while leaving an unused
write Process uncompiled. This does not establish readiness for the write operation. A host that needs
all bindings admitted before readiness calls `ValidateBindings`; this reuses preparation and reports
retained failures without dispatching operations or proving backend availability. Declaration-only API
projection stays independent of runtime preparation; typed runtime projections may resolve their binding.
`ServiceQueryBinding.GetReference` projects the exact canonical query identity/revision/fingerprint for
service declarations without constructing a dummy evaluator or copying fingerprint conversion logic.

Tests in `ServiceQueryRuntimeTests` cover concurrent one-time preparation, retained factory/admission
failures, immediate coverage checks, tenant isolation, and physical reads. These are deterministic
work-count guarantees, not startup or end-to-end latency measurements.

### Fluent Process-backed operations (implementation in progress)

Service authoring now lowers an existing typed or compiled Process to the same canonical service IR:

```csharp
var service = Service.Define(new("notes"), new("1"), provenance)
    .Require(new("notes.read"))
    .Operation("echo")
        .Run(echoProcess)
        .ExecuteEphemerally(TimeSpan.FromSeconds(2))
    .Build();
```

`Run` references the exact Process revision/fingerprint; its input and output contracts remain authoritative.
`ServiceEphemeralProcessBinding` associates a prepared Process and an invocation-scoped host factory. The
factory runs after service authorization and exact input validation; its Transition/Query bindings remain
responsible for resource authorization and persistence. Execution uses the canonical interpreter and existing
service trace/metrics. The current budget covers execution after admission and host construction, not total
HTTP request latency. Cancellation may follow a committed write and preserves canonical host outcomes for
reconciliation; it does not imply rollback or retry safety.

For a durable Process start, choose `ReturnAfterDurableAdmission()` instead. Lifetime and completion are
separate canonical policy fields; neither confers ACID. Existing omitted policies retain native durable-start
behavior. Bindings reject unsupported combinations. Native start HTTP projection rejects ephemeral policies
rather than exposing an admission contract for an operation promising completion.

A linked process API may independently choose bounded result waiting through `ServiceProcessResponse.WaitForResult`.
It composes admission with an authorized result read; its timeout ends waiting without cancelling execution.
The start dispatcher itself remains an admission boundary. Host-lifetime background execution is also explicit
through `ReturnAfterAdmission(ProcessExecutionLifetime.Host)` and cannot satisfy a Durable policy.


A single-entity mutation can now be authored as a typed composition and supplied to `Run`:

```csharp
var approval = ServiceMutation.HydrateWith(ApprovalFacts)
    .Apply(Proposal.Approve, facts => facts.Id)
    .EnrichWith(ReviewDetails)
    .Build(new(new("proposal/approval"), new("1"),
        ProcessRecoveryPolicy.ContinueAttempt, provenance));
```

The subject selector becomes a portable field path. The Transition's exact output becomes the enrichment
input; the last step supplies the public Process output. Entry, edges and bindings are derived deterministically.
`ServiceMutation.Apply(...)` omits hydration when caller input already contains the required facts. No runtime
callback survives lowering. Reference hosts still own resource authorization, fact freshness and actual commits.
A second mutation is rejected by this shorthand; use an explicitly authored Process for multi-entity work.
There is no automatic compensation or interpretation of a domain outcome as rejection: domain branching belongs
in an explicit Process when an outcome requires it. Interpreter/host failure stops subsequent steps.

The executable synthetic example in `ServiceMutationTests` proves exact canonical-byte equivalence for a direct
mutation, inferred contracts, ordered hydration/mutation/enrichment, pre-write failure, post-write enrichment
failure and rejection of a second mutation. Its host records writes in memory; it is not deployed storage or
cross-entity transaction qualification. Exact definition links and shape evidence remain required at compilation.


`MapServiceEphemeralProcess` exposes a typed Process-backed operation without resolving the runtime during
route registration. It derives request/result types from the exact typed Process and returns its public
terminal value on success. Domain failure and execution interruption expose a standard problem explaining
possible prior effects, not private receipt locators, host values or backend exception messages. Request abort
propagates; a cooperative execution deadline returns an infrastructure problem after the host stops. It never
returns an asynchronous admission receipt or schedules background work. Internal callers retain the full
`EphemeralProcessResult` evidence for authorized reconciliation. The HTTP tests cover typed success, deferred
resolution, one execution and redaction; deployed qualification still needs the refinement's remaining work.

The four-type `MapServiceEphemeralProcess<TRequest, TResponse, TInput, TOutput>` overload keeps an
existing HTTP contract while the declared Process owns execution. For example, a request body containing
`{ "text": "hello" }` and a route prefix `route/` can map to the canonical input `"route/hello"`; a
successful string output maps to `{ "text": "route/hello" }`. `bind` may combine route and body data;
`project` sees only the public successful terminal output. Both delegates must be pure medium projections,
with no repository access, additional steps, retries, or background scheduling. The canonical Process still
owns input validation, sequencing and the execution budget. API metadata describes the medium types while
retaining the same declared operation identity, authorization and scope policies. The original two-type
overload uses identity projections through this same implementation. `ServiceEphemeralProcessTests`
exercises both forms against the same host, including private failure redaction and no response projection
on failure. Business result classification is declared separately as described below.

Explicit `ReturnAfterDurableAdmission()` operations now return `ApiResultKind.Accepted`, projected as HTTP
202 with the native `ProcessStartResult` receipt. Replaying the same admission returns 202 with its retained
receipt as well; this is not a terminal-success claim. Native lifecycle commands retain their own outcomes.
A legacy omitted execution policy preserves the earlier start result contract until consumers adopt explicit
policies. An explicit admission-only operation cannot be attached to the legacy bounded entity-completion
adapter; that would contradict its declared response promise. Tests exercise direct admission and actual
HTTP replay against the in-memory native admission adapter. This is not real-provider durability evidence.

Ephemeral query calls receive the same native start-attribution contract used by durable handlers, populated
only after service admission from the normalized actor, scope, time and provenance. Invocation-scoped command
and idempotency identities identify this call; they do not create a durable receipt or deduplication guarantee.
`WithInvocationStartContext` checks instance/authority affinity before attaching that attribution. The retained
start helper remains for durable replay. This lets existing query handlers enforce scope and attribute generated
artifacts without accepting caller-supplied actor/time fields or introducing an Ari-specific identity model.

### Classifying public Process results

`ReadResultOf(process, classifier)` declares an optional exact deterministic hosted query from the
Process output to `ServiceResultClassification`. The runtime validates the reference and both contracts
when binding, then evaluates the classifier only after independent result-read authorization and
terminal-value validation. A rejection exposes its selected diagnostics without the raw output; success
returns the unchanged canonical value. No entity repository or internal commit-node selector is required.
The existing committed-entity result path shares the same classification implementation.

`.Run(process).ExecuteEphemerally(timeout, classifier)` uses that same classifier for successful ephemeral
terminal output. The canonical declaration retains its exact Query reference; binding rejects a missing,
different, or contract-incompatible classifier. Durable admission cannot select this classifier because no
terminal value exists at admission. Failed host execution, cancellation and denied/invalid input never invoke
the classifier. Classification adds no reads, writes, retries or background work and does not extend the
Process execution budget. Classifiers must remain bounded deterministic computations and honor cancellation.

For example, a preview Process may successfully return a public `SourceMissing` result; its classifier
selects `NotFound`, and HTTP emits 404 with selected diagnostics instead of an execution-failure message.
A failed physical read remains an execution failure with private evidence redacted. Business `DomainError`
classifications similarly expose only their explicitly selected public diagnostics, while unclassified
failed executions retain the possible-prior-effects warning. Rejection suppresses the original output and
its response mapper. `ServiceEphemeralProcessTests` covers declaration round-trips, fluent/direct IR
equivalence, exact binding, authorization and input gating, and the mapped HTTP rejection boundary.

For example, a review Process can return `Result<CommittedProposal, ReviewRejection>`. Its classifier
selects success or conflict from that value; HTTP then projects the successful proposal into its resource
view. This preserves a Process-owned output while keeping transport status and domain rejection distinct.
A classifier grants no authorization and provides no execution, persistence or commit guarantee.

Data-authored workflows can use `Run(document)` and `ReadResultOf(document, classifier)` directly.
These overloads validate the original canonical Process document without inventing CLR input records
or compiling its dependency closure. The typed classifier must exactly match the public output.
Document validation is local to declaration construction; callers should retain the resulting service
declaration at host lifetime, as with other immutable authoring results.

The ASP.NET domain-input projection parses and binds the medium request before resolving the service
runtime. Missing retry headers or other binder-rejected fields therefore cannot initialize a Process
host or dispatch work. Authorized semantic input validation remains owned by the runtime.

A failed public result retains native concurrency-conflict semantics only when the exact Process
identifies the failed node as a Transition and the terminal attempt, activation, token and operation
sequence agree with its retained failure evidence. A matching diagnostic on another node is not enough.
This classification does not assert rollback of earlier mutations or authorize automatic retry.


### Host a finite process with entity transitions and native queries

`Service.Define(...).Operation("fulfill").Run(process, bindings => bindings
.Transition(transition, repository).Query(query, handler)).Build(...)` prepares the exact
linked process, transition adapter, hosted-query catalog and ephemeral service runtime at host setup. Supply
an explicit service declaration, operation identity, authority, finite timeout and authorization. The optional `Run`
interaction catalog is shared by transition associations; omission selects the empty catalog. This convenience
owns composition only: canonical Process/Transition/Query documents remain the semantic authorities.
Repositories must advertise atomic state/receipt support. Fixed receipt partitions flow into transition reads;
conflicting explicit placement is rejected during binding construction. No durable worker, retry loop, tenant
inference or provider options are introduced. The prepared result exposes the declaration and runtime for the
existing HTTP binding, independently of endpoint authoring. See the Aspire fulfillment example.

The ordinary declaration-only `Run(process)` remains unchanged. Its binding overload stays under the same
service and operation authoring flow; there is no separate `Service.Host` entry point. Transition association
uses `CreateProcessDefinitionLink` as its single capability/authority check. Its structured storage binding
failure is projected to `ServiceBindingValidationException`, preserving separate capability and observation
codes/locations (including `services.binding.observationMismatch`) through an explicit mapping of shared
constants. Unknown native codes retain their exact identity instead of being rewritten by a naming convention.
The hosting overload returns `ServiceProcessHostBuilder<TInput, TResult>`, which has association methods and
`Build` but no `Run`; chaining another selection is a compile error. The original immutable operation builder
can still produce independent branches, just like declaration-only authoring. No selection flag is retained.
Pass `expectedConcurrencyTokenField: nameof(Input.Token)` for a captured storage fence, or
attach a complete `ProcessTransitionOperationBinding` to retain custom subject, placement and emission policies.
Core runtime tests exercise matching/stale tokens through both forms independently of the example.

A built host exposes a typed, instance-scoped operator subscription:

```csharp
using var subscription = hosted.SubscribeTransitionFailures(failure =>
    protectedLog.Write(failure.TraceContext, failure.Result.Diagnostics));
```

`protectedLog` is the application's chosen private operator sink. No process-wide discovery channel is
registered. Hold the disposable for the host lifetime, then dispose it; callbacks must be thread-safe and
may contain native identities and tokens. The fulfillment example uses its own debug logger and stops the
subscription with the application. `ProcessTransitionBindingDiagnosticCodes` is the complete native admission
catalog; tests require an explicit service mapping (or deliberate passthrough case) for every catalog constant.

Process host preparation returns `HostedServiceProcess<TInput, TResult>`, retaining the selected operation
and exact typed process alongside the declaration/runtime. ASP.NET can map the prepared value with
`app.MapServiceEphemeralProcess(hosted, http: ...)`. Preparation remains explicit and host-scoped; the
existing declaration plus deferred resolver overload is available for lazy runtime construction. The
non-generic base remains the host-scoped diagnostic subscription contract.

### Deriving process bindings from service registrations

`Service.Define(...).Use(new ServiceDependencies().Transition(transition).Lookup(query, entity, key, result))`
registers canonical behavior once. After declaring the operation with `.Operation(...).Run(process).ExecuteEphemerally(timeout)`,
call `.Bind(process, repositories...).Build(authority, authorization)`. Exact Process references select the
registered dependencies; repositories match authoritative entity contracts. Missing, ambiguous or incompatible
bindings fail at setup through `ServiceBindingValidationException`. Unused transition registrations do not
resolve repositories. The existing explicit process-host builder remains available for other binding profiles.

`Service.Bind(document, process, dependencies, repositories...)` supports a separately declared service through
that same path, preserving its timeout and authorization requirements. The automatic profile accepts one
unclassified, ephemeral terminal process operation; it does not infer durable hosting or arbitrary effects.

`ServiceDependencies.Query` selects relational transport roots with explicit revision, result bounds and
consistency. The optional `Cohesive.Adapters.Postgres.Services` package consumes these same selections for
native readers and infrastructure evidence. These host attachments are not serialized into the portable
service document or converted into scoped `ServiceQueryOperation` definitions.

Registration sets are immutable. Transition compilation is lazy, thread-safe and shared by branches of the
same registration; its result or failure is cached for that registration's lifetime. Binding and query preparation
belong at host setup. Repository reads, identity, authorization, inputs and results remain invocation-scoped.
Lookup delegates must be safe for concurrent invocation, and hosts retain ownership of repositories/data sources.

## Generated process dependencies

`new ServiceDependencies().Process(processModel)` consumes typed attachments generated from Execute. It reuses
Transition/Lookup registration, validates exact graph references, deduplicates aliases to one declaration and
rejects competing recipes. Generated attachments must match the graph immediately; complete graph coverage is checked at final Bind,
after all contributions are available, before any repository IO. Process/Lookup/Transition registration order
is independent. All missing exact references are reported together with identity, revision and fingerprint.
The required set is prepared once per immutable definition and weakly retained, shared by admission and binding. Compilation is cached by the
resulting registration and repositories remain host-owned. Explicit Transition/Lookup registrations remain
available for separately authored contracts; conflicting explicit/generated registrations cannot overwrite each other.

Required dependency preparation uses the shared WeakPreparationCache/PreparationSlot mechanism. Successful projections are retained for the immutable definition lifetime; failed preparation remains retryable. Transition and query references are sorted once by canonical identity, revision and complete fingerprint, and the same arrays drive diagnostics and host attachment.

## Accepted process composition

`ServiceBuilder.AcceptedApi<TRequest, TResult>` declares a 202 native admission receipt and an independently
authorized polling endpoint. `ServiceApiBindingsBuilder` binds the linked pair to a complete `ServiceRuntime`;
`MapServiceAcceptedProcess` supports direct native routing. Execution remains with the qualified native
dispatcher and retained-value provider, with no implicit worker activation or automatic retry.
See [the protocol and binding walkthrough](../../docs/design/accepted-process-api.md) for contracts, examples and limits.

`ServiceStorageComposition` admits endpoint selections against model-declared entity placement,
without native clients or transport dependencies. Adapters derive `Observations` and `Shapes`
from storage mappings. They do not accept API plans in their storage declarations. Admission
routes each compiled query to the unique composition covering all source and traversal shapes,
then calls `PrepareQueries` to validate its bounds and consistency offline. Cross-store queries
need explicit composed storage; a native snapshot is never silently weakened.

Ownership failures are aggregated as `services.storage.*` diagnostics naming the contracts,
queries and contributing models. Query routing uses canonical compiled-plan fingerprints,
including definition, shape, relationship and demand inputs. Exact query ID/revision and bounds
must agree across modules; rebuilt equivalent requests do not depend on CLR reference identity.
Repository ownership uses canonical observation contracts. Process repository requirements
are derived from actual references; every missing transition or lookup is reported by the
existing dependency validator before native preparation, never filtered out.

## Inspect admitted implementations

`ServiceImplementationPlan.Implementations` retains the original endpoint operation,
its exact execution reference (query/process/service where the binding supplies one),
and its entity observation contract. It freezes once with the plan; failed contributions
roll back the links along with coverage and query selections. Registration requires an execution reference or an entity observation contract; there is no unlinked overload. Entity-only endpoints need not invent an execution document.

After `ServiceStorageComposition.Validate(plans)` succeeds, `Explanation` exposes the
query references, compiled-plan references, all source/traversal shapes, selected storage
model labels, declared consistency and bounds, plus repository ownership. It is projected
from that same admission pass, without another compilation or native preparation.
Before successful admission the property throws. These records are derived inspection
views, not new semantic authorities or trusted provider capability evidence. Runtime
readiness must be established separately.

`Cohesive.Application.ApplicationExplanation.Create` collects root-exposed
`IServiceImplementationModel`, `StorageModel` and `DomainModel` contributions and
projects the shared report with explicit environment/source attribution. It rejects
incomplete or foreign infrastructure compilation before admission. the Application-owned `AddApplicationExplanation` extension on `CliApplication`
registers the named offline command and writes a report only when requested; both native Aspire
examples use this entry point. History metadata derives from the storage-owned declaration;
a composition without a history attachment does not invent a history selection.

### Storage-owned query read selection

A storage composition can select a serving interpretation with
`source.SelectQuery(query, new ServiceQueryReadBinding(backend, resource, consistency), prepare)`.
The source retains repository and entity-placement ownership. Selection uses canonical
query identity, so separately constructed equivalent query declarations resolve identically.
Admission checks the endpoint's consistency demand before native preparation; binding
prepares bounded readers once and checks their canonical identity and promised consistency
before preparing source persistence. A selected reader failure propagates, never falling
back to a stronger or fresher backend silently. Unused selections require no native target.

`ServiceStorageExplanation.Queries[].Read` reports the chosen backend, existing logical
resource identity and declared guarantee. This is offline admission evidence, not runtime
readiness. `PrepareQueries` must complete before `BindAsync`; host-owned clients remain
owned by the host. The [fulfillment walkthrough](../../eng/examples/aspire-first/OrderMaterialization/README.md#explicit-http-read-selection-and-rollback)
shows eventual Elasticsearch serving and explicit rollback to PostgreSQL without changing
the API contract.

Query lookup retains canonical identities in the shared weak preparation cache, keyed
by immutable compilation requests. Successful preparation is shared concurrently;
failed preparation is retryable and keys are not strongly retained. No parameters or
query results are cached. A warmed 100-lookup OrderDetails fixture on .NET 10/macOS
allocated 104,048,224 bytes before this cache and zero afterwards, including the
fallback through storage composition. This is a lookup allocation measurement, not
an end-to-end latency claim; cold compilation is outside that measured boundary.

`IServiceStorageComposition.DescribeRead` is now required (an unreleased interface
change). Native and composed implementations must describe their reader; admission
rejects a null description. Backend names remain provider display labels, not
semantic identities; the existing resource identity and consistency carry the
binding semantics. Composed PostgreSQL/remote reads report `Composed` and
`IndependentSources`, never a cross-store snapshot.

For materialized reads, prefer the declarative composition:

```csharp
return native.SelectMaterializedQuery(queries.Details, queries.DetailsRelation,
    source: () => materializationStorage.ForReads(configurationSection: "Replication"),
    target: elasticReads,
    comparisonSection: "Reads");
```

`IMaterializationReadSourceBinding` owns the canonical materialization and deferred
source configuration/native admission. `IMaterializationReadTargetBinding` owns the
serving identity and provider interpretation. They are independent Storage ports;
there is no package for every source/target pair. `SelectMaterializedQuery` reuses
`SelectQuery` for consistency, ownership and bounded-reader preparation. At startup
it loads `Reads:ComparisonFile`, checks its definition/freshness, validates source
configuration, admits target and source ports, and prepares the typed reader. All
of this is skipped for unused selections; offline explanation needs no configuration
or native resources. The target's admitted identity must match the declared identity.
The lower-level callback form remains for custom query interpretations, not as a
second materialization recipe.

The comparison section contract is exposed by `ServiceMaterializedReadSelection.ComparisonFileKey`.
PostgreSQL owns its separate source contract through `PostgresMaterializationStorage.PositionKeyConfigurationKey`
and `SlotGenerationConfigurationKey`; API execution does not read those provider-specific keys.
Source preparation returns the named `PreparedMaterializationReadSource` delegate, which performs native admission
only when invoked. Target adapters validate direct binding callers; composition independently validates target
identity because custom adapter implementations also cross this boundary. Backend labels are presentation metadata,
not capability or identity evidence (`ElasticMaterializationReadBinding.BackendName` is the Elasticsearch label).

## Live read selection

`SelectQuery` and `SelectMaterializedQuery` each accept one optional
`ServiceReadSelection<TInput>`: `Native`, `Alternate` (the default), or
`ByFeatureFlag<TContext>`. `FromPolicy` lowers a configuration-bound
`RelationQueryReadPolicy` to the same choice. There are no separate flag methods.
A fixed native choice skips alternate declaration and native preparation.

```csharp
return native.SelectMaterializedQuery(queries.Details, queries.DetailsRelation,
    source: () => materializationStorage.ForReads(configurationSection: "Replication"),
    target: elasticReads,
    comparisonSection: "Reads",
    selection: ServiceReadSelection<string>.ByFeatureFlag<TenantContext>(
        "orders-materialized", services =>
        {
            var tenants = services.GetRequiredService<TenantAccessor>();
            return orderId => tenants.Current; // Independent, trusted targeting contract.
        }));
```

Register `IFeatureFlagEvaluator<TenantContext>` using the provider's helper. The
projection factory runs once at binding; its returned function runs per invocation.
It can combine query input with trusted request identity without making the order ID
the tenant ID. No invocation context is retained. Providers may be shared concurrently;
target projections belong to individual selections, not one global query-input rule.

Binding first requires the flag to exist, without constructing a request context or
opening native readers. Both adapters throw `FeatureFlagNotFoundException` for an
absent key. Microsoft also checks native definition metadata on evaluation, so a
removed flag cannot quietly become disabled. Native refresh is not a cross-provider
or fleet-wide atomic snapshot. Providers retain responsibility for refresh/freshness.

True selects the alternate, false the source's live interpretation. Both readers and
the comparison artifact are prepared before traffic, even if the flag starts false.
Each read captures one decision and retains it through completion. Provider errors,
cancellation and backend errors propagate; there is no implicit retry or fallback.
Immutable plans/readers are reused; no client lookup, reflection or compilation occurs
per read. The warm dispatch allocation regression remains zero added managed bytes
for 1,000 synchronous decisions against completed readers, excluding SDK/backend cost.

The endpoint must admit the weakest candidate guarantee: PostgreSQL/Elasticsearch
switching requires explicit `Eventual` consent regardless of the current flag value.
Explanation schema v3 has distinct `kind: fixed` and `kind: featureFlag` shapes.
Only the fixed shape has `backend`/`resource`. A flag shape contains `flag`, `disabled`
and `enabled` candidates, plus the minimum guarantee; it makes no claim about the
current decision. No synthetic backend identity is invented for the switch.

The source enum remains `Live`/`Materialized`. In configuration, `Source: Materialized`
plus an optional `FeatureFlag` selects that candidate or live reads. Omitting the flag
makes the choice fixed. A flag on `Source: Live`, a blank key, or missing eventual
consent fails validation. Previously unreleased `Select*ByFeatureFlag` methods and
`RelationQueryReadSource.FeatureFlag` are removed. Custom compositions now return the
`ServiceQueryReadSelection` inspection base; fixed adapters still construct
`ServiceQueryReadBinding`. Custom evaluators must implement flag admission.

ASP.NET hosts can pass `RequestIdentityTargeting.For<TInput>` to `FromPolicy` or
`ByFeatureFlag<IdentityContext>`. It validates fixed/resolved identity registration
and operation-context access during preparation. Future requests still need the operation
middleware and a resolved identity: absence returns a 401 failure before flag evaluation,
not an anonymous targeting default. Startup cannot prove future request identity.

## Entity transition discovery

`ServiceRuntime.InspectTransitionsAsync` exposes actor-specific, snapshot-bound availability of registered
entity transitions, using the existing authorization policy and canonical Transition interpreter without writes.
See [transition discovery](Services/TRANSITION_DISCOVERY.md) for capability grants, visibility policy, input
requirements, result semantics and execution rechecks.

## Typed hosted execution

Pass the same repositories to `declaration.Bind(process, orders, inventory, reservations)` or
`declaration.PrepareProcess(process, orders, inventory, reservations)`. Both match exact observation
contracts and reject duplicate or missing authorities during setup. Use the resolver overload for
additional interaction contracts or native queries.

```csharp
var execution = await hosted.ExecuteAsync(context, new(new(operationId), new("attempt/1")), input);
var result = execution.RequireResult();
```

The host supplies the declared operation. The caller supplies the instance and attempt. Inspect
`execution.Response` for the original service kind, diagnostics, trace and decision before requiring
success. Cancellation propagates. A missing, redacted or nonterminal result raises an invalid operation
error. Incompatible JSON raises a decoding error. Record constructor requirements and enum converters
apply. Reusing an identity does not itself make ephemeral side effects durable.

### Commands with a route subject and JSON body

A subject group can mix route-only commands, commands with JSON input and protected reads.
Supply a typed projection to declare the body and form the atomic Process input.

```csharp
.Post("renew", "/books/{id}/renew", renew,
    (string id, Renewal body) => new RenewBook(id, body.Days))
```

The route supplies the subject. The shared HTTP reader rejects invalid JSON or a null body
with 400 and unsupported media with 415 before calling the projection. Use the Process
for business rules and the group's normal outcome mapping for its result.

### Declare access and input rules once

```csharp
public sealed record Renewal([property: Required] string Copy, int Days);

// Inside an ApiBindingModel constructor
var group = Service.Define(new("library"), new("1"), renew.Provenance)
    .Subjects<Decision>(new("books.write"), TimeSpan.FromSeconds(5),
        r => r.Accepted(Decision.Accepted).NotFound(Decision.Missing),
        read: new("books.read"),
        access: new("branch", new("BranchId")),
        inputs: InputValidator.Create(o => o.UseDataAnnotations()))
    .Post("renew", "/books/{id}/renew", renew,
        (string id, Renewal body) => new RenewBook(id, body.Copy, body.Days),
        validate: body => body.Days > 0)
    .Get("status", "/books/{id}", books, book => book.OnLoan)
    .GetMany("loans", "/loans", books, where: b => b.OnLoan,
        select: b => new Loan(b.Id), read: new("loans.review"))
    .Build();
Bindings.BindAtomic(new("library", "north"), group);
```

An explicit operation permission replaces the group default for that operation. A service-wide
requirement set with `Require` still applies. Missing read permissions fail during authoring.
The entity overload uses the same declared ownership field for the mandatory scope filter and
runtime admission. Binding rejects substitution of a different identity policy. Defaults lower
to the same operation requirements and query as their explicit equivalents.

The optional `IInputValidator` prepares each declared HTTP body type during authoring.
Typed CLR projection needs preserved metadata and dynamic code. The supported DataAnnotations subset
covers required and length constraints. A further typed `validate` predicate runs only after the
contract passes. A rejected decoded body yields the declared 400 problem with code
`services.input.invalid` before projecting the Process input. Neither HTTP predicates nor claims
mapping are part of the portable Process. Keep business invariants inside transitions or Processes
for callers that bypass HTTP.

### Return a typed view after an atomic command

A reservation can be newly applied or already recorded. Both callers should receive the
current balance. Declare the outcome table and grant once for the service.

```csharp
var service = Service.Define(new("shop/orders"), new("1"), reserve.Provenance)
    .Subjects<Decision>(new("orders.write"), r => r
        .Ok(Decision.Applied, Decision.Replay)
        .NotFound(Decision.Missing)
        .Conflict(Decision.Refused, "Unavailable"),
        access: new("tenant", new("Tenant")))
    .Post("reserve", "/orders/{id}/reserve", reserve, project: ReadBalance)
    .Build();

async Task<SubjectResult<Balance>> ReadBalance(OperationContext context, string id) =>
    await balances.ReadAsync(id, context.CancellationToken) is { } row
        ? SubjectResult<Balance>.Ok(row)
        : SubjectResult<Balance>.NotFound();
```

The command grant must include disclosure of this view. Restrict the reader to the authorized
scope and subject. The reader runs after commit, so it may observe later changes. A missing or
conflicting view returns 404 or 409 without reversing the command. A failed read is safe to retry
only if the command itself is idempotent. The typed reader belongs to HTTP binding and does not
enter the portable Process.

The default timeout is five seconds per command. Pass a timeout before the response rules to
override it for the group. Each Process declares its isolation. A POST can override the write
grant. With a coded conflict, an unhandled strict transition rejection or singleton cardinality
mismatch rolls back and uses the same 409 body. Authorization and infrastructure failures remain
distinct. A handled TryTransition result is an ordinary decision.

Use `Bindings.BindAtomic(scope, service)` for a DI host. An existing ASP.NET host can instead
register same-named policies with `AddCohesiveAuthorization()` and call
`app.MapServices(service, persistence.ForServices(), scope)` after preparing storage.
Both paths validate the group, bind one transaction per command and stage the routes before
publication. The ASP.NET policy does not replace runtime ownership checks.

For a command with a bounded PostgreSQL query, supply an additional grant through
`ForServices(authorizeQuery: ...)`. Check the operation and exact query reference, and constrain
the input and scope. A missing grant fails setup. Receipt-enabled mappings require explicit
`atomicReceipts: AtomicReceiptPolicy.StateOnly` for existing-row commands using state for
idempotency. This cannot bypass a receipt, history or outbox store attached to the service.

### A second current grant on an atomic command

Use a directory-backed subject group and an input implementing `IActorCommand` with a required
`string Actor`. The service checks that field against the authenticated principal even for
direct invocations. A literal command path can bind just the authenticated caller.
It still requires a JSON object and current directory membership. Extra fields cannot replace the actor.

```csharp
.PostAs("close", "/desk/close", new CloseDesk(domain),
    actor => new CloseDeskCommand(actor.Id), requireEmptyObject: true, write: new("desk.control"))
```

The optional `requireEmptyObject: true` accepts `{}` and rejects unknown fields before executing the command. Omit it to ignore extra fields. Both forms require a JSON object. Neither needs a request DTO or converter.

For typed JSON on a literal path pass `[]` and use the route, caller and body overload.
When the route identifies a subject, declare the required parameter names.

```csharp
.PostAs("approve", "/orders/{id}/requests/{reference}", new Approve(domain),
    ["id", "reference"],
    (route, caller) =>
        new Approval(route["id"], route["reference"], caller.Id),
    write: new("requests.approve"),
    participant: ParticipantGrant.On(domain.Requests, domain.Approve,
        row => row.ProposedBy, new("requests.write")))
```

The two-argument mapping accepts a JSON object and ignores its fields. To use validated body fields,
add a typed third argument to the mapping. PostgreSQL checks the caller on every attempt. Immediately before applying the selected
transition it reads the other user from the locked entity and holds both local membership
locks until commit. By default the users must differ. A replay path that returns before
that transition rechecks only the caller. Route every first acceptance through the guarded
transition. The policy is local to this service binding and covers one existing subject,
one direct, required text field and one grant. It cannot protect writes made outside this binding.
