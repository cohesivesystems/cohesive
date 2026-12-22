"""A fresh CLI process at each crash cut. Separate databases for the two authorities."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
from hashlib import sha256
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "lean/Tests"))
from Live import temporary_postgres


def package(path, model):
    raw = json.dumps(model, separators=(",", ":"))
    path.write_text(json.dumps({"sha256": sha256(raw.encode()).hexdigest(), "model": model},
                               separators=(",", ":")))


def qualify(binary, tmp, pg, sql):
    protocol, deployment = tmp / "protocol.cohesive", tmp / "app.cohesive"
    compiler = binary.with_name("cohesive")
    for mode, path, args in [("protocol", protocol, ["protocol"]), ("deployment", deployment, [])]:
        subprocess.run([compiler, mode, "Examples/TenderCarrier.lean", path, *args],
                       cwd=ROOT / "lean", check=True)
    model = json.loads(deployment.read_text())["model"]
    assert model["participant"]["protocol"] == json.loads(protocol.read_text())["model"]
    # Saturate admission on a third tender without changing the protocol.
    model["infrastructure"]["admission"]["capacity"] = 2
    package(deployment, model)
    sql("CREATE DATABASE tenders")
    coordinator = pg.replace("/postgres?", "/tenders?")
    clean = {k: v for k, v in os.environ.items() if not k.startswith("COHESIVE_")}

    def run(*args, authority=False, body=None, error=None):
        env = ({"COHESIVE_RESOURCE_tenders": coordinator} if authority else
               {"COHESIVE_RESOURCE_carrier": pg})
        if args[0] == "seed":
            env["COHESIVE_SETUP"] = "1"
        result = subprocess.run([binary, *args], env=clean | env, text=True, capture_output=True,
                                input=json.dumps(body), timeout=30)
        if error:
            assert result.returncode and error in result.stderr, (args, result.stderr)
        else:
            assert not result.returncode, (args, result.stderr)
            if result.stdout.strip():
                return json.loads(result.stdout)

    role = "freight/carrier"
    vectors = json.loads((ROOT / "rust/src/plan/conversation_vectors.json").read_text())
    source = vectors["paths"][0]["steps"][0]["observation"]

    def reply(instance):
        run("protocol", protocol, "start", instance, "10", authority=True)
        sent = deepcopy(source)
        sent["ticket"]["instanceId"] = instance
        run("protocol", protocol, "send", instance, "freight/broker", body=sent, authority=True)
        poll = run("protocol", protocol, "request", instance, role)
        return run("protocol", protocol, "exchange", instance, role, "30", body=poll, authority=True)

    def inbox(instance):
        return run("protocol", protocol, "inbox", instance, role)

    def counts():
        return sql("""SELECT (SELECT count(*) FROM cohesive.receipts),
                     (SELECT count(*) FROM cohesive.invocations),
                     (SELECT count(*) FROM public.cohesive_sync_publications),
                     (SELECT sum(version) FROM cohesive.entities)""")

    def carrier(p):
        return next(m for m in p["protocol"]["mailboxes"] if m["role"]["id"] == role)

    # Recompute the outer digest so each failure exercises the Rust linker.
    bad = tmp / "bad.cohesive"
    for error, mutate in [
        ("participant.wrongOwner", lambda p: p["role"].update(revision=2)),
        ("participant.wrongOwner", lambda p: carrier(p)["owner"].update(revision=2)),
        ("participant.wrongAuthority", lambda p: carrier(p)["publication"].update(resource="other")),
        ("participant.wrongMessage", lambda p: p["reactions"][0]["message"].update(id="tender/counter")),
        ("participant.unknownMessage", lambda p: p["reactions"][0]["message"].update(revision=2)),
        ("unknown operation", lambda p: p["reactions"][0]["operation"].update(revision=2)),
        ("expected Text", lambda p: p["reactions"][0].update(key="cents")),
        ("participant.duplicateReaction", lambda p: p["reactions"].append(p["reactions"][0])),
        ("participant.empty", lambda p: p["reactions"].clear()),
    ]:
        edited = deepcopy(model)
        mutate(edited["participant"])
        package(bad, edited)
        run("inspect-infra", bad, error=error)

    seed = tmp / "seed.json"
    seed.write_text(json.dumps({"bids": [{"id": "t1"}, {"id": "t2"}, {"id": "t3"}]}))
    run("seed", deployment, seed)
    # The second bid already has a price from an earlier negotiation.
    sql("""UPDATE cohesive.entities SET body=jsonb_set(body,'{offered}','99') WHERE key='t2'""")
    before = counts()
    first = reply("t1")
    run("protocol", protocol, "confirm", "t1", role, body=first, error="applicationRequired")
    run("receive", deployment, "t2", body=first, error="wrongTarget")
    assert counts() == before and "latest" not in inbox("t1")

    # A valid but reordered handler list cannot reuse an installation.
    edited = deepcopy(model)
    edited["participant"]["reactions"].reverse()
    package(bad, edited)
    run("receive", bad, "t1", body=first, error="database deployment mismatch")
    assert counts() == before

    sql("ALTER TABLE public.cohesive_sync_publications SET UNLOGGED")
    try:
        run("receive", deployment, "t1", body=first, error="participant.mailboxStorageMismatch")
    finally:
        sql("ALTER TABLE public.cohesive_sync_publications SET LOGGED")
    assert counts() == before

    # Fail the final mailbox write after the command and admission SQL.
    sql("ALTER TABLE public.cohesive_sync_publications ADD CONSTRAINT fault CHECK(false) NOT VALID")
    try:
        run("receive", deployment, "t1", body=first, error="23514")
    finally:
        sql("ALTER TABLE public.cohesive_sync_publications DROP CONSTRAINT fault")
    assert counts() == before and "latest" not in inbox("t1")

    def receive(_):
        return run("receive", deployment, "t1", body=first)

    with ThreadPoolExecutor(max_workers=2) as workers:
        left, right = workers.map(receive, [1, 2])
    assert left == right == inbox("t1")
    command, start = left["settlements"][0]
    assert command["applied"] and command["outcome"] == "ok", command
    assert start["workflow"] == sql("SELECT instance FROM cohesive.invocations WHERE outcome IS NULL")
    assert counts() == "1|1|1|4", counts()
    assert sql("SELECT body->>'offered',body->>'reviewing' FROM cohesive.entities WHERE key='t1'") == "20000|false"

    # A conclusive domain refusal settles delivery. The independent workflow
    # obligation still starts, and the original price is unchanged.
    second = reply("t2")
    refused = run("receive", deployment, "t2", body=second)
    decision, review = refused["settlements"][0]
    assert not decision["applied"] and decision["outcome"] == "declined", decision
    assert review["workflow"] != start["workflow"]
    assert run("receive", deployment, "t2", body=second) == refused
    assert sql("SELECT body->>'offered' FROM cohesive.entities WHERE key='t2'") == "99"
    assert counts() == "2|2|2|4", counts()

    # Lifetime capacity is full. No command or confirmation may leak through.
    third = reply("t3")
    run("receive", deployment, "t3", body=third, error="capacity exhausted")
    assert counts() == "2|2|2|4" and "latest" not in inbox("t3")
    assert run("dispatch-pending", deployment)
    assert run("dispatch-pending", deployment)
    assert not run("dispatch-pending", deployment)
    assert sql("SELECT body->>'reviewing' FROM cohesive.entities WHERE key='t1'") == "true"
    after = counts()
    assert receive(None) == left and after == counts()
    # The same local mailbox can still stage an outgoing proposal. Confirmation
    # clears pending and advances past the echo without replaying the offer.
    proposal = deepcopy(next(step["observation"] for step in vectors["paths"][0]["steps"]
                             if "expected" in step and step["observation"]["input"] != "timeout"
                             and step["observation"]["input"]["message"]["flow"]["id"] == "tender/counter"))
    del proposal["timeMs"]
    proposal["ticket"]["instanceId"] = "t1"
    run("protocol", protocol, "stage", "t1", role, body=proposal)
    assert inbox("t1")["pending"] == proposal
    poll = run("protocol", protocol, "request", "t1", role)
    ack = run("protocol", protocol, "exchange", "t1", role, "40", body=poll, authority=True)
    final = run("receive", deployment, "t1", body=ack)
    assert "pending" not in final and final["settlements"] == left["settlements"] + [[]], final
    assert final == inbox("t1") and counts() == after
    print("Participant command, durable admission, atomic rollback and replay passed")


def qualify_wait(binaries, tmp, url):
    """Drive the existing workflow APIs and the participant in one real database."""
    artifact = tmp / "review.cohesive"
    coordinator = tmp / "reviews.db"
    coordinator.touch()
    subprocess.run([binaries / "cohesive", "deployment", "Examples/StockReview.lean", artifact],
                   cwd=ROOT / "lean", check=True)
    result = subprocess.run(["cargo", "test", "--locked", "--features", "databases", "--lib",
                             "live_participant_wait", "--", "--ignored"], cwd=ROOT / "rust",
                            env=dict(os.environ, COHESIVE_STORAGE_TEST_URL=url,
                                     COHESIVE_STORAGE_TEST_MODEL=str(artifact),
                                     COHESIVE_TEST_COORDINATOR=str(coordinator)),
                            stdout=subprocess.PIPE, text=True, check=True)
    print(result.stdout)
    assert "1 passed" in result.stdout, result.stdout


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT / "rust/target/release")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp, temporary_postgres("postgres:17-alpine") as (url, sql):
        qualify(args.bin.resolve() / "cohesive-runtime", Path(tmp), url, sql)
    with tempfile.TemporaryDirectory() as tmp, temporary_postgres("postgres:17-alpine") as (url, _):
        qualify_wait(args.bin.resolve(), Path(tmp), url)
