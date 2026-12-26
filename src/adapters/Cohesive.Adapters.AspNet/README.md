# Cohesive.Adapters.AspNet

ASP.NET Core endpoint and request-binding adapters for Cohesive APIs, entities, relations, processes, and identity context.

## Accepted processes with a trusted request context

For direct mapping, reuse the service authorization for both HTTP policies. With
`using Cohesive.Adapters.AspNet.Services;` register before building the host.

```csharp
var policies = builder.Services.AddAcceptedProcessAuthorization(api, authorization);
// After Build, run authentication and trusted request enrichment before authorization.
app.UseAuthentication();
app.UseRequestOperationContext();
app.UseAuthorization();
app.MapServiceAcceptedProcess(api, runtime, bind, project, policies);
```

Use the same authorization when binding the runtime. Register AddRequestOperationContext
and configure the host's authentication and denial handling. The final request context
supplies actor, scope and grants. Keep the original authenticated principal unchanged.
A fixed local identity is for isolated demos only. Do not issue local permission claims
to incoming callers. Admission and polling check their own declared requirements.

## Secure service operations

For service operations declared with `.Require(new("notes.write"))` and
`.Require(new("notes.read"))`, register matching ASP.NET policies once before building the host.

```csharp
using Cohesive.Adapters.AspNet;

builder.Services.AddCohesiveAuthorization()
    .AddPolicy("notes.write", policy => policy.RequireClaim("permission", "notes.write"))
    .AddPolicy("notes.read", policy => policy.RequireClaim("permission", "notes.read"));
```

Configure authentication and the trusted Cohesive operation context separately.
`MapServiceAcceptedProcess` maps admission and result requirements independently.
Missing names fail at mapping time. An explicit `authorizationPolicyResolver` overrides
this convention, including for dynamic policies. Service grants still apply.

## Install

```bash
dotnet add package Cohesive.Adapters.AspNet
```

## Use When

- You want to expose Cohesive API declarations through ASP.NET Core endpoints.
- You need route builders for entity operations, relation queries, process execution, or process status.
- You want ASP.NET request identity and scope policy enforcement to flow into Cohesive operation context.

## Example

```csharp
using Cohesive.Adapters.AspNet.Entities;
using Cohesive.Api;
using Microsoft.AspNetCore.Http;

var api = Api.Define("Notes");
var getNote = api.Entity<NoteResource>()
    .Query("Get")
    .Route("GET", "/notes/{id}")
    .RouteParameter<string>("id")
    .Returns<NoteResource>()
    .Build();

app.MapEntityApiDefinition(api.Build(), new EntityApiEndpointOptions
{
    Entity = NoteEntity.Instance.Definition
}
    .Bind(getNote.Get(static (_, snapshot) =>
        Results.Ok(ToResource(snapshot)))));
```

## Request operation context

By default, `AddRequestOperationContext()` registers `IHttpContextAccessor` and
resolves the operation from the active HTTP request. If all consumers resolve
`OperationContext` through request services, the host can avoid registering
ambient HTTP access.

```csharp
builder.Services.AddRequestOperationContext(registerHttpContextAccessor: false);
// Configure identity resolution and authorization as usual.
var app = builder.Build();
app.UseRequestOperationContext();
app.UseAuthorization();
```

For example, a typed order endpoint can inject `OperationContext` directly.
The middleware still creates a fresh context, applies all enrichers, and
pushes the enriched context for asynchronous work. The scoped service returns
the request context even inside a nested operation. Resolve it after the
middleware runs and use a separate service scope per request. Independent
scopes cannot resolve the request's context in this mode. Outside the request
use explicit operation inputs.

Passing `false` leaves other registrations intact. If another component
requires `IHttpContextAccessor`, keep the default or register the accessor
explicitly. Do not share a request scope, principal or operation context
between requests.

## Generic semantic API projection

The root `Cohesive.Adapters.AspNet` namespace owns the direct Minimal API interpretation of `ApiDefinition` and
`ApiEndpoint`. Mapping preserves each original `ApiOperation`, `HttpBinding`, authorization requirement, scope
policy, and semantic reference as endpoint metadata. Definitions are mapped in stable declaration order, and the
optional callback can attach additional ASP.NET metadata without changing semantic authority.
The default ASP.NET endpoint name is the canonical operation ID, so services may reuse local names
such as `result`. Explicit endpoint-name selectors override that projection.

```csharp
using Cohesive.Adapters.AspNet;
using Cohesive.Api;

var definition = Api.Define("Shipping")
    .Query("Health")
        .Route("GET", "/health")
        .Returns<HealthResponse>()
        .Done()
    .Build();

app.MapApiDefinition(
    definition,
    operation => operation.Name switch
    {
        "Health" => () => Results.Ok(new HealthResponse("ready")),
        _ => throw new InvalidOperationException($"No handler is bound for '{operation.Id}'.")
    });
```

For secured operations without the host convention, supply an `AspNetAuthorizationPolicyResolver`. Mapping fails closed before registering any
route when a definition contains an authorization requirement without a valid ASP.NET policy projection.

This surface previously lived in the `Cohesive.Api` assembly and namespace. Existing ASP.NET hosts must reference
this adapter and add `using Cohesive.Adapters.AspNet;`; no compatibility shim remains in the host-neutral package.

## Canonical relation/query evaluation

Relation/query endpoints author a new `RelationQueryEvaluation` for each HTTP request and delegate the complete
compile-realize-plan-execute pipeline to `IRelationQueryEvaluator`. The request context supplies the evaluation
identity so runtime evidence, diagnostics, and traces remain correlated with the HTTP request. The result mapper is
required: the in-process evaluation outcome deliberately is not treated as a default wire contract.

