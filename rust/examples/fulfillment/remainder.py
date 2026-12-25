"""Run the keyed HTTP transaction contract against a disposable PostgreSQL 17."""
import argparse
import contextlib
from concurrent.futures import ThreadPoolExecutor
import hashlib
import http.client
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import time

from check import ROOT, qualify, send, serve, temporary_postgres


def fixture():
    data = dict(orders=[], inventory=[], reservations=[])
    for key in ("legacy", "first", "absent", "many", "invalid", "unpacked", "shipped",
                "overflow", "duplicate", "race0", "race1", "race2"):
        status = {"unpacked": "Submitted", "shipped": "Shipped"}.get(key, "Packed")
        packed = status == "Packed"
        data["orders"].append(dict(id=key, status=status, held=packed,
                                   remaining=0 if status == "Shipped" else 2,
                                   released=int(packed), cancelledQuantity=0))
        sku = "widget" if key == "legacy" else f"sku-{key}"
        data["inventory"].append(dict(sku=sku, available=2**31-1 if key == "overflow" else 7))
        for n in range({"absent": 0, "many": 2}.get(key, 1)):
            data["reservations"].append(dict(id=f"line-{key}-{n}", sku=sku, orderId=key,
                                             quantity=1 if key == "invalid" else 3, released=False))
    return data


def package(tmp, raw):
    digest = hashlib.sha256(raw.encode()).hexdigest()
    path = tmp / digest
    path.write_text('{"sha256":"' + digest + '","model":' + raw + '}')
    return path


def publication(args, tmp, url, sql):
    """Exercise installed publication, writer failures, moves and operator recovery."""
    raw, bounded, eventual, search, remote = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "Tests/Publication.lean"],
        cwd=ROOT / "lean", text=True).splitlines()
    # Projection resources are asynchronous sinks. Capture still has one source authority.
    subprocess.run([args.host, "recommend-indexes", package(tmp, search)],
                   env={}, check=True, stdout=subprocess.DEVNULL)
    artifact = package(tmp, raw)
    env = dict(os.environ, COHESIVE_RESOURCE_primary=url, COHESIVE_SETUP="1")

    def run(action, model=artifact, reason=None):
        """Check admission failures separately from a missing database."""
        result = subprocess.run([args.host, action, model], env=env, timeout=15,
                                text=True, capture_output=True)
        if reason is None:
            assert result.returncode == 0, result.stderr
        else:
            assert result.returncode != 0 and reason in result.stderr, result.stderr

    def modified(section, **fields):
        """Repackage after altering one contract, forcing independent Rust admission."""
        model = json.loads(raw)
        owner = model["infrastructure"] if section == "materializations" else model
        owner[section][0].update(fields)
        return package(tmp, json.dumps(model, separators=(",", ":")))

    def query(**fields):
        """Keep the execution program unchanged while replacing its stored projection."""
        definition = json.loads(raw)["publications"][0]["query"]
        return modified("publications", query={**definition, **fields})

    run("inspect-infra", modified("materializedGets", path="/orders/{id}"), "ambiguous route")
    run("inspect-infra", modified("materializedGets", name="alias"), "duplicate name")
    run("inspect-infra", modified("materializedGets", target=dict(id="example/available", revision=2)),
        "unresolved materialized GET")
    run("inspect-infra", modified("materializations", resource="absent"), "source coordinator")
    run("inspect-infra", modified("materializations", target=dict(id="example/available", revision=2)),
        "missing exact materialization store")
    run("inspect-infra", modified("materializations", table="internal_state"), "dedicated table")
    run("inspect-infra", modified("materializations", columns=[["id","a"],["units","a"]]),
        "duplicate materialized column")
    run("inspect-infra", modified("materializations", columns=[["id","a"]]), "query layout")
    run("inspect-infra", query(targetRevision=6), "unresolved root")
    run("inspect-infra", modified("publications", key="held"), "source identity")
    run("inspect-infra", query(columns=[["id", "id"]]), "exactly one")
    for expression, problem in [
        (dict(entity="noSuchField"), "noSuchField"),
        (dict(command="released"), "released"),
        (dict(choose=[dict(lit=True), dict(lit=1), dict(lit=False)]), "expected Integer"),
        (dict(choose=[dict(lit=1), dict(lit=1), dict(lit=0)]), "expected Flag"),
        (dict(add=[dict(lit=1), dict(lit=1)]), "arithmetic"),
        (dict(lit=42), "conflicting publication query"),
    ]:
        run("inspect-infra", query(computed=[["id", dict(entity="id")], ["x", expression]]), problem)
    with serve(args, tmp, url, fixture(), artifact) as base:
        path = "/available/legacy"
        def compare(key, units, held, state):
            """Compare the direct evaluator and the SQL projection to explicit expectations."""
            expected = dict(id=key, units=units, held=held, state=state,
                            label="held" if held else "free")
            assert send(base, "GET", f"/direct/{key}", 200) == expected
            assert send(base, "GET", f"/available/{key}", 200) == expected
            assert send(base, "GET", f"/alias/{key}", 200) == expected

        compare("legacy", 1, True, "Packed")
        assert sql("SELECT count_units FROM available_orders WHERE order_key='legacy'") == "1"
        assert sql("SELECT state FROM internal_state WHERE ref='legacy'") == "Packed"
        send(base, "GET", "/internal_state/legacy", 404)
        # A route-only redeployment must reopen the same installation. The old
        # deployment revision is stale even though the storage contract matches.
        moved = package(tmp, raw.replace("/alias/{id}", "/renamed/{id}"))
        with serve(args, tmp, url, None, moved) as other:
            send(other, "GET", "/alias/legacy", 404)
            assert send(other, "GET", "/renamed/legacy", 200)["units"] == 1
            with contextlib.closing(http.client.HTTPConnection(other.removeprefix("http://"), timeout=10)) as conn:
                conn.request("GET", path, headers={"x-cohesive-revision": artifact.name})
                response = conn.getresponse()
                assert response.status == 412 and response.getheader("x-cohesive-revision") == moved.name
        compare("unpacked", 0, False, "Submitted")
        sql("""UPDATE cohesive.entities SET body=body || '{"held":false,"released":0}'
               WHERE key='race0'""")
        compare("race0", 2, False, "Packed")
        send(base, "POST", path, 405)
        send(base, "GET", path, 400, {})
        # A target write failure rolls back the source and its receipt.
        sql("ALTER TABLE available_orders ADD CONSTRAINT forced CHECK (count_units > 0) NOT VALID")
        send(base, "POST", "/orders/legacy/ship", 503, dict(quantity=1))
        assert sql("SELECT body->>'released' FROM cohesive.entities WHERE key='legacy'") == "1"
        assert sql("SELECT count(*) FROM cohesive.receipts") == "0"
        sql("ALTER TABLE available_orders DROP CONSTRAINT forced")
        send(base, "POST", "/orders/legacy/ship", 200, dict(quantity=1))
        compare("legacy", 0, True, "Packed")
        sql("""UPDATE cohesive.entities SET key='moved', body=body || '{"id":"moved"}'
               WHERE key='legacy'""")
        send(base, "GET", path, 404)
        assert send(base, "GET", "/available/moved", 200)["units"] == 0
        assert sql("SELECT count(*) FROM internal_state WHERE ref='legacy'") == "0"
        assert sql("SELECT state FROM internal_state WHERE ref='moved'") == "Packed"
        sql("DELETE FROM cohesive.entities WHERE key='moved'")
        assert sql("SELECT count(*) FROM internal_state WHERE ref='moved'") == "0"
        send(base, "GET", "/available/moved", 404)
        sql("DELETE FROM available_orders WHERE order_key='first'; INSERT INTO available_orders VALUES ('stale',42,false,'Packed','free')")
        send(base, "GET", "/available/first", 404)
        assert send(base, "GET", "/direct/first", 200)["units"] == 1
        run("resync", modified("materializations", table="elsewhere"), "deployment mismatch")
        assert sql("SELECT to_regclass('public.elsewhere') IS NULL") == "t"
        sql("DELETE FROM internal_state WHERE ref='first'")
        run("resync")
        assert sql("SELECT state FROM internal_state WHERE ref='first'") == "Packed"
        send(base, "GET", "/available/stale", 404)
        compare("first", 1, True, "Packed")
        sql("ALTER TABLE cohesive.entities DISABLE TRIGGER publish_row")
        run("inspect-infra", reason="publication trigger")
    print("Keyed publication passed admission, source rollback, moves, deletion, resync and drift checks")
    return (bounded, eventual), remote


