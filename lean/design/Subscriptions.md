# Durable subscriptions

[Issue #1227](https://github.com/cohesivesystems/cohesive/issues/1227) adds a
PostgreSQL interpretation of [relational synchronization](Synchronization.md).
A subscription owns one private, keyed result. All destinations and all input
checkpoints become visible together. A provider can require a separate
acknowledgement after that commit. A failed poll can therefore mean **the
result is already visible and settlement is still due**. Inspect `status`
or retry `poll` with the original binding.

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
  source := "sales_v4"
  settlement := .explicit
}

def capture : Wire.Runtime.SubscriptionPlacement ChangeFeedProvider := {
  source := .postgres "events"
  publication := .postgres "warehouse"
}

def deployment := syncOrders.realize capture
```

The source `sales_v4` identifies a retained logical catalog. Its feeds are
derived from the roles in the projections. Both branches consume the same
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
  projection locations. The retained contract also pins the logical stream,
  provider profile and source resource. Independent readers of those same
  roots can share one log.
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
pins the artifact fingerprint, logical source and stream. A producer
appends one complete single-input page at a time. Taking the stream lock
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
