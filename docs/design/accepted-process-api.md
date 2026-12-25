# Accepted process execution and linked results

An accepted endpoint promises **admission under its declared lifetime**, not completion. The service declares that lifetime;
HTTP response timing cannot turn host-owned execution into durable execution. A second service operation reads
the original retained process result under independent authorization.

## Declare, attach, bind

Given a typed `process` declaration, author both service operations using the existing service builder:

```csharp
var service = Service.Define(new("orders"), new("1"), provenance)
    .Operation("fulfill").Require(new("orders.fulfill"))
        .Run(process).ReturnAfterDurableAdmission()
    .Operation("fulfillment-result").Require(new("orders.results.read"))
        .ReadResultOf(process);

var api = service.AcceptedApi<FulfillCommand, FulfillmentResult>(
    startOperationId: "fulfill",
    resultOperationId: "fulfillment-result",
    startRoute: "/orders/fulfillment",
    resultRoute: "/orders/fulfillment/{instanceId}");
```

`api.Start` is a typed command returning `ServiceProcessReceipt`; `api.Result` is the typed terminal view.
`api.Result.Operation.ResultOf` points to the start endpoint ID. The relationship survives `WithHttp`,
API combination and OpenAPI emission (`x-cohesive-result-of`). The paired contract validates that both
operations refer to the same exact process definition/revision/fingerprint. Their authorization requirements
remain separate. Its service may contain other operations; the runtime must bind **all** of them.

Native execution stays explicit:

```csharp
var runtime = new ServiceRuntime(api.Declaration,
    [new ServiceProcessBinding("fulfill", plan, authority, durableStart),
     new ServiceProcessResultBinding("fulfillment-result", plan, authority, retainedValues)],
    authorization);

var model = new ServiceApiBindingsBuilder()
    .Implement(api, implementation => implementation.Bind(
        pair => pair,
        runtime,
        bind: (_, command) => (
            new(command.CommandId),
            new(command.IdempotencyKey),
            new(new(command.InstanceId), new(command.AttemptId)),
            ObservationValue.FromObject(command.Input)),
        project: value => DecodeFulfillmentResult(value),
        authorizationPolicyResolver: (_, requirement) => requirement.Id))
    .Build(builder.Services, persistence);

app.MapServices(model);
```

This host-attachment sketch assumes a prepared `plan`, qualified `durableStart` dispatcher, protected
`retainedValues` repository, application authorization, and a pure result decoder. They are dependencies,
not services this API silently creates. Existing durable storage/scheduler adapters own receipt retention,
activation and recovery. The API layer neither compiles a process per request nor launches background tasks.
`ApiModel` and the linked pair implement `IApiDeclaration`, so registration reads their own definition.
The three-argument `Implement(catalog, definition, configure)` remains for a plain catalog whose contract is
owned separately; it is not required here.
The same API can be included in a larger `ApiDefinition.Combine` and implemented alongside entity/query
endpoints. Instance-owned API catalogs use `Endpoints.AcceptedProcess<TRequest, TResult>(service, ...)` to declare and atomically register both endpoints. Standalone `service.AcceptedApi(...)` remains available; `Endpoints.Include(pair.Definition)` composes an already-declared pair. The pair binding
checks both original operations belong to the contributed definition. Separately declared services remain supported.
`MapServiceAcceptedProcess` is available for hosts that use native route registration directly.

For an existing runtime, the example assumes the host registers ASP.NET policies named
`orders.fulfill` and `orders.results.read`. Map each requirement to the appropriate native name for
your host. The builder resolves both operations during `Implement` and reports
`services.api.authorizationPolicyMissing` for absent or blank mappings. Direct route registration
checks both operations before adding either route. When the host opts into `AddCohesiveAuthorization`,
direct registration uses same-named policies unless an explicit resolver overrides them.
The existing-runtime builder still needs a resolver at `Implement` time, before the host is built.
Policy names are captured once. ASP.NET still
looks up and enforces those policies at request time. Runtime admission and read checks remain
independent. With `BindHosted` or `BindDurable`, omitting an explicit resolver keeps the generated
operation-scoped policies backed by invocation authorization.

## Location receipt and client polling

Choose the location preset for an admission-only POST with a JSON string receipt. It declares the
same outcome mappings for HTTP and OpenAPI. It leaves the native receipt contract available through
the original two-type-argument overload.

