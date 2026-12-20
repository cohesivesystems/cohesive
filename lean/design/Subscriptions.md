# Durable synchronization over retained images

[Issue #1227](https://github.com/cohesivesystems/cohesive/issues/1227) adds a
PostgreSQL interpretation of [relational synchronization](Synchronization.md).
A subscription owns one private, keyed result. All destinations and all input
checkpoints become visible together. A provider can require a separate
acknowledgement after that commit. A failed poll can therefore mean **the
result is already visible and settlement is still due**. Inspect `status`
or retry `poll` with the original binding.

## Declare and run OrderSplit

The [example](../Examples/OrderSplit.lean) uses the same projections,
identities and coverage checks as the offline migration. Lean declares
the consumer, retained stream, source resource, publication resource and
settlement policy.

```lean
def subscription :=
  Synchronization.subscribe "orders" "sales_v4" "events" "warehouse" .explicit
```

Run from `lean/` with `jq` and two PostgreSQL URLs supplied in
`COHESIVE_RESOURCE_events` and `COHESIVE_RESOURCE_warehouse`. The databases
may be independent. Use disposable stores with permission to create tables
in `public`. Keep credentials out of the model.

```sh
lake build
cargo build --manifest-path ../rust/Cargo.toml --locked --features databases --bins
bin=../rust/target/debug
work=$(mktemp -d)
"$bin/cohesive" migration Examples/OrderSplit.lean "$work/orders.cohesive"
lake env lean --run Examples/OrderSplit.lean subscription > "$work/binding.json"
lake env lean --run Examples/OrderSplit.lean replay > "$work/input.json"
orders_subscription() {
  "$bin/cohesive-runtime" migration "$work/orders.cohesive" subscription "$work/binding.json" "$@"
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
The latest page's affected roots are in `result.trace`. A Load Search
view uses `mapping-backfill FILE subscription BINDING` with the same
operations. The Rust API exposes `BackfillPlan::subscribe` and
`MigrationPlan::subscribe` under the `databases` feature.

## What a restart observes

The [provider](../../rust/src/host/postgres/rooted/subscription/feed.rs)
stores an immutable baseline and assigns its stream an epoch. The contract
pins the artifact fingerprint, logical source and stream. A producer
appends one complete single-input page at a time. Taking the stream lock
before advancing its tail gives a total commit order across inputs. Each
input also has its own contiguous position starting at 1. Retrying an
identical append returns its original ordinal. Gaps, conflicting retries
and writes for another epoch fail.

The [subscriber](../../rust/src/host/postgres/rooted/subscription.rs)
binds the consumer name, publication resource and settlement policy to the
contract. Use a unique consumer name per stream and publication database.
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

A worker locks the subscription row, reads the last committed snapshot,
reconstructs dependency memberships and checks the keyed values against a
fresh rebuild before applying a page. The shared interpreter checks before
images and evaluates every affected branch. One conditional PostgreSQL
update writes the working snapshot, all extents, input positions, latest
trace, stream ordinal and optional receipt. It verifies the returned row
before committing. `status` reads that boundary without locking the row
for update or contacting the provider.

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
C# also handles provider-specific starting positions, opaque resume tokens
and idle watermark advancement. This profile uses a caller-supplied
baseline and retained PostgreSQL log with one global page per poll.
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
PostgreSQL storage. Poll scheduling, retention management, native logical
decoding, MongoDB change streams, paged generation refresh and switching
application readers or writers remain separate work.

Run `python3 -B ../rust/examples/rooted.py --bin ../rust/target/debug --postgres`
with Docker and `postgres:17-alpine` available. The
[recovery suite](../../rust/examples/subscriptions.py) uses two servers and
a fresh worker per request. It compares Load Search and OrderSplit with
clean Lean rebuilds, races workers, suppresses publication and confirmation
updates, rejects provider acknowledgements, injects a conflicting receipt
and checks missing pages, source replacement and corrupt checkpoints.