```csharp
using Cohesive.Adapters.AspNet.Relations;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;

// Configure an evaluator with the application's placement policy and source readers.
builder.Services.AddSingleton<IRelationQueryEvaluator>(relationQueryEvaluator);

var api = Api.Define("Transportation");
var loads = api.Action("SearchLoads")
    .Route("GET", "/loads")
    .Query<SearchLoadsRequest>()
    .Returns<SearchLoadsResponse>()
    .Build();

app.MapRelationQueryApiDefinition(api.Build(), new RelationQueryApiEndpointOptions()
    .Bind(loads.RelationQuery(
        (context, request) =>
        {
            var search = (SearchLoadsRequest)request!;
            return loadsByCustomerDocument
                .Evaluate(context.EvaluationId, loadShapeDocuments, relationshipCatalog)
                .Set(customerNameParameterId, ObservationValue.FromString(search.CustomerName))
                .Select(loadRowsId)
                .Build();
        },
        (_, outcome) =>
        {
            if (outcome.Result is not { IsSuccessful: true } result)
                return Results.UnprocessableEntity(outcome.Compilation.Diagnostics);

            var rows = result.QueryResults.Single(branch => branch.Result == loadRowsId).Rows;
            return Results.Ok(new SearchLoadsResponse(rows));
        })));
```

`EvaluationIdSelector` can override the default `aspnet/request/.../operation/...` convention when an application
already has a stable correlation identity. The endpoint verifies that the per-request factory and evaluator preserve
the selected identity and passes one effective token, linking operation cancellation with
`HttpContext.RequestAborted`, through request binding, evaluation authoring, execution, and result mapping.

Entity-declared query endpoints use this same canonical binding rather than a repository-specific Entity query path.
Map point reads and writes with the Entity adapter, then map the query endpoint from the same API definition with the
Relations adapter. Each mapper emits only its bound endpoints, so the route is created exactly once:

```csharp
var definition = api.Build();

app.MapEntityApiDefinition(definition, new EntityApiEndpointOptions
{
    Entity = NoteEntity.Instance.Definition
}.Bind(noteGet.Get(static (_, snapshot) => Results.Ok(ToResource(snapshot)))));

app.MapRelationQueryApiDefinition(definition, new RelationQueryApiEndpointOptions()
    .Bind(noteSearch.RelationQuery(
        (context, request) => NoteQueries.Search(
            context.EvaluationId,
            (SearchNotesRequest)request!),
        static (_, outcome) => MapSearchResponse(outcome))));
```

The required result mapper receives the complete canonical outcome, including rows, aggregations, requirement gaps,
diagnostics, and provenance, and remains responsible for the endpoint's HTTP status policy.

## Canonical Process observation reads

`MapProcessExecutionInspectApi`, `MapProcessExecutionExplainApi`, and `MapProcessExecutionTracesApi` project the
existing route-neutral `ExecutionControlApiCatalog` handles as HTTP GETs without adding status, explanation, or trace
DTOs. Each route carries only the logical Process identity. Their shared `ProcessExecutionAuthorityScopeResolver`
must derive authority and tenant from authenticated server-side identity and scope evidence; it must not copy them
from caller data. The required authorization-policy resolver maps each catalog semantic authorization requirement to
ASP.NET authorization metadata.

```csharp
using Cohesive.Adapters.AspNet.Processes;
using Cohesive.Api.Execution;

var executionControl = ExecutionControlApiCatalog.Create();

app.MapProcessExecutionInspectApi(
    executionControl.Inspect,
    "/api/processes/{processInstanceId}",
    (operationContext, httpContext, processInstanceId) =>
        ResolveAuthorizedProcessScope(operationContext, httpContext, processInstanceId),
    (operation, requirement) => ResolveAuthorizationPolicy(requirement));

app.MapProcessExecutionExplainApi(
    executionControl.Explain,
    "/api/processes/{processInstanceId}/explain",
    (operationContext, httpContext, processInstanceId) =>
        ResolveAuthorizedProcessScope(operationContext, httpContext, processInstanceId),
    (operation, requirement) => ResolveAuthorizationPolicy(requirement));

app.MapProcessExecutionTracesApi(
    executionControl.Traces,
    "/api/processes/{processInstanceId}/traces",
    (operationContext, httpContext, processInstanceId) =>
        ResolveAuthorizedProcessScope(operationContext, httpContext, processInstanceId),
    (operation, requirement) => ResolveAuthorizationPolicy(requirement));
```

The inspect binding resolves `IProcessExecutionRepository`, performs its provider-neutral logical read, and returns
only a retained canonical `ExecutionStatus` inside the catalog's existing `ExecutionControlResult` with exact
`Inspected` disposition. Missing executions and pending admissions without canonical status produce the same opaque
not-found problem; provider lifecycle values are never promoted into semantic status. The explain binding resolves
`IProcessExecutionExplainRepository` and writes the successful `ExecutionExplainArtifact` as exact canonical bytes
from `ExecutionExplainJsonSerializer`. Missing or malformed explanation targets use the catalog's opaque problem
variants. Conflicting status, runtime, or trace affinity fails closed. The original catalog remains route-neutral and
unchanged. The trace binding resolves `IProcessExecutionTraceRepository`; available artifacts are written as exact
canonical bytes from `ProcessExecutionTraceJsonSerializer`, while missing, active, and terminal-without-artifact
states map to the catalog's opaque not-found, conflict, and precondition-failed results.

## Related Packages

- `Cohesive.Api` for semantic API declarations.
- `Cohesive.Api.Execution` for the canonical execution-control catalog and safe result projections.
- `Cohesive.Identity` for identity context and scope resolution.
- `Cohesive.Processes`, `Cohesive.Relations`, and `Cohesive.Storage` for the runtime surfaces exposed by endpoints.

## Declared service operations

For an admitted `ServiceRuntime`, `MapServiceTransition<TInput,TOutcome>` projects the operation
without per-route repository loading or commit callbacks:

```csharp
using Cohesive.Adapters.AspNet.Services;

app.MapServiceTransition<ReviseNote, bool>(
    runtime, "revise", "/notes/{id}/revise",
    authorizationPolicyResolver: (_, requirement) => requirement.Id);
```

A separately projected transition catalog can be mapped as one operation:

```csharp
app.MapServiceTransitions<ReviseNote, bool>(runtime, commands,
    authorizationPolicyResolver: (_, requirement) => requirement.Id);
```

