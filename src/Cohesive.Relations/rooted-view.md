## Build one document per root

Install `Cohesive.Adapters.Postgres` for maintenance. In `Cohesive.Relations`, declare a
`RootedRelation<T>` with a stable root identity, child ownership key and child identity.
Use `PostgresRootedView.For` to bind the roots, set page budgets, bind child tables with
`Table` and custom readers with `Bind`, then call `Open`. Run `InitializeAsync` and
`BackfillAsync` before reading published documents with `GetAsync`.

The default `ConcurrentReads: 1` runs one provider at a time. Ready `Table` lookups
share one PostgreSQL batch and count as one provider. For three independent `Bind`
readers, `ConcurrentReads: 4` lets them overlap that batch once their keys are known.
Only enable overlap if the callbacks can run together and never use the view connection.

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

## Apply a batch of changes

When several committed changes for one input are already available, pass both
images of every change to the view. For example, a Stop that moves A → B → C
requires both moves, even when the final source row already belongs to C.

```csharp
long roots = await view.ApplyBatchAsync<Stop>(
    [(atA, atB), (atB, atC), (null, inserted), (deleted, null)], ct);
```

The batch must be nonempty. Keep images immutable through completion. Each
pair must contain at least one image and passes the same admission checks as
a single change. The SDK takes the view gate once, preserves the union of
lookup keys for any active rebuild (including different owner fields), and
refreshes distinct live roots from current sources in bounded pages. The
return value counts affected roots, including requested root deletions.
An inverse lookup can match zero current roots. Page and provider row limits
still apply. Use small groups because the key set occupies memory and the
transaction holds the gate across all provider reads.

Use this for final-state views. Individual notifications can share a document
write and trigger execution. Preserve individual calls for per-event effects.
Do not discard arrivals while a batch is in flight. Submit them in a later
batch. Each call handles one source type and coalesces only within that call.

To store a checkpoint atomically, use
`await view.ApplyBatchInTransactionAsync<Stop>(transaction, changes, ct)`
on the view connection at read committed isolation. Advance only a contiguous
completed checkpoint, then commit. On error roll back the whole transaction,
rebind after a revision change and retry the unacknowledged deliveries. The
standalone overload manages its own transaction. Acknowledge only after commit.

For scalar change images the SDK binds the compiled projection once per
batch and route. The reader validates the complete image before selecting a
key. Scratch storage stays local to that call. Rebuilds with a different owner
path still inspect both original images for that path.

On a source-backed inverse edge directly under the root, the owner keys
already identify the candidate roots. The adapter reads those rows in chunks
of at most the root page size. Only IDs returned by that same SQL statement
participate in replacement. Missing owners count as zero matches and leave
prior documents intact until a root deletion or a rebuild removes them.
