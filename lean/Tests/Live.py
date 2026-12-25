"""Exercise the packaged SQLx drivers against the same fixtures as the SQL oracle."""
from contextlib import contextmanager, closing
import json
import os
import secrets
import sqlite3
import subprocess
import time

from Aggregates import (EXAMPLES, POSTGRES_SCHEMA, SQLITE_SCHEMA, compare,
                        seed_postgres, seed_sqlite, tables, values)
from Placement import joined_binding, literal, page_binding


@contextmanager
def temporary_postgres(image, *server_args):
    """A temporary, password-protected server published only to loopback."""
    def docker(*args, notices=False, **kwargs):
        result = subprocess.run(["docker", *args], check=True, timeout=60, text=True,
                                capture_output=True, **kwargs)
        return (result.stdout.strip(), result.stderr) if notices else result.stdout.strip()

    password = secrets.token_hex(24)
    cid = docker("run", "--pull=never", "--rm", "-d", "-e", "POSTGRES_PASSWORD",
                 "-p", "127.0.0.1::5432", image, *server_args,
                 env=os.environ | {"POSTGRES_PASSWORD": password})
    try:
        for _ in range(100):
            try:
                docker("exec", cid, "pg_isready", "-U", "postgres", "-h", "127.0.0.1")
                break
            except subprocess.CalledProcessError:
                time.sleep(0.2)
        else:
            raise AssertionError("PostgreSQL did not start")
        port = docker("port", cid, "5432/tcp").rsplit(":", 1)[1]

        def setup(sql, *, notices=False):
            return docker("exec", "-i", cid, "psql", "-U", "postgres", "-XqAt", "-v",
                          "ON_ERROR_STOP=1", input=sql, notices=notices)

        yield f"postgres://postgres:{password}@127.0.0.1:{port}/postgres?sslmode=disable", setup
    finally:
        docker("rm", "-f", cid)


@contextmanager
def postgres():
    """Prepare the relational adapter fixtures on the existing test profile."""
    with temporary_postgres("postgres:16-alpine") as (url, setup):
        setup(POSTGRES_SCHEMA)
        def verify_index(ddl, statement, args, name="reservation"):
            # Test eligibility on a tiny fixture without assuming production cost estimates.
            params = ", ".join(map(literal, args))
            plan = setup(f"{ddl} SET enable_seqscan = off; SET enable_bitmapscan = off; "
                         f"PREPARE page_plan AS {statement}; EXPLAIN EXECUTE page_plan({params});")
            if name == "fulfillment/demand-page":
                assert "Aggregate" in plan and "Sort" in plan, plan
                print("PostgreSQL grouped page", [l for l in plan.splitlines() if "Scan using" in l])
                return
            if name == "fulfillment/stock-page":
                assert "inventory" in plan and "Left Join" in plan, plan
            assert "Scan using page_seek" in plan and "Sort" not in plan, plan
            assert "quantity <=" in plan.split("Filter:")[0], plan
            print("PostgreSQL page index", plan)

        yield (url, verify_index,
               lambda fixture: setup("\n".join(seed_postgres(fixture))),
               lambda: setup("ALTER TABLE reservations RENAME TO held; "
                             "CREATE VIEW reservations AS SELECT r.* FROM held r "
                             "CROSS JOIN pg_catalog.pg_sleep(3);"))


def check(runtime, artifact, suites, package, with_postgres):
    import ApplicationQueries
    import DurablePacking
    application = ApplicationQueries.build(artifact.parent)
    durable = DurablePacking.build(artifact.parent)
    file = artifact.with_suffix(".db").resolve()
    missing = file.with_name("missing.sqlite")
    with closing(sqlite3.connect(file)) as db:
        db.executescript(SQLITE_SCHEMA)

        def seed(fixture):
            with db:
                seed_sqlite(db, fixture)

        def verify_index(ddl, statement, args, name="reservation"):
            if ddl:
                db.execute(ddl)
            plan = db.execute("EXPLAIN QUERY PLAN " + statement, args).fetchall()
            if name == "fulfillment/demand-page":
                assert "GROUP BY" in str(plan) and "ORDER BY" in str(plan), plan
                print("SQLite grouped page", [row for row in plan if "INDEX" in row[-1]])
                return
            if name == "fulfillment/stock-page":
                assert "scoped_inventory" in str(plan), plan
            assert "page_seek" in str(plan) and "TEMP B-TREE" not in str(plan), plan
            assert "quantity<" in str(plan), plan
            print("SQLite page index", plan)

        run(runtime, artifact, suites, package, "sqlite", {"COHESIVE_SQLITE_PATH": str(file)},
            verify_index, seed, lambda: db.execute("BEGIN EXCLUSIVE"), application, durable)
        assert not missing.exists()
    if with_postgres:
        with postgres() as (url, verify_index, seed_pg, stall):
            run(runtime, artifact, suites, package, "postgres", {"COHESIVE_POSTGRES_URL": url},
                verify_index, seed_pg, stall, application, durable)


