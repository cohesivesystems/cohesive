"""Cross-process tests of the same Lean tender against both publication stores."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
from hashlib import sha256
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "lean/Tests"))
from Live import temporary_postgres
from participants import participants

VECTORS = json.loads((ROOT / "rust/src/plan/conversation_vectors.json").read_text())
BROKER, CARRIER, MANAGER = (p["role"]["id"] for p in VECTORS["program"]["participants"])


def qualify(binary, artifact, resource, inject, repair):
    def run(operation, *args, body=None, error=None, deployment=artifact):
        result = subprocess.run(
            [binary, "protocol", deployment, operation, *args],
            env=os.environ | {"COHESIVE_RESOURCE_tenders": str(resource)},
            input=json.dumps(body), capture_output=True, timeout=30, text=True,
        )
        if error:
            assert result.returncode != 0 and error in result.stderr, (operation, result)
        else:
            assert result.returncode == 0, (operation, result.stderr)
            return json.loads(result.stdout)

    def send(instance, observation, **options):
        actor = observation["input"]["message"]["sender"]["id"]
        return run("send", instance, actor, body=observation, **options)

    def check(expected):
        assert run("status", "t1") == expected["status"]
        for view in expected["views"]:
            assert run("view", "t1", view["role"]["id"]) == view

    path, expiry = VECTORS["paths"][:2]
    assert run("start", "t1", "10") == path["initial"]["status"]
    check(path["initial"])
    run("start", "t1", "11", error="conflictingStart")
    # Repackage a valid new revision. The old instance must still be found,
    # and the new program must neither read it nor start over in its place.
    model = json.loads(artifact.read_text())["model"]
    model["target"]["revision"] += 1
    encoded = json.dumps(model, separators=(",", ":"))
    changed = artifact.with_name("revised.cohesive")
    changed.write_text(json.dumps({"model": model, "sha256": sha256(encoded.encode()).hexdigest()},
                                  separators=(",", ":")))
    assert run("explain", deployment=changed)["target"] == model["target"]
    run("status", "t1", deployment=changed, error="incompatibleJournal")
    run("start", "t1", "10", deployment=changed, error="incompatibleJournal")
    sent = path["steps"][0]["observation"]
    run("send", "t1", MANAGER, body=sent, error="wrongSender")
    run("timeout", "t1", body=sent, error="expectedTimeout")
    run("view", "t1", "unknown", error="unknownRole")
    run("send", "t1", BROKER, body=dict(sent, successor="approved"), error="unknown field")
    # Interrupt publication after locking and computing the next state.
    inject()
    try:
        send("t1", sent, error="failed")
    finally:
        repair()
    check(path["initial"])

    expected = path["initial"]
    for step in path["steps"]:
        obs = step["observation"]
        options = {"error": "protocol." + step["error"]} if "error" in step else {}
        if obs["input"] == "timeout":
            run("timeout", "t1", body=obs, **options)
        else:
            send("t1", obs, **options)
        if not options:
            expected = step["expected"]
        check(expected)

    # The sender loses its acknowledgement. An equal retry after completion
    # returns its current projection without creating a second receipt.
    inject()
    try:
        assert send("t1", sent) == run("view", "t1", BROKER)
        assert run("start", "t1", "10") == expected["status"]
    finally:
        repair()
    assert len(run("view", "t1", MANAGER)["messages"]) == 2
    assert len(run("view", "t1", CARRIER)["messages"]) == 2

    def retarget(observation):
        obs = deepcopy(observation)
        obs["ticket"]["instanceId"] = "race"
        return obs

    run("start", "race", "10")
    send("race", retarget(sent))
    timeout = retarget(expiry["steps"][1]["observation"])
    reply = retarget(expiry["steps"][-1]["observation"])

    def compete(timer):
        try:
            if timer:
                run("timeout", "race", body=timeout)
            else:
                send("race", reply)
            return True
        except AssertionError as exc:
            if "protocol.stale" not in str(exc):
                raise
            return False

    with ThreadPoolExecutor(max_workers=2) as workers:
        timer, carrier = workers.map(compete, [True, False])
    assert timer != carrier
    state = run("status", "race")["state"]
    assert state == ({"finish": {"outcome": "expired"}} if timer else {"enter": {"phase": "request"}})
    check(expected)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT / "rust/target/release")
    parser.add_argument("--postgres", action="store_true")
    args = parser.parse_args()
    binary = args.bin.resolve() / "cohesive-runtime"
    with tempfile.TemporaryDirectory() as directory:
        tmp = Path(directory)

        def build(*provider):
            artifact = tmp / "tender.cohesive"
            subprocess.run([binary.with_name("cohesive"), "protocol", "Examples/TenderService.lean",
                            artifact, *provider], cwd=ROOT / "lean", check=True)
            return artifact

        local = tmp / "journal.db"
        local.touch()
        with sqlite3.connect(local, isolation_level=None) as db:
            qualify(binary, build(), local,
                    lambda: db.execute("""CREATE TRIGGER fail BEFORE UPDATE ON cohesive_sync_heads
                                       BEGIN SELECT RAISE(ABORT, 'injected fault'); END"""),
                    lambda: db.execute("DROP TRIGGER fail"))
            db.execute("UPDATE cohesive_sync_generations SET digest='corrupt'")
            bad = subprocess.run([binary, "protocol", tmp / "tender.cohesive", "status", "t1"],
                                 capture_output=True, text=True,
                                 env=os.environ | {"COHESIVE_RESOURCE_tenders": str(local)})
            assert bad.returncode and "incompatibleJournal" in bad.stderr
        print("SQLite participant views, fault rollback, deadline race, restart and corruption passed")

        if args.postgres:
            pg = build("postgres")
            with temporary_postgres("postgres:17-alpine") as (url, sql):
                qualify(binary, pg, url,
                        lambda: sql("ALTER TABLE public.cohesive_sync_publications ADD CONSTRAINT fault CHECK(false) NOT VALID"),
                        lambda: sql("ALTER TABLE public.cohesive_sync_publications DROP CONSTRAINT fault"))
                participants(binary, build("participants"), tmp, url, sql, VECTORS)
            print("PostgreSQL participant views, fault rollback, deadline race and restart passed")


if __name__ == "__main__":
    main()
