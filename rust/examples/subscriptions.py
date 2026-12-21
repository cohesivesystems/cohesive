"""Crash boundaries with two independent PostgreSQL servers and a fresh worker per call."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from copy import deepcopy
import hashlib
import json
import os
import sqlite3
from pathlib import Path
import subprocess
import tempfile

from fulfillment.check import temporary_postgres


def canonical(value):
    return json.dumps(value, separators=(",", ":"), sort_keys=True, ensure_ascii=False).encode()


def check_streams(host, lean, entry, config):
    # Inspection must work without resource credentials or a running source.
    expected = subprocess.check_output(
        ["lake", "env", "lean", "--run", entry, "streams"], cwd=lean, timeout=45)
    actual = subprocess.check_output([host, "subscription", config, "streams"], env={}, timeout=15)
    assert json.loads(actual) == json.loads(expected)
    return json.loads(actual)


def shared_history(lean, package, run):
    """Two Lean projections share capture while progress and receipts remain private."""
    fixtures = subprocess.check_output(
        ["lake", "env", "lean", "--run", "Tests/Nested.lean", "readers"], cwd=lean, timeout=45)
    numbers, keys = fixtures.splitlines()
    first, second = package(numbers), package(keys)
    assert run("streams", settings=first) == run("streams", settings=second)
    old = {"id": "A", "reference": "one"}
    new = {"id": "A", "reference": "two"}
    baseline = {"loads": [old]}
    epoch = run("retain", value=baseline, settings=first)["epoch"]
    assert run("retain", value=baseline, settings=second)["epoch"] == epoch
    page = {"position": 1, "changes": [{"input": "loads", "before": old, "after": new}]}
    assert run("append", epoch, value=page, settings=first)["ordinal"] == 1
    assert run("append", epoch, value=page, settings=second)["ordinal"] == 1
    left = run("provision", settings=first)
    right = run("provision", settings=second)
    assert left["result"]["extents"] == {"dispatch/numbers": {"A": {"Number": "one"}}}
    assert right["result"]["extents"] == {"dispatch/keys": {"A": {"Key": "A"}}}
    assert left["through"] == right["through"] == 0
    latest = run("poll", settings=first)
    assert latest["through"] == 1
    assert latest["result"]["extents"] == {"dispatch/numbers": {"A": {"Number": "two"}}}
    assert run("status", settings=second) == right
    assert run("poll", settings=second)["through"] == 1
    assert run("status", settings=first) == latest

    # An independently revised view can read the source. It may never
    # silently adopt a different publication under the same consumer ID.
    changed = json.loads(keys)
    changed["subscription"]["target"] = json.loads(numbers)["subscription"]["target"]
    run("provision", settings=package(canonical(changed)), error="incompatible subscription")
    for field in ("revision", "key", "layout"):
        changed = json.loads(keys)
        sub = changed["subscription"]
        root = sub["maintain"]["view"]["root"]
        if field == "revision":
            sub["sourceSchema"]["revision"] += 1
        elif field == "key":
            root["key"] = "reference"
        else:
            root["fields"].append(["extra", "text"])
        run("provision", settings=package(canonical(changed)), error="incompatible retained source")
    print("Two independently pinned views shared a retained log and isolated their progress")


def exercise(host, lean, package, cases):
    with temporary_postgres("postgres:17-alpine") as (provider, source), \
            temporary_postgres("postgres:17-alpine") as (target, publication), \
            tempfile.TemporaryDirectory() as tmp:
        env = dict(os.environ, COHESIVE_RESOURCE_events=provider,
                   COHESIVE_RESOURCE_warehouse=target, COHESIVE_RESOURCE_alias=target)
        for entry, fixture, graph in cases:
            config = Path(tmp) / (Path(entry).stem + ".cohesive")
            subprocess.run([host.with_name("cohesive"), "subscription", entry, config],
                           cwd=lean, check=True, timeout=90)
            streams = check_streams(host, lean, entry, config)
            model = json.loads(config.read_bytes())["model"]
            setup = model["subscription"]
            name = setup["target"]["id"]
            # The subscription uses the same logical graph as offline replay,
            # without its MongoDB transfer or table acquisition configuration.
            assert setup["maintain"] == graph
            revision = hashlib.sha256(canonical(graph)).hexdigest()
            request, *expected = map(json.loads, fixture)
            baseline, pages = request["baseline"], request["pages"]
            cmd = [host, "subscription"]

            def changed(**fields):
                return package(canonical(dict(model, subscription=dict(setup, **fields))))

            def run(*args, value=None, error=None, settings=config):
                proc = subprocess.run([*cmd, settings, *args], env=env, capture_output=True, text=True,
                                      input=json.dumps(value) if value is not None else None, timeout=15)
                if error:
                    assert proc.returncode and error in proc.stderr and not proc.stdout, (args, proc)
                    return
                assert not proc.returncode, (args, proc.stderr)
                return json.loads(proc.stdout)

            def compare(state, index):
                observation = expected[index]
                if isinstance(observation, list):
                    extents = {"load/search": {row["Id"]: row for row in observation}}
                else:
                    extents = {k: {row["id"]: row for row in rows} for k, rows in observation.items()}
                positions = {p["changes"][0]["input"]: p["position"] for p in pages[:index]}
                assert state["through"] == index and state["epoch"] == epoch, state
                assert state["result"]["extents"] == extents, state
                assert state["result"]["checkpoints"] == positions, state
                assert state["result"]["revision"] == revision

            if "view" in graph:
                shared_history(lean, package, run)
            epoch = run("retain", value=baseline)["epoch"]
            assert run("retain", value=baseline)["epoch"] == epoch
            run("append", epoch, value=dict(pages[0], position=2), error="skipped retained position")
            for i, page in enumerate(pages, 1):
                assert run("append", epoch, value=page)["ordinal"] == i
            assert run("append", epoch, value=pages[0])["ordinal"] == 1
            run("append", epoch, value=dict(pages[0], changes=2 * pages[0]["changes"]),
                error="conflicting retained page")
            initial = run("provision")
            compare(initial, 0)
            assert run("provision") == initial
            other = changed(target=dict(setup["target"], id=name + "-reader"), settlement="cursor")
            assert run("streams", settings=other) == streams
            run("poll", settings=other, error="missing or incompatible subscription")
            compare(run("provision", settings=other), 0)
            run("provision", settings=changed(settlement="cursor"), error="incompatible subscription")
            run("status", settings=changed(target=dict(setup["target"], revision=2)),
                error="incompatible subscription")
            # A resource alias that happens to reach the same server cannot
            # silently adopt an existing consumer's publication.
            moved = deepcopy(model)
            moved["placement"]["publication"]["postgres"] = "alias"
            run("status", settings=package(canonical(moved)), error="incompatible subscription")
            # Even a valid graph with identical names and a different revision
            # cannot consume the old stream or load the previous checkpoint.
            revised = deepcopy(graph)
            projection = revised["migration"][0]["projection"] if "migration" in graph else revised["view"]
            projection["target"]["revision"] += 1
            stale = changed(maintain=revised)
            run("status", settings=stale, error="incompatible subscription")
            run("provision", settings=stale, error="incompatible retained source")
            # A projection edit under the original revision must also be fenced.
            projection["target"]["revision"] -= 1
            columns = projection["root"]["columns"]
            columns[1][1] = columns[0][1]
            run("status", settings=changed(maintain=revised), error="incompatible subscription")
            assert run("status") == initial
            # Reject a suppressed local checkpoint. Neither destination nor
            # receipt may advance even if the projection was fully evaluated.
            publication("""
                CREATE OR REPLACE FUNCTION block_sync() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN RETURN NULL; END $$;
                CREATE TRIGGER no_checkpoint BEFORE UPDATE ON cohesive_sync_publications
                FOR EACH ROW EXECUTE FUNCTION block_sync();
            """)
            run("poll", error="checkpoint was not persisted")
            assert run("status") == initial
            publication("DROP TRIGGER no_checkpoint ON cohesive_sync_publications")
            receipt = f"SELECT ordinal,receipt FROM cohesive_sync_receipts WHERE consumer='{name}'"
            assert source(receipt) == ""
            # Provider unavailable after local commit. A restart must settle
            # this exact publication before it even considers the next page.
            source("""
                CREATE OR REPLACE FUNCTION reject_ack() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN RAISE EXCEPTION 'provider unavailable'; END $$;
                CREATE TRIGGER no_ack BEFORE INSERT ON cohesive_sync_receipts
                FOR EACH ROW EXECUTE FUNCTION reject_ack();
            """)
            run("poll", error="PostgreSQL operation failed")
            pending = run("status")
            compare(pending, 1)
            assert pending["pending"] and source(receipt) == ""
            assert run("provision") == pending
            run("poll", error="PostgreSQL operation failed")
            assert run("status") == pending
            source("DROP TRIGGER no_ack ON cohesive_sync_receipts")
            # Accept the receipt remotely, then lose its local confirmation.
            publication("""CREATE TRIGGER lost_ack BEFORE UPDATE ON cohesive_sync_publications
                FOR EACH ROW EXECUTE FUNCTION block_sync()""")
            run("poll", error="checkpoint was not persisted")
            assert source(receipt) == "1|" + pending["pending"]
            assert run("status") == pending
            publication("DROP TRIGGER lost_ack ON cohesive_sync_publications")
            # A response for the same position alone is insufficient.
            source(f"UPDATE cohesive_sync_receipts SET receipt='wrong' WHERE consumer='{name}'")
            run("poll", error="source rejected settlement")
            assert run("status") == pending
            source(f"UPDATE cohesive_sync_receipts SET receipt='{pending['pending']}' WHERE consumer='{name}'")
            assert run("poll") == dict(pending, pending=None)
            compare(run("status", settings=other), 0)
            for i in range(2, len(pages) + 1):
                done = run("poll")
                compare(done, i)
                assert done["pending"] is None
            assert run("poll") == done == run("provision")
            # Two workers compete for a cursor-only subscription. Every page
            # is committed exactly once. Neither worker owes provider receipts.
            with ThreadPoolExecutor(2) as pool:
                states = list(pool.map(lambda _: run("poll", settings=other), pages))
            for i, state in enumerate(sorted(states, key=lambda x: x["through"]), 1):
                compare(state, i)
            assert run("status", settings=other) == done
            assert source(f"SELECT count(*) FROM cohesive_sync_receipts WHERE consumer='{name}-reader'") == "0"
            if "migration" in graph:
                # An independent subscription to the same PostgreSQL log
                # promotes both destinations through one SQLite generation.
                local = Path(tmp) / "local.cohesive"
                compiler = [host.with_name("cohesive"), "subscription", entry, local, "--placement"]
                subprocess.run([*compiler, "local"], cwd=lean, check=True, timeout=90)
                local_model = json.loads(local.read_bytes())["model"]
                assert local_model["subscription"]["maintain"] == graph
                failed = subprocess.run([*compiler, "unknown"], cwd=lean, capture_output=True, timeout=90)
                assert failed.returncode and json.loads(local.read_bytes())["model"] == local_model
                file = Path(tmp) / "warehouse.db"
                file.touch()
                env["COHESIVE_RESOURCE_local"] = str(file)

                def step(*args, error=None):
                    return run(*args, error=error, settings=local)

                local_initial = step("provision")
                compare(local_initial, 0)
                assert step("provision") == local_initial
                with closing(sqlite3.connect(file)) as db:
                    def head():
                        return db.execute("SELECT generation FROM cohesive_sync_heads").fetchone()[0]

                    def assert_single():
                        assert db.execute("SELECT count(*) FROM cohesive_sync_generations").fetchone() == (1,)

                    initial_head = head()
                    # Reject the switch after the candidate has been staged.
                    db.execute("""CREATE TRIGGER block BEFORE UPDATE ON cohesive_sync_heads
                                BEGIN SELECT RAISE(IGNORE); END""")
                    step("poll", error="checkpoint was not persisted")
                    assert step("status") == local_initial and head() == initial_head
                    assert_single()
                    db.execute("DROP TRIGGER block")
                    # Fail promotion of confirmation only. The source has
                    # already accepted the receipt when the second switch fails.
                    db.execute(f"""CREATE TRIGGER lost BEFORE UPDATE ON cohesive_sync_heads
                        WHEN OLD.generation != {initial_head} BEGIN SELECT RAISE(IGNORE); END""")
                    step("poll", error="checkpoint was not persisted")
                    debt = step("status")
                    compare(debt, 1)
                    local_receipt = "SELECT ordinal,receipt FROM cohesive_sync_receipts WHERE consumer='local-orders'"
                    assert debt["pending"] and source(local_receipt) == "1|" + debt["pending"]
                    assert head() > initial_head and step("provision") == debt
                    assert_single()
                    db.execute("DROP TRIGGER lost")
                    assert step("poll") == dict(debt, pending=None)
                    for i in range(2, len(pages) + 1):
                        compare(step("poll"), i)
                    assert step("status") == done
                    assert_single()
                    # Racing workers serialize before inspecting the source.
                    cursor = deepcopy(local_model)
                    cursor["subscription"]["target"]["id"] = "sqlite-reader"
                    cursor["subscription"]["settlement"] = "cursor"
                    reader = package(canonical(cursor))
                    compare(run("provision", settings=reader), 0)
                    with ThreadPoolExecutor(2) as pool:
                        observed = list(pool.map(lambda _: run("poll", settings=reader), pages))
                    for i, state in enumerate(sorted(observed, key=lambda s: s["through"]), 1):
                        compare(state, i)
                    assert db.execute("SELECT count(*) FROM cohesive_sync_generations").fetchone() == (2,)
                print("SQLite atomic promotion, aborted handoff, receipt retry and competing writers passed")

                # Only rename one contributor to a shared customer. Failure
                # of the derived extent blocks both extents and settlement.
                rename = pages[2]["changes"][0]
                undo = dict(rename, before=rename["after"], after=rename["before"])
                broken = dict(pages[2], position=4, changes=[undo])
                last_receipt = source(receipt)
                run("append", epoch, value=broken)
                run("poll", error="conflicting identity")
                assert run("status") == done and source(receipt) == last_receipt
                source(f"DELETE FROM cohesive_sync_pages WHERE epoch='{epoch}' AND ordinal={len(pages)+1}")
                run("poll", error="retained page missing")
                assert run("status") == done
            # Replacing the provider must never look like an idle source.
            source(f"UPDATE cohesive_sync_sources SET contract='changed' WHERE stream='{setup['source']}'")
            run("poll", error="retained source changed")
            assert run("status") == done
            publication(f"UPDATE cohesive_sync_publications SET state=state-'result' WHERE name='{name}'")
            run("poll", error="checkpoint changed")
    print("Durable PostgreSQL subscriptions, independent readers and lost acknowledgement recovery passed")
