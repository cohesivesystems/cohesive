# Atomic changes across mapped PostgreSQL rows

Use one PostgresPersistenceRegistration for existing, state-only entities. Prepare once at startup.
For transactional creation, repository binding and protected reads, use the `atomic-service` example.
This example moves units between distinct accounts using an adjustment transition with a signed Delta input.

```csharp
using Cohesive.Adapters.Postgres;
using Cohesive.Transitions.IR;

var adjust = storage.PrepareTransition(account, move);
var transferred = await storage.InTransactionAsync(async tx =>
{
    var debit = await adjust.ApplyAsync(tx, ctx, "scope", "a", new Delta(-2), new("debit"));
    if (debit is not { Kind: TransitionDecisionKind.Applied }) return false;

    var credit = await adjust.ApplyAsync(tx, ctx, "scope", "b", new Delta(2), new("credit"));
    if (credit is not { Kind: TransitionDecisionKind.Applied })
        throw new InvalidOperationException("Credit failed");
    return true;
});
```

ApplyAsync locks the current row by partition and ID. Missing returns null. Read result.Kind,
.State and .Outcome directly. A typed reader from storage.Query can share tx via ReadAsync(tx, input).
For a decision based on mutable fields, use the locked transition state, even if you queried earlier.
Run operations sequentially. Returning normally commits, including returning a rejection. Throw to
undo prior writes. For competing transfers use a consistent lock order or handle deadlock retries.

The host owns authorization, operation context, unique activation IDs and retry semantics.
The labels above are for a single invocation. IDs alone do not deduplicate requests.
History, receipts, outbox attachments and emitted interactions require a different binding.
For machine-bound retries see machine-replay.md in Cohesive.Transitions.
