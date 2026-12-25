# Run a Lean query against SQLite or PostgreSQL

The native SDK includes `cohesive-runtime live`. For a source build use
`cargo build --locked --features databases` in `rust/`. The default host
and the browser build omit SQLx. The feature adds both providers and
bundles SQLite.

## Try order coverage

Run this from an unpacked SDK with `bin/` on PATH, or from `lean/` with
the native binaries on PATH. Python creates a fresh fixture using the
[same schema as the conformance tests](../lean/Tests/Aggregates.py).
Only the fixture setup writes data.

```sh
work=$(mktemp -d)
query="$work/coverage.cohesive"
binding=Examples/Placement/sqlite.json
cohesive query Examples/Queries.lean "$query"
cohesive-runtime explain "$query" "$binding" > "$work/plan.json"
pin=$(python3 -c 'import json,sys; print(json.load(sys.stdin)["physical"])' < "$work/plan.json")

unset COHESIVE_POSTGRES_URL
export COHESIVE_DATABASE_DOMAIN=orders-local
export COHESIVE_SQLITE_PATH="$work/coverage.sqlite"
PYTHONPATH=Tests python3 - <<'PY'
import os, sqlite3
from Aggregates import SQLITE_SCHEMA, seed_sqlite

with sqlite3.connect(os.environ["COHESIVE_SQLITE_PATH"]) as db:
    db.executescript(SQLITE_SCHEMA)
    seed_sqlite(db, {
        "orders": [("A", "west", "Draft", 0), ("C", "west", "Draft", 1)],
        "inventory": [("X", "west", 5, 0)],
        "reservations": [("r1", "west", "A", "X", 2, False, 0),
                         ("r2", "west", "A", "Y", 1, False, 1)],
    })
PY
cohesive-runtime live "$query" "$binding" "$pin" west <<'JSON'
{"args":{"orderId":"A","minimum":0}}
{"args":{"orderId":"C","minimum":0}}
{"args":{"orderId":"D","minimum":0}}
JSON
```

A has two lines. X has `"stock":{"available":5,"covered":true}` and Y
has `"stock":null`.
C exists with `lines: []`. D yields `{"rows":[]}`. Each input line
runs one [grouped, correlated query](AGGREGATES.md) in its own statement
snapshot. The process reuses a single connection when possible.

The local example takes the pin directly from `explain`. For deployment,
review [placement](PLACEMENT.md), retain the approved physical fingerprint
and pass it independently. The host must authorize the partition and verify
the database, effective role, schema, indexes and ordering guarantees behind
the domain. A matching label alone cannot establish these facts.

## Connect PostgreSQL

Use the same artifact with `Examples/Placement/postgres.json` and its own
approved pin. Supply `COHESIVE_POSTGRES_URL` from the deployment's secret
store using a read-only role with access to the example tables in `public`.
With `query` from above and `POSTGRES_PIN` set to that deployment's pin, run

```sh
unset COHESIVE_SQLITE_PATH
export COHESIVE_DATABASE_DOMAIN=orders
cohesive-runtime live "$query" Examples/Placement/postgres.json "$POSTGRES_PIN" west <<'JSON'
{"args":{"orderId":"A","minimum":0}}
JSON
```

The [SQLx driver](src/plan/query/live/driver.rs) verifies the certificate
and hostname using native trust roots. Explicit `sslmode=disable` requires
a loopback IP such as `127.0.0.1`. Each checkout checks PostgreSQL 16,
UTF8 and read-only mode and sets a server statement timeout. The data
query uses qualified relations and the session search path is `pg_catalog`.
SQLite requires an absolute path to an existing file. It uses a read-only
handle, query-only mode, a 250 ms busy timeout and a VM progress callback.

## Serve a linked application

[OrderQueries.lean](../lean/Examples/OrderQueries.lean) registers three typed
catalog operations from [shared declarations](../lean/Examples/Shared/Queries.lean).
Coverage and demand have identical standalone and embedded placement
reports. The third query supplies active reservation lines to packing.
The same `demand` definition backs an HTTP read, a
workflow guard and a typed result binding. The endpoint name and URL stay out of the query plan.

```lean
def demand := CatalogQuery.mk "fulfillment/active-demand" 1 location% activeDemand

def checkDemand : Workflow DemandFilter DemandStatus :=
  workflow "fulfillment/check-demand" 1 fun request => do
    require exists demand { orderId := request.orderId, minimum := request.minimum } else .absent
    return .present
```

Continue in the shell from **Try order coverage**, with that SQLite file
and domain. A read-only POST takes the named fields directly. JSON Lines
uses the same object in `body`. Neither accepts snapshot rows or a partition
override. This example fixes the scope to `west` in Lean.

