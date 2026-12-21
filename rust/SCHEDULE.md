# Recover scheduled shipping on PostgreSQL

[Shipping](../lean/Examples/Scheduled/Shipping.lean) compiles to a finite
activation table. The Unix journal and [PostgresSchedule](src/host/scheduled.rs)
use the same replay, checksum, revision and observation rules. PostgreSQL
makes pending activities and deadlines discoverable across workers. This
is a Rust library API on Unix with the `databases` feature. It assumes a
trusted Lean producer, database, clock and worker pool.

## Run a worker

1. Install [the schema](src/host/scheduled.sql) once with
   `PostgresSchedule::install(&pool).await?`. Use a private database or schema
   per deployment. An instance ID identifies one attempt across all revisions.
   Keep the artifact bytes for each active revision.
2. Construct `PostgresSchedule::new(pool, Schedule::load(&bytes)?)` per revision.
   Use `deliver(instance, bytes)` for [start, delivered and cancel](README.md#scheduled-process-journal)
   observations. Pass JSON null for status. Reserve IDs beginning with
   `pg_` for the driver. Supply the returned revision after start.
3. Poll `claim(lease_ms)` in each available worker slot. Back off on an
   empty reply. Route by the returned work contract and revision. Perform
   the external operation outside the database transaction. Use
   `work.key` for deduplication and the increasing instance fence for
   ownership. Keep the instance, revision and fence together.
4. Call `finish(instance, fence, action_bytes)` with the settlement,
   publication or cleanup action. Retry the identical completion if its
   response was lost. On transient failure, `retry(instance, fence, delay_ms)`
   releases the work with a delay. A crashed worker's lease expires using
   database time. Choose a lease long enough for a normal attempt.
5. Poll `tick()` independently. It commits one eligible clock observation
   per call. Use Unix epoch milliseconds for deadlines and trusted signal
   times. When delivery wins equality, the first eligible clock is one
   millisecond later. The first valid observation serialized on the row
   wins. A backdated delivery cannot overturn a committed timeout.

The journal, work key and deadline change in the same transaction.
Publication keeps its lease across delivery or timeout. Cancellation
invalidates it and queues the cleanup child with the accepted receipt.
The fence protects database completions. External delivery is at least
once. Receivers must deduplicate and handle stale attempts, including a
publication already in flight during cancellation. Retain the row for the
full retry and retention window. There is no automatic garbage collection.

## Upgrade a wait

Use `old.upgrade(instance, &next)` only after publication and before
delivery or timeout. A higher workflow revision and source location are
the only allowed differences. The driver verifies both replays under a row
lock and records the old and new digests and history length in the same
transaction. Route subsequent deliveries using the new revision and wait
key. Coordinate this change with the signal sender. Old pins fail closed.
[ShippingV2](../lean/Examples/Scheduled/ShippingV2.lean) demonstrates this
narrow migration.

## Qualification and remaining work

| Priority | Exercised here | Remaining scope |
| --- | --- | --- |
| Recovery | Replay every shipping prefix from another process | Extend parity to the other supported workflow instructions and stores |
| Timers and signals | Indexed deadline, recorded delivery, tie policy | Independent sleeps, buffered signals and retention collection |
| Parallelism | Publication alongside a cancellable delivery wait | Dynamic keyed fan-out, multiple concurrent effects, general race policies |
| Activities | Contract-bound results, retry delay, stable key | Declared retry budgets, backoff and receiver-side enforcement |
| Children | Cleanup request with receipt and terminal result | Execute separately journaled children and propagate cancellation |
| Ownership | Concurrent claim, lease expiry, stale completion rejection | Lease renewal, supervised worker service and multi-host failure testing |
| Evolution | Audited version-only upgrade at a signal wait | Explicit state and pending-work transformations |

[Keyed packing](DURABLE.md#run-independent-postgresql-workers) now covers
dynamic bounded fan-out under a separate application profile. Its existing
capture, batch, position and registration identify independent work. Shipping
still uses a single dispatchable effect. [Keyed cancellation](DURABLE.md#cancel-and-compensate-a-keyed-parent)
revokes outstanding leases and corrects local writes. External cleanup remains
specific to the separate shipping profile.

## Reproduce the tests

Use an empty disposable PostgreSQL database for each run. Set
`SCHEDULE_DATABASE_URL` to its connection URL. Start at the repository root.

```sh
set -eu
export SCHEDULE_FIXTURES="$(mktemp -d)"
export SCHEDULE_DATABASE_URL
(cd rust && cargo build --locked --features databases --bins)
(
  cd lean
  lake build Examples.Shared.Shipping Cohesive.Portable.Schedule
  ../rust/target/debug/cohesive schedule Examples/Scheduled/Shipping.lean "$SCHEDULE_FIXTURES/shipping.cohesive"
  ../rust/target/debug/cohesive schedule Examples/Scheduled/ShippingV2.lean "$SCHEDULE_FIXTURES/next.cohesive"
  lake env lean --run Examples/Scheduled/Shipping.lean fixtures > "$SCHEDULE_FIXTURES/traces.json"
)
cd rust
cargo test --locked --features databases --lib live_schedule -- --ignored
```

The live test starts a fresh process to inspect every committed prefix,
compares phases with the Lean enumerator, and checks duplicate deliveries,
lost acknowledgments, worker failover, cancellation, clock races, incompatible
upgrades and journal corruption. PostgreSQL stays running throughout.
