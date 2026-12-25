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

## Project a record or initialize a DTO

For a simple collection, capture the child binding and put its projection
directly in a result constructor or initializer.

```csharp
var jobs = RelationQuery.Expression().Rooted<Job>(j => j.Id);
var parts = jobs.Children<Part>(p => p.JobId);
var notes = parts.Children<Note>(n => n.PartId);
var plan = jobs.Project(j => new Summary(j.Id,
    parts.Select(p => new Item(p.Id)),
    notes.Select(n => new Item(n.Id)))).BuildRelation(new("Notes"));
```

`Select` is an expression marker. Use a local binding and pass the lambda directly.
It groups and sorts by the source identity even when the result renames or omits
it. Both `Select` and `ProjectMany` use the source shape's declared string identity,
falling back to a unique `Id` or `id` only when there is no declared identity.
If inference fails or the collection needs a different grouping key, use
`parts.Select(p => p.Code, p => new Item(p.Code))`. An explicit collection key
does not change the provider's source identity or lookup requirements.

Declare a collection once in a helper, then call it on each view's own branch.
For example, a shipping summary and an invoice can share line ordering and the
fallback when a product is missing.

```csharp
static RootedCollection<Entry> Entries(RootedBranch<Order> orders)
{
    var lines = orders.Children<Line>(l => l.Owner);
    var product = lines.Optional<Product>(l => l.Product);
    return lines.ProjectMany(l => new Entry(l.Id, l.Rank, product.Row.Name ?? l.Product))
        .OrderBy(i => i.Rank);
}

var orders = RelationQuery.Expression().Rooted<Order>(o => o.Id);
var rows = Entries(orders);
var report = orders.Project(o => new Report { OrderId = o.Id, Rows = rows.Items })
    .BuildRelation(new("Report"));

var other = RelationQuery.Expression().Rooted<Order>(o => o.Id);
var items = Entries(other);
var summary = other.Project(o => new Summary(o.Id, items.Items)).BuildRelation(new("Summary"));
```

Use a direct string property as the grouping key. Assign it directly to reuse
the identity slot. Capture local bindings and collection fragments before calling
`Project`. The expression markers `.Row` and `.Items` are valid only inside
projection expressions. A missing optional row yields null in a field read.
`??` preserves empty strings. A collection belongs to its branch and can appear
only on the root result. Each fragment maps one level of child objects, including
children reached through multiple traversals. The compiler validates constructor
and initializer assignments and lowers the fields to the same portable assembly
as `Field` and `Collection`. No projection delegate runs on each document.

## Check relationship paths without a database

Copy [preview.sh](../../eng/examples/rooted-preview/preview.sh) to your project directory.
The script uses a temporary .NET 10 project with local build outputs and no package downloads.
The default runner rebuilds the project with `--no-restore -p:CopyLocalLockFileAssemblies=true`
so checks can reference driver packages even for class libraries. For a custom output directory,
build with that property yourself and pass the directory as the first argument to skip the rebuild.

After `dotnet build`, run your own top-level C# checks without creating a project.
Use `sh preview.sh < /tmp/check.cs` or a here-document. It references the current
build and imports Cohesive.Relations.Authoring. Rebuild after editing.

```sh
sh preview.sh <<'CS'
Console.WriteLine(typeof(RootedSamples).Name);
// Supply sample rows and assert against your public plan here.
CS
```

### Reuse declarations and select effective versions

A fragment declares bindings on the receiving relation at build time. Each
view supplies its own filtered collection and context. The fragment can
return a binding, a tuple of bindings or a projection fragment.

```csharp
static RootedBinding<Basket, Offer> Offers(
    RootedChildren<Basket, Line> lines, RootedBinding<Basket, Basket> baskets) =>
    lines.Optional<Offer>()
        .On(baskets, b => b.Region, o => o.Region)
        .On(lines, l => l.Sku, o => o.Sku);

var lines = baskets.Children<Line>(l => l.BasketId).Where(l => !l.Hidden);
var offer = lines.Include(baskets.Root, Offers);
var price = lines.Optional<Price>()
    .On(l => l.Sku, p => p.Sku)
    .AsOf(l => l.OrderedAt, p => p.EffectiveFrom);
// Use price.Row.Amount ?? offer.Row.Amount inside lines.Select(...).
```

