## Admit a business command

Use `InputValidator` for input shape and constraints. Check permission separately
(see `caller-authorization` in `Cohesive.Adapters.AspNet`). In the transition, use
`Requires` for a business precondition. For example, protect a note revision with

```csharp
t => t.Requires(new("allowed"), (note, input) => input.Text != "blocked", (note, input) => false)
      .Set(new("text"), note => note.Text, (note, input) => input.Text)
      .Return(new("result"), TransitionOutcomeDisposition.Applied, true)
```

Start with Text equal to "before". For "blocked" expect `TransitionDecisionKind.AdmissionRejected`
and the false rejection result. Keep the original state and version. For "after" expect
`TransitionDecisionKind.Applied` and true. Commit the candidate conditionally and read
back "after" with one version increment. Assert the decision and retained state independently.

Choose `TransitionOutcomeDisposition.NoChange` for an accepted action that should leave
state alone, such as an allowed repeat. See `machine-replay` for that choice, `assurance`
for offline testing and the Cohesive.Transitions README for a typed approval example.

## Default a missing value in a transition

When a booking moves to another vehicle, compare the next change against
the most recent assignment time. Before the first transfer, use the
original start of the booking.

```csharp
t.Requires((s, c) => c.At > (s.AssignedFrom ?? s.Start), (_, _) => false)
```

The transition lowers C# `??` to the portable `coalesce` function. It reads
the first operand once. Only a missing, absent or null value evaluates
the fallback. Zero, false and empty text are present values. Unknown and
failed reads do not select a default. Non-nullable value results also
require a concrete value. A conversion lambda on the present operand is
unsupported and fails during authoring.
