# Durable subscriptions

[Issue #1227](https://github.com/cohesivesystems/cohesive/issues/1227) adds a
PostgreSQL interpretation of [relational synchronization](Synchronization.md).
A subscription owns one private, keyed result. All destinations and all input
checkpoints become visible together. A provider can require a separate
acknowledgement after that commit. A failed poll can therefore mean **the
result is already visible and settlement is still due**. Inspect `status`
or retry `poll` with the original binding.

## Declare a change source

[OrderSplit](../Examples/Shared/Sales.lean) declares its history once,
before choosing any projections, subscriptions or providers. The shape
`Sales` contains three collections. Each path selects a logical role and
supplies the type of both change images.

```lean
def sales : ChangeCatalog := {
  db := Sales
  schema := ⟨"sales", 4⟩
  name := "sales_v4"
  roles := [
    { path := path% orders, key := path% id },
    { path := path% lines, key := path% id, owner := some (path% orderId) },
    { path := path% products, key := path% sku }]
}

def orders := sales.input (path% orders)
def orderChanges := orders.changes

def replacements := relation {
  from c in orderChanges
  select { current := c.after }
}
```

The ordinary `relation` binder infers both images from `orders`. The result
is another `StreamRelation`, so a second projection can select `current`
without repeating its type. An observer can run a temporal query over these
rows directly. A durable subscription is needed only to maintain a result
and own its recovery state.

A collection can exist in the snapshot without being a change role.
`input` requires a declared role and the catalog requires distinct names.
Keys and owners are direct text fields. A child identity includes its owner.

## Declare a subscription

[Issue #1229](https://github.com/cohesivesystems/cohesive/issues/1229)
separates the logical consumer from the resources used to run it. The
[OrderSplit example](../Examples/OrderSplit.lean) uses the same projections,
identities and coverage checks as the offline migration.

```lean
def destinations := [extract.extent, embed.extent]
def maintenance := Synchronization.migration destinations

def syncOrders := subscription "orders" {
  maintain := maintenance
  source := sales
  settlement := .explicit
}

def capture : Wire.Runtime.SubscriptionPlacement ChangeFeedProvider := {
  source := .postgres "events"
  publication := .postgres "warehouse"
}

def deployment := syncOrders.realize capture
```

Linking checks the input layout, keys and owners against `sales`, and the
migration source revision against `sales.schema`. Only used roles need
feed bindings. Both branches consume the same
orders feed. The resource `events` supplies that catalog at this deployment.
The entire publication belongs to `warehouse`. This adapter can supply a
local cursor or an explicit provider receipt. Credentials belong to the host.

A [single view](../Tests/Nested.lean) uses the same declaration.

```lean
def syncSearch := subscription "search" {
  maintain := .view search ⟨"load/search", 2⟩ "test"
  source := "loads"
  settlement := .explicit
}
```

`syncOrders.graph` and `syncOrders.lower` both validate the consumer and
link the flows. Inspect the graph with
`lake env lean --run Examples/OrderSplit.lean graph`. Independent consumers
share source ports and have separate publication identities. Only explicit
settlement creates outbound receipt flows. A cursor-only subscription
still commits progress with its results.

The executable graph is encoded by its typed roots, either a view or the
complete set of migration mappings. The compiler derives the port graph
and the Rust interpreter derives its working plan from those same roots.
No separately editable edge list, backfill tables or offline MongoDB
target is needed. Changing the placement leaves the logical subscription
unchanged. A deployed checkpoint remains tied to its original placement.

## Query a subscription input

Each used role supplies one unfiltered scan. In
[OrderSplit](../Examples/OrderSplit.lean) the compiler links the orders
scan to both customer extraction and order embedding. To inspect the
linked scan, use `syncOrders.changes customers.root`. Asking a consumer for
a role it does not use fails even if the catalog declares it.

Inserts have only `after`, deletes only `before`, and updates
have both. A delete yields a row with `current := none` in this projection.
The maintenance scan always retains both available images so it can
invalidate the previous owner of a moved child as well as its new owner.

| Identity | Source | Example |
| --- | --- | --- |
| Logical stream | Catalog reference, logical source and input role | Sales revision 4, `sales_v4`, `orders` |
| Subject | Key and any owner in the image | A line ID within its order |
| Occurrence | Authority, partition, stream and mutation token | Two edits to order 19 have distinct tokens |
| Delivery | Bound feed and provider progress | PostgreSQL slot position or MongoDB resume token |
| Publication | Consumer and deployment pin | `orders` and `local-orders` advance independently |

For a [temporal observation](../Examples/Proofs/SubscriptionStreams.lean),
supply a committed `Rooted.Change` and authoritative metadata.

```lean
def observeOrder : Temporal.Occurrence :=
  orders.observe sales.schema "sales" "edit-19" ⟨2, 3⟩
    (.update ("19", "17", "Grace", ()) ("19", "C", "Ada", ()))
```

`StreamRelation.during` compares the complete original
observation on retry. A conflicting before image fails even when the
observer selects only `after`. The two logical time coordinates are
effective time and recording time. A provider can advance a cursor on an
idle page. Such a page contributes no occurrence.

The Rust worker executes the complete scans through the existing rooted
plans. Both the worker and Lean derive the same stream references from the
roots. Inspect them with `orders_subscription streams` below or
`lake env lean --run Examples/OrderSplit.lean streams` without credentials.
The deployment carries no additional editable stream list. Projected
observations currently run in the Lean reference interpreter. Live feeds
do not promise per-mutation clock coordinates or occurrence identities,
so the application host rejects routing these scans directly to commands.

### Share capture across views

The [dispatch example](../Examples/LoadSearch.lean) has two views over the
same `loads` role. One projects a reference number and one projects a key.
Their projection IDs, revisions, settlement choices and checkpoints differ.
Both use `source := dispatch` and lower to the same logical stream reference.
The existing native CDC example uses the string `"dispatch"` with a
view-derived revision. Its source and checkpoint pins remain unchanged.
Sharing a name alone does not make those streams interchangeable.

For such views the compiler includes `sourceSchema` in the subscription.
The PostgreSQL retained log checks the source name and resource, schema
reference, and complete set of captured roles with their ordered fields,
nullability, keys and owner scopes. A change to any of these requires
a fresh source. The log can serve different projections over this exact
input set. It cannot currently serve views requesting different subsets.
Each publication still pins the full deployment, including its projection.
A new projection needs its own consumer to replay an existing history.

Supplying only a name, as in `source := "loads"`, infers input contracts
from the view. These views keep the original graph-scoped retained log.
Migrations already carry their source revision and also retain their
original log contract. Switching an existing inferred view to independent
capture changes the pin. Use a fresh history and consumer for that cutover.
A physical feed still needs a dedicated binding and settlement resources
where required by its adapter.

### C# correspondence

[RootedSynchronization](../../src/Cohesive.Storage/Materialization/Authoring/RootedSynchronization.cs)
binds changes by logical input role. The C# `ChangeRoute<T>()` tests
reject ambiguous repeated shapes and self-references. Lean selects the
collection explicitly, so pickup and drop-off can share a Facility shape
and still have distinct streams. Both paths reject incompatible keys.
The broader
[materialization change contract](../../src/Cohesive.Storage/Materialization/MaterializationChangeContracts.cs)
also supports upserts and partial previous values. This profile requires
complete images for every mutation. It retains both identities across a
key change, including owner moves. C# sources requiring a stable subject
must represent a key replacement as deletion and insertion. PostgreSQL
feedback follows durable publication. Cursor-only sources follow their own
progress rules, as in the C# Cosmos adapter. The live Rust coverage uses
MongoDB for the cursor-only case.

## Choose how changes reach the subscription

The optional `requirements` field strengthens the maintenance plan on every
input. See [delivery evidence](NativeCdc.md#match-subscription-requirements-to-delivery-evidence)
for the provider matrix and the distinction between replay and settlement.

For independent sources, supply `source := .feeds bindings`. Each
`ChangeFeedBinding` associates a durable feed ID with an input mapping
and its [versioned adapter](AdapterExtensions.md). The maintenance graph owns the logical input
name, before and after image types, and receipt obligation. The provider
owns the resume position and the meaning of feedback. See
[Load Search](NativeCdc.md) for a subscription spanning two providers.

For a shared retained catalog, supply `source := .postgres "events"`.
The producer appends complete images to a single ordered history.
This source advances one global ordinal across inputs. Treating it as
independent feeds would lose that ordering and change retry semantics.
The remaining instructions describe this retained log profile.

## Run OrderSplit

Run from `lean/` with `jq` and two PostgreSQL URLs supplied in
`COHESIVE_RESOURCE_events` and `COHESIVE_RESOURCE_warehouse`. The databases
may be independent. Use disposable stores with permission to create tables
in `public`. Keep credentials out of the model.

```sh
lake build
cargo build --manifest-path ../rust/Cargo.toml --locked --features databases --bins
bin=../rust/target/debug
work=$(mktemp -d)
"$bin/cohesive" subscription Examples/OrderSplit.lean "$work/orders.cohesive"
jq '.model | {consumer:.subscription.target, placement}' "$work/orders.cohesive"
lake env lean --run Examples/OrderSplit.lean replay > "$work/input.json"
orders_subscription() {
  "$bin/cohesive-runtime" subscription "$work/orders.cohesive" "$@"
}
orders_subscription streams
epoch=$(jq -c '.baseline' "$work/input.json" | orders_subscription retain | jq -r .epoch)
orders_subscription provision
jq -c '.pages[0]' "$work/input.json" | orders_subscription append "$epoch"
orders_subscription poll
jq -c '.pages[1]' "$work/input.json" | orders_subscription append "$epoch"
orders_subscription poll
orders_subscription status | jq '{through,pending,checkpoints:.result.checkpoints}'
```

After both commits, `through` is 2, each changed input is at position 1
and `pending` is null. `result.extents` contains both customers and orders.
The latest page's affected roots are in `result.trace`. The Rust API
is `SubscriptionWorker::load(artifact_bytes)` under the `databases`
feature. The compiler passes `subscription` to the Lean entry point so
the same module can also export its offline migration.

## Choose a publication authority

[Issue #1247](https://github.com/cohesivesystems/cohesive/issues/1247) separates
publication from capture. The default OrderSplit deployment keeps its original
PostgreSQL wire encoding, deployment pin and table. An independent consumer
can read the same log into a different warehouse.

```lean
def localOrders := { syncOrders with name := "local-orders" }
def localCapture := { capture with publication := .sqlite "local" }
def localDeployment := localOrders.realize localCapture
```

The placement name belongs to the Lean entry point. The CLI forwards it
to the entry as `["subscription", "local"]`. After the PostgreSQL example
above has populated the retained log, run the following from the same shell.

```sh
export COHESIVE_RESOURCE_local="$work/warehouse.db"
touch "$COHESIVE_RESOURCE_local"
"$bin/cohesive" subscription Examples/OrderSplit.lean "$work/local.cohesive" --placement local
"$bin/cohesive-runtime" subscription "$work/local.cohesive" provision
"$bin/cohesive-runtime" subscription "$work/local.cohesive" poll
"$bin/cohesive-runtime" subscription "$work/local.cohesive" poll
```

Both deployments derive their demands from the [same maintenance graph](../Cohesive/Relations/Publication.lean).
One authority must supply durable atomic checkpoints, exclusive turns
and a consistent snapshot read. Multiple destinations require joint
visibility. Any input requiring feedback also needs a durable pending
receipt. The compiler checks the entire scope before attributing coupled
progress to a feed channel. Rust recomputes the applicable requirements
from graph shape and settlement using the generated Lean rules. See
[adapter registration](AdapterExtensions.md#add-a-publication-provider).

| Store | Writer exclusion | Visibility and recovery |
| --- | --- | --- |
| [PostgreSQL](../../rust/src/host/publication/postgres.rs) | Provisioning lock, then subscription row lock | Conditional update of the same JSONB row, with synchronous commit |
| [SQLite](../../rust/src/host/publication/sqlite.rs) | `BEGIN IMMEDIATE` on a dedicated file connection | Stage a complete generation, switch the expected head, retire its predecessor and validate the result in one transaction |

SQLite requires an existing absolute file path, durable journaling and
storage that honors synchronous writes. Every advancing turn rewrites the
bounded snapshot, even for receipt confirmation. The file admits a single
writer across consumers. A busy timeout can require retry. One joined read
observes the committed head and contents. Losing the switch or failing
cleanup rolls back the candidate. Generation IDs are private storage
identities. They carry no rollout or source-position meaning.

The C# [atomic routing manifest](../../src/Cohesive.Storage/Materialization/MaterializationAtomicRoutingManifest.cs)
requires one authority covering the whole scope. The
[generation tests](../../src/Cohesive.Tests/Storage/MaterializationTargetGenerationTests.cs)
also cover competing promotions, inactive generations and explicit retirement.
Here the candidate lives only within one database transaction. This bounded
profile has no external serving alias, background generation build or transfer
of writer ownership. A separate Elasticsearch serving copy would need its own
durable handoff, admission and reconciliation after an ambiguous promotion.

## Revisions and upgrades

- `revision` on the declaration defaults to 1. Increase it explicitly for
  a revised consumer contract. An ID and revision alone cannot establish
  that the deployed projection is unchanged.
- `result.revision` fingerprints the complete maintenance roots, including
  projection locations. Inferred views and migrations include this revision
  in the retained contract. Views with an independent source pin their
  [capture schema](#share-capture-across-views) instead. Both profiles pin
  the logical stream and source resource.
- The publication and provider receipts pin the exact deployment artifact,
  including both resources, consumer identity and settlement policy.
  Recompiling a changed declaration cannot silently reuse old progress.

This replaces the experimental two-file interface from #1228. Its bindings
and checkpoints are incompatible with this profile. For an upgrade, retain
a trusted baseline under a fresh stream, provision a fresh consumer and
reconcile the new publication before changing readers. No operation here
automatically resets or migrates a previous checkpoint.

## What a restart observes

The [provider](../../rust/src/host/subscription/feed.rs)
stores an immutable baseline and assigns its stream an epoch. The contract
pins the source resource, stream name and capture or graph revision.
A producer appends one complete single-input page at a time. Taking the stream lock
before advancing its tail gives a total commit order across inputs. Each
input also has its own contiguous position starting at 1. Retrying an
identical append returns its original ordinal. Gaps, conflicting retries
and writes for another epoch fail.

The [subscriber](../../rust/src/host/subscription.rs)
binds the consumer name, publication resource and settlement policy to the
contract. Use a unique consumer name per publication database and per retained source epoch.
A new consumer can replay the same history independently. Provisioning
inserts the initial projection at position zero once. Re-provisioning a
compatible subscription preserves its current state, including any debt.

| Durable state at interruption | Next poll |
| --- | --- |
| No publication yet | Fail until explicitly provisioned. |
| Last commit intact, candidate failed | Read the same next page. No receipt is due for the failed candidate. |
| Publication committed with a pending receipt | Send only that receipt. Leave it pending if the source is unavailable. |
| Source accepted, local confirmation lost | The provider recognizes the identical receipt. Clear the debt locally without evaluating another page. |
| Settlement confirmed, or cursor-only commit | Advance at most one page. An idle poll leaves the checkpoint unchanged. |

A worker acquires exclusive publication access, reads the last committed snapshot,
reconstructs dependency memberships and checks the keyed values against a
fresh rebuild before applying a page. The shared interpreter checks before
images and evaluates every affected branch. One conditional publication
writes the working snapshot, all extents, input positions, latest trace,
stream ordinal and optional receipt. `status` observes that boundary
without taking writer ownership or contacting the source.

With `.explicit`, the receipt identifies the binding, epoch and exact
committed result and progress. The worker reacquires the publication
lock after commit, since another worker may already have settled it.
The provider keeps the latest accepted receipt per epoch and consumer.
It accepts only contiguous progress for the same binding or an exact
retry. Confirmation runs in a separate publication transaction. With
`.cursor`, the local checkpoint alone suffices. There is no distributed
transaction or guarantee of a single network delivery.

## Scope and evidence

The ordering follows the C# [rooted coordinator](https://github.com/cohesivesystems/cohesive/pull/709)
and [feed adapters](https://github.com/cohesivesystems/cohesive/pull/1217).
The C# builder checks input coverage, plan revision and provider evidence
at binding. This implementation derives every feed from the selected graph
and can bind a retained PostgreSQL log or [independent feeds](NativeCdc.md).
The retained profile uses a caller-supplied baseline and one global page per poll.
Capture must cover every committed change after the baseline. The adapter
cannot detect omitted changes in a contiguous log or make independent
inputs a single source transaction. Append checks image shape and order.
A stale before image or unsatisfied join blocks consumption at that page.
Repair requires a trusted new baseline and a fresh stream and consumer.

The bounded profile retains up to 1,000 rows per input, 4 KiB per source
row, 100 changes per page and 16 MiB of serialized keyed output. CLI
deliveries are limited to 2 MiB each. Recovery cost depends on snapshot
size. Each advancing poll rebuilds memberships and rewrites the whole
publication. The retained source grows until managed externally. Keep all
pages for replay from zero. Protect these tables from independent writes,
rollback and deletion. Digests check consistency under this ownership
assumption. The adapter requests synchronous commits and assumes durable
PostgreSQL storage. Poll scheduling, retention management, paged generation refresh and switching
application readers or writers remain separate work.

Run `python3 -B ../rust/examples/rooted.py --bin ../rust/target/debug --postgres`
with Docker and `postgres:17-alpine` available. The
[recovery suite](../../rust/examples/subscriptions.py) uses two servers and
a fresh worker per request. It compares Load Search and OrderSplit with
clean Lean rebuilds, races workers, suppresses publication and confirmation
updates, rejects provider acknowledgements, injects a conflicting receipt
and checks missing pages, source replacement and corrupt checkpoints.