Use one or two direct text keys from a direct child and a nullable or
required Int64 instant in the same units as the required Int64 start.
Each partition must have a unique start for every version. The greatest
start at or before the instant wins. A null key, null instant or missing
predecessor preserves the child with an absent match. Preview with the
current timeline, then inspect each lookup's AsOf and EffectiveFrom.
AffectedRoots checks each change image from its start up to the next
strictly later current start, excluding that endpoint.

Register the child and history with PostgreSQL Input<T>(name). Index
history uniquely on the partition columns followed by start, and the
child on partition, instant and owner. The reader batches distinct
partition/instant pairs and limits selected winners. Historical rows
examined inside PostgreSQL do not consume the source budget. Each
distinct root/partition/instant request consumes dependency capacity.
Reverse paging queries current visible children and existing roots
directly. Deliver both images of a move and all child changes.
External readers and nested child histories are unsupported.

### Follow a relationship through a page

* **Two keys.** Chain two `.On(binding, parentKey, targetKey)` calls on
  `Optional<T>()` to request exact ordered pairs. Use the resolved optional
  bindings when both rows must exist. A foreign key on the root can still
  have a value when its target is missing. Start at `lines.Optional<T>()` to infer
  child correlation or end a branch lookup with `.For(lines)`. For a nullable
  string, `price.Row.Label ?? product.Row.Label` keeps an empty label.
* **Multiple paths.** Register a physical type once with `Input<T>`. Follow
  each path from its own parent with `Optional<T>(...)`. For paths sharing a
  lookup key, acquisition combines distinct requested keys. The source row
  limit applies to the matching rows across that union. Two children sharing
  one target still produce two children. `Select` uses child identity for
  default ordering and as a tie-breaker after `OrderBy`.
* **Changes.** A missing optional target still has a lookup when its key was
  requested. A later insert can therefore reach the root. A downstream pair
  that requires the missing row is requested only once both parents resolve.
  Inspect `page.Lookups` by root and source. Use `page.AffectedRoots(old, next)`
  to check both sides of a move. A remaining path can still reach a root
  after another path is removed. Preview shows logical requests. Count
  physical queries separately with an instrumented provider.

## Verify a compiled relation offline

### Share samples across plans

For a small offline example, add the rows you care about and call
`.EmptyRemaining()` to supply empty tables for every other input in each plan.
Pass just roots and samples. No connection or manual limits are needed.

```csharp
var samples = new RootedSamples().Add(stores).Add(lines).EmptyRemaining();
var full = await receipts.PreviewAsync(baskets, samples);
var shortList = await directory.PreviewAsync(baskets, samples);
```

Finish registration before previewing. Each plan selects its own tables.
Empty tables still record missing lookups, so you can test later inserts.
Omit `.EmptyRemaining()` to catch forgotten inputs and use `.Add<Price>()`
for a single empty table. Duplicate registrations fail. Unused tables
produce no lookups. `RootedSamples.Strict()` rejects unused tables.

Preview sizes the root budget to the page and estimates row and dependency
budgets from the sample size, capped at 100,000 each. For large fan-outs or
boundary tests pass explicit `RootedPageLimits` as the third argument.
`SourceRows` limits matching physical rows per table. `ExecutionRows` bounds
each derived path and query execution. Two baskets referencing one store
consume one Store read row and two path rows. An optional miss consumes
one path row and no physical row.

Use `PreviewAsync` on the same relation you pass to `Open`. It runs derived
acquisition (including filters and composite joins), child correlation and
projection against immutable sample rows. Each `Add<T>` registers a whole
table. Call it once per physical row type. Pass all rows together with
`.Add(first, second)` or `.Add(rows.ToArray())`. Repeating `Add` for the same
type throws, even after an empty registration. Use `.Add<Product>()` only
when that table is empty. No connection is needed.