```csharp
var api = service.AcceptedApi<FulfillCommand, FulfillmentResult, string>(
    "fulfill", "fulfillment-result", "/orders/fulfillment", "/orders/fulfillment/{instanceId}",
    AcceptedProcessResponses.Location());
```

The preset returns an empty 503 on admission capacity or quota policy failure and empty 202 or
404 for pending or missing results. Its JSON string errors are 400 Invalid, 409 Conflict, 424 Rejected,
500 Failed and 503 Offline. Use explicit mappings for bounded waits because a combined POST must
agree on the body type of each status.

```csharp
using var admission = await client.PostAsJsonAsync("/orders/fulfillment", command, cancellationToken);
admission.EnsureSuccessStatusCode();
var path = admission.Headers.Location?.OriginalString ?? throw new InvalidOperationException("Missing result path.");
using var reply = await AcceptedProcessClient.PollAsync(client, path, TimeSpan.FromSeconds(30), cancellationToken);
reply.EnsureSuccessStatusCode();
var result = await reply.Content.ReadFromJsonAsync<FulfillmentResult>(cancellationToken);
```

Configure the client's base address, credentials and redirect policy. Polling accepts a local path
and repeats GET only on 202. It respects a positive Retry-After or waits one second. The first other
response, including an error, belongs to the caller. The polling deadline covers requests through
terminal headers. Canceling the wait leaves the admitted execution running.

## Observable protocol

For a command with instance `order-42`:

1. POST admits the exact process through the native dispatcher. A new or replayed admission returns HTTP 202,
   a receipt containing the native `ProcessStartResult`, and `Location: /orders/fulfillment/b3JkZXItNDI`.
   The receipt repeats that local URL as `resultLocation`; it includes no process input or protected trace.
2. GET of that URL invokes only the protected result reader. Pending returns 202 with the existing
   `services.process.inProgress` problem. Completed returns the declared terminal view with HTTP 200.
3. A denied read returns 403 before storage access; missing or differently pinned execution returns 404.
   Retained unsuccessful execution uses the existing process-result failure classification (for example 422);
   missing terminal evidence returns 500. A 202 receipt does not imply those failures cannot happen.
4. A rejected start conflict retains its native conflict body and does not emit Location. Lost responses or
   cancellation can leave admission ambiguous. The adapter does not retry; callers retain the exact command,
   idempotency, continuation and input across a deliberate retry. Receipt replay is not process re-execution.

Start receipts and terminal results have different declared schemas. Pending polling is an API problem,
not a second admission receipt. Hosts may use ordinary API/OpenAPI tooling to inspect all alternatives.
The local polling route has exactly one `{instanceId}` parameter; instance IDs use reversible UTF-8/base64url tokens and PathBase is
preserved. This avoids routing ambiguity for IDs containing slashes or literal percent escapes; clients follow
the receipt URL rather than constructing it. Malformed tokens fail before protected reads. The URL conveys no authority and never embeds a credential.

## Evidence and limits

`ServiceAcceptedProcessTests` exercises actual HTTP routing, unified model registration, accepted/replayed
native receipts, conflicting retry input, pending/completed/failed/missing results, independent read denial,
lost response after native receipt commit, exact runtime selection, invalid result routes and OpenAPI linkage.
The tests use the existing in-memory native admission reference adapter and controlled retained values;
they prove composition and protocol behavior, **not crash durability or production worker readiness**.
Existing service/runtime/provider suites retain responsibility for durable storage and activation guarantees.

The running Aspire-first fulfillment demo uses Host lifetime: one bounded generic-host worker over native
in-memory admission and checkpoint execution. OrderApi colocates the service policy and linked start/result contract; generated dependencies follow the selected process.
It survives request disconnects but loses execution history on host exit. PostgreSQL entity receipts have their
own lifetime. No external scheduler, cloud resource or deployment is activated by this change.
SSE, SignalR, callbacks, cancellation APIs and event-authoritative state are separate capabilities.

## Response timing versus execution lifetime

The service admits work using `ReturnAfterAdmission(ProcessExecutionLifetime.Host)` or
`ReturnAfterDurableAdmission()`. `ServiceProcessBinding` checks the provider lifetime against that declaration.
Invocation-local `ExecuteEphemerally(timeout)` remains a separate terminal-only execution profile, whose
deadline requests cancellation; it cannot silently promise background continuation.