def run(runtime, artifact, suites, package, provider, connection, verify_index, seed, stall,
        application, durable):
    deployment = EXAMPLES / (provider + ".json")
    domain = json.loads(deployment.read_text())["bindings"][0]["domain"]
    env = {k: v for k, v in os.environ.items() if not k.startswith(("COHESIVE_", "PG"))}
    env.update(connection, COHESIVE_DATABASE_DOMAIN=domain)
    count = 0

    def explain(name, config):
        package(artifact, suites[name]["model"])
        report = subprocess.check_output([runtime, "explain", artifact, config], timeout=10)
        return json.loads(report)

    def prepare(name, config=deployment):
        return explain(name, config)["physical"]

    def invoke(pin, partition, inputs, failure=None, config=deployment, **overrides):
        args = [runtime, "live", artifact, config, pin, partition]
        body = "".join(json.dumps(data) + "\n" for data in inputs)
        p = subprocess.run(args, input=body, text=True, env=env | overrides,
                           capture_output=True, timeout=30)
        if failure:
            assert p.returncode and not p.stdout and failure in p.stderr, (failure, p.stderr)
            assert "secret" not in p.stderr
            for value in connection.values():
                assert value not in p.stderr
            return
        assert p.returncode == 0, (provider, p.stderr)
        rows = [json.loads(line) for line in p.stdout.splitlines()]
        assert len(rows) == len(inputs), (provider, p.stderr, len(rows), len(inputs))
        return rows

    def compare_cases(name, cases, config=deployment):
        nonlocal count
        pin = prepare(name, config)
        for partition in sorted({c["partition"] for c in cases}):
            batch = [c for c in cases if c["partition"] == partition]
            inputs = [{"args": c["request"]["args"]} for c in batch]
            for case, actual in zip(batch, invoke(pin, partition, inputs, config=config)):
                compare(name, case, actual)
                count += 1

    # Apply the actual proposal once, then test the unchanged parameterized
    # statement and the live driver with the new evidence pinned.
    pages = page_binding(provider)
    config = artifact.with_suffix(".pages.json")
    config.write_text(json.dumps(pages))
    report = explain("fulfillment/reservation-page", config)
    advice = report["pageIndex"]
    stage = report["stages"][0]
    cases = suites["fulfillment/reservation-page"]["cases"]
    seed(tables(cases[0]))
    ddl = f'CREATE INDEX page_seek ON reservations ({advice["keySql"]});'
    verify_index(ddl, stage["statement"], values(cases[0], stage))
    pages["bindings"][0]["adapter"]["pageAccess"]["orderedIndexes"] = [advice["keys"]]
    config.write_text(json.dumps(pages))
    invoke(report["physical"], "west", [{"args": cases[0]["request"]["args"]}],
           "stale physical plan", config=config)
    for name in ("fulfillment/reservation-page", "startLines", "skipLines", "ascendingLines", "byLine"):
        compare_cases(name, suites[name]["cases"], config)

    # Join probes use the existing scoped inventory index. Only the grouping
    # input needs a new proposal. The aggregate result still requires a sort.
    pages = joined_binding(provider)
    pages["bindings"][0]["adapter"]["pageAccess"]["orderedIndexes"] = [advice["keys"]]
    config.write_text(json.dumps(pages))
    for name in ("fulfillment/stock-page", "fulfillment/demand-page"):
        cases = suites[name]["cases"]
        seed(tables(cases[0]))
        report = explain(name, config)
        stage = report["stages"][0]
        ddl = ""
        if name == "fulfillment/demand-page":
            group = next(iter(report["pageInputs"].values()))["groupInput"]["index"]
            ddl = f'CREATE INDEX page_group ON reservations ({group["keySql"]});'
            pages["bindings"][0]["adapter"]["pageAccess"]["orderedIndexes"].append(group["keys"])
            config.write_text(json.dumps(pages))
        verify_index(ddl, stage["statement"], values(cases[0], stage), name)

    for name in ("fulfillment/stock-page", "stockFirst", "fulfillment/demand-page", "demandFirst", "joinAfterSum",
                 "sumAfterJoin"):
        if name == "sumAfterJoin":
            del pages["bindings"][1]["adapter"]["pageAccess"]
            config.write_text(json.dumps(pages))
        cases = suites[name]["cases"]
        while cases:
            data = tables(cases[0])
            seed(data)
            compare_cases(name, [c for c in cases if tables(c) == data], config)
            cases = [c for c in cases if tables(c) != data]

    # An empty requested window cannot hide an over-budget source.
    pages["bindings"][0]["adapter"]["maxAggregateRows"] = 2
    config.write_text(json.dumps(pages))
    case = suites["fulfillment/demand-page"]["cases"][4]
    assert case["expected"] == {"rows": []}
    seed(tables(case))
    pin = prepare("fulfillment/demand-page", config)
    assert invoke(pin, "west", [{"args": case["request"]["args"]}], config=config) == [
        {"error": {"workLimit": 2}}]

    # Each process reads multiple requests through one pinned driver and pool.
    fixture = tables(suites["active"]["cases"][0])
    seed(fixture)
    for name in ("historical", "reservationIds", "selectedOrders", "active", "stats", "spread",
                 "counts", "filtered", "mean", "correlated", "joined", "lineCount", "rawTotals",
                 "joinedTotals", "byParent", "repeated", "scalar", "joinSingle",
                 "fulfillment/order-coverage"):
        cases = [c for c in suites[name]["cases"] if tables(c) == fixture]
        assert cases, name
        compare_cases(name, cases)

    inputs = [{"args": {"orderId": "A", "minimum": 0}}]
    pin = prepare("fulfillment/order-coverage")
    invoke("stale", "west", inputs, "stale physical plan")
    invoke(pin, "west", inputs, "mismatch", COHESIVE_DATABASE_DOMAIN="other")
    invoke(pin, "", inputs, "empty query partition")
    invoke(pin, "west", inputs, "row limit", COHESIVE_QUERY_MAX_ROWS="3")
    invoke(pin, "west", inputs, "byte limit", COHESIVE_QUERY_MAX_BYTES="1")
    invoke(pin, "west", inputs, "positive", COHESIVE_QUERY_MAX_ROWS="0")
    invoke(pin, "west", [inputs[0] | {"rows": {}}], "invalid database query input")
    invoke(pin, "west", [{"args": {"orderId": "A", "minimum": False}}], "Integer")
    if provider == "sqlite":
        missing = artifact.resolve().with_name("missing.sqlite")
        invoke(pin, "west", inputs, "connection failed", COHESIVE_SQLITE_PATH=str(missing))
    else:
        bad = "postgres://invalid:secret@127.0.0.1:invalid/path"
        invoke(pin, "west", inputs, "invalid PostgreSQL", COHESIVE_POSTGRES_URL=bad)
        invoke(pin, "west", inputs, "loopback IP",
               COHESIVE_POSTGRES_URL="postgres://example.invalid/db?sslmode=disable")

    pin = prepare("historical")
    invoke(pin, "west", [{"args": {"id": "A"}}], "row limit", COHESIVE_QUERY_MAX_ROWS="1")
    split = EXAMPLES / "split.json"
    pin = prepare("historical", split)
    invoke(pin, "west", inputs, "one admitted database statement", config=split)

    # The negative and positive extremes exercise the complete i64 path,
    # including legitimate semantic failures and a later cancelling sum.
    for case in suites["active"]["cases"]:
        quantities = [r[4] for r in tables(case)["reservations"]]
        if quantities in ([2**63 - 1, 1], [2**63 - 1, 1, -1], [-2**63, -1], [-2**63, 2**63 - 1]):
            seed(tables(case))
            compare_cases("active", [case])
    import ApplicationQueries
    ApplicationQueries.check(application, deployment, env, suites, seed)
    import DurablePacking
    DurablePacking.check(durable, deployment, env, suites, seed, application[1])
    if provider == "postgres":
        DurablePacking.check_keyed_postgres(durable[0], deployment, env, seed)
    # Force the read to block beyond its deadline. Neither backend may
    # publish a prefix on cancellation.
    seed(fixture)
    pin = prepare("fulfillment/order-coverage")
    stall()
    invoke(pin, "west", inputs, "timed out", COHESIVE_QUERY_TIMEOUT_MS="150")
    print(f"{provider} SQLx driver matched {count} Lean observations and admission, limit and timeout checks.")