`commands` is the same `ApiDefinition` consumed by client generation. The bulk mapping validates every
entry against its runtime transition before registering routes, then preserves the supplied endpoint's
identity, HTTP route, result bindings and authorization metadata. This typed profile requires shared input
and outcome contracts, POST bodies, a string subject route parameter, and a string expected-token header;
unsupported or mixed catalogs fail registration. It delegates execution to the same handler as the single
transition mapping.

The CLR types must match the referenced Transition contracts. The caller sends the opaque reviewed token
in `X-Expected-Concurrency-Token` and receives the next token in the same response header. The response
body is the Transition outcome. A top-level enum or nullable enum result uses the exact serialized
name. For example, a bare `Archived = 1` is returned as `"Archived"`. With a standard string enum
converter and `[JsonStringEnumMemberName("OrderArchived")]`, the response is `"OrderArchived"`.
Clients that previously received a number for a bare enum should read the string.

Routes retain standard API metadata and native ASP.NET authorization
policy associations, while direct and HTTP calls both pass the runtime's mandatory authority binding.
Repository factories are not resolved during mapping. This initial profile supports existing subjects
without emissions; see [its guarantees and qualification](../../../docs/decisions/declarative-service-runtime.md).

Process entries and lifecycle controls project their native command contracts through the same service runtime:

```csharp
app.MapServiceProcessStart(runtime, "publish", "/notes/publish",
    authorizationPolicyResolver: (_, requirement) => requirement.Id);
app.MapServiceProcessControl<PauseProcessCommand>(runtime, "pause", "/notes/pause",
    authorizationPolicyResolver: (_, requirement) => requirement.Id);
```

`PauseProcessCommand` is the native `Cohesive.Execution` contract. A mismatched command CLR type fails mapping.
Native API result definitions determine statuses and response bodies. Service admission failures use the existing
`ExecutionApiProblem`; native Process decisions retain their own result. Start/control authority and exact-target
admission run in the shared service runtime, while ASP.NET policy metadata remains an additional host integration.

Declared terminal results use `MapServiceProcessResult<TResponse>` with the portable service document,
a lazy runtime resolver, operation identity, GET route and a pure `PortableValue` response projection.
The exact Process remains the output-contract authority. Declaration-derived metadata preserves result
alternatives, capability requirements and supplied scope policies without constructing repositories.
Invocation checks that the resolved service has the registered identity, revision and fingerprint, then
uses the runtime's protected terminal reader. Success emits the selected response view; pending and
rejected reads use the shared declared problem/status projection. No entity concurrency token is emitted.

For example, a compiler may return diagnostics without creating an entity. Its result endpoint can
return that retained output directly rather than selecting a nonexistent entity receipt. Tests exercise
successful serialization, forbidden reads without protected storage access, pending HTTP 202, lazy
construction and rejection of a mismatched runtime. These are mapped endpoint tests, not deployed
middleware or remote-provider qualification.

Process start and lifecycle-control endpoints also accept a portable service declaration plus a lazy
runtime resolver. `ServiceApiProjection.ProjectProcess<TRequest>` derives their native command types,
result alternatives and service authorization requirements without creating execution bindings.
Both eager and lazy overloads use the same request reader and invocation path. The lazy resolver must
return the registered service identity, revision and fingerprint; mismatch fails before dispatch.
Host scope policies can be attached explicitly. Inspection and Signal ingress are rejected by the same
lifecycle admission rule at projection and runtime binding, rather than generating unusable endpoints.

For a domain-specific request body, use `ServiceApiProjection.ProjectProcessInput<TRequest>` and
`MapServiceProcessInput<TRequest>`. A synchronous medium binder returns native command/idempotency/
continuation identities and an `ObservationValue` input; it must perform no reads or writes and must
preserve all retry values. The service runtime chooses the exact Process and trusted authority,
validates input against its Process-owned portable contract, and dispatches native admission. The
response retains native admission/conflict outcomes; it does not imply workflow completion. The
medium request is a projection, not a competing semantic input contract. This profile does not add
bounded completion waiting or custom result-read orchestration to starts.

Declared queries use `ServiceApiProjection.ProjectQuery<TRequest,TResponse>` and
`MapServiceQuery<TRequest,TResponse>`. Registration validates the service/query operation and attaches
host scope policies without resolving runtime/evaluator dependencies. The pure request projection
supplies caller parameters; ServiceRuntime injects the trusted scope parameter and rejects attempted
scope overrides before evaluator resolution. Evaluation identity reuses the existing relation-query
HTTP convention, and the native runtime retains compilation, output-demand and provider semantics.

The pure response projection receives the complete native outcome, including failed evaluations,
so it can preserve/redact native phase diagnostics intentionally. A successful outcome uses the primary
response; failed evaluation uses the typed `queryEvaluationFailed` alternative. Admission failures
use the separate standard `admissionValidationFailed` problem. Both validation alternatives are
represented in generated API contracts. Provider exceptions and cancellation propagate normally;
there is no hidden retry or result cache. The mapper adds no query execution algorithm.

### Authored entity transitions

Complete a JSON entity command with `BindTransition` before building the API definition.
Mapping an earlier definition snapshot fails at startup and identifies the missing bound endpoint.

```csharp
var options = new EntityApiEndpointOptions { Entity = entity.Definition };
var api = Cohesive.Api.Api.Define();

api.Entity<ShipmentResource>().Command("Assign")
    .Route("POST", "/shipments/{id}/assign")
    .RouteParameter<string>("id")
    .Returns<ShipmentResource>()
    .BindTransition(options, assign,
        static (EntityApiRequestContext context, AssignShipmentRequest request) =>
            new AssignInput(request.Carrier, context.OperationContext.UtcNow),
        static (_, snapshot) => Results.Ok(ToResource(snapshot)));

app.MapEntityApiDefinition(api.Build(), options);
```

The input projection declares the request type. The authored transition supplies the exact
identity, revision, and fingerprint used by both the API definition and runtime binding. Compilation
runs during registration, with structured diagnostics on `TransitionApiPreparationException`.
Use `EntityTransitionCommandPolicy<TRequest>` for an external shape graph, a custom concurrency
fence, or emission lowering. The name-based and untyped entity transition binding factories have
been replaced by the command builder step. The typed session below still handles bodyless commands.