def deferred(args, tmp, url, sql, raw, bounded):
    """Force a pending change through rollback, retry, downtime and competing hosts."""
    artifact = package(tmp, raw)
    path = "/available/legacy"
    pending = "SELECT count(*) FROM cohesive.publication_work"
    change = """UPDATE cohesive.entities SET body=body || '{"held":false,"released":0}' WHERE key='legacy'"""

    def drained():
        deadline = time.monotonic() + 5
        while sql(pending) != "0":
            assert time.monotonic() < deadline, "publication did not catch up"
            time.sleep(.05)

    with serve(args, tmp, url, fixture(), artifact, crash=True) as base:
        assert send(base, "GET", path, 200)["units"] == 1
        sql(f"BEGIN; {change}; ROLLBACK;")
        assert sql(pending) == "0"
        # Induce a target failure only. The independent synchronous view remains usable.
        sql("ALTER TABLE available_orders ADD CONSTRAINT forced CHECK (count_units < 2) NOT VALID")
        sql(change)
        assert send(base, "GET", "/direct/legacy", 200)["units"] == 2
        assert send(base, "GET", path, 200)["units"] == 1
        # Deterministically age the durable marker. Another source update must not reset it.
        sql("UPDATE cohesive.publication_work SET pending_since=clock_timestamp()-interval '1 hour'")
        sql(change)
        assert sql(pending) == "1"
        assert send(base, "GET", "/available/first", 200)["units"] == 1
        if bounded:
            assert send(base, "GET", path, 503)["code"] == "materializationStale"
            sql("DELETE FROM available_orders WHERE order_key='legacy'")
            assert send(base, "GET", path, 503)["code"] == "materializationStale"
            sql("UPDATE cohesive.publication_work SET pending_since=clock_timestamp()+interval '1 hour'")
            assert send(base, "GET", path, 503)["code"] == "materializationStale"
        else:
            assert send(base, "GET", path, 200)["units"] == 1
    assert sql(pending) == "1"
    sql("ALTER TABLE available_orders DROP CONSTRAINT forced")
    sql("""UPDATE cohesive.entities SET key='moved', body=body || '{"id":"moved"}'
           WHERE key='legacy'""")
    assert sql(pending) == "2"
    assert sql("SELECT count(*) FROM internal_state WHERE ref='moved'") == "1"
    # More than two claim batches. Race worker catch-up with a new committed value.
    sql("""INSERT INTO cohesive.entities(root,key,route,body)
           SELECT root,'bulk-'||n,route,body || jsonb_build_object('id','bulk-'||n)
           FROM cohesive.entities CROSS JOIN generate_series(1,150) n WHERE key='moved'""")
    assert sql(pending) == "152"
    with serve(args, tmp, url, None, artifact) as base, serve(args, tmp, url, None, artifact) as peer:
        sql("""UPDATE cohesive.entities SET body=body || '{"remaining":3}'
               WHERE key LIKE 'bulk-%'""")
        drained()
        assert sql("""SELECT count(*) FROM available_orders WHERE order_key LIKE 'bulk-%'
                      AND count_units=3""") == "150"
        send(base, "GET", path, 404)
        assert send(peer, "GET", "/available/moved", 200)["units"] == 2
        sql("""UPDATE cohesive.entities SET body=body || '{"held":true,"released":1}' WHERE key='moved';
               DELETE FROM cohesive.entities WHERE key='first';""")
        drained()
        assert send(base, "GET", "/available/moved", 200)["units"] == 1
        send(peer, "GET", "/available/first", 404)
    sql("DELETE FROM cohesive.entities WHERE key='moved'")
    assert sql(pending) == "1"
    env = dict(os.environ, COHESIVE_RESOURCE_primary=url, COHESIVE_SETUP="1")
    subprocess.run([args.host, "resync", artifact], env=env, check=True, timeout=20)
    assert sql(pending) == "0"
    assert sql("SELECT count(*) FROM available_orders WHERE order_key='moved'") == "0"
    sql("ALTER TABLE cohesive.publication_work SET UNLOGGED")
    check = subprocess.run([args.host, "inspect-infra", artifact], env=env,
                           capture_output=True, text=True, timeout=15)
    assert check.returncode and "publication_work" in check.stderr, check.stderr
    print("Deferred materialization passed", "bounded" if bounded else "eventual")


