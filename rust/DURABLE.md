# Resume a keyed workflow after a restart

For automatic discovery of admitted serial workflows on PostgreSQL see
[Durable fulfillment](RECOVERY.md). This guide covers explicit delivery
and partitioned children using the Unix journal.

[DurablePacking](../lean/Examples/DurablePacking.lean) uses the same
[packing loop](../lean/Examples/Shared/Packing.lean) as the HTTP example.

```lean
def durablePack : Workflow PickingRequest PackingResult :=
  { packOrder with id := "fulfillment/durable-pack", recovery := .continueAttempt }
```

The application requires `.durableAtomicEntity`. Its JSON Lines method
names select the workflow and a point read. Use the Unix journal driver
below. A volatile host refuses to load these methods for serving.

## Try a restart

Use a native SDK on Unix with its binaries on PATH. From `lean/` or an
unpacked SDK, run this in Bash. The fixture contains two reservations for X
and one for Y. The example approves fresh placement pins for a disposable
database. Review pins independently in a deployment.

```sh
work=$(mktemp -d)
app="$work/packing.cohesive"
binding=Examples/Placement/sqlite.json
pins="$work/pins.json"
mkdir "$work/journal"
lake build Examples.Shared.DurablePacking
cohesive build Examples/DurablePacking.lean "$app"
cohesive-runtime explain-queries "$app" "$binding" > "$work/plans.json"
python3 - "$work/plans.json" "$pins" <<'PY'
import json, sys
plans = json.load(open(sys.argv[1]))
assert all(p["location"] == "database" for p in plans.values())
with open(sys.argv[2], "w") as out:
    json.dump({k: p["physical"] for k, p in plans.items()}, out)
PY

unset COHESIVE_POSTGRES_URL
export COHESIVE_DATABASE_DOMAIN=orders-local
export COHESIVE_SQLITE_PATH="$work/data.db"
PYTHONPATH=Tests python3 - <<'PY'
import os, sqlite3
from Aggregates import SQLITE_SCHEMA, seed_sqlite
with sqlite3.connect(os.environ["COHESIVE_SQLITE_PATH"]) as db:
    db.executescript(SQLITE_SCHEMA)
    seed_sqlite(db, {"orders": [], "inventory": [], "reservations": [
        ("r1", "west", "A", "X", 2, False, 0),
        ("r2", "west", "A", "X", 3, False, 1),
        ("r3", "west", "A", "Y", 1, False, 2)]})
PY

resume_packing() {
  cohesive-runtime resume "$app" "$work/journal" pack-A "$binding" "$pins"
}
next_delivery() {
  python3 -c 'import json,sys; print(json.dumps(json.load(sys.stdin)["next"]))' < "$1"
}
echo '{"start":{"method":"packOrder","body":{"orderId":"A","capacity":5}}}' | resume_packing | tee "$work/start"
```

The reply has `completed: 0` and positions `[0,2]`. The host has persisted
the ordered rows and validated the entire pass before admitting any writes.
Each call below starts a new process. Send the returned `next` object
unchanged. Keep the last delivery until you have a reply.

```sh
next_delivery "$work/start" | resume_packing | tee "$work/first"
next_delivery "$work/start" | resume_packing
echo '{"read":{"method":"pick","id":"X"}}' | resume_packing
next_delivery "$work/first" | resume_packing
echo null | resume_packing
echo '{"read":{"method":"pick","id":"X"}}' | resume_packing
```

The duplicate delivery still reports one completed batch and position
`[1]` pending. X holds two units. The next batch finishes with `Packed`
and X holds five. Try a fresh directory with capacity four to see
`Unavailable` and two units of X retained.

## Execute a child per reservation

Use `require child` when each reservation needs its own durable request and
terminal reply. The [parent](../lean/Examples/Shared/Packing.lean) passes
only the fields in the child's input schema.

```lean
parallel for line in lines partition by line.sku limit 2 do
  require child packReservation {
    sku := line.sku, orderId := request.orderId,
    units := line.quantity, capacity := request.capacity
  } returns .packed else .unavailable
```

