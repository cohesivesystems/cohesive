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

## Propagate changes in memory

Given a compiled `RootedRelation<Document>` called `search`, use its existing joins and
collection mappings to maintain documents and a grouped report. Here each visible
load contributes once to its market, regardless of how many stops it has.

```csharp
var state = search.Differentiate<Load>(
    new RootedPageLimits(Roots: 1, SourceRows: 500, Dependencies: 1000),
    where: Expr.Gt(Expr.Field("Amount"), Expr.Const(0)),
    groupBy: Expr.Field("Market"),
    sum: Expr.Field("Amount"));

foreach (var load in openingLoads)
    state = (await state.ApplyAsync(null, load, sources)).Next;

// Update the stop source first. Both images are needed if its owner changed.
var update = await state.ApplyAsync(oldStop, newStop, sources);
state = update.Next;
```

Bind `sources` using `RootedPageSources` over one consistent post-change snapshot.
Deliver every change once in source order. Use null for the absent image on insert
or delete. Supply immutable root records with value equality. The interpreter
checks the old root against its retained record and traversal before images against
the admitted fields. A missing change can leave retained inputs stale even when
another edit refreshes the same root. Reinitialize from a consistent snapshot if
there is a gap in the feed.

### Which changes need a read?

The initial insert acquires each root's complete reachable inputs. Each snapshot
retains the admitted rows and requested keys per root, including missing targets
and empty child sets. Later edits update those inputs before evaluating downstream
lookups. The same `ApplyAsync` API handles all of these cases.

- Renaming a carrier updates every referencing load from the supplied images.
- A stop move removes it from the old owner and inserts it at the new owner.
  Neither owner needs a stop read. Newly referenced facilities may need a read.
- If two stops reference East and one switches to West, the reader gets only
  West. Once the last reference to East disappears, the snapshot drops East.
  Reattaching it fetches its current value.

Keep all readers bound even when no keys are missing. Source and execution limits
apply to the combined rows. A reader returning a retained or unrequested key fails
the update. Always retain `Next`, including after a change that leaves the document
unchanged. Failed reads or expression errors leave the old state usable.

Selectors use observation field names on the projected DTO, including JSON aliases.
The optional filter runs before grouping. A string group key enables `Count` and
an optional integral contribution adds `Sum`. Each update retracts old contributions
and adds new ones, checking the final Int64 total and removing empty groups.
`update.Documents` and `update.Groups` are net `ObservationChange` edits on the
respective maps. For example, applying the group edit to
`ObservationValue.FromObject(previous.Groups)` reproduces
`ObservationValue.FromObject(update.Next.Groups)`.

This interpreter uses the rooted page contract with one distinct type per traversal.
It keeps state in memory and makes no changes to PostgreSQL publication or recovery.

### Child collection changes

When the child DTO exposes the collection identity through the identity mapping,
the SDK derives the key field from the relation. For example, moving stop B from
rank 2 to rank 0 in [A, B] emits one edit for B. Its original position is 1,
its final position is 0, and its nested record edit sets Rank to 0. A keeps its
stored fields. Inserting or removing B leaves From or To null respectively.
A move between visible owners removes B from one collection and inserts it in the other.

```csharp
if (update.Documents is ObservationChange.Record documents
    && documents.Fields.TryGetValue("load-1", out var document)
    && document is ObservationChange.Record load
    && load.Fields.TryGetValue("Stops", out var change)
    && change is ObservationChange.Collection stops)
{
    foreach (var edit in stops.Edits)
        Console.WriteLine($"{edit.Key} {edit.From} -> {edit.To} {edit.Change}");
}
```

The positions are simultaneous. Apply the whole edit with
`ObservationValue.Changes.Apply` against its original snapshot. An identity omitted
from the projection leaves the array on replacement semantics. For standalone arrays
use `ObservationChange.DiffCollection(before, after, "StopId")` with a unique string
field. Ordinary observation differences and composition still use array replacement.

On independent left traversals, the interpreter can reuse a direct child's canonical
projection when its admitted row is unchanged. `update.ReusedChildProjections`
counts these hits. The previous order is retained for surviving keys at the same
rank. New or reranked keys are sorted and merged using ordinal identity for ties.
Children with further lookups require fresh projection because the lookup result
can change independently. The cache uses memory proportional to retained rows.
Only new lookup keys require provider calls. The general path validates, materializes
and compares the affected page. Changed arrays still require
linear space to hold the new snapshot. Shared targets can occupy space in
multiple root snapshots.

### Indexed child edits

For a direct child with a projected source identity, a rank change looks up the
previous child by key and binary-searches the old and new positions. An insertion
or deletion changes one side of the collection. An owner move updates each
reachable side independently. The interpreter still checks the old image, reader
bindings, row limits and changed values. Filters and aggregates see the updated
document even if the previous version was hidden.

This path requires independent child mappings, a directly constructed parent
and child DTO, and unconstrained scalar child fields of supported types
(string, int, long or bool). Child lookups, computed constructors, changes of
identity within an owner and unsupported shapes use general projection. The
interpreter shares untouched child records across snapshots. Copying array slots
still takes space proportional to collection size.

### Parent-only lookup edits

Renaming an existing carrier in the Load Search example changes a parent string
field. When the compiler proves the children are independent, the in-memory
interpreter can apply the edit to each affected document without walking its
stops. Filters and groups still see the updated name. A later stop change
uses the renamed carrier, and the old snapshot remains available.

This path requires an unchanged lookup identity, a terminal forward relationship,
a verified direct DTO constructor and unconstrained mapped text fields with
non-null new values. Inserts, deletes, custom construction, detailed evaluation
telemetry and unsupported shapes use the general path. The retained snapshot
still grows with the number of children. The rename cost scales with the number
of affected parents.