def independent(args, tmp, raw):
    """Bind two real servers. Fail both sides of the commit/settlement boundary."""
    from unittest.mock import patch

    def wait(predicate):
        deadline = time.monotonic() + 8
        while not predicate():
            assert time.monotonic() < deadline, "feed progress timeout"
            time.sleep(.05)

    with temporary_postgres("postgres:17-alpine") as (url, source), \
            temporary_postgres("postgres:17-alpine") as (other, target), \
            patch.dict(os.environ, COHESIVE_RESOURCE_reporting=other):
        artifact = package(tmp, raw)
        path = "/available/legacy"
        env = dict(os.environ, COHESIVE_RESOURCE_primary=url, COHESIVE_SETUP="1")

        def operator(action, reason=None, *files, **settings):
            result = subprocess.run([args.host, action, artifact, *files], env=env | settings,
                                    timeout=30, text=True, capture_output=True)
            if reason:
                assert result.returncode and reason in result.stderr, result.stderr
            else:
                assert result.returncode == 0, result.stderr
                return result.stdout

        pending = "SELECT count(*) FROM cohesive.feed_changes"
        value = "SELECT count_units FROM available_orders WHERE order_key='legacy'"
        change = """UPDATE cohesive.entities SET body=body || '{"held":false,"released":0}'
                    WHERE key='legacy'"""
        # The source commits capture before provisioning the remote baseline.
        # A collision must leave the foreign table alone and permit resync.
        seed = tmp / "source.json"
        seed.write_text(json.dumps(fixture()))
        target("CREATE TABLE available_orders(unrelated text)")
        operator("seed", "source committed", seed)
        assert source(pending) == str(len(fixture()["orders"]))
        target("DROP TABLE available_orders")
        operator("resync")
        assert source(pending) == "0"
        with serve(args, tmp, url, None, artifact, crash=True) as base:
            assert send(base, "GET", path, 200)["units"] == 1
            assert source("SELECT to_regclass('public.available_orders') IS NULL") == "t"
            assert target("SELECT to_regclass('cohesive.entities') IS NULL") == "t"
            assert "coalescedKeys" in operator("inspect-infra")
            operator("inspect-infra", "separate database", COHESIVE_RESOURCE_reporting=url)
            source(f"BEGIN; {change}; ROLLBACK;")
            assert source(pending) == "0"
            target("ALTER TABLE available_orders ADD CONSTRAINT forced CHECK (count_units < 2) NOT VALID")
            source(change)
            assert send(base, "GET", "/direct/legacy", 200)["units"] == 2
            assert target(value) == "1"
            source("UPDATE cohesive.feed_changes SET pending_since=now()-interval '1 hour'")
            assert send(base, "GET", path, 503)["code"] == "materializationStale"
            assert send(base, "GET", "/available/first", 200)["units"] == 1
            # Allow publication, but force the subsequent source acknowledgement to fail.
            source("""CREATE FUNCTION reject_ack() RETURNS trigger LANGUAGE plpgsql AS
                $$BEGIN RAISE EXCEPTION 'interrupt settlement'; END$$;
                CREATE TRIGGER reject_ack BEFORE DELETE ON cohesive.feed_changes
                FOR EACH ROW EXECUTE FUNCTION reject_ack()""")
            target("ALTER TABLE available_orders DROP CONSTRAINT forced")
            wait(lambda: target(value) == "2")
            assert source(pending) == "1"
            version = target("SELECT xmin FROM available_orders WHERE order_key='legacy'")
        source("DROP TRIGGER reject_ack ON cohesive.feed_changes")
        with serve(args, tmp, url, None, artifact) as base:
            wait(lambda: source(pending) == "0")
            assert target("SELECT xmin FROM available_orders WHERE order_key='legacy'") == version
            assert send(base, "GET", path, 200)["units"] == 2
            # A target trigger pauses delivery after the old source snapshot.
            # Its acknowledgement must leave the newer source change pending.
            target("""CREATE FUNCTION delay_change() RETURNS trigger LANGUAGE plpgsql AS
                $$BEGIN IF NEW.count_units=4 THEN PERFORM pg_sleep(2); END IF; RETURN NEW; END$$;
                CREATE TRIGGER delay_change BEFORE UPDATE ON available_orders
                FOR EACH ROW EXECUTE FUNCTION delay_change()""")
            source("""UPDATE cohesive.entities SET body=body||'{"remaining":4}' WHERE key='legacy'""")
            wait(lambda: target("SELECT count(*) FROM pg_stat_activity WHERE wait_event='PgSleep'") == "1")
            source("""UPDATE cohesive.entities SET body=body||'{"remaining":2}' WHERE key='legacy'""")
            wait(lambda: source(pending) == "0")
            assert target(value) == "2"
        source("""UPDATE cohesive.entities SET key='moved',body=body||'{"id":"moved"}'
                  WHERE key='legacy';
                  INSERT INTO cohesive.entities(root,key,route,body)
                  SELECT root,'bulk-'||n,route,body||jsonb_build_object('id','bulk-'||n)
                  FROM cohesive.entities CROSS JOIN generate_series(1,300) n WHERE key='moved'""")
        assert source(pending) == "302"
        with serve(args, tmp, url, None, artifact) as base, serve(args, tmp, url, None, artifact) as peer:
            source("""UPDATE cohesive.entities SET body=body||'{"remaining":3}' WHERE key LIKE 'bulk-%'""")
            wait(lambda: source(pending) == "0")
            send(base, "GET", path, 404)
            assert send(peer, "GET", "/available/moved", 200)["units"] == 2
            assert target("SELECT count(*) FROM available_orders WHERE order_key LIKE 'bulk-%' AND count_units=3") == "300"
        target("""DELETE FROM available_orders WHERE order_key='moved';
                  INSERT INTO available_orders VALUES ('extra',1,false,'Packed','free')""")
        source("DELETE FROM cohesive.entities WHERE key='first'")
        operator("resync")
        assert source(pending) == "0"
        assert target("SELECT count(*) FROM available_orders WHERE order_key IN ('extra','first')") == "0"
        assert target("SELECT count_units FROM available_orders WHERE order_key='moved'") == "2"
        target("UPDATE cohesive_projection.bindings SET receiver='foreign'")
        operator("inspect-infra", "origin mismatch")
        operator("resync", "origin mismatch")
        target("UPDATE cohesive_projection.bindings SET origin='foreign'")
        operator("inspect-infra", "origin mismatch")
        operator("resync", "origin mismatch")
        print("Independent materialization passed capture, replay, concurrent catch-up, repair and origin checks")