```csharp
using Cohesive.Relations.Authoring;

var baskets = RelationQuery.Expression().Rooted<Basket>(b => b.Id);
var lines = baskets.Children<Line>(l => l.BasketId);
var price = lines.Optional<Price>()
    .On(baskets.Root, b => b.Region, p => p.Region)
    .On(lines, l => l.Sku, p => p.Sku);
var plan = baskets.Project(b => new Receipt(b.Id,
    lines.Select(l => new Entry(l.Id, price.Row.Amount))))
    .BuildRelation(new("Receipts"));

var west = new Price("west", "p", "5");
var east = west with { Region = "east" };
var samples = new RootedSamples()
    .Add(new Line("1", "a", "p"), new Line("2", "b", "p"))
    .Add(west);
var page = await plan.PreviewAsync(
    new[] { new Basket("a", "west"), new Basket("b", "east") },
    samples, new RootedPageLimits(2, 100, 1000));

var missing = page.Rows.Single(r => r.Id == "b").Items.Single().Amount; // null
var requests = page.Lookups.Where(l => l.Source == typeof(Price)); // both pairs
var insert = page.AffectedRoots(null, east); // ["b"]
var move = page.AffectedRoots(west, east);   // ["a", "b"]

record Basket(string Id, string Region);
record Line(string Id, string BasketId, string Sku);
record Price(string Region, string Sku, string Amount);
record Entry(string Id, string? Amount);
record Receipt(string Id, IReadOnlyList<Entry> Items);
```

Each lookup contains a root ID, source type and ordered key fields. The second
field is null for a single key. Change matching covers only registered inputs
on this page, including missing targets. Verify physical provider bindings,
SQL limits, database indexes and transaction behavior separately.

### Filter children and check changes

Use `Children(...).Where(...)` with a direct Boolean property or its negation.
Declare one filter per child source. Excluded children do not count toward
the source row limit or drive downstream lookups. The parent remains visible.

Call `PreviewAsync` directly on the compiled plan. Skip view construction and
database setup. Each lookup exposes `Root`, `Source`, `Key.First` and `Key.Second`.
`AffectedRoots(before, after)` returns a sorted `string[]` for this page.
Use `.Length` or `.Any()` to check for matches.
You can send the same lookup change to several previews. A shared preview
returns an empty array when the plan does not use that input type, even
if its table was never registered. Strict previews reject unrelated inputs.
Required tables still need registration at preview time unless you opt into
`EmptyRemaining()`. Supply at least one change image. Root rows are outside
this lookup API and are rejected.

This standalone example sets a one-row source limit. Only the visible line
requests a product, even though both lines reference the same SKU.

```csharp
using Cohesive.Relations.Authoring;

var carts = RelationQuery.Expression().Rooted<Cart>(c => c.Id);
var lines = carts.Children<Line>(l => l.CartId).Where(l => !l.Hidden);
var product = lines.Optional<Product>(l => l.Sku);
var plan = carts.Project(c => new Receipt(c.Id,
    lines.Select(l => new CartItem(l.Id, product.Row.Name)))).BuildRelation(new("CartPreview"));

var visible = new Line("1", "a", "p", false);
var hidden = visible with { CartId = "b", Hidden = true };
var samples = new RootedSamples()
    .Add(visible, hidden with { Id = "2" })
    .Add(new Product("p", "Pen"));
var page = await plan.PreviewAsync(new[] { new Cart("a"), new Cart("b") }, samples, new(2, 1, 32));

if (page.Rows.Single(r => r.Id == "a").Items.Single().Name != "Pen" ||
    page.Rows.Single(r => r.Id == "b").Items.Any() ||
    page.Lookups.Any(l => l.Root == "b" && l.Source == typeof(Product)) ||
    !page.AffectedRoots(visible, hidden).SequenceEqual(["a"]) ||
    !page.AffectedRoots(hidden, visible).SequenceEqual(["a"]) ||
    page.AffectedRoots(hidden, hidden with { CartId = "a" }).Length != 0)
    throw new Exception("Unexpected filtered page or change routing.");

record Cart(string Id);
record Line(string Id, string CartId, string Sku, bool Hidden);
record Product(string Id, string Name);
record CartItem(string Id, string? Name);
record Receipt(string Id, IReadOnlyList<CartItem> Items);
```