### Typed entity endpoint bindings

`TypedEntityApiBindings<T>` offers combined or separate declaration/binding over the same existing
Create/Get/Transition handlers. The registration session prepares one entity materializer, and each
completed transition binding prepares one plan. It does not implement another persistence or execution path.

Separate declarations retain ordinary portable `ApiEndpoint` handles:

```csharp
var get = Api.Define().Entity<Order>().Query("Get")
    .Route("GET", "/orders/{id}").RouteParameter<string>("id")
    .Returns<OrderSummary>().Result(ApiResultKind.NotFound).Build();

app.MapEntityApi<Order>(entity, repository, "local", endpoints => endpoints
    .Get(get, order => TypedResults.Ok(new OrderSummary(order.Id, order.Status))));
```

When identity lives in entity metadata rather than the POCO, use the identity-aware overload:

```csharp
app.MapEntityApi<Order>(entity, repository, "local", endpoints => endpoints
    .Get(get, (id, order) => TypedResults.Ok(new OrderSummary(id, order.Status))));
```

Both overloads use the same point-read and prepared materializer. Missing entities receive the existing
empty 404 response; typed enum and other field conversion is owned by the materializer. Only the domain
response projection remains in the host. The explicit partition selects storage; it is not an authorization
policy. Response JSON follows the host's ASP.NET JSON profile, which must match client-generation options.

The equivalent combined form creates that same endpoint representation:

```csharp
app.MapEntityApi<Order>(entity, repository, "local", endpoints => endpoints
    .Get("Get", "/orders/{id}", order => TypedResults.Ok(new OrderSummary(order.Id, order.Status))));
```

Creation accepts a typed initializer receiving the effective binding partition, an identity selector and `Created<T>` response. Its declaration uses
`.Returns<T>(ApiResultKind.Created)` (201); combined authoring supplies this automatically. Combined
lookup and transition declarations include NotFound (404); separately declared handles should include it. Transition bindings use
`.Transition(endpoint, authored).Input(request => command).OnApplied((state, outcome) => TypedResults.Ok(response))`
followed by `.OnRejected(outcome => TypedResults.Conflict(response))` or an explicit 409
`TypedResults.Problem(...)`; the latter declares `ProblemDetails` and aligns the body shape with concurrency
conflicts. The input callback receives the existing `EntityApiRequestContext`, including `RequiredEntityId`,
operation and HTTP context. Combined authoring accepts name/route
instead of an endpoint. Response generic types are inferred from native TypedResults. Existing endpoint
handles are checked at registration for entity, operation kind, request and primary response types; transition
handles must reference the exact authored revision/fingerprint and declare the typed Conflict result.
Combined transition authoring adds that result declaration automatically. Only admission/domain rejection
reaches OnRejected; unexpected execution failures are not converted into domain rejection.

For top-level enum outcomes, both callbacks receive the CLR value decoded from its exact wire
name. Numeric tokens and alternate casing fail decoding. The callbacks still choose their own
response bodies and status codes.

The current convenience surface covers bodyless create/get commands and route-derived transition inputs,
with an explicit fixed point-read partition and conventional `id` route key. It does not infer authentication
or tenant policy. Use existing lower-level bindings for request bodies, custom route/partition policies,
asynchronous result projections or emitting transitions. Native endpoint handles carry no ASP.NET delegates;
CLR callback types are checked at compile time, while agreement with a supplied declaration is validated at
registration, including the primary success kind. This is not compile-time certification of arbitrary serialized definitions.

Sessions are registration-scoped and non-thread-safe, reject duplicates and unfinished transitions, and freeze
after Map. Entity observations use a compiled materializer; structured transition outcomes use the existing
ObservationValue conversion contract. Keep custom serialization conventions aligned with canonical authoring.

### Exception-to-HTTP integration

```csharp
builder.Services.AddCohesiveExceptionHandling();
// After Build, before request middleware and endpoints:
app.UseExceptionHandler();
```

The transition binding already turns a lost conditional commit into a sanitized 409 result without any
global handler. It and `ServiceRuntime` share `ApiProblemCodes.ConcurrencyConflict`; the HTTP projection
uses Problem Details, while the service result retains its semantic diagnostics contract. The optional
fallback above covers storage exceptions from other endpoints.

This registers a native `IExceptionHandler` and Problem Details services. An
`ObservationConcurrencyConflictException` becomes HTTP 409 with `application/problem+json`, a stable
`code` of `services.concurrency.conflict`, and a `traceId`. The response contains a safe reload
instruction, never the exception message or backend identity/token. No request or decision is retried.
A sanitized JSON fallback is used if no configured Problem Details writer accepts the response.

Unknown exceptions and responses that have already started are not handled. Other application handlers
and ASP.NET's normal fallback retain responsibility for them; registration order follows native ASP.NET
conventions. Domain rejection is an ordinary `.OnRejected(...)` result and does not enter this mapping.
The mapping does not change native server-side logging or application-supplied Problem Details customizers.

Applications choosing `Conflict<TDomain>` for domain rejection will have two 409 body shapes: their
explicit domain body and Problem Details for concurrency. Use the Problem Details `OnRejected` overload
(as the order example does) for one HTTP error shape; distinguish conditions by their stable `code`.

### Prepared rejection cases and no-input transitions

Use `.FromBody()` when the JSON DTO is the transition input. Use
`.FromBody<TBody>((ctx, body) => ...)` to combine it with route values.
JSON body bindings declare HTTP 400 (`http.invalidJson`) and 415
(`http.unsupportedMediaType`) by default. Both use `ApiValidationProblem`
with the `application/problem+json` media type. The response includes `code` and `status`.
Explicit response contracts take precedence. Classify a decoded command with
`.InvalidInput(code, title, detail)` to return the same shape with a domain code.

For a closed outcome discriminator, classify every case at registration:

```csharp
.OnRejected(outcome => outcome.Code, codePrefix: "orders.submit", responses => responses
    .Conflict(SubmitCode.NotDraft, title: "Cannot submit", detail: "Order must be draft.")
    .NotRejected(SubmitCode.Submitted))
```

