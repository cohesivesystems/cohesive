# Cohesive.Adapters.DurableTask

`Cohesive.Adapters.DurableTask` executes an explicitly bounded canonical Process profile on Azure Durable Task and
provides monitoring projections for current and migrated historical task hubs.

## Install

```bash
dotnet add package Cohesive.Adapters.DurableTask
```

## Check a Process realization

Use `Compile` to inspect the planning profile. Before deploying, use `CompileExecutable` on the exact
canonical plan. Inspect the diagnostics for unsupported requirements such as whole-definition atomicity.
This offline check requires no hub. Execution needs a configured client, worker, operation bindings
and a reachable Scheduler or emulator.

```csharp
var result = DurableTaskProcessRealizationCompiler.CompileExecutable(compiledProcessPlan);

if (!result.IsSuccessful)
{
    foreach (var diagnostic in result.Realization.Diagnostics)
        Console.Error.WriteLine($"{diagnostic.Code}: {diagnostic.Message}");

    return;
}

DurableTaskProcessRealizationPlan plan = result.Plan!;
```

The physical orchestration retains `CompiledProcessPlan` and `ProcessReferenceInterpreter` as semantic authority.
Durable Task owns scheduling, deterministic replay, activities, sub-orchestrations, timers, and provider history.

## Implemented profile

The executable slice covers Transition and Relation/query operations, bound Requests, durable after-origin domain
events, Choice, Match, bounded Fork/Join, AwaitMatch, Timer, Process-token Signals, child Processes, bounded
partitioning and recurrence, durable cuts, Return, and Fail.

The adapter also provides:

- Canonical start admission and exact replay.
- Safe Process status, trace, and explain projections.
- Separate authority-scoped retrieval of retained canonical input and terminal values.
- Lifecycle control across Continue-as-new.
- Current standalone-SDK monitoring repositories.
- A migration-only reader for hubs created by the retired Core adapter.
- Differential and Scheduler-emulator conformance coverage.

## Prepared service processes

`AddCohesiveDurableTaskServices(configureClient, configureWorker)` registers DI-owned native clients and
workers. Map the API with `BindDurable` and call `MapServicesAsync` before starting the host. Preparation
compiles and admits the exact process without starting execution; worker activation freezes the catalog.
The same provider supplies persistent start admission and independently authorized result polling through
`DurableTaskProcessExecutionRepository`. HTTP response behavior remains declared on the API pair.

This convenience profile supports repository transitions and queries in finite process graphs. Request,
child-process, event-publication and signal binding closures that require additional deployment evidence use
the standalone catalog APIs. Conflicting process revisions and competing query-host authorities fail at
preparation rather than selecting a host by registration order. Native resources are borrowed and remain
owned by the generic host. The local [fulfillment example](../../../eng/examples/aspire-first/FULFILLMENT.md)
qualifies worker replacement under State and Events authority, including lost acknowledgement after a stock commit.

### Bounded admission and polling over HTTP

For a prepared string echo process, let the scheduler own both the request identity and the terminal
value. This example uses the ASP.NET adapter and the Azure Managed Durable Task client and worker.
Supply the scheduler connection, trusted operation context, authorization, stable authority name,
process declaration and provenance from the host. The command body is a record with string Id and Text.

```csharp
builder.Services.AddCohesiveDurableTaskServices(
    client => client.UseDurableTaskScheduler(scheduler),
    worker => worker.UseDurableTaskScheduler(scheduler),
    maximumRetainedInstances: 1000);

var service = Service.Define(new("echo-service"), new("1"), provenance)
    .Operation("start").Run(process).ReturnAfterDurableAdmission()
    .Operation("result").ReadResultOf(process);
var responses = AcceptedProcessResponses.Receipt(location => location.ResultLocation)
    .IdentityConflict(409, "Conflict").InvalidRequest(400, "Invalid")
    .AtCapacity(503).QuotaPolicyMismatch(503).Pending(202).Missing(404)
    .ExecutionFailed(424, "Rejected").EngineFailed(500, "Failed")
    .InfrastructureError(500, "Unavailable");
var api = service.AcceptedApi<Command, string, string>(
    "start", "result", "/commands", "/results/{instanceId}", responses);
var prepared = service.PrepareProcess(process, _ => throw new InvalidOperationException("Echo needs no repository."));
var app = builder.Build();
var provider = app.Services.GetRequiredService<DurableTaskServiceProcessProvider>();
var runtime = provider.Bind(prepared, api.Declaration, authority, authorization);
app.MapServiceAcceptedProcess(api, runtime,
    (_, command) => AcceptedProcessIntent.FromRequestId(command.Id, ObservationValue.FromString(command.Text)),
    value => value.Value!.Value.GetRequiredString());
await app.RunAsync();
```