Test provider bindings separately. If opening a PostgreSQL view with an
operator data source, set both `Pooling=false` and `Enlist=false`.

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

### Optional expiration on a history lookup

```csharp
var price = lines.Optional<Price>().On(l => l.Sku, p => p.Sku)
    .AsOf(l => l.OrderedAt, p => p.EffectiveFrom, p => p.ExpiresAt);
```

The optional third selector names an exclusive end (long or nullable long).
Choose the latest start at or before the lookup time first. A null end is
open. At or after a finite end the lookup is missing, even if an older
version was open. The next start always supersedes the previous version.

Preview and PostgreSQL apply the same rule. For a correction at a fixed
partition and start, supply both images so the SDK refreshes the union of
their windows up to the next start. Inserts, deletes and moves can change
which predecessor wins even in a gap, so they include gaps up to the next
start on each affected timeline.

## AsOf owner refresh and compiled plan inspection

A visible child looks up the latest start at or before its instant, within
the partition selected by On. A missing key or time skips the lookup.
Check expiration after choosing the version. An expired winner leaves a
gap, even if an earlier version was open.

* Same partition and start in both images, including a rename. Refresh
  the union of the old and new validity windows. The later expiration
  wins. Either null end leaves the window open until the next start.
* Insert, delete, or change of partition or start. Include the gap after
  expiration because adding or removing a start can change the winning
  predecessor. Check each supplied image on its own timeline.

In both cases the start is inclusive. The next start in current history
and any applicable expiration are exclusive. Refresh each matching root
once even if a higher-priority value hides the change.

For example, a price starts at 100, expires at 120 and has a successor at
150. A rename affects [100, 120). Extending the end to 130 affects
[100, 130). Deleting the original version affects [100, 150).

Inspect the compiled relation without opening a store or supplying rows.

```csharp
foreach (var lookup in relation.InspectAsOf())
    Console.WriteLine(lookup.Describe());
```

Use PreviewAsync and AffectedRoots with sample rows to get concrete root IDs.

### Computed document properties

A nested result can derive a property from mapped values directly.
For example, a receipt can expose `public int LineCount => Items.Count;`.
No annotation or second mapping is needed. A computed collection such
as a per-category summary works the same way. JSON serialization includes
the getter in the PostgreSQL document body.

For newly inferred result types, the convention treats a concrete,
handwritten getter without a setter as computed unless its name matches
a constructor parameter (ignoring case) or it has `[JsonInclude]`.
Auto-properties, init-only properties and properties with private setters
remain mapped. Use `[JsonInclude]` to retain a getter backed by custom
storage without a matching constructor parameter. Existing registered
shapes and ordinary input inference retain their contracts.
`[Cohesive.Model.ShapeIgnore]` still explicitly excludes a property from
all inferred shapes and reflected observations.

Map all dependencies. Getters run in application code and must be
deterministic. Changes to their logic do not advance the relation
fingerprint. Rebuild persisted documents when the computation changes.

### Incremental grouped counts over published rows

For a serial in-memory consumer of whole replacements, use
`Cohesive.Relations.Execution.IncrementalGroups<TOwner, TRow, TKey>`.
For example, a store sends its current list of stock lines. Two stores
can carry the same product. Removing one store must preserve products
still carried by another.

```csharp

var stock = new IncrementalGroups<int, Stock, string?>(s => s.Department);
var products = stock.CountDistinct(s => s.Sku);
var damaged = stock.CountWhere(s => s.Damaged);
var stores = stock.CountOwners();
var widelyAvailable = stock.CountDistinctByOwnerThreshold(s => s.Sku, minimumOwners: 2);
stock.Replace(10, [new Stock("Food", "A", true), new Stock("Food", "A", false)]);
stock.Replace(11, [new Stock("Food", "A", false)]);
var coverage = stock.Snapshot((department, g) =>
    (department, stores: g[stores], sharedSkus: g[widelyAvailable]));
// ("Food", 2, 1)
stock.Replace(10, null);
var totals = stock.Snapshot((department, g) =>
    (department, lines: g.Count, skus: g[products], damaged: g[damaged]));
// ("Food", 1, 1, 0)

public sealed record Stock(string? Department, string? Sku, bool Damaged);
```