```sh
app="$work/orders.cohesive"
binding=Examples/Placement/sqlite.json
pins="$work/pins.json"
cohesive build Examples/OrderQueries.lean "$app"
cohesive-runtime explain-queries "$app" "$binding" > "$work/plans.json"
python3 - "$work/plans.json" "$pins" <<'PY'
import json, sys
plans = json.load(open(sys.argv[1]))
assert all(plan["location"] == "database" for plan in plans.values())
with open(sys.argv[2], "w") as out:
    json.dump({name: plan["physical"] for name, plan in plans.items()}, out)
PY
cohesive-runtime stdio "$app" "$binding" "$pins" <<'JSON'
{"method":"coverage","body":{"orderId":"A","minimum":0}}
{"method":"checkDemand","body":{"orderId":"A","minimum":3}}
JSON
```

The second result is `Absent`. The largest active total per SKU in this
fixture is two. Start the HTTP host in the same shell.

```sh
cohesive-runtime run "$app" "$binding" "$pins"
```

From a second terminal, request the matching demand rows and check the
same threshold in the workflow. The first response contains X with two
units. The second returns `{"outcome":"Present"}`.

```sh
curl -fsS -H 'Content-Type: application/json' -d '{"orderId":"A","minimum":2}' http://127.0.0.1:8787/orders/demand
curl -fsS -H 'Content-Type: application/json' -d '{"orderId":"A","minimum":2}' http://127.0.0.1:8787/orders/check
```

For local editing, stop the host and run
`cohesive dev Examples/OrderQueries.lean "$binding" "$pins"`.
Each entry edit rechecks the links, placement and pins before publishing
the routes, workflows and readers together. A rejected revision leaves the
previous application live. Restart after changing imports or only the
deployment files. To switch to PostgreSQL, change the connection settings
and binding as described above, then review fresh plans for that deployment.

### Use query rows in a workflow

Order A has two demand groups. Picking requires that *all* groups fit
the supplied capacity before assigning *any* slot. Fetch once and use
the same rows in both passes.

```lean
def planPicks : Workflow PickingRequest PickingResult :=
  workflow "fulfillment/plan-picks" 1 fun request => do
    let lines ← fetch demand { orderId := request.orderId, minimum := 0 }
    require nonempty lines else .empty

    for line in lines do
      require line.units <= request.capacity else .oversized

    parallel for line in lines limit 4 do
      require call assign(line.sku) { orderId := request.orderId, units := line.units } else .unavailable
    return .assigned
```

The empty case is explicit because a plain `for` skips an empty result
and continues. Removing the guard here would report `Assigned` for an
order with no demand. A failed `require` inside the first loop returns
`Oversized` from the workflow before the assignment loop starts.

The catalog determines the types of `line.sku` and `line.units`. The
[assignment transition](../lean/Examples/Shared/Picking.lean) owns the
unit refinement and occupied-slot guard. In each pass the interpreter
validates all derived keys and command payloads before executing the
first row. The demand query groups by SKU within the requested order.
This makes each assignment independent. If different rows could write the
same slot, the host would return 422 before starting any assignments.

With a limit of four, an occupied slot in the first four rows yields
`Unavailable` after those four finish. Row five never starts. Other
assignments in the same batch can succeed and stay committed. Use plain
`for` when each row must succeed before the next starts.

The `review` workflow distinguishes missing and ambiguous results.

```lean
let line ← require one lines else
  | .empty => return .absent
  | .many => return .multiple
```

Only the single-row case reaches the next statement with `line` in scope. With the same HTTP host
running, try two thresholds and inspect the local assignment.

```sh
curl -fsS -H 'Content-Type: application/json' -d '{"orderId":"A","minimum":0}' http://127.0.0.1:8787/orders/review
curl -fsS -H 'Content-Type: application/json' -d '{"orderId":"A","minimum":2}' http://127.0.0.1:8787/orders/review
curl -fsS -H 'Content-Type: application/json' -d '{"orderId":"A","capacity":2}' http://127.0.0.1:8787/orders/pick
curl -fsS http://127.0.0.1:8787/picks/X
```

On a fresh host these return `Multiple`, `Standard`, `Assigned` and
`{"orderId":"A","units":2}`. Repeating the pick returns `Unavailable`.
The SQL data stays unchanged. Restarting clears the local assignments.

### Pack repeated SKUs in order

The [packing workflow](../lean/Examples/Shared/Packing.lean) reads individual
reservations. The database uses a scoped order lookup, filters out released
lines and returns the rest in ordinal order. A slot can receive several
lines for the same SKU.

```lean
def packOrder : Workflow PickingRequest PackingResult :=
  workflow "fulfillment/pack-order" 1 fun request => do
    let lines ← fetch reservations { orderId := request.orderId, minimum := 0 }
    require nonempty lines else .empty
    parallel for line in lines partition by line.sku limit 2 do
      require call packLine(line.sku) {
        orderId := request.orderId, units := line.quantity, capacity := request.capacity
      } else .unavailable
    return .packed
```

