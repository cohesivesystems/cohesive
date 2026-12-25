# Machine-bound transitions and retries

## Creation

The `CreatesFrom` initializer must match the machine's initial state. Move
through a guarded edge or use `PreserveMachineState()` to stay there.

```csharp
var accept = orders.Transition<NewOrder, bool>(new("orders/accept"), new("1"), t => t
    .CreatesFrom(new("initialize"), input => new Order(input.Id, OrderStatus.Draft, input.Quantity))
    .Move(lifecycle.Submit, (_, _) => false)
    .Return(true));
```

Only the accepted candidate is inserted at version zero under an absence
check. Initializing directly in a noninitial state fails before admission
with `transitions.execution.machine.initialStateRequired`. Missing or
ambiguous matches still fail classification. An insert conflict alone
cannot prove a replay.

## Retries

Use Cohesive.Transitions.IR for TransitionDecisionKind and TransitionOutcomeDisposition.
A successful branch must cover its machine effect. For an action that can repeat, declare
both the ordinary edge and a self-edge on the same action. Guard repeats using stored state
that proves the operation previously succeeded. A terminal status alone may be ambiguous.

```csharp
var confirm = machine.Action("confirm");
confirm.Edge().From(pending).To(confirmed);
confirm.Edge("repeat").From(confirmed).To(confirmed);
```

Inside a Choose branch for a proven repeat, use the same action and an explicit disposition.

```csharp
replay => replay.Move(confirm, (_, _) => "Rejected")
    .Return(new("unchanged"), TransitionOutcomeDisposition.NoChange, "Confirmed")
```

NoChange alone does not declare machine coverage. For a whole transition that never moves
the machine, use PreserveMachineState(). Compile before serving and inspect validation
diagnostics, including transitions.compilation.machine.coverage.

A successful outcome can accompany Applied or NoChange. Check Kind before triggering
follow-up writes. With string-encoded enum outcomes use the matching System.Text.Json
converter on the enum, e.g. [JsonConverter(typeof(JsonStringEnumConverter<Result>))].
Test both initial and repeated calls including a round trip through the actual adapter.