Continue in the same shell with a fresh repository. Dispatch X and Y, then
execute Y twice to simulate a lost reply. The second delivery reports the
same result. The parent still has zero completed batches because X is pending.

```sh
mkdir "$work/children"
resume_children() {
  cohesive-runtime resume "$app" "$work/children" pack-B "$binding" "$pins"
}
echo '{"start":{"method":"packByChild","body":{"orderId":"A","capacity":5}}}' | resume_children > "$work/parent"
next_delivery "$work/parent" | resume_children > "$work/dispatched"
python3 -c 'import json,sys; print(json.dumps(json.load(sys.stdin)["children"][1]["next"]))' < "$work/dispatched" > "$work/y"
resume_children < "$work/y" > "$work/partial"
resume_children < "$work/y"
next_delivery "$work/partial" | resume_children > "$work/joined"
next_delivery "$work/joined" | resume_children > "$work/later"
next_delivery "$work/later" | resume_children
echo '{"read":{"method":"pick","id":"X"}}' | resume_children
```

Draining the first batch commits X at position 0. Only then can the parent
dispatch the second X at position 1. The final drain returns `Packed`, and
the read shows five units. To automate the whole pass, follow the parent's
`next` until it disappears. Use each child's `next` for finer control.

## Suspend a child until a scan

In [confirmReservation](../lean/Examples/Shared/DurablePacking.lean) each reservation
updates its slot, commits a checkpoint, waits for the scan window to open,
then needs a warehouse scan by its deadline.

```lean
checkpoint
sleepUntil item.opensAt
await scanned until item.dueAt retainMs 86400000 else fail .expired
return .confirmed
```

Continue from the setup above. This small driver starts a fresh process
for every delivery. It simulates a clock at 10 ms and a scan at 20 ms.
The signal contract and registration come from the waiting child.

```sh
mkdir "$work/scans"
python3 - "$app" "$work/scans" "$binding" "$pins" <<'PY'
import json, subprocess, sys
app, journal, binding, pins = sys.argv[1:]
def send(message):
    command = ["cohesive-runtime", "resume", app, journal, "pack-C", binding, pins]
    return json.loads(subprocess.check_output(command, input=json.dumps(message), text=True))

state = send({"start": {"method": "confirmPacking", "body": {
    "orderId": "A", "capacity": 5, "opensAt": 10, "dueAt": 20}}})
while "outcome" not in state:
    if "next" in state:
        state = send(state["next"])
        continue
    assert state["waiting"]
    child = next(c for c in state["children"] if "resume" in c)
    if "timer" in child["wait"]:
        observation = {"clock": 10}
    else:
        signal = child["wait"]["signal"]
        observation = {"delivered": {"contract": signal["contract"], "at": 20}}
    message = {"resume": {**child["resume"], "observation": observation}}
    state = send(message)
    assert send(message) == state
assert state["outcome"] == "Packed"
print(json.dumps(send({"read": {"method": "pick", "id": "X"}})))
PY
```

The final read reports five units of X. The driver can stop at any point.
Send `null` to recover current status. A parent with `waiting: true` has
no automatic `next`. Supply an observation for a child with a `resume`
object. A checkpoint already has a complete `next` message. Waiting
children hold their admission until they finish. Their siblings can
advance independently, and the next batch waits for the entire join.

| Observation | Accepted by the active registration |
| --- | --- |
| `"continue"` | A checkpoint after its preceding decisions are durable. |
| `{"clock": t}` | A timer or signal deadline when `t` is at or past the due time. |
| `{"delivered": {"contract": ref, "at": t}}` | A signal matching the exact ID and revision, at or before the deadline. |

The trusted driver supplies absolute milliseconds and orders observations.
Time cannot move backwards within a child. Each message offers one
observation. The first eligible message commits the choice. Deliver a
scan before a clock reading at the same deadline to honor signal priority.
If the clock wins, the child fails with `Expired`. The parent drains its
admitted siblings, returns `Unavailable` and retains the packed units.
Releasing them would require an explicit compensating transition.