def service_operations(args, tmp, url, sql):
    """Check the declared shipping interface against a real entity commit and two atomic reads."""
    raw = subprocess.check_output(["lake", "env", "lean", "-DwarningAsError=true", "Tests/Services.lean"],
                                  cwd=ROOT / "lean", text=True).strip()
    artifact = package(tmp, raw)
    with serve(args, tmp, url, fixture(), artifact) as base:
        # Registered application dependencies remain unreachable through this service.
        send(base, "GET", "/inventory/widget", 404)
        send(base, "GET", "/orders/legacy", 404)
        order = "/orders/legacy"
        assert send(base, "POST", order + "/ship", 200, dict(quantity=1))["remaining"] == 1
        expected = dict(id="legacy", status="Cancelled", shipped=2, cancelled=1, outstanding=0)
        assert send(base, "POST", order + "/cancel-remainder", 200) == expected
        assert send(base, "GET", order + "/reservation-balance", 200) == expected
        assert sql("SELECT body->>'available' FROM cohesive.entities WHERE key='widget'") == "8"


def corrections(args, tmp, url, sql):
    """Run a Lean correction through HTTP and verify the committed row independently."""
    models = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "Tests/Keyed.lean"],
        cwd=ROOT / "lean", text=True).splitlines()
    raw, = (model for model in models if "corrections" in json.loads(model))
    sql("""
        CREATE TABLE picking_stock(location text, sku text, units integer NOT NULL,
            units_milli bigint, PRIMARY KEY(location,sku));
        INSERT INTO picking_stock VALUES ('X','a/b',2,NULL), ('Y','a/b',3,-1);
        CREATE FUNCTION rewrite_units() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF NEW.units_milli = 7 THEN NEW.units_milli := 8;
            ELSIF NEW.units_milli = 9 THEN NEW.units_milli := NULL;
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER rewrite BEFORE UPDATE ON picking_stock
            FOR EACH ROW EXECUTE FUNCTION rewrite_units();
    """)
    artifact = package(tmp, raw)
    ddl = subprocess.check_output([args.host, "lookup-schema", artifact], text=True)
    sql(ddl)
    sql(ddl)
    with serve(args, tmp, url, fixture(), artifact) as base:
        item = "/inventory/widget"
        with contextlib.closing(http.client.HTTPConnection(base.removeprefix("http://"), timeout=10)) as conn:
            conn.request("GET", item, headers={"x-cohesive-revision": "stale"})
            reply = conn.getresponse()
            assert reply.status == 412 and reply.getheader("x-cohesive-revision") == artifact.name
        original = dict(sku="widget", available=7)
        assert send(base, "GET", item, 200) == original
        sql("INSERT INTO order_limits VALUES ('missing',5),('Widget',3),('widget',100)")
        send(base, "GET", "/inventory/missing", 404)
        assert send(base, "GET", item, 200) == dict(original, maxPerOrder=100)
        sql("DELETE FROM order_limits WHERE sku='widget'")
        assert send(base, "GET", item, 200) == original
        sql("ALTER TABLE order_limits DROP CONSTRAINT order_limits_ceiling_check;"
            "INSERT INTO order_limits VALUES ('widget',0)")
        assert send(base, "GET", item, 500)["code"] == "executionFailed"
        sql("ALTER TABLE order_limits RENAME TO missing_limits")
        assert send(base, "GET", item, 503)["code"] == "repositoryUnavailable"
        sql("ALTER TABLE missing_limits RENAME TO order_limits")
        sql("ALTER TABLE order_limits DROP CONSTRAINT order_limits_pkey;"
            "UPDATE order_limits SET ceiling=1; INSERT INTO order_limits VALUES ('widget',2)")
        assert send(base, "GET", item, 500)["code"] == "executionFailed"
        path = "/stock/X/a%2Fb"
        assert send(base, "GET", path, 200) == {"milli": 2000}
        assert send(base, "GET", "/stock/Y/a%2Fb", 500)["code"] == "correctionMismatch"
        send(base, "PUT", "/stock/Z/a%2Fb", 404, {"milli": 1})
        send(base, "PUT", path, 400, {"milli": -1})
        assert send(base, "PUT", path, 200, {"milli": 375}) == {"milli": 375}
        for value in (7, 9):
            assert send(base, "PUT", path, 500, {"milli": value})["code"] == "correctionMismatch"
            # An independent writer must be able to lock the original row immediately.
            assert sql("SELECT units_milli FROM picking_stock WHERE location='X' FOR UPDATE NOWAIT") == "375"
        assert send(base, "GET", path, 200) == {"milli": 375}
        # A broken chunk fails during buffering, before JSON decoding.
        with contextlib.closing(http.client.HTTPConnection(base.removeprefix("http://"), timeout=10)) as conn:
            conn.request("PUT", path, b"invalid-chunk-size\r\n",
                         {"Transfer-Encoding": "chunked", "Content-Type": "application/json"})
            response = conn.getresponse()
            assert response.status == 400 and json.loads(response.read())["code"] == "unreadableBody"
        assert send(base, "PUT", path, 413, "x" * (2 * 1024 * 1024))["code"] == "bodyTooLarge"
        # PostgreSQL UTF-8 byte order places the private-use key first. Lean,
        # C# and the database window use UTF-16 ordinal tie-breaking instead.
        sql("""INSERT INTO picking_stock VALUES
            ('X','😀',1,4000000000), ('X','',1,4000000000), ('X','zero',0,0)""")
        total = 8000000375
        assert send(base, "GET", "/report/X", 200) == [
            dict(sku="😀", total=total, items=[dict(prior=0, units=4000000000)])]
        for key, sku, prior, units in (("%EE%80%80", "", 4000000000, 4000000000),
                                      ("a%2Fb", "a/b", 8000000000, 375),
                                      ("zero", "zero", total, 0)):
            assert send(base, "GET", "/report/X/" + key, 200) == dict(
                sku=sku, total=total, items=[dict(prior=prior, units=units)])
        send(base, "GET", "/report/X/absent", 404)
        assert send(base, "GET", "/report/missing", 200) == []
        for target in ("/report/X", "/report/X/zero"):
            with contextlib.closing(http.client.HTTPConnection(base.removeprefix("http://"), timeout=10)) as conn:
                conn.request("POST", target)
                response = conn.getresponse()
                assert response.status == 405 and response.getheader("Allow") == "GET"
                assert json.loads(response.read())["code"] == "methodNotAllowed"

        # Four rows fit exactly. A fifth UNION ALL row marks a tie in the
        # level-only ordering, even for a detail outside the tied pair.
        assert send(base, "GET", "/levels/X/zero", 500)["code"] == "executionFailed"
        sql("""INSERT INTO picking_stock VALUES
              ('X','more',1,NULL), ('overflow','a',1,9223372036854775807),
              ('overflow','b',1,1), ('escaped',repeat('😀',500),1,1);
            INSERT INTO picking_stock
              SELECT 'transfer', repeat('a',1500)||i,0,0 FROM generate_series(1,3) AS i;""")
        assert send(base, "GET", "/report/overflow", 500)["code"] == "executionFailed"
        # Exercise row, transfer and final web-encoded byte limits respectively.
        # The transfer limit applies even if all groups would be hidden.
        for target in ("/report/X/zero", "/report/transfer", "/report/escaped"):
            assert send(base, "GET", target, 422) == {"code": "ReadResultTooLarge"}
        sql("ALTER TABLE picking_stock RENAME TO offline_stock")
        for target in (path, "/report/X", "/report/X/zero"):
            assert send(base, "GET", target, 503)["code"] == "repositoryUnavailable"

    sql("ALTER TABLE offline_stock RENAME TO picking_stock")
    refused = subprocess.run([args.host, "serve", artifact], text=True, capture_output=True, timeout=10,
                             env=dict(os.environ, COHESIVE_ADDR="127.0.0.1:0", COHESIVE_RESOURCE_primary=url))
    assert refused.returncode and "order_limits" in refused.stderr, refused.stderr