CountOwners counts the owners contributing rows to each group.
CountDistinctByOwnerThreshold counts non-null values supplied by at
least the specified number of owners in that group. The minimum must
be positive. A minimum of one matches CountDistinct. Duplicate lines
from one store contribute once per SKU and department. After removing
store 10 above, Food has one store and zero shared SKUs.

Use `Where` on a measure to keep groups with zero matching rows. In contrast,
the constructor's `where:` determines which rows enter any group.
A selection supports `Count()`, `CountOwners()` and `Values(...)`. Select
non-null values with `Values` and choose `CountDistinct()` for one total
or `CountByMinimumOwners` to count distinct values at several minima. Both ordinary groups and `WithContext` accept this declaration. The
selector runs once per included row. All levels share the same per-value
owner count. Each level counts values meeting or exceeding that minimum.

```csharp
var inventory = new IncrementalGroups<int, Stock, string?>(s => s.Department);
var coverage = inventory.Values(s => s.Sku).CountByMinimumOwners(1, 5, 10);
var measure = coverage[5];
var result = inventory.Snapshot((department, counts) => (department, counts[measure]));
```

Use the actual minimum as the index. Declare distinct positive levels in any
order. Looking up an undeclared minimum throws `ArgumentOutOfRangeException`.
Choose the measure before calling Snapshot to validate even on empty state.

Declare measures once before the first replacement. Each handle belongs
to its instance. Replace captures the selected values and retracts the
previous contribution for that owner. Empty or null removes an owner.
Distinct counts skip null and include empty strings. The group key may
itself be null. Snapshot projects each live group in ascending key order
(ordinal strings, null last) or accepts a custom order comparer.

Use immutable keys and pure selectors. Calls must be serial. State lives
in the consumer and can be rebuilt from current publications. It retains
selected values per row and a frequency per distinct membership. There
is no automatic subscription, durable checkpoint or SQL translation.

### Grouping with owner context and composite keys

To exclude rows from group membership and every measure, pass a pure
`where:` predicate to the constructor. For example, count only undamaged
stock by department with
`new IncrementalGroups<int, Stock, string?>(s => s.Department, where: s => !s.Damaged)`.
Only matching rows reach the key and measure selectors. An all-excluded
replacement removes the owner's previous contribution. A predicate failure
preserves it. Use `CountWhere` when only one measure needs a condition.

When a group combines owner metadata with a row field, declare
`IncrementalGroups<TOwner, TRow, TKey>.WithContext<TContext>`.
Supply the context once per replacement. Changing the context for the
same owner moves its contribution, even when the row list is unchanged.
The grouping selector receives the context and one row. Measures still
select directly from rows. No temporary enriched row list is needed.

```csharp
var regional = new IncrementalGroups<int, Stock, (string? Region, string? Department)>
    .WithContext<string?>((region, item) => (region, item.Department),
        where: item => !item.Damaged);
var stores = regional.CountOwners();
var order = GroupOrder<(string? Region, string? Department)>
    .By(key => key.Region).ThenBy(key => key.Department);

regional.Replace(10, "West", [new Stock("Food", "A", false)]);
regional.Replace(10, "East", [new Stock("Food", "A", false)]);
var totals = regional.Snapshot((key, g) => (key.Region, key.Department, g[stores]), order);
// ("East", "Food", 1)
regional.Replace(10, null, null);
```

A null context is valid when the selector accepts it. Null or empty rows
remove the owner without invoking the selector. Only captured keys and
measure values are kept. Use stable keys, especially when the context is
mutable. GroupOrder applies ordinal string comparison and ascending order
with nulls last to each component by default. Pass `direction:` and
`nulls:` per component using `QuerySortDirection` and `QueryNullPlacement`
from `Cohesive.Relations.IR`. List all tie breakers for deterministic order.
The comparer changes only snapshot ordering, never group identity.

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
