"""Cold-worker CDC conformance on a real logical WAL source and replica set."""
from contextlib import contextmanager
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time

from fulfillment.check import temporary_postgres
from rooted import package_model
from subscriptions import canonical

ROOT = Path(__file__).resolve().parents[2]


@contextmanager
def directory():
    def docker(*args):
        return subprocess.check_output(["docker", *args], text=True, timeout=45,
                                       stderr=subprocess.STDOUT).strip()

    cid = docker("run", "--pull=never", "--rm", "-d", "-p", "127.0.0.1::27017",
                 "mongo:8.0", "--replSet", "directory", "--bind_ip_all")
    try:
        def mongo(js):
            return docker("exec", cid, "mongosh", "--quiet", "fixture", "--eval", js)

        for _ in range(50):
            try:
                mongo('rs.initiate({_id:"directory",members:[{_id:0,host:"localhost:27017"}]})')
                break
            except subprocess.CalledProcessError:
                time.sleep(.25)
        mongo("while (!db.hello().isWritablePrimary) { sleep(100) }")
        port = docker("port", cid, "27017/tcp").rsplit(":", 1)[1]
        yield f"mongodb://127.0.0.1:{port}/fixture?directConnection=true&serverSelectionTimeoutMS=5000", mongo
    finally:
        docker("rm", "-f", cid)