Missing, duplicate and undefined cases fail setup. This API projects domain rejections to the existing
HTTP 409 Problem Details contract; it does not infer arbitrary HTTP status codes. Wire codes are prepared
once through Core `SerializedEnum<T>.GetWireName`, using the authoring enum catalog. Request handling
performs dictionary lookup, with no enum reflection or serialization. A transition incorrectly returning
an explicitly non-rejected case as a rejection returns sanitized HTTP 500 Problem Details with code
`cohesive.transitions.rejection_mapping_invalid`; it is a server contract violation, not a domain conflict.

No-input transitions authored with `TransitionAuthoring.Create<TEntity, TOutcome>` use shared Unit;
the binding supplies it automatically, so no `.Input(...)` callback is needed. The singleton wire contract
is explicit to that authoring overload; default CLR inference for existing Unit declarations is unchanged.

## Bind a typed read operation

Use `app.MapApiQuery(endpoint, preparedRead).FromRoute<Guid>("id", id => id.ToString("D")).OkOrNotFound()`
when a separately declared, bodyless `ApiEndpoint<TResult>` returns a nullable typed result.
Use `Build<TResult>()` on the declaration to retain the response type at the binding boundary. `preparedRead` is a
`IRelationQueryReader<TInput, TResult?>` retaining its canonical `Definition`; pass the object, not
its `ReadAsync` method group. No database adapter dependency is required. Registration
checks the endpoint's query kind and response type, route declaration and 404 policy. Invalid input returns
400 before invocation, request cancellation propagates, and null returns the declared empty-body 404.
Other results use 200 JSON. The native route builder remains available for further configuration, and
semantic authorization still requires the existing policy resolver. The binder owns no query compilation,
result assembly or retry policy.

The typed reader is a complete-result convenience contract. For composed/cross-source evaluation with
phase artifacts, requirement gaps and source-read traces, retain the existing `MapRelationQueryApiDefinition`
and `IRelationQueryEvaluator` path. Do not turn a failed or partial evaluation into an ordinary typed success.

The `OkOrNotFound` convenience requires a reference response type: absence is represented by null,
not the default value of a struct. Request-typed `ApiEndpoint<TInput, TResult>` handles built with
`BuildQuery<TInput, TResult>()` can be passed directly to `MapApiQuery`; their query DTO is bound by
the existing HTTP query binder. Body requests remain outside this query convenience.
`BuildBody` and `BuildQuery` validate a prospective request/response/HTTP declaration before publishing it;
failed preparation leaves the builder unchanged without rollback.

## Private process failure logging