POST returns 202 with a result location. Poll that URL until GET changes from 202 to the terminal
response. Keep the request ID stable across retries. The same input replays the receipt and changed
input returns 409, including after worker replacement and at capacity. No second identity table,
dispatch loop or result cache is needed.

The worker enforces the positive limit per process definition and authority scope, counting completed
identities too. Omitting the limit selects unlimited retention. Configure every worker consistently.
A new identity over the limit produces QuotaExceeded. A different policy on a replacement worker
produces QuotaPolicyMismatch for a new identity. Use the standalone catalog for an explicit quota
increase. The two 503 mappings only translate these outcomes to HTTP. They do not set the limit.

## Important boundaries

The executable profile is narrower than the planning profile. Reply emission nodes, non-Process Signal targets,
activation-local Signal delivery, lifecycle Signal qualification, atomic-with-origin event publication, and complete
provider cleanup/recovery semantics remain unavailable and fail closed.

Scheduler custom status and history are physical evidence, not a replacement Process definition, continuation,
inbox, outbox, or semantic trace. Potentially sensitive input and terminal values are available only through the
separate trusted value repository and never enter generic monitoring records.

The migration reader does not fabricate canonical evidence that historical runs did not retain.

## Telemetry

The Process execution repository emits native .NET activities and metrics from
`Cohesive.Adapters.DurableTask.ProcessExecutionRepository`. Register the package-owned scopes directly with the
host's OpenTelemetry pipeline:

```csharp
tracing.AddSource(DurableTaskProcessExecutionRepositoryTelemetry.ActivitySourceName);
metrics.AddMeter(DurableTaskProcessExecutionRepositoryTelemetry.MeterName);
```

One repository query produces a parent query activity plus separate provider-read and Cohesive-projection children.
The `cohesive.durable_task.process_execution.query.duration` histogram exposes the same split through its bounded
`cohesive.durable_task.query.phase` dimension. Provider and returned item-count histograms help distinguish page size
from provider latency without exporting task hubs, continuation tokens, Process identities, definitions, or payloads.

This adapter scope is intentionally not part of `AddCohesiveInstrumentation`: applications opt into the providers
they actually use by registering their package constants.

## Observational read retry progress

`process.PointRead(entity, key, policy: ...)` remains a canonical Relation/Query node. A policy demanding
`ProcessReadProgress.Durable` is realized by orchestration history: each classified failed attempt is a retained
activity result, backoff is a durable timer, and every activity receives the original absolute deadline.
A worker restart replays completed results and timers without resetting the logical attempt budget. There is no
new retry store. No-policy reads preserve their existing activity path.

A queued activity checks the deadline before calling its host. Running reads use cooperative cancellation and
wait for host quiescence; worker shutdown propagates for scheduler redelivery. An unrecorded activity completion
may cause another physical read, so this does not promise exactly-once database access. Only explicitly selected
structured failures retry; exceptions are not classified automatically. Deadline exhaustion becomes a sanitized
`processes.read.deadlineExceeded` operation failure. Retained observations remain subject to existing history
payload protection and retention policies.

Tests simulate history replay after interruption, verify deadlines and attempt exhaustion, and exercise the
canonical interpreter and activity boundary. They do not establish live scheduler restart qualification.

## Continue

- [Internals](INTERNALS.md) contains monitoring, trusted value retrieval, planning, worker registration, execution,
  suspension, recovery, validation, and the full capability boundary.
- [Durable Task interpreter decision](../../../docs/decisions/durable-task-process-interpreter.md) records the
  accepted architecture.
- [`Cohesive.Processes`](../../Cohesive.Processes/README.md) owns canonical Process semantics.
- [`Cohesive.Storage`](../../Cohesive.Storage/README.md) provides the separate provider-neutral durable Process
  runtime and store port.