The registration binds a wait to the exact capture, batch and occurrence.
Retry the same message after uncertainty. Changing an accepted observation
is a conflict. An invalid or early delivery leaves the wait open. The
journal keeps all accepted registrations for its lifetime. `retainMs` is
the minimum time to keep delivery identities addressable. It sets no
deadline for a child or its siblings. Only an explicit clock observation
can trigger the timeout. Without one, the parent can wait indefinitely.
The driver has no early signal inbox or background timer.

## Compact the application journal

By default the host keeps every event in `keyed-batches-v1`. Use the JSON
string `"compact"` with an existing instance to opt the **whole directory**
into `keyed-batches-v2`. All instances share one entity projection. A
checkpoint for one instance alone could lose another instance's writes.

After the scan walkthrough, try this in the same shell.

```sh
echo '"compact"' | cohesive-runtime resume "$app" "$work/scans" pack-C "$binding" "$pins"
echo null | cohesive-runtime resume "$app" "$work/scans" pack-C "$binding" "$pins"
```

The first reply includes the usual status and a `compaction` object. Its
`covered` field counts all events folded into the checkpoint, `receipts`
counts accepted resumes, and `interval` reports the automatic checkpoint
interval. The second reply shows the same status without the report.
Repeating the command with an empty tail leaves the file unchanged.

**This is a one-way format upgrade.** Older hosts reject the upgraded
file. Archive the original journal separately if you need historical
event-by-event verification. The compacted prefix becomes the trusted
recovery point. It can no longer reconstruct every intermediate write.

The [checkpoint](src/host/runtime/durable/checkpoint.rs) retains frozen
query rows, original requests, changed entity rows, instance progress,
the last dispatch's child decisions and observation times. It also keeps
each consumed registration with a digest of its instance, ticket, position
and observation. A changed observation still conflicts after compaction.
The host derives schedules and child requests from the pinned application,
checks stored rows and child stops against their contracts, reconstructs
wait registrations, repeats the last join and replays the remaining events.
A damaged checkpoint or invalid tail fails recovery before any delivery.

After opt-in, every 32 new events the host folds the tail into another
checkpoint. Each published file has at most 31 events left to replay.
The triggering delivery and checkpoint share the same synced temporary
file and atomic rename. Allow disk space for both files until replacement.
If publication fails, retry the same delivery. A retry after a lost reply
checks the retained receipt and validates the entire remaining tail.

This limits interpreter replay. The file still grows with captured rows,
instances and receipts. Startup reads and verifies the whole file and
rebuilds the schedules. Each write still replaces the whole file.
The separate scheduled-process journal is unchanged.

## Delivery and recovery contract

| Input | Durable effect |
| --- | --- |
| `start` | Bind the instance to a method and typed body. Capture one complete result under the approved physical plan. An empty bag takes the authored empty or success exit. |
| `advance` | Commit an inline batch or persist every child request in the next batch before executing any of them. |
| `execute` | Run one pending child identified by the batch ticket and original row position. Commit its local decisions with a wait or terminal reply. |
| `drain` | Run all unstarted siblings within the local worker budget. Already waiting or terminal children stay unchanged. |
| `resume` | Validate the child's registration and observation. Run the authored continuation until the next wait or exit. |
| `"compact"` | Checkpoint every instance and enable periodic compaction. |
| `null` | Inspect current progress. A terminal reply has an outcome and no next delivery. |
| `read` | Execute an admitted point projection against the current shared repository. |

The last reply joins the batch in the same commit. Only a successful return
of the declared case satisfies `returns`. A different case or authored
failure takes the parent's `else` exit after all siblings finish. The
child reply keeps its failure flag. In the example, `else .unavailable`
returns a normal parent outcome even when a child fails with `Expired`.

**A decline neither rolls back writes nor stops admitted siblings.** If X
declines while Y waits for a scan, Y can still resume and commit a write
before the parent returns `Unavailable`. Later batches never start.
An execution fault publishes none of that delivery's decisions. Retry
the same ticket.

