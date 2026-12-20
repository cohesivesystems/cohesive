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
Deliver one change at a time in source order. Use null for the absent image on insert
or delete. Supply immutable root records with value equality. The state retains them
and checks root replacements against the prior image. It does not retain traversal
tables, so callers are responsible for correct traversal images.

The reverse index includes missing forward targets and empty child sets. A stop move
refreshes both owners. Each affected root gets one bounded page read, including all
its children. A lookup change can
produce identical documents while changing which future updates reach them.
Always retain `Next`. Failed reads or expression errors leave the old state usable.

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
Source reads, validation, DTO materialization and comparison still cover the affected
page. Changed arrays still require linear space to hold the new snapshot.