def cardinality(args, tmp, url, sql):
    # The very same Lean definition runs under Workflow.runAtomic. A
    # provisional shipment exposes an accidental return in either error arm.
    raw = subprocess.check_output(["lake", "env", "lean", "-DwarningAsError=true",
                                   "Tests/Cardinality.lean"], cwd=ROOT / "lean", text=True).strip()
    with serve(args, tmp, url, fixture(), package(tmp, raw)) as base:
        before = sql("SELECT key,version,body FROM cohesive.entities ORDER BY ordinal")
        assert send(base, "POST", "/orders/absent/probe", 404) == {"code": "OrderMissing"}
        assert send(base, "POST", "/orders/many/probe", 409) == {"code": "OrderRemainderNotCancellable"}
        assert sql("SELECT key,version,body FROM cohesive.entities ORDER BY ordinal") == before
        assert sql("SELECT count(*) FROM cohesive.receipts") == "0"
        assert send(base, "POST", "/orders/legacy/probe", 200) == dict(
            id="legacy", status="Packed", shipped=2, cancelled=0, outstanding=1)
        assert sql("SELECT count(*) FROM cohesive.receipts") == "1"
    print("Cardinality handlers matched Lean for zero, one and many rows")


def admission(args, tmp, url):
    # Replace the digest so the reader has to validate the actual policy.
    def reject(index, value, reason):
        model = json.loads(args.artifact.read_bytes())["model"]
        model["program"]["endpoints"][3]["transaction"][index] = value
        raw = json.dumps(model, ensure_ascii=False, separators=(",", ":"))
        path = package(tmp, raw)
        result = subprocess.run([args.host, "inspect-infra", path], capture_output=True, timeout=15,
                                env=dict(os.environ, COHESIVE_RESOURCE_primary=url))
        assert result.returncode and reason in result.stderr, result.stderr

    reject(1, "get", b"GET transaction cannot execute a command")
    reject(4, [], b"invalid transaction binding")
    reject(4, [["OK", 200], ["OrderMissing", 404], ["OrderRemainderNotCancellable", 200]],
           b"transaction status conflicts with exit")
    reject(5, dict(id="orders/ship", revision=3), b"requires a workflow and a result query")


