## Build one document per root

Install `Cohesive.Adapters.Postgres` for maintenance. In `Cohesive.Relations`, declare a
`RootedRelation<T>` with a stable root identity, child ownership key and child identity.
Use `PostgresRootedView.For` to bind the roots, set page budgets, bind child tables with
`Table` and custom readers with `Bind`, then call `Open`. Run `InitializeAsync` and
`BackfillAsync` before reading published documents with `GetAsync`.

The [Load Search binding](https://github.com/cohesivesystems/cohesive/blob/main/eng/examples/load-search/LoadSearch.cs)
groups stops by load and looks up facilities. To add sequence ordering, first add an integer
`Sequence` to both the stop row and the projected item. In the collection mapping use

```csharp
child.Field(item => item.Sequence, stops, stop => stop.Sequence);
child.OrderBy(item => item.Sequence);
```

Mapping the field alone leaves children in ordinal identity order. For stops
`a:9, z:-1, x:-1` that gives `a, x, z`. Ordering by the mapped int or long sorts
ascending and breaks ties by ordinal identity, giving `x, z, a`.

After committing a move of x from load A to B, call `await view.ApplyAsync(oldStop, newStop)`
with both owner IDs in their respective images. Read both documents. A should retain z and a,
and B should gain x exactly once. See [publication and recovery](https://github.com/cohesivesystems/cohesive/blob/main/eng/examples/load-search/README.md#publication-and-recovery)
for interrupted builds and retries. For asynchronous row projections see `materialization`.