The linked API independently selects `ServiceProcessResponse.Acknowledge` (default) or
`ServiceProcessResponse.WaitForResult(maximumWait)`. Waiting adds the result endpoint's terminal alternatives
to the start API, while preserving the primary receipt contract and 202 fallback. Location is present after
successful admission even if result reading fails or returns a terminal value. Result authorization is performed
independently before waiting/disclosure. Expiration returns the original receipt; disconnect only cancels the
HTTP wait. The process is never redispatched by polling or a wait timeout.

`BindHosted` records complete offline API coverage and prepares execution only during model Build. It delegates
to the shared native process runtime, not a second orchestration interpretation. Retention is bounded by instance
count, includes completed instances, and never evicts retry evidence implicitly. One sequential worker runs
finite supported graphs; there is no timer driver, retry loop, distributed coordination or recovery after exit.
Tests hold a native query open to prove admission precedes completion, caller cancellation is detached,
waiting expires without cancelling work, replay does not execute twice, and a new worker has no old results.
The actual PostgreSQL demo HTTP test follows the linked receipt to the committed fulfillment result.

## Colocated and separate authoring

`Endpoints.Process(process).Accepted<TRequest>(...)` constructs the same canonical service document as
`Service.Define(...).AcceptedApi<TRequest,TResult>(...)`. Its configure callback uses the existing service
builder, with generated dependencies already attached. Explicit service identity/revision remain durable
contracts rather than inferred CLR names. The typed pair retains the process recipe so `BindHosted` need not
repeat service/process arguments. It never constructs an executor during authoring.

Separately declared services remain supported for reusable contracts and independent composition.
`ServiceApiBindingsBuilder` and its prepared `ServiceApiBindings` live in the ASP.NET adapter; these are
route implementation/preparation objects, not a second semantic service model.

## Durable admission capacity and HTTP projections

Set `maximumRetainedInstances` on the worker's `DurableTaskSequentialProcessPlanCatalog`. The first admission pins the policy for its authority, tenant and process definition in a durable entity. Every admission checks that policy, including unlimited admissions and replays. A worker with an unexpected limit returns the typed admission disposition `QuotaPolicyMismatch` (HTTP 503) before claiming an identity. Scopes are discovered on first use. To raise a finite limit in place, deploy the new maximum together with `raiseQuotaFrom: oldMaximum`. The entity compares the old limit before applying the increase and preserves the count and all replay rights. During a rolling deployment, the first raising worker to touch a scope changes its policy immediately. Old workers then return 503 for submissions and replays in that scope. Drain old admission workers before enabling the raise if clients require uninterrupted admission. A decrease or change between finite and unlimited retention requires a separate migration. Initialize a fresh scope for this prerelease.

The quota counts distinct retained identities per authority, tenant and process definition. Completion and failure preserve replay rights, so neither releases a slot. At capacity, a replay returns its original receipt, a conflicting payload returns 409, and a new identity returns 503. All starts consult the scope policy entity. Metered starts also serialize on that entity to atomically commit the count and scheduling action. This bounds retained identities, with no throughput or eviction guarantee. The [fulfillment pilot](https://github.com/cohesivesystems/cohesive-evals/pull/56) records the unmetered HTTP latency comparison, SDK revisions, trial order and raw samples.

Use `AcceptedProcessResponses.Receipt(link => ...)` to declare a typed public receipt and chain HTTP mappings. An unsuccessful canonical execution defaults to HTTP 422. A verified engine failure defaults to 500. Use `ExecutionFailed(status, body)` for canonical outcomes and `EngineFailed(status, body)` for verified engine failures. To expose a uniformly bodyless admission 503, declare both `AtCapacity(503)` and `QuotaPolicyMismatch(503)`. Each HTTP status on an accepted-process route must have one declared body type. An empty response counts as its own type. Route construction reports conflicting alternatives, including result reads that a bounded-wait POST can return. Use `ResultFailures(500, engineFailed: ..., infrastructureError: ...)` for two distinguishable public errors with a shared status and schema. To give them independent statuses, use `EngineFailed` and `InfrastructureError` separately. On a bounded-wait POST, shared admission and read rejection kinds use the polling problem type by default. Explicit admission mappings take precedence and are checked against the combined POST contract. Missing terminal evidence retains its infrastructure classification. Routing, OpenAPI and mock clients consume the declared contract.