def picking(args, tmp):
    """Bind a live-table plan offline, including untrusted edits with a fresh digest."""
    subprocess.run(["lake", "build", "Examples.History"], cwd=ROOT / "lean", check=True)
    raw, history = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "Tests/Picking.lean"],
        cwd=ROOT / "lean", text=True).splitlines()
    subprocess.run([args.host, "recommend-indexes", package(tmp, history)], env={}, check=True,
                   stdout=subprocess.DEVNULL)

    def rejects(model, reason):
        path = package(tmp, json.dumps(model, separators=(",", ":")))
        result = subprocess.run([args.host, "recommend-indexes", path], env={}, capture_output=True)
        assert result.returncode and reason in result.stderr, result.stderr

    for change, reason in [
        (dict(maxRate=0), b"backfill controls"),
        (dict(path="/locations/{id}/pick-list"), b"overlapping backfill"),
        (dict(table="picking_line"), b"distinct tables"),
        (dict(ordinal="order_id"), b"integer ordinal"),
        (dict(outputs=[]), b"backfill"),
        (dict(outputs=[[dict(id="warehouse/assignment", revision=1), [["priority", "sku"]]]]),
         b"invalid backfill assignment"),
    ]:
        model = json.loads(history)
        model["infrastructure"]["backfill"].update(change)
        rejects(model, reason)
    subprocess.run([args.host, "recommend-indexes", package(tmp, raw)], env={}, check=True,
                   stdout=subprocess.DEVNULL)
    for change, reason in [
        (dict(keys=["key"]), b"incompatible read table key"),
        (dict(keys=["priority"]), b"incompatible read table key"),
        (dict(keys=["order_id", "order_id"]), b"invalid or duplicate read table"),
        (dict(table="x" * 64), b"invalid or duplicate read table"),
        (dict(subject=dict(id="warehouse/assignment", revision=2)), b"incompatible read table key"),
        (dict(subject=dict(id="example/order", revision=1)), b"invalid or duplicate read table"),
    ]:
        model = json.loads(raw)
        model["infrastructure"]["readTables"][0].update(change)
        rejects(model, reason)

    # Repeat the Lean missing-source cases after bypassing the authoring checks.
    model = json.loads(raw)
    tables = model["infrastructure"].pop("readTables")
    rejects(model, b"unbound query source 'warehouse/assignment'")
    for i, table in enumerate(tables):
        model["infrastructure"]["readTables"] = tables[:i] + tables[i + 1:]
        rejects(model, f"unbound query source '{table['subject']['id']}'".encode())
    return package(tmp, raw)


def bounded_picking(args, tmp, url, sql, artifact):
    """Exercise a plain HTTP view over ledger and external rows without publication."""
    sql("""
        CREATE TABLE picking_assignment(order_id text PRIMARY KEY, location text, priority integer);
        CREATE TABLE picking_line(id text PRIMARY KEY, order_id text, sku text, quantity integer);
        CREATE TABLE picking_stock(location text, sku text, units integer, PRIMARY KEY(location,sku));
        INSERT INTO picking_assignment VALUES ('a','X',7);
        INSERT INTO picking_line VALUES ('first','a','part',1),('second','a','part',1);
        INSERT INTO picking_stock VALUES ('X','part',2);
    """)
    order = dict(id="a", status="Packed", held=False, remaining=2, released=0, cancelledQuantity=0)
    seed = dict(orders=[order], inventory=[], reservations=[])
    path = "/locations/X/pick-list"
    with serve(args, tmp, url, seed, artifact) as base:
        expected = [dict(orderId="a", priority=7)]
        assert send(base, "GET", path, 200) == expected
        # Five contributing rows. Cross the old limit with unrelated orders.
        sql("""
            INSERT INTO cohesive.entities(root,key,route,body)
            SELECT root,'other-'||i,route,jsonb_set(body,'{id}',to_jsonb('other-'||i))
            FROM cohesive.entities CROSS JOIN generate_series(1,19996) i WHERE key='a';
            ANALYZE cohesive.entities;
        """)
        assert send(base, "GET", path, 200) == expected
        assert send(base, "GET", "/locations/Y/pick-list", 200) == []
        sql("UPDATE picking_stock SET units=1")
        assert send(base, "GET", path, 200) == []
        # The final take 50 cannot truncate a required input or hide overflow.
        sql("""
            INSERT INTO picking_assignment
            SELECT 'missing-'||i,'X',0 FROM generate_series(1,19996) i;
            ANALYZE picking_assignment;
        """)
        assert send(base, "GET", path, 500) == {"code": "ExecutionFailed"}
        assert send(base, "GET", "/locations/Y/pick-list", 200) == []


def owner_lookup(sql):
    """Inspect the actual nested trigger plans and reject collation-only matches."""
    trigger = (ROOT / "rust/src/host/postgres/transition.sql").read_text()
    # A point edit takes the scalar-array branch. Keep reltuples unknown
    # so the second edit takes the join branch, with enough rows to make a
    # parameterized index lookup cheaper than scanning the entire index.
    script = """
        BEGIN;
        CREATE SCHEMA cohesive;
        CREATE TABLE cohesive.page_keys(key text COLLATE "C" PRIMARY KEY, dirty bigint DEFAULT 0);
        CREATE FUNCTION cohesive.page_change() RETURNS bigint LANGUAGE sql AS 'SELECT 1::bigint';
        CREATE COLLATION english (provider=icu, locale='en-US');
        CREATE COLLATION insensitive (provider=icu, locale='und-u-ks-level2', deterministic=false);
        CREATE TABLE parent (id text COLLATE {parent_collation} PRIMARY KEY, page text)
            WITH (autovacuum_enabled=false);
        INSERT INTO parent VALUES ('A','upper'),('b','second'),('c','third'),
            (repeat('X',80),'long-upper'),(repeat('y',80),'long-exact');
        INSERT INTO parent SELECT i::text,i::text FROM generate_series(1,4096) i;
        INSERT INTO cohesive.page_keys(key) SELECT page FROM parent;
        CREATE TABLE child (owner text);
    """ + trigger + """
        CREATE TRIGGER invalidate AFTER INSERT ON child REFERENCING NEW TABLE AS new_rows
        FOR EACH STATEMENT EXECUTE FUNCTION cohesive.invalidate_page_set(
            '{"strategy":"through","parent":"parent","page":"page","key":"id","column":"owner"}');
        LOAD 'auto_explain';
        SET LOCAL enable_seqscan = off;
        SET LOCAL enable_hashjoin = off;
        SET LOCAL enable_mergejoin = off;
        SET LOCAL jit = off;
        SET LOCAL auto_explain.log_level = notice;
        SET LOCAL auto_explain.log_nested_statements = on;
        SET LOCAL auto_explain.log_min_duration = 0;
        INSERT INTO child VALUES ('a');
        SELECT count(*) FROM cohesive.page_keys WHERE dirty<>0;
        INSERT INTO child VALUES ('a'), ('b');
        SELECT key FROM cohesive.page_keys WHERE dirty<>0;
        UPDATE cohesive.page_keys SET dirty=0;
        INSERT INTO child VALUES (repeat('x',80)),(repeat('y',80));
        SELECT key FROM cohesive.page_keys WHERE dirty<>0;
        -- Exercise hashing separately from the index-eligibility check.
        SET LOCAL auto_explain.log_min_duration = -1;
        SET LOCAL enable_seqscan = on;
        SET LOCAL enable_hashjoin = on;
        SET LOCAL enable_nestloop = off;
        UPDATE cohesive.page_keys SET dirty=0;
        INSERT INTO child VALUES (repeat('x',80)),(repeat('y',80));
        SELECT key FROM cohesive.page_keys WHERE dirty<>0;
        -- Exceed the distinct-key budget using only short keys.
        INSERT INTO child SELECT i::text FROM generate_series(1,131073) i;
        SELECT count(*) FROM cohesive.page_keys WHERE dirty<>0;
        ROLLBACK;
    """
    for collation in ('"default"', "english", "insensitive"):
        result, plans = sql(script.replace("{parent_collation}", collation), notices=True)
        assert result.splitlines() == ["0", "second", "long-exact", "long-exact", "4097"], result
        owners = [s for s in plans.split("Query Text:") if "SELECT p.page FROM public.parent p" in s]
        assert len(owners) == 3, plans
        assert "ANY(" in owners[0] and "unnest(" in owners[1] and "GROUP BY keys.k" in owners[2], owners
        for plan in owners:
            assert "parent_pkey" in plan and "Index Cond: (id =" in plan, plan


