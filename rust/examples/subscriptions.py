"""Crash boundaries with two independent PostgreSQL servers and a fresh worker per call."""
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import subprocess
import tempfile

from fulfillment.check import temporary_postgres


def exercise(host, cases):
    with temporary_postgres("postgres:17-alpine") as (provider, source), \
            temporary_postgres("postgres:17-alpine") as (target, publication), \
            tempfile.TemporaryDirectory() as tmp:
        env = dict(os.environ, COHESIVE_RESOURCE_events=provider, COHESIVE_RESOURCE_warehouse=target)
        for kind, plan, fixture, setup in cases:
            name = setup["name"]
            request, *expected = map(json.loads, fixture)
            baseline, pages = request["baseline"], request["pages"]
            config = Path(tmp) / name
            config.write_bytes(json.dumps(setup).encode())
            cmd = [host, kind, plan, "subscription"]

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
                assert state["result"]["revision"] == json.loads(plan.read_bytes())["sha256"]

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
            other = Path(tmp) / (name + "-reader")
            other.write_text(json.dumps(dict(setup, name=name + "-reader", settlement="cursor")))
            run("poll", settings=other, error="missing or incompatible subscription")
            compare(run("provision", settings=other), 0)
            changed = Path(tmp) / "changed"
            changed.write_text(json.dumps(dict(setup, settlement="cursor")))
            run("provision", settings=changed, error="incompatible subscription")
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
            if kind == "migration":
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
            source(f"UPDATE cohesive_sync_sources SET contract='changed' WHERE stream='{setup['stream']}'")
            run("poll", error="retained source changed")
            assert run("status") == done
            publication(f"UPDATE cohesive_sync_publications SET state=state-'result' WHERE name='{name}'")
            run("poll", error="checkpoint changed")
    print("Durable PostgreSQL subscriptions, independent readers and lost acknowledgement recovery passed")
