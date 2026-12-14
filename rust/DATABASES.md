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
CLI without emitting a partial result for that line. Named query failures
are complete observations and the next input can still run.

Run `python3 Tests/Queries.py --live` for SQLite. Add `--postgres` with
Docker running and `postgres:16-alpine` already pulled to include a
disposable server on loopback. The [live suite](../lean/Tests/Live.py)
uses local fixtures and ignores existing database credentials.