def advice(args, tmp):
    """Exercise real Lean declarations before a database or resource URL exists."""
    raw, local, split, expected = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "Tests/IndexAdvice.lean"],
        cwd=ROOT / "lean", text=True).splitlines()
    baseline = package(tmp, raw)
    observation = tmp / "observations.json"

    def report(path, samples=None, error=None, host=args.host):
        command = [host, "recommend-indexes", path]
        if samples is not None:
            observation.write_text(json.dumps(samples))
            command.append(observation)
        result = subprocess.run(command, capture_output=True, timeout=15, env={})
        if error:
            assert result.returncode and error in result.stderr and not result.stdout, result
            return
        assert result.returncode == 0, result.stderr
        return json.loads(result.stdout)

    actual = report(baseline)
    [candidate], local_paths, split_paths = json.loads(expected)
    assert actual == dict(deployment=baseline.name, resource="primary", recommendations=[candidate])
    assert report(baseline, host=args.host.with_name("cohesive")) == actual
    assert report(args.artifact)["recommendations"] == []
    assert report(package(tmp, local))["recommendations"] == local_paths
    assert report(package(tmp, split))["recommendations"] == split_paths

    sample = dict(deployment=baseline.name, resource="primary", evidence="synthetic/write-heavy",
                  field=candidate["field"], subject=candidate["subject"],
                  baseline=dict(lookupMicros=100, writeMicros=50, storageBytes=200),
                  indexed=dict(lookupMicros=60, writeMicros=110, storageBytes=320))
    estimate = dict(evidence=sample["evidence"], lookupSavedMicros=40, writeAddedMicros=60,
                    netSavedMicros=-20, addedBytes=120)
    assert report(baseline, [sample])["recommendations"] == [dict(candidate, estimate=estimate)]
    report(args.artifact, [sample], b"deployment and resource")
    report(baseline, [sample, sample], b"duplicate")
    for change, reason in [
        (dict(resource="elsewhere"), b"deployment and resource"),
        (dict(subject=dict(candidate["subject"], revision=5)), b"recommendation"),
        (dict(field="id"), b"recommendation"),
        (dict(evidence=" "), b"evidence"),
        (dict(extra=True), b"unknown field"),
        (dict(indexed=dict(sample["indexed"], storageBytes=-1)), b"index observations"),
        (dict(indexed=dict(sample["indexed"], storageBytes=2**64-1)), b"exceeds i64"),
    ]:
        report(baseline, [dict(sample, **change)], reason)
    print("Offline index advice matched Lean, placement, declared coverage and paired workload costs")


def indexes(args, url, sql):
    """Compare compiled index requirements with the installed catalog, including drift."""
    env = dict(os.environ, COHESIVE_RESOURCE_primary=url)
    env.pop("COHESIVE_SETUP", None)

    def run(command, ok=True, setup=False):
        """Use the same CLI and pin as the service, without starting its listener."""
        result = subprocess.run([args.host, command, args.artifact], timeout=30, capture_output=True,
                                env=dict(env, COHESIVE_SETUP="1") if setup else env)
        assert (result.returncode == 0) == ok, (command, result.stderr)
        return result

    def inspect(ok):
        """Validate both the exit status and the evidence for this exact root."""
        result = run("inspect-infra", ok)
        if not ok:
            assert b"indexMismatch" in result.stderr
        [index] = json.loads(result.stdout)["indexes"]
        assert index["valid"] == ok and index["root"] == "example/reservation"
        assert index["field"] == "orderId"
        return index["name"]

    name = inspect(True)
    assert name.startswith("ix_text_") and name[8:].isalnum()
    before = sql("SELECT pin FROM cohesive.deployment")
    sql(f"DROP INDEX cohesive.{name}")
    inspect(False)
    assert b"COHESIVE_SETUP=1" in run("prepare-indexes", False).stderr
    inspect(False)
    for method, field, collation, owner in [
            ("btree", "orderId", "C", "example/reservation"),
            ("hash", "sku", "C", "example/reservation"),
            ("hash", "orderId", "POSIX", "example/reservation"),
            ("hash", "orderId", "C", "example/order")]:
        sql(f"""CREATE INDEX {name} ON cohesive.entities USING {method}
                ((body ->> '{field}') COLLATE "{collation}") WHERE root='{owner}'""")
        inspect(False)
        run("prepare-indexes", False, setup=True)
        inspect(False)
        sql(f"DROP INDEX cohesive.{name}")
    for _ in range(2):
        run("prepare-indexes", setup=True)
        assert inspect(True) == name
    assert before == sql("SELECT pin FROM cohesive.deployment")
    print("Index setup, drift and requalification passed")


