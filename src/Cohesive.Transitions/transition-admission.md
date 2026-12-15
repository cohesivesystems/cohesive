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
