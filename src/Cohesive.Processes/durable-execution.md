## Resume after a crash

Author the workflow with `Cohesive.Processes`. For Azure Durable Task install
`Cohesive.Adapters.DurableTask`. Check the exact compiled plan offline first.

```csharp
var result = DurableTaskProcessRealizationCompiler.CompileExecutable(compiledProcessPlan);
foreach (var diagnostic in result.Realization.Diagnostics)
    Console.Error.WriteLine($"{diagnostic.Code}: {diagnostic.Message}");
if (!result.IsSuccessful) return;
```

The executable profile supports bounded workflows including timers and bound requests.
Whole-definition atomicity fails planning. Monitoring an old Core task hub only reads history.
An accepted plan still needs a reachable Scheduler or emulator, configured client and worker,
and bindings for its operations.

For prepared services with finite repository transitions and queries, register
`AddCohesiveDurableTaskServices`, use `BindDurable` and call `MapServicesAsync` before host
startup. For requests or child bindings see the [standalone adapter](https://github.com/cohesivesystems/cohesive/blob/main/src/adapters/Cohesive.Adapters.DurableTask/README.md).
Restart a compatible worker on the same hub and follow the original instance ID.
Durable Task replays history. A lost reply can still cause activity redelivery, so reuse
stable operation keys and reconcile committed effects before retrying. Use the `processes`
guide when failure or cancellation requires a corrective action.