def exercise(args, tmp, url, sql):
    admission(args, tmp, url)

    def snapshot():
        return sql("SELECT key,version,body FROM cohesive.entities ORDER BY ordinal; "
                   "SELECT count(*) FROM cohesive.receipts")

    def cancel(key, status=200):
        return send(base, "POST", f"/orders/{key}/cancel-remainder", status)

    def ship(key, status=200):
        return send(base, "POST", f"/orders/{key}/ship", status, dict(quantity=1))

    def balance(key, status=200):
        return send(base, "GET", f"/orders/{key}/reservation-balance", status)

    def check(key, shipped):
        expected = dict(id=key, status="Cancelled", shipped=shipped, cancelled=3-shipped, outstanding=0)
        before = snapshot()
        assert cancel(key) == balance(key) == expected
        assert snapshot() == before
        assert send(base, "GET", f"/orders/{key}", 200) == dict(
            id=key, status="Cancelled", held=False, remaining=0, released=0)
        sku = "widget" if key == "legacy" else f"sku-{key}"
        assert send(base, "GET", f"/inventory/{sku}", 200)["available"] == 10-shipped
        ship(key, 409)

    def race(left, right):
        barrier = threading.Barrier(2)

        def run(action):
            barrier.wait(timeout=5)
            return action()

        with ThreadPoolExecutor(2) as pool:
            return list(pool.map(run, (left, right)))

    with serve(args, tmp, url, fixture(), crash=True) as base:
        before = snapshot()
        send(base, "POST", "/orders/legacy/cancel-remainder", 400, {})
        send(base, "GET", "/orders/legacy/cancel-remainder", 405)
        balance("missing", 404)
        cancel("missing", 404)
        for key in ("absent", "many", "invalid"):
            balance(key, 409)
            cancel(key, 409)
        for key in ("unpacked", "shipped", "overflow"):
            balance(key)
            cancel(key, 409)
        assert snapshot() == before

        # Hide the source row after credit. The final projection must see
        # the change and roll everything back, including the trigger's delete.
        sql("""
          CREATE FUNCTION hide_line() RETURNS trigger LANGUAGE plpgsql AS $$
          BEGIN
            DELETE FROM cohesive.entities WHERE key = 'line-legacy-0';
            RETURN NEW;
          END $$;
          CREATE TRIGGER hide_line AFTER UPDATE ON cohesive.entities
          FOR EACH ROW WHEN (NEW.key = 'widget') EXECUTE FUNCTION hide_line();
        """)
        assert cancel("legacy", 409) == {"code": "ExpectedSingleResult"}
        assert snapshot() == before
        sql("DROP TRIGGER hide_line ON cohesive.entities")

        # Raise only at COMMIT, after both decisions and the response query.
        sql("""
          CREATE FUNCTION reject_credit() RETURNS trigger LANGUAGE plpgsql AS $$
          BEGIN RAISE EXCEPTION 'credit refused'; END $$;
          CREATE CONSTRAINT TRIGGER reject_credit AFTER UPDATE ON cohesive.entities
          DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.key = 'widget')
          EXECUTE FUNCTION reject_credit();
        """)
        cancel("legacy", 503)
        assert snapshot() == before
        sql("DROP TRIGGER reject_credit ON cohesive.entities")
        assert balance("legacy") == dict(id="legacy", status="Packed", shipped=1, cancelled=0, outstanding=2)
        assert cancel("legacy") == balance("legacy")
        check("legacy", 1)
        ship("first")
        assert balance("first") == dict(id="first", status="Packed", shipped=2, cancelled=0, outstanding=1)
        assert cancel("first") == balance("first")
        check("first", 2)

        first, second = race(lambda: cancel("duplicate"), lambda: cancel("duplicate"))
        assert first == second
        check("duplicate", 1)
        for key in ("race0", "race1", "race2"):
            result, shipment = race(lambda: cancel(key), lambda: ship(key, (200, 409)))
            assert result == balance(key)
            check(key, 2 if "remaining" in shipment else 1)
        assert sql("SELECT version,body->>'quantity' FROM cohesive.entities WHERE key='line-legacy-0'") == "1|3"

    indexes(args, url, sql)
    with serve(args, tmp, url, None) as base:
        check("legacy", 1)
        check("first", 2)
        # A large unrelated bag must not crowd out the two matching rows.
        # A large matching bag still breaches the acquisition limit before
        # either a partial result or a cardinality outcome can escape.
        sql("""
          INSERT INTO cohesive.entities (root, key, route, body)
          SELECT root, 'extra-' || i, route,
                 jsonb_set(body, '{id}', to_jsonb('extra-' || i))
          FROM cohesive.entities CROSS JOIN generate_series(1, 20000) AS i
          WHERE key = 'line-many-0'
        """)
        check("legacy", 1)
        cancel("many", 503)
        balance("many", 503)
        # Selected document fields still undergo route validation.
        sql("UPDATE cohesive.entities SET route=ARRAY['wrong'] WHERE key='line-legacy-0'")
        balance("legacy", 503)
        cancel("legacy", 503)
    print("HTTP transactions passed admission, rollback, replay, restart and shipment races")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT / "rust/target/release")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        tmp = Path(directory)
        args.artifact = tmp / "remainder.cohesive"
        args.host = args.bin.resolve() / "cohesive-runtime"
        subprocess.run([args.bin.resolve() / "cohesive", "deployment", "Examples/Remainder.lean",
                        args.artifact], cwd=ROOT / "lean", check=True)
        advice(args, tmp)
        ranked = picking(args, tmp)
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            bounded_picking(args, tmp, url, sql, ranked)
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            owner_lookup(sql)
            qualify("live_page_gate", url, args.artifact)
            exercise(args, tmp, url, sql)
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            cardinality(args, tmp, url, sql)
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            service_operations(args, tmp, url, sql)
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            corrections(args, tmp, url, sql)
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            policies, remote = publication(args, tmp, url, sql)
        independent(args, tmp, remote)
        for raw, bounded in zip(policies, (True, False), strict=True):
            with temporary_postgres("postgres:17-alpine") as (url, sql):
                deferred(args, tmp, url, sql, raw, bounded)