def exercise(bin_dir):
    lean = ROOT / "lean"
    oracle = subprocess.check_output(
        ["lake", "env", "lean", "--run", "Tests/Nested.lean", "sync"], cwd=lean)
    _, *observations = map(json.loads, oracle.splitlines())
    with tempfile.TemporaryDirectory() as temp, \
            temporary_postgres("postgres:17-alpine", "-c", "wal_level=logical") as (ops, sql), \
            temporary_postgres("postgres:17-alpine") as (warehouse, target), directory() as (uri, mongo):
        artifact = Path(temp) / "search.cohesive"
        subprocess.run([bin_dir/"cohesive", "subscription", "Examples/LoadSearchCdc.lean", artifact],
                       cwd=lean, check=True, timeout=120)
        env = dict(os.environ, COHESIVE_RESOURCE_ops=ops, COHESIVE_RESOURCE_directory=uri,
                   COHESIVE_RESOURCE_warehouse=warehouse)

        def run(op, error=None, config=artifact):
            proc = subprocess.run([bin_dir/"cohesive-runtime", "subscription", config, op],
                                  capture_output=True, text=True, env=env, timeout=25)
            if error:
                assert proc.returncode and error in proc.stderr and not proc.stdout, (op, proc.stderr)
            else:
                assert not proc.returncode, (op, proc.stderr)
                return json.loads(proc.stdout)

        def check(i, state):
            assert state["through"] == i and state["pending"] is None, state
            assert state["result"]["extents"]["load/search"] == {
                row["Id"]: row for row in observations[i]}, state

        def feedback():
            return sql("SELECT confirmed_flush_lsn FROM pg_replication_slots WHERE slot_name='stops_search'")

        sql("""
            CREATE TABLE loads(id text PRIMARY KEY, reference text NOT NULL);
            CREATE TABLE stops(id text NOT NULL, load_id text NOT NULL,
                sequence bigint NOT NULL, facility_id text NOT NULL, PRIMARY KEY(load_id,id));
            INSERT INTO loads VALUES ('A','one'),('B','empty');
            INSERT INTO stops VALUES ('x','A',2,'late'),('a','A',1,'east'),('b','A',1,'east');
            ALTER TABLE loads REPLICA IDENTITY FULL;
            ALTER TABLE stops REPLICA IDENTITY FULL;
            CREATE PUBLICATION loads_pub FOR TABLE loads;
            CREATE PUBLICATION stops_pub FOR TABLE stops;
            SELECT pg_create_logical_replication_slot('loads_search','pgoutput');
            SELECT pg_create_logical_replication_slot('stops_search','pgoutput');
        """)
        mongo('db.facilities.insertOne({_id:"east",Name:"Pier"})')
        run("provision", "requires pre/post images")
        mongo('db.runCommand({collMod:"facilities",changeStreamPreAndPostImages:{enabled:true}})')
        # Leave only one invalid provider at a time, regardless of binding order.
        sql("ALTER TABLE stops REPLICA IDENTITY DEFAULT")
        run("provision", "incompatible publication")
        sql("ALTER TABLE stops REPLICA IDENTITY FULL")
        initial = run("provision")
        check(0, initial)
        # Cursor ownership follows binding IDs. Logical progress and events
        # always use input names, including for the renamed Load feed.
        cursors = json.loads(target("SELECT state->'cursors' FROM cohesive_sync_publications"))
        assert set(cursors) == {"load-events", "stops", "facilities"}, cursors
        # Preserve the binding and recompute the digest so recovery exercises
        # the cursor identity check itself. Restore the fixture before polling.
        pin, state = json.loads(target(
            "SELECT json_build_array(binding,state) FROM cohesive_sync_publications"))
        def save_state():
            digest = hashlib.sha256(canonical([pin, state])).hexdigest()
            payload = json.dumps(state)
            target(f"UPDATE cohesive_sync_publications SET state=$state${payload}$state$,digest='{digest}'")

        positions = state["cursors"]
        positions["loads"] = positions.pop("load-events")
        save_state()
        run("status", "subscription cursor identities changed")
        positions["load-events"] = positions.pop("loads")
        save_state()
        assert run("status") == initial
        model = json.loads(artifact.read_bytes())["model"]
        feeds = model["placement"]["source"]["feeds"]
        assert [f["id"] for f in feeds] == ["facilities", "load-events", "stops"]
        # Use valid package hashes to exercise admission and the durable pin.
        def repack():
            return package_model(Path(temp), canonical(model))

        assert run("status", config=repack()) == initial
        # A mixed deployment needs a witness on every input. PostgreSQL
        # cannot lend its transaction boundary or capacity to MongoDB.
        demand = {"guarantees": ["transactionAligned"], "minPageCapacity": 2, "minRetentionMs": 0}
        model["subscription"]["requirements"] = demand
        run("status", 'feed facilities input facilities via mongodb/change-stream@1: '
            r'feed.guaranteeUnavailable \"transactionAligned\", '
            'feed.limitExceeded pageCapacity required 2, available 1', repack())
        demand.update(guarantees=["inputOrder"], minPageCapacity=1)
        run("poll", "incompatible subscription", repack())
        del model["subscription"]["requirements"]
        feeds.reverse()
        run("status", "canonical order", repack())
        feeds.reverse()
        feeds[1]["id"] = "facilities"
        run("status", "duplicate change feed ID facilities for inputs facilities and loads", repack())
        feeds[1]["id"] = "other-loads"
        run("poll", "incompatible subscription", repack())
        assert run("provision") == initial
        run("retain", "independent feeds own capture")
        mongo('db.facilities.insertOne({_id:"late",Name:"New"})')
        check(1, run("poll"))
        prior = feedback()
        sql("UPDATE stops SET load_id='B' WHERE id='x'")
        # Reject the local publication. No feedback should reach the slot.
        target("""
            CREATE FUNCTION block() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RETURN NULL; END $$;
            CREATE TRIGGER fail BEFORE UPDATE ON cohesive_sync_publications
            FOR EACH ROW EXECUTE FUNCTION block();
        """)
        run("poll", "checkpoint was not persisted")
        assert feedback() == prior
        check(1, run("status"))
        # Lose the local confirmation after PostgreSQL accepted the feedback.
        target("""
            DROP TRIGGER fail ON cohesive_sync_publications;
            CREATE TRIGGER lost BEFORE UPDATE ON cohesive_sync_publications
            FOR EACH ROW WHEN (OLD.state ? 'pending') EXECUTE FUNCTION block();
        """)
        run("poll", "checkpoint was not persisted")
        pending = run("status")
        assert pending["through"] == 2 and pending["pending"] and feedback() != prior
        target("DROP TRIGGER lost ON cohesive_sync_publications")
        # Queue both events before reading. A lookup of current state would miss the update.
        mongo('db.facilities.updateOne({_id:"late"},{$set:{Name:"Updated"}});'
              'db.facilities.deleteOne({_id:"late"})')
        check(2, run("poll"))
        check(3, run("poll"))
        check(4, run("poll"))
        sql("DELETE FROM loads WHERE id='B'")
        check(5, run("poll"))
        check(5, run("poll"))
        sql("BEGIN; INSERT INTO loads VALUES ('B','new'); UPDATE loads SET reference='edited' WHERE id='B'; COMMIT")
        done = run("poll")
        assert done["through"] == 6 and done["result"]["extents"]["load/search"]["B"]["Reference"] == "edited"
        assert done["result"]["checkpoints"] == {"loads": 2, "stops": 1, "facilities": 3}
        # Lag on unrelated WAL is checkpointed first, then confirmed on the
        # next turn. No user-visible input counter should advance.
        old = feedback()
        sql("SELECT pg_switch_wal(); CHECKPOINT; SELECT pg_switch_wal(); CHECKPOINT")
        assert run("poll") == done and feedback() == old
        assert run("poll") == done and feedback() != old
        mongo('db.facilities.drop(); db.createCollection("facilities",{changeStreamPreAndPostImages:{enabled:true}})')
        run("poll", "MongoDB collection changed")
        assert run("status") == done
        # The next input is stops. Never split an oversized transaction or
        # acknowledge a prefix, even when every individual row fits.
        old = feedback()
        sql("INSERT INTO stops SELECT 'n'||i,'A',i,'east' FROM generate_series(1,101) i")
        run("poll", "transaction too large")
        assert run("status") == done and feedback() == old
        sql("SELECT pg_drop_replication_slot('stops_search')")
        run("poll", "incompatible publication")
        assert run("status") == done
        # Exercise an embedding host outside the runtime crate. Its only
        # extra provider is defined by the test package, outside built-ins.
        fixture = Path(temp) / "extension.jsonl"
        fixture.write_bytes(subprocess.check_output(
            ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/FeedExtension.lean"],
            cwd=lean, timeout=90))
        subprocess.run(["cargo", "test", "--locked", "--features", "mongodb",
                        "--test", "change_feed", "--", "--ignored"],
                       cwd=ROOT / "rust", check=True, timeout=600,
                       env=dict(env, EXTENSION_FIXTURE=str(fixture)))
    print("Mixed native pgoutput and MongoDB change stream recovery matched Lean")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT/"rust/target/debug")
    exercise(parser.parse_args().bin.resolve())