Reuse the instance ID after a lost reply. An identical start or a previously
accepted ticket returns current status. A different body, wrong capture
or future batch fails. A new ID starts different work and can repeat
business effects. A failed initial capture leaves no durable observation.
Retrying it can see newer data. Once captured, the loop never reissues its
query. Each invocation still validates the deployment and approved pins.

The [Rust interpreter](src/plan/application/process.rs) accepts one fetch
of scalar rows, an optional nonempty guard, one partitioned parallel loop
and a terminal exit. The row body may use predicates, local point reads
and local transitions. Alternatively, its sole statement can invoke one
child with local tasks and [supported waits](src/plan/application/process/waits.rs).
All continuations must be reachable and acyclic. Register the child
in `workflows` with `.continueAttempt` and no endpoint. The host checks
all projected inputs and actual child entity keys before admitting work.
The [journal](src/host/runtime/durable.rs) replays
the event tail from the last checkpoint or the exact application seeds.
The application digest pins the workflow, entities and partition. Capture
identity also covers the physical pins, instance, method, arguments and
ordered rows. Restore rechecks the schedule, projected child
requests, waits, observations, exact replies, exits and final entity digest.
The snapshot and ordered tail share one file. There is no separate entity
write that can get ahead of the cursor.

Recovery checks the checkpoint receipt index and the accepted
observations in the tail. Each instance keeps activation data for only the current
or most recently joined batch. A batch number alone cannot distinguish
an exact retry from a conflicting observation. The journal retains both
the registration and its evidence. The `keyed-batches-v1` identifier is
SHA-256 over the compact JSON tuple of ticket, position and bound wait.
The field order and wire names are part of that format.

### Inspecting journal records

