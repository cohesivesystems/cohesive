# Recover scheduled shipping on PostgreSQL

[Shipping](../lean/Examples/Scheduled/Shipping.lean) compiles to a finite
activation table. The Unix journal and [PostgresSchedule](src/host/scheduled.rs)
use the same replay, checksum, revision and observation rules. PostgreSQL
makes pending effects and deadlines discoverable across workers. This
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
   releases work on schedules without a declared effect policy. A crashed worker's lease expires using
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

Ordinary serial workflows also support [bounded timers and guarded
signals](RECOVERY.md#timers-and-guarded-signals) through the PostgreSQL journal.

## Typed effects and retry budgets

[Effects.lean](../lean/Examples/Scheduled/Effects.lean) uses
`compileEffects` to pin receiver idempotency and three retry budgets
alongside the request, notification, compensation and receipt contracts.
Use the PostgreSQL driver for this profile. The Unix driver rejects it.
Re-run `PostgresSchedule::install` before deploying the new workers to
add queue metadata and the failure ledger. Unmanaged shipping artifacts
retain their original bytes and caller-directed retries.

| Operation | Attempts including the first lease | Delays after transient failure | Retryable codes |
| --- | ---: | --- | --- |
| Request | 4 | 250, 500, 750 ms | timeout, unavailable |
| Publication | 2 | 500 ms | unavailable |
| Compensation | 3 | 1000, 2000 ms | timeout, unavailable |

Use [the typed worker API](src/host/scheduled/effect.rs) with a trusted
adapter for each contract. Call `claim_effect(lease_ms)` and match
`lease.effect()`. Check the contract ID and revision before invoking the
receiver. Send `lease.key()` unchanged. After the call, pass the lease and
one of the following values to `complete_effect`.

| Effect | Confirmed result |
| --- | --- |
| `Request` | `Accepted(nonempty_receipt)` or `Refused` |
| `EmitEvent` (named transition event) | `Published` |
| `Publish` | `Published` |
| `Compensate` | `Compensated` or `CompensationRejected` |

A reported transport failure goes through `fail_effect(&lease, code)`.
The first report records the disposition for that fence. An identical
retry returns the same delay, even after another claim. A conflicting
report fails. The delay doubles from the initial delay up to the cap.
A lost worker consumes an attempt and starts the same backoff at lease
expiry. Timers and signals preserve the current operation's retry budget.
Cancellation replaces a pending publication with a fresh compensation
budget and forwards the original receipt. A confirmed compensation
refusal follows the authored reconciliation exit.

An unlisted failure, an exhausted budget or the loss of the last worker
parks the effect. Check `effect_state(instance)`. In
`EffectState::Reconcile`, look up the receiver's actual result by the
returned lease key before calling `reconcile_effect`. An absent failure
code indicates lease expiry. An unknown result stays parked. No timeout
creates a business refusal. Operators need a trusted path to the receiver
and the instance ID. Retain the failure ledger for duplicate reports.

### Generate handler interfaces

Run these commands on a compiled schedule or application with named events.
With the `databases` feature, the generator also accepts a PostgreSQL
[deployment with bounded serial calls](RECOVERY.md#bounded-external-calls).

```sh
cohesive effect-types rust shipping.cohesive > shipping.rs
cohesive effect-types typescript shipping.cohesive > shipping.ts
```

The Rust worker links `cohesive-host` with `databases` on Unix, `serde` with
`derive`, and `serde_json`. Implement the generated `EffectHandler`. Its
`dispatch(&handler, &lease)` checks the artifact pin and contract before
calling the handler. Forward the key unchanged. Report transport errors
through `fail_effect` and keep contract or decoding errors out of the
retry allowlist.

TypeScript generates the handler interface and artifact revision. The
transport adapter must validate the revision and work envelope, decode
integers losslessly as `bigint` and route the work to the declared method.
Ordinary JSON parsing can round 64-bit values. The Rust host owns leases.

Older pinned schedules with the `activities` property remain loadable.
Keep their original bytes and inbox tables during recovery. Recompilation
with `effects` changes the pin. The prototype Rust worker API now uses
`EffectLease`, `EffectResult` and `claim_effect`.

### Named transition events

After initializing a local PostgreSQL application and before accepting
commands, bind a deployment retry policy once.

```rust
app.install_effects(br#"{
    "maxAttempts": 4, "initialDelayMs": 250,
    "maxDelayMs": 750, "retryable": ["timeout", "unavailable"]
}"#).await?;
```

Installation locks the receipt table and requires DDL privileges. An
identical installation is safe to repeat. A changed model or policy is
rejected. The trigger copies each declared named event from a newly
inserted successful command receipt into the outbox in the same transaction.
Existing receipts are left alone. Receipt replay creates no deliveries.
The same rule covers local command receipts inside workflows. Delivery
requires the receipt store to meet the deployment's durability requirements.

Use `app.claim_effect(lease_ms)`, `app.complete_effect` and `app.fail_effect`
with the same worker contract. Each occurrence, step and emission ordinal
gets an independent stable receiver key. Workers can finish out of order.
Use `app.parked_keys("", 100)` to start paging by key and `app.parked_effect`
to inspect an exhausted delivery. Only call `app.reconcile_effect` after
confirming publication with the receiver. Retain completed rows and
receiver keys for retries. This prototype has no automatic pruning.

### Receiver deduplication

The `reuseResultByKey` contract requires each receiver to store and return
the original result on redelivery. For a PostgreSQL receiver, install
`EffectLease::install_receiver(&receiver_pool)` once and wrap its local
write in `lease.receive_once(&receiver_pool, handler)`. The handler takes a
mutable PostgreSQL connection and returns a typed effect result. Use
only that connection for the effect. The inbox binds the key to a digest
of the work payload. Concurrent callers wait for the first commit. A
changed payload is rejected. An invalid result or a handler error rolls
back the inbox row and the local effect together.

Keep an inbox per deployment and retain keys through retries and manual
reconciliation. Database transactions cannot cover an HTTP call or
retract an in-flight publication. Remote providers need their own
idempotency and result lookup support. Lease fencing controls scheduler
commits, while receivers remain responsible for stale external messages.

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
| Effects | Typed results, bounded retries, backoff and a PostgreSQL receiver inbox | Additional transports and operator tooling |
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
  ../rust/target/debug/cohesive schedule Examples/Scheduled/Effects.lean "$SCHEDULE_FIXTURES/effects.cohesive"
  lake env lean --run Examples/Scheduled/Shipping.lean fixtures > "$SCHEDULE_FIXTURES/traces.json"
)
cd rust
cargo test --locked --features databases --lib live_schedule -- --ignored --test-threads=1
```

The live test starts a fresh process to inspect every committed prefix,
compares phases with the Lean enumerator, and checks duplicate deliveries,
lost acknowledgments, worker failover, cancellation, clock races, incompatible
upgrades and journal corruption. PostgreSQL stays running throughout.


The effect suite also checks competing receiver transactions, rollback
on invalid results, recovery of a lost receipt, exhausted leases, separate
cleanup retries, cancellation during backoff and explicit reconciliation.