With an empty host, consider lines X × 2, X × 3, Y × 1 and capacity four.
The first batch packs two units of X and one of Y. The second X would
raise the total to five, so the workflow returns `Unavailable`. Both
earlier writes remain. Reversing the X lines leaves three units of X.
The limit bounds concurrent rows across SKUs. Each SKU has one place
in a batch, and different keys must still access independent writable
entities. This rule applies within one loop invocation.

To try the successful path, continue on the running host from the picking
example. Its fixture has one X line and one Y line. Packing adds each
quantity to the existing assignment.

```sh
curl -fsS -H 'Content-Type: application/json' -d '{"orderId":"A","capacity":4}' http://127.0.0.1:8787/orders/pack
curl -fsS http://127.0.0.1:8787/picks/X
```

Expect `Packed` and `{"orderId":"A","units":4}`. The example demonstrates
incremental commits. Replaying a successful request can add the same
quantities again if capacity permits. For retries across restarts, use
[durable packing](DURABLE.md) with a stable instance ID.

### What the host checks

- `Runtime::load` checks the application and embedded logical definitions
  without credentials. `Runtime::explain_queries` returns the placement
  report per ID. The example derives pins for a disposable fixture. In a
  deployment, review the reports independently and retain the approved
  ID-to-fingerprint map. The application digest covers the composed model,
  including its scope and routes. A query pin covers its own model and
  placement. Check both when deploying a revision.
- `Runtime::decode_query_pins` reads the generated `QueryPins` map. The CLI
  rejects duplicate IDs even when the same name uses different JSON escapes.
  The durable journal retains the same map and checks it on recovery.
- `Runtime::with_queries` accepts one deployment and one trusted driver
  for all registered catalog queries. The CLI shares a pool of up to eight
  connections. Missing, stale, extra or mismatched bindings fail before
  serving. Connections open lazily. The first read can still fail if
  credentials, database access or session requirements are invalid.
- The HTTP adapter returns 200 with ordered `rows`, 422 for invalid query
  arguments or a named evaluation failure, and 503 for provider or result
  budget failures. Malformed workflow inputs return 400. The published
  application digest travels in `x-cohesive-revision`. Supplying a stale
  digest on a request yields 412.
- `require exists` tests the complete top-level result. An existing order
  with no lines still counts as a row. Only an empty bag takes the rejection
  edge. Failures abort the workflow and retain any earlier independent
  commits. Each query gets one statement snapshot, including in parallel
  branches. The ephemeral interpreter provides no cross-step snapshot,
  shared transaction or durable replay. In-memory entity writes do not
  update the database.
- `fetch` waits for a complete, validated result within the query budgets.
  Each binding lives for one workflow invocation. Traversals reuse the
  captured scalar fields. Each occurrence retains its result position.
  Parallel iterations can finish in a different order.
  Nested collections, optional values, nested traversal and scheduling
  inside a row action are outside this profile.
- The local host has no authentication. A fixed application partition is
  appropriate for this isolated example. Keep the service on loopback.
  This example uses unrestricted signed integers, so browser client
  generation rejects it under the existing JavaScript safe-integer policy.

## Execution contract

Choose exactly one connection variable. A Rust host can share
`SqlxDriver::postgres` or `SqlxDriver::sqlite` across requests with a
positive pool capacity and [bind a reader](README.md#run-a-catalog-query).
The pool opens lazily. Only a single complete database placement qualifies.
Pin, domain, dialect and request checks precede database access. The driver
binds values separately from SQL and streams one JSON column to the
[result validator](src/plan/query/live/result.rs). It discards interrupted
connections. There is no retry, mixed execution or local fallback.

| Positive integer setting | Default | Scope per invocation |
| --- | ---: | --- |
| `COHESIVE_QUERY_MAX_ROWS` | 10000 | Top-level and collected rows combined |
| `COHESIVE_QUERY_MAX_BYTES` | 8388608 | JSON cell bytes received from the provider |
| `COHESIVE_QUERY_TIMEOUT_MS` | 10000 | Driver future including pool acquisition |

These bounds protect publication. An engine can materialize a large cell
before the byte check. Native cancellation is best effort and provider work
can continue past the deadline. A protocol, limit or driver error stops the
standalone `live` CLI without emitting a partial result for that line. Named query failures
are complete observations and the next input can still run.

Run `python3 Tests/Queries.py --live` for SQLite. Add `--postgres` with
Docker running and `postgres:16-alpine` already pulled to include a
disposable server on loopback. The [live suite](../lean/Tests/Live.py)
uses local fixtures and ignores existing database credentials.