Host-owned logging lives in [Cohesive.Host](../../Cohesive.Host/README.md#private-process-failure-logging).
Use `AddCohesiveTransitionFailureLogging(process)` from `Cohesive.Host.Services` before building the
native host. It is independent of ASP.NET routing and works in background workers too.

For an explicitly fixed local/test identity, `services.AddFixedRequestIdentity(identity)` registers the
request-context enricher. The caller supplies all actors, scopes and grants; the adapter neither authenticates
nor invents permissions. Combining it with `AddRequestIdentityContext`, in either order, or registering a
second fixed identity fails at registration before modifying the collection. It must not stand in for
per-user authentication. Continue to register and use request OperationContext middleware normally.

For a prepared typed process, `app.MapServiceEphemeralProcess(hosted, route: "/fulfillment")` derives the
JSON body type from the host. The explicit `HttpBinding` overload remains available for other transports.

## Partial API implementation composition

`ServiceApiBindingsBuilder.Implement(api, contribution)` binds instance API selectors to canonical queries, existing
entity bindings and separately declared ephemeral services. Several modules can contribute to the same API;
`Implement(catalog, definition, contribution)` also accepts separately authored catalogs. Build validates complete, unique endpoint coverage before resolving the
selected native storage. `app.MapServices(prepared)` stages
all native bindings and checks mapping completeness before publication. No provider configuration is wrapped.

Queries record bounded preparation requirements, owned by the portable `ServiceImplementationPlan` and exposed as `Plan.QueryDependencies` for infrastructure evidence.
Process endpoints must project the exact service's terminal contract; accepted execution is not silently
substituted. Optional private failure logging is integrated with the existing generic host subscription lifetime.
A model maps once; setup errors publish no model routes. Exact method/template duplicates are rejected;
general ASP.NET route-pattern overlap remains native responsibility.


Service composition validates portable endpoint coverage through `ServiceApiBindingsBuilder.Plan.Definition`
before resolving persistence. Repeated `Build` for the same host scope returns the same prepared model;
create a separate builder for a different host. Missing, foreign, duplicate and process-mismatched
implementations report `ServiceBindingValidationException` with `services.api.*` codes.
Query response bindings support `Ok()` for value/collection results and `OkOrNotFound(predicate)`
for explicit absence. Reference results retain the null-as-absent default.

Process binding requires `ServiceProcessEndpoint<TInput,TResult>` from the portable projection, including
its operation ID. HTTP attachment through a base endpoint reference preserves that proof. Failed
implementation callbacks contribute nothing. Mapping errors are `ServiceMappingException` (an
`InvalidOperationException`) with structured `Validation` diagnostics; admission errors remain contract-validation exceptions.

The fluent `Endpoints.Process` helper targets the single-operation finite-host profile and rejects larger
service declarations during authoring. General service declarations support multiple operations; their
runtime requires complete binding coverage. The multi-operation hosting follow-up is tracked in
`docs/design/application-composition.md` with its removal condition and required policy-isolation tests.

## Accepted process composition

`ServiceBuilder.AcceptedApi<TRequest, TResult>` declares a 202 native admission receipt and an independently
authorized polling endpoint. `ServiceApiBindingsBuilder` binds the linked pair to a complete `ServiceRuntime`;
For an existing runtime with protected operations, supply `authorizationPolicyResolver` to `Bind`.
Register the mapped policies with ASP.NET. Missing mappings fail during contribution before host setup.
`AcceptedProcessResponses.Location()` and `AcceptedProcessClient.PollAsync` provide a local receipt
and deadline-bounded polling for the admission-only profile.

For a public DTO with one retry key, bind the command with
`AcceptedProcessIntent.FromRequestId(request.RequestId, input)`. This opt-in convention hashes the
exact UTF-8 key into the command, idempotency and instance identities and selects the first attempt.
Use the explicit binder when those identities have independent lifetimes.

Pass a typed `AcceptedProcessResponses.Receipt(...)` declaration to the accepted API declaration to customize its
HTTP contract. For example, `AcceptedProcessResponses.Receipt(link => new Receipt(link.ResultToken, link.ResultLocation))
.IdentityConflict(409, new Error("IdConflict")).AtCapacity(503).QuotaPolicyMismatch(503).Pending(202).Missing(404)`
describes both the HTTP responses and their OpenAPI alternatives. `InvalidRequest` covers POST
decoding and binding. `ExecutionFailed` projects an unsuccessful process outcome. `EngineFailed` projects a verified provider failure. Both apply to polling and bounded waits.
The declaration takes a snapshot of the mappings at construction.

`MapServiceAcceptedProcess` supports direct native routing. Execution remains with the qualified native
dispatcher and retained-value provider, with no implicit worker activation or automatic retry.
See [the protocol and binding walkthrough](../../../docs/design/accepted-process-api.md) for contracts, examples and limits.

For colocated process APIs with `ServiceProcessCommand<TInput>`, `BindHosted(select, authority, authorization,
maximumExecutions)` supplies typed input/result projection from the declared process contracts. It preserves
caller-owned retry identities and rejects malformed envelopes before admission. Default host-local HTTP
policies invoke the same authorization object as runtime admission, with separate operation scope and no
capability-name collisions. Supplying `authorizationPolicyResolver` explicitly retains native policy ownership.
Identity acquisition and authentication remain host responsibilities. Custom transport contracts retain the
explicit `bind`/`project` overloads. No additional encoding or compilation is introduced per request.

### One service for commands and a status read

Use a subject group when several commands select the same route parameter and share a terminal outcome
contract. Name the service once. Each POST starts its own bounded transaction. The GET uses a point
read outside the command transactions. Each `Post` or `Get` returns a new builder. Keep the returned
value or chain the calls. Two branches can reuse a common prefix without sharing later additions.

```csharp
var orders = Service.Define(new("shop/orders"), new("1"), provenance)
    .Subjects<Admission>(new("orders.write"), TimeSpan.FromSeconds(5),
        r => r.Accepted(Admission.Accepted).Conflict(Admission.Conflict).NotFound(Admission.Missing))
    .Post("confirm", "/orders/{id}/confirm", new ConfirmOrder(domain))
    .Post("release", "/orders/{id}/release", new ReleaseOrder(domain))
    .Get("status", "/orders/{id}", domain.Orders, new("orders.read"), OrderView.From)
    .Build();
Bindings.BindAtomic(new("shop", "local"), access, orders);
```

One subject POST can both return a completed view and acknowledge pending work.
For example, a cancellation may need to wait for an external release.

```csharp
.Subjects<CancelDecision>(new("orders.write"), rules => rules
    .Ok(CancelDecision.Cancelled).Accepted(CancelDecision.Releasing)
    .NotFound(CancelDecision.Missing).Conflict(CancelDecision.Conflict))
.Post("cancel", "/orders/{id}/cancel", commands.Cancel, project: ReadCancelledOrder)
```

Only Cancelled runs the typed post-commit view. Its 200 response is primary.
Releasing commits the command and returns an empty 202. OpenAPI advertises both.
The application owns subsequent work and its status resource.

A group can share a result enum across commands. For mixed success maps, registration
examines explicit enum returns, including both arms of conditionals. An enqueue-only
command keeps just 202 even if another command returns 200 or 204. Rejections remain
available to both. Dynamic returns or combining 204 with another success in one
Process fail registration with `services.subjectSuccessConflict`. A map with a single
success kind needs no inference.

The service document carries the exact Process and entity point-read references. The view projection is
host code. Service-wide requirements apply to all operations. The command grant applies only to POST.
The GET checks its own grant and the configured tenant and partition before loading a row, then authorizes
the resource before calling the projection. Under the fixed-identity host, a denied grant or scope returns
403 before the lookup. A missing row and an inaccessible row both return an empty 404. The host retains
control of authentication challenges.

### A protected collection

For an entity list, pass the same identity policy to the operation and to `Bindings.BindAtomic`.
Only write the business predicate and projection. For example, with
`var access = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"));`
add this next to the status GET before building the group.

```csharp
.GetMany("reserved", "/reserved", domain.Orders, new("orders.read"), access,
    where: o => o.Reserved, select: o => new OrderRow(o.Id))
```

The generated relation first requires the logical owner field to equal the admitted scope.
A business predicate containing OR cannot widen that scope. Registration still verifies the
query against the binding policy. The query ID is `{serviceId}/collections/{operationId}`.
Keep an explicitly named query when sharing its definition across multiple consumers.

In a `QueryModel`, declare a direct array of projected rows. The owner comparison must be a mandatory
predicate on the single source. It can be combined with further filters using `&&`.

```csharp
Reserved = Queries.WithInput<string>("owner").Array("shop/reserved", (q, owner) =>
    q.Source(domain.Orders)
        .Where(o => o.Tenant == owner.Value && o.Reserved)
        .Select(o => new OrderRow(o.Id)));
```

Before `.Build()`, add a route to the same subject group.

```csharp
.GetMany("reserved", "/reserved", queries.Reserved, new("orders.read"))
```

Queries inherit the service revision. Each collection defaults to 10,000 rows and 16 MiB of
decoded scalar values, including presence fields. HTTP serialization and CLR object overhead
are outside this budget. Exceeding either budget returns `ApiResultKind.DomainError` with
an `ApiProblem` carrying code `services.query.resultLimitExceeded` (HTTP 422). No partial rows
or provider details are returned. Authorization failure remains a bodyless 403.

To change the defaults, call `.WithQueryDefaults(revision: new("v2"), limits: new(500, 1_048_576))`
on the service before `.Subjects(...)`. Override only what differs on each operation.

```csharp
.GetMany("reserved", "/reserved", queries.Reserved, new("orders.read"), maximumRows: 100)
.GetMany("available", "/available", queries.Available, new("orders.read"),
    revision: new("v3"), maximumBytes: 65_536)
```

Here `reserved` retains v2 and the 1 MiB budget. `available` retains the 500-row limit.
The revision contributes to query identity. Limits belong to the prepared reader. Reuses of the
same query definition must agree on revision and limits in a plan. Use explicit positive budgets
appropriate to the workload. Readers can impose additional restrictions at preparation time.
These routes materialize the complete array in memory.

The service records the query revision and fingerprint. The host supplies authorization when registering
the endpoint or binding the runtime. This is when the scope-wide `IdentityServiceInvocationAuthorization`
policy and exact configured ownership field are checked. Binding also requires a single-snapshot reader.
The owner comparison must use the configured field
(including JSON aliases). Joins, ownership under OR alone, route parameters and custom per-resource
policies fail registration. The admitted logical scope supplies the only argument. Both it and the
physical partition must match the bound tenant. HTTP parameters cannot change either. The row and
byte limits apply to the complete result. A successful empty result returns `[]`.

For a single PostgreSQL placement, register the mappings in a `StorageModel` constructor.

```csharp
Mappings = Storage.Postgres(new("orders"), b =>
{
    b.Entity(domain.Orders, mappings.Orders);
    b.Entity(domain.Stock, mappings.Stock);
}, "shop");
```

Expose that model and the API binding as required properties of the same `ApplicationModel`, register the
`NpgsqlDataSource` keyed by `"orders"`, call `services.AddCohesiveServices(model)`, then
`await app.MapServicesAsync()`. Each atomic command must have a single transaction owner covering its
repository dependencies. Other operations can select different stores. A worker can reuse the frozen
mappings with the same data source. Providers still enforce their own isolation and attachment limits.

### Register atomic subject commands

Group bodyless `PostSubject` commands with the same outcome enum, authority scope and authorization evaluator.
The declarations retain their own routes, grants, atomic isolation and HTTP outcome rules.

```csharp
sealed class OrderCommands : ApiBindingModel
{
    public OrderCommands(ServiceSubjectApi<Admission> reserve, ServiceSubjectApi<Admission> release)
    {
        Bindings.BindAtomic(new("shop", "local"),
            new IdentityServiceInvocationAuthorization("tenant", new("Tenant")),
            reserve, release);
    }
}
```

Register with the existing service host. This example obtains an already configured atomic persistence
target through DI. The host also configures authentication and a trusted request identity.

```csharp
builder.Services.AddRequestOperationContext();
builder.Services.AddCohesiveServices(new OrderCommands(reserve, release),
    (provider, _) => new(provider.GetRequiredService<IServicePersistence>()));

var app = builder.Build();
app.UseRequestOperationContext();
app.UseAuthorization();
await app.MapServicesAsync<OrderCommands>();
```

Each request gets its own transaction. The implementation plan includes the command's process and repository
requirements. A non-atomic command fails registration. A persistence target that cannot bind it fails before
mapping publishes the routes. Use another `BindAtomic` call for a different outcome type or authority.

Each protected route evaluates its exact service operation against the request's `OperationContext` before
execution. The runtime still checks scope and resource ownership. Keep the evaluator safe for repeated checks.
For local hosts using `AddFixedRequestIdentity`, a denied generated policy returns 403 when no challenge
scheme exists. Configured challenge schemes and custom middleware result handlers retain control.
Direct `MapServiceSubjectProcess` remains available for hosts supplying their own policy resolver.

### Composing service bindings

`ApiBindingModel` is an optional constructor-authoring shell over `ServiceApiBindingsBuilder`. Contribute
through protected `Bindings`; activation freezes recipes and validates their complete API coverage before
infrastructure consumers inspect `Plan`. Runtime `Build(services, persistence)` remains explicit and cached
for the exact host. Direct builder authoring remains supported.

### DI-backed storage preparation

`services.AddCohesiveServices(apiBindingModel, storageModel)` registers offline contracts and lifecycle support
without constructing a second provider or resolving clients. The storage model must own an
`IServiceStorageComposition`. After building the host, `await app.MapServicesAsync<TBindings>()` awaits native
metadata validation, resolves each repository/query and maps the prepared API. Startup reuses this preparation
and starts its host-owned process workers. A preparation failure publishes no routes; the failed task remains
attached to that host rather than silently retrying metadata or allocation work.

An asynchronous factory overload permits explicit schema migration and optional native attachments. Resources
are borrowed from the final host provider and remain under their original DI ownership. This callback runs once;
request/tenant state and transaction lifetimes must not be captured in its singleton result. Use keyed singleton
SDK registrations under existing infrastructure connection names. The original explicit `Build` and
`MapServices` APIs remain available for callers that prepare native persistence themselves.

### Application-wide service composition

```csharp
builder.Services.AddCohesiveServices(model); // activated ApplicationModel
await using var app = builder.Build();
await app.MapServicesAsync();
```

The application overload collects `ApiBindingModel` and `StorageModel` components exposed by
public properties on the activated root. Incidental transitive dependencies do not contribute.
Properties are visited in ordinal member-name order, independent of DI factory resolution;
that order also controls preparation across stores. Expose each contributing module on the root.

Storage owns entity placement, not a list of API queries. Admission compiles each selected
query offline and routes it to the one composition covering all source and traversal shapes.
Two independent API modules can add queries over an unchanged Postgres storage model.
A query spanning stores requires an explicitly composed storage declaration; selection never
probes providers or weakens a snapshot requirement to independent-source execution.

Repository ownership uses canonical observation contracts. Query ownership uses canonical
compilation fingerprints (including definition, shapes, relationships and demand), with exact
query ID/revision and bounds checked across modules. Rebuilt equivalent requests are accepted.
Missing process dependencies, missing ownership and competing ownership fail before native
preparation. Ownership diagnostics are collected together and name contracts and contributing
models. Provider query planning also finishes before any client is resolved. Route attachment
remains atomic after preparation.

Each distinct storage composition is prepared once per host. Repeated references share it;
competing compositions cannot claim the same entity or native binding. Native clients retain
their existing keyed DI ownership; there is no second resource catalog.

The explicit `AddCohesiveServices(bindings, storage)` overload applies the same ownership
admission across all explicit registrations and shares their preparation. A failed registration
does not change that set. Its shared storage task uses host-shutdown cancellation; each caller
can cancel its own wait without canceling another module's preparation. A canceled API mapping
still fails that binding's retained preparation: rebuild the host to retry it. The callback overload
is the deliberate escape hatch: caller-owned persistence has no placement metadata to validate.

Application registration cannot overlap explicit registration. Initial application cancellation
or preparation failure is retained without automatic retry. Schema writes already completed by
a provider are not rolled back across stores. Disposal releases process lifetimes; native clients
remain DI-owned. Starting without mapping all registered bindings fails host admission.

### Shared entity command responses

```csharp
var orders = bindings.Group("/orders/{id}", state => TypedResults.Ok(new OrderSummary(state.Id, state.Status)),
    code => TypedResults.Conflict(new ErrorResponse(code)));
orders.Command("Pack", "pack", transitions.Pack, "OrderNotPackable");
orders.Command("Submit", "submit", transitions.Submit, outcome => ConflictCode(outcome));
```

Use `group.Transition(...)` for an individual input binding or a different success or rejection projection.
Both forms use the ordinary transition declarations, preparation, route filters and repository concurrency handling.

## Startup read policies

A host can serve a published catalog while its primary store is starting. Enable transient
startup retries separately on any PostgreSQL partition initializer and entity delivery worker
that may start without a connection. Install the gate after routing and authorization.

```csharp
using Cohesive.Adapters.AspNet;

app.UseStartupReadiness();
var published = new StartupReadPolicy("catalog", () => index.IsActive);
app.MapGet("/catalog", () => index.Read()).AllowDuringStartup(published);
```

The gate finds all singleton hosted services implementing `IStartupReadiness` when the pipeline
is built. Both hosted PostgreSQL adapters above participate automatically. No contributors is
a configuration error. While any contributor is pending, requests reaching the gate get an
empty 503 unless a selected GET or HEAD has one available policy. A route group may carry
the policy only if all its endpoints are reads. Startup validates method declarations and
rejects duplicate policies. Do not use endpoints that short-circuit routing to bypass the gate.

Keep the predicate cheap, thread-safe and free of I/O. The handler must be able to serve the
request even if **all** contributors are pending. An available policy only passes the request
to the remaining pipeline. It grants no permission. Once all startup checks finish, normal
routing resumes regardless of the predicate. Later health and failover remain separate.
The policy is host metadata and is not part of the portable Process or API definition.

Run `cohesive snippet UseStartupReadiness` for the library example.

## Direct atomic POST responses

After registering AddRequestOperationContext and identity enrichment, install
UseRequestOperationContext before invoking endpoints. Prepare the command
once. MapAtomicPost obtains the current request context, requires identity
and calls the host's admission policy before invoking the command.

```csharp
app.MapAtomicPost("/orders/{id}/cancel-remainder", cancel.ExecuteAsync,
    admit: CanCancel, respond: r => r
        .NotFound(Outcome.Missing)
        .On(Outcome.Conflict, Conflict)
        .OnCardinalityMismatch(Conflict)
        .OnTransitionRejected(Conflict)
        .OnSuccess(GetBalance, Outcome.Applied, Outcome.Replay));
```

CanCancel receives OperationContext and the route ID and returns ValueTask&lt;bool&gt;.
Keep the binding's row and projection grants. Admission alone cannot authorize
the transaction or guarantee current membership at commit. A missing identity
returns 401 and failed admission returns 403. Registration requires a mapping
for every enum value. Unmapped rollback causes and execution faults propagate.
GetBalance receives the subject and cancellation token after commit. It must
enforce its own read policy. A failed projection cannot undo committed writes.
These direct host callbacks are outside canonical Process IR and Service API
export. AtomicProcessExecution now lives in Cohesive.Api.Execution.Services
so the HTTP adapter can use the result independently of a database provider.

### Inspectable atomic subject POST

Pass the prepared command itself for a fingerprinted Service operation.

```csharp
app.MapAtomicPost("/orders/{id}/cancel-remainder", cancel,
    operation: "orders/cancel", revision: "1", policy: "orders.cancel", admit: CanCancel,
    missing: Outcome.Missing, conflict: Outcome.Conflict, conflictCode: "NotCancellable",
    projection: "reservation-balance", read: GetBalance, statuses: [200, 404, 409],
    projected: [Outcome.Applied, Outcome.Replay]);
```

Read `endpoint.Metadata.GetRequiredMetadata<AtomicPostDocuments>()` from the route.
Use ServiceDefinitionDocuments.ValidateAndProject on Service and follow the
ServiceAtomicPostOperation.Process reference to Process.Reference. Serialize
each document with ExecutionDefinitionJsonSerializer. The service revision is
independent of the process revision. Include these documents explicitly in any
catalog. Registering a route alone does not publish them to an external server.

The prepared-command overload checks strict rejection and singleton cardinality
mismatch before decoding a completed result. For the declaration above, each
of these paths skips the named read.

| Process outcome | Earlier writes | HTTP behavior |
| --- | --- | --- |
| A strict `await process.Transition(...)` rejects | Roll back | 409 with `{"code":"NotCancellable"}` |
| A required singleton query has zero or multiple rows | Roll back | 409 with the same body |
| A handled `TryTransition` refusal returns `Outcome.Conflict` normally | Commit | 409 with the same body |
| A handled refusal returns `process.Fail(Outcome.Conflict)` | Roll back | `RequireResult()` throws `InvalidOperationException`. The host handles the fault. |

Use a strict transition when a refusal must undo earlier writes and produce
the configured 409. A failed terminal carries failure detail outside the
completed enum mapping. With default production Kestrel handling, that
exception produces an empty 500. Exception middleware may choose another response.

For projected outcomes the named read runs after commit and must return an
explicit declared status. Any other status raises a host error after commit.
The policy and read names identify host bindings. Their code and response
body schemas are outside the document.