[Lean](../lean/Cohesive/Portable/JournalWire.lean) defines the persisted
records and the smaller set of inputs accepted from a driver. For example,
a resume supplies only the ticket, child position, registration and observation.
The Rust interpreter computes the reply, next wait and parent outcome.
[The encoding contract](../lean/design/Encoding.md#durable-journals-and-replay)
specifies omitted fields, explicit nulls and the original positional tuples.

The reader verifies the checksum and compares the stored model with the
generated writer byte for byte before replay. This requires one additional
linear pass over a journal, including its checkpoint. Existing writer
output remains usable. Keep the original file intact. Pretty-print a copy
for inspection, since even a re-sealed model with changed field order or
whitespace fails admission.

### Filesystem requirements

Use a private, trusted directory on a local Unix filesystem with file
locking, atomic rename and file and directory sync. The journal contains
plaintext requests, observations and query results. Checksums detect corruption. They
provide no authentication or protection against replacing a file with an
older valid history. Cooperating writers share one application lock.
Concurrent attempts can fail with a lock error. Retry the same delivery.
Instances share state and can interleave between deliveries, including
between two child commits. The query database is read-only and does not hold the workflow's entity state.

This target is for small local runs. There is no background
dispatcher, cross-host fencing, automatic migration, cancellation or
remote child execution. See the [C# comparison](RELATIONS-PARITY.md#recovering-a-captured-pass)
and [restart tests](../lean/Tests/DurablePacking.py).

## Run independent PostgreSQL workers

The [keyed PostgreSQL adapter](src/host/runtime/durable/postgres.rs) uses
the same application, frozen rows, child tickets, join, checkpoint format
and projection checks as the Unix driver. Each live child has its own
queue entry. With the packing example, workers can claim positions 0 and
2 in either order. Position 1 uses the same SKU as position 0 and becomes
eligible only after the first batch joins. A suspended child keeps its
place in the batch and releases its worker.

Build with the `databases` feature on Unix. Keep the application, query
binding, physical pins and seeded source database from the setup above.
Set `COHESIVE_JOURNAL_URL` to a private PostgreSQL database. Query source
and journal connections are independent. Start captures the query result
once per successful admission. A crash before admission can repeat the
query. The entity projection lives in the journal.

```sh
packing_pg() {
  cohesive-runtime resume-pg "$app" warehouse "$1" "$binding" "$pins"
}
echo '"install"' | packing_pg order-A
echo '{"start":{"method":"packByChild","body":{"orderId":"A","capacity":5}}}' | packing_pg order-A
echo '{"claim":30000}' | packing_pg '*'
```

Install the schema once. Each claim returns null or an object containing
`parent`, `key`, `delivery` and `run`. Send only the returned fence to the
returned parent. For example, if the reply names `order-A` with fence 42,
run `echo '{"run":42}' | packing_pg order-A`. Repeat claim and run from
independent workers. Use a specific parent in place of `'*'` for scoped
discovery. Poll with backoff when no eligible work is available. Use
`echo null | packing_pg order-A` to inspect progress. A null claim can
mean a timer, a pending signal, an outstanding lease or no matching work.

The Rust equivalents are `Runtime::install_keyed` and
`Runtime::resume_postgres` with a fresh query-bound runtime per operation.
Use trusted workers. Fences are database-wide sequence values and confer
no authentication. The lease duration is in milliseconds. A replacement
claim keeps the ticket key and changes the fence. An expired worker cannot
publish. Retrying a committed fence returns the latest parent status.
Database time drives timers and signal expiry. Deliver a scan via its
registered `resume` envelope using Unix epoch milliseconds. A delivery at
the deadline is eligible. The timeout becomes eligible one millisecond
later. The first committed observation consumes the registration.

Each repository pins one application and set of query plans. Workers
evaluate on private projections. Commit validates the repository version,
checks lease ownership and publishes the history, receipt and successor
tickets in one transaction. A competing publication forces a fresh replay
under the repository lock. Keep all parents sharing entities in the same
repository. This prototype serializes commits and rewrites the shared
journal. Use `"compact"` to bound the replay tail. Completed fences remain
in the work table for retries. The adapter has no retention collector or arbitrary nested child execution.

From `lean/`, put both binaries on PATH and run
`python3 Tests/Queries.py --live --postgres` with Docker and
`postgres:16-alpine` available. The packing tests start a new process per
operation and cover overlapping claims, lost workers, repeated completions,
shared parents, checkpoint recovery, scans and expiry.

## Cancel and compensate a keyed parent

[CancellablePacking](../lean/Examples/CancellablePacking.lean) opts into
the `cohesive/keyed-compensation` v1 finalizer contract. Build it in place
of DurablePacking in the setup above, generate its query pins and use a
fresh repository name with `resume-pg`. Keep the initial
`next.advance.capture` from the start reply. The following request cancels
a running parent, including one with leased or suspended children.

```sh
printf '{"cancel":"%s"}\n' "$capture" | packing_pg order-A
```

The repository lock orders cancellation against publication. If a worker
committed first, its accepted write participates in cleanup. If cancellation
committed first, the worker loses its fence. Unstarted children and entry
declines have no write to correct. A terminal parent rejects cancellation.
A repeated request with the same capture returns the recorded disposition.
The driver also recognizes previously committed signal and worker retries.
New observations cannot revive the parent.

The [linker](src/plan/application/process/correction.rs) admits a single
entry transition with a distinct refusal result. The private cleanup workflow
must use one transition on the same entity and key. Its fields come from
the frozen child input and its return and failure cases must match the
declared contract. Both calls are bound before any work runs. The example
subtracts only the units belonging to each accepted occurrence. See the
[Lean proofs](../lean/Examples/Proofs/Cancellation.lean) for the remaining
quantity and owner checks.

The [driver](src/host/runtime/durable/postgres/cancel.rs) visits eligible
positions in reverse batch and source order. It commits the corrected
checkpoint, cancellation receipt and queue removal in one transaction.
Inspect `cancellation.outcome` in the reply.

* `"cancelled"` means every listed position was corrected.
* `{"reconcile":{"position":0,"reason":"Conflict"}}` means a correction
  refused. The original writes remain intact, including any positions
  whose correction provisionally succeeded. The parent stops. An operator
  must resolve the conflict separately.

Storage or execution errors abort publication. Retry the same capture
after an uncertain response. Cancellation runs synchronously under the
repository lock. This profile excludes external effects, multi-write
children, detached cleanup and suspending finalizers. Older workers cannot
read a repository containing cancellation receipts. Deploy compatible
workers before using the new profile.
