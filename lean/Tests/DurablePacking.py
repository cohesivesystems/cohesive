"""One OS process per delivery, with no worker or database session surviving restart."""
import fcntl
import json
import resource
import subprocess

from Aggregates import tables
from Runtime import CLI, RUNTIME, run, write_model


def build(directory):
    app = directory / "packing.cohesive"
    run(CLI, "build", "Examples/DurablePacking.lean", app)
    run(RUNTIME, "stdio", app, error="requires journal resume")
    run(RUNTIME, "run", app, error="requires journal resume")

    def reject(edit, message, index=0):
        model = json.loads(app.read_bytes())["model"]
        edit(model["workflows"][index][1])
        bad = directory / "bad-packing.cohesive"
        write_model(bad, model)
        run(RUNTIME, "stdio", bad, error=message)

    def loop(workflow):
        return workflow["entry"]["fetch"][3]["nonempty"][2]["forEach"]

    reject(lambda w: w.update(recovery="ephemeral"), "expected continueAttempt")
    reject(lambda w: loop(w).__setitem__(1, {"parallel": {"limit": 2}}), "partitioned parallel for")
    reject(lambda w: loop(w)[2]["perform"].__setitem__(0, {"someRows": [
        w["entry"]["fetch"][1], w["entry"]["fetch"][2]]}), "without additional database calls")

    def child(w):
        return loop(w)[2]["invokeProcess"]

    reject(lambda w: child(w)[0].update(revision=2), "unresolved target", 1)
    reject(lambda w: child(w).__setitem__(2, "Unknown"), "declared return case", 1)
    reject(lambda w: child(w)[1].update(units={"input": "$row.sku"}), "expected Integer", 1)
    reject(lambda w: loop(w).__setitem__(1, {"parallel": {"limit": 2}}), "durable partitioned row", 1)
    model = json.loads(app.read_bytes())["model"]
    child(model["workflows"][1][1])[1]["sku"] = {"lit": "X"}
    write_model(directory / "child-conflict.cohesive", model)
    model = json.loads(app.read_bytes())["model"]
    model["workflows"][2][1]["entry"]["perform"][1] = {"fail": "Packed"}
    write_model(directory / "child-failure.cohesive", model)
    return app


def check(app, deployment, env, suites, seed, cases):
    root = app.parent / ("durable-" + deployment.stem)
    root.mkdir()
    plans = json.loads(run(RUNTIME, "explain-queries", app, deployment).stdout)
    pins = root / "pins.json"
    pins.write_text(json.dumps({k: p["physical"] for k, p in plans.items()}))

    def send(message=None, *, instance="packing", folder=root, artifact=app, error=None, **settings):
        folder.mkdir(exist_ok=True)
        p = subprocess.run([RUNTIME, "resume", artifact, folder, instance, deployment, pins],
                           input=json.dumps(message), env=env | settings, text=True,
                           capture_output=True, timeout=15)
        if error:
            assert p.returncode and not p.stdout and error in p.stderr, (error, p.stderr)
            return
        assert not p.returncode, p.stderr
        return json.loads(p.stdout)

    def start(capacity=5, order="A"):
        return {"start": {"method": "packOrder", "body": {"orderId": order, "capacity": capacity}}}

    def slot(key, **options):
        return send({"read": {"method": "pick", "id": key}}, **options)["read"]

    fixture = tables(next(c for c in suites["fulfillment/order-coverage"]["cases"]
                          if c["partition"] == "west"))
    seed(fixture)
    # Compare persisted outcomes and both projections to Lean. Separate
    # repositories preserve the same seed state as each reference run.
    def compare(method, i, expected):
        folder = root / f"{method}-{i}"
        status = send({"start": {"method": method, "body": expected["args"]}}, folder=folder)
        for batch in expected["batches"]:
            assert status["positions"] == batch["positions"]
            prior = status
            status = send(prior["next"], folder=folder)
            if method == "packByChild":
                assert [c["request"]["position"] for c in status["children"]] == batch["positions"]
                assert status["completed"] == prior["completed"]
                status = send(status["next"], folder=folder)
                assert all("result" in c for c in status["children"])
            assert status["completed"] == prior["completed"] + 1
            assert [slot(k, folder=folder) for k in ("X", "Y")] == batch["slots"]
        assert status["outcome"] == expected["outcome"] and "next" not in status
        if not expected["batches"]:
            assert [slot(k, folder=folder) for k in ("X", "Y")] == expected["slots"]

    for i, case in enumerate(cases):
        for method in ("packOrder", "packByChild"):
            compare(method, i, case["packing"])

    journal = root / "application.journal"
    seed(fixture | {"reservations": [
        ("r1", "west", "A", "X", 2, False, 0),
        ("r2", "west", "A", "X", 3, False, 1),
        ("r3", "west", "A", "Y", 1, False, 2)]})
    send(error="unknown instance")
    send(start(), error="database query unavailable", COHESIVE_QUERY_MAX_ROWS="1")
    assert not journal.exists()

    first = send(start())
    assert first["positions"] == [0, 2] and first["completed"] == 0
    assert slot("X")["units"] == 0
    original = journal.read_bytes()
    with (root / "application.lock").open("r+") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        send(first["next"], error="instance lock")
    send({"advance": first["next"]["advance"] | {"batch": 1}}, error="invalid batch ticket")
    send(start(6), error="conflicting instance request")
    assert journal.read_bytes() == original

    # Interrupt publication after the private decisions. Limit only this
    # child process's file writes. A partial temporary file cannot be
    # mistaken for a committed batch when the same ticket is retried.
    def interrupt_write():
        resource.setrlimit(resource.RLIMIT_FSIZE, (1, 1))

    interrupted = subprocess.run([RUNTIME, "resume", app, root, "packing", deployment, pins],
                                 input=json.dumps(first["next"]), text=True, env=env,
                                 capture_output=True, timeout=15, preexec_fn=interrupt_write)
    assert interrupted.returncode and not interrupted.stdout
    assert any(p.stat().st_size == 1 for p in root.glob(".application.*.tmp"))
    assert journal.read_bytes() == original and send() == first
    assert slot("X")["units"] == 0

    # Register only the current bounded batch. Complete Y before X in
    # separate processes, then retry each delivery around the join.
    folder = root / "children"

    def deliver(msg=None, **options):
        return send(msg, folder=folder, **options)

    def child_start(capacity):
        return {"start": start(capacity)["start"] | {"method": "packByChild"}}

    # Different partition keys cannot alias the same slot via child inputs.
    send(child_start(5), folder=root / "alias", artifact=app.parent / "child-conflict.cohesive",
         error="positions 0 and 2")
    assert not (root / "alias" / "application.journal").exists()

    # An authored failure with the accepted wire value is still a failure.
    def failing(message):
        return send(message, folder=root / "failure", artifact=app.parent / "child-failure.cohesive")

    registered = failing(child_start(5))
    dispatched = failing(registered["next"])
    failed = failing(dispatched["next"])
    assert failed["outcome"] == "Unavailable"
    assert all(c["result"] == {"outcome": "Packed", "failed": True} for c in failed["children"])

    parent = deliver(child_start(5))
    ticket = parent["next"]["advance"]
    deliver({"drain": ticket}, error="not been dispatched")
    active = deliver(parent["next"])
    assert deliver(parent["next"]) == active
    x, y = active["children"]
    assert x["request"] == {"position": 0,
                            "target": {"id": "fulfillment/pack-reservation", "revision": 1},
                            "input": {"orderId": "A", "sku": "X", "units": 2, "capacity": 5}}
    assert y["request"]["position"] == 2 and slot("X", folder=folder)["units"] == 0
    deliver({"execute": {"ticket": ticket, "position": 1}}, error="invalid child ticket")
    deliver({"execute": {"ticket": ticket, "position": 0, "outcome": "Packed"}}, error="unknown field")
    deliver({"drain": first["next"]["advance"]}, error="invalid child ticket")
    log = folder / "application.journal"
    partial = deliver(y["next"])
    assert partial["completed"] == 0 and partial["children"][0] == x
    assert partial["children"][1]["result"] == {"outcome": "Packed", "failed": False}
    saved = log.read_bytes()
    assert deliver(y["next"]) == deliver(child_start(5)) == partial and log.read_bytes() == saved
    assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [0, 1]
    # A failed reply publication leaves only the first child's commit.
    interrupted = subprocess.run([RUNTIME, "resume", app, folder, "packing", deployment, pins],
                                 input=json.dumps(x["next"]), text=True, env=env,
                                 capture_output=True, timeout=15, preexec_fn=interrupt_write)
    assert interrupted.returncode and not interrupted.stdout
    assert log.read_bytes() == saved and deliver() == partial
    joined = deliver(partial["next"])
    assert joined["positions"] == [1] and joined["completed"] == 1
    assert deliver(x["next"]) == deliver(active["next"]) == joined
    later = deliver(joined["next"])
    assert len(later["children"]) == 1 and later["children"][0]["request"]["position"] == 1
    assert deliver(x["next"]) == later
    closed = deliver(later["children"][0]["next"])
    assert closed["outcome"] == "Packed" and closed["completed"] == 2
    assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [5, 1]

    good_children = log.read_bytes()
    for change, message in [
            (lambda events: events[1]["dispatched"]["requests"][0]["target"].update(revision=2),
             "inconsistent journal batch"),
            (lambda events: events[1]["dispatched"]["requests"][1]["input"].update(sku="X"),
             "inconsistent journal batch"),
            (lambda events: events[2]["resolved"]["replies"][0].__setitem__(1, "Declined"),
             "inconsistent child reply"),
            (lambda events: events.insert(3, events[2]), "inconsistent child reply"),
            (lambda events: events.pop(2), "inconsistent child reply")]:
        history = json.loads(good_children)["model"]
        change(history["events"])
        write_model(log, history)
        deliver(error=message)
    log.write_bytes(good_children)
    assert deliver() == closed

    # A declined child stops later admission only after its sibling drains.
    folder = root / "declined"
    active = deliver(deliver(child_start(1))["next"])
    refused = deliver(active["children"][0]["next"])
    assert refused["children"][0]["result"]["outcome"] == "Declined"
    assert "outcome" not in refused
    assert deliver(refused["next"])["outcome"] == "Unavailable"
    assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [0, 1]

    # Two parents with identical inputs share the repository. Y commits for
    # the first, X for the second. Pending work sees both committed writes.
    folder = root / "interleaved"
    a = deliver(child_start(2))
    b = deliver(child_start(2), instance="other")
    a = deliver(a["next"])
    b = deliver(b["next"], instance="other")
    deliver(b["children"][0]["next"], error="invalid child ticket")
    a = deliver(a["children"][1]["next"])
    b = deliver(b["children"][0]["next"], instance="other")
    assert deliver(a["next"])["outcome"] == "Unavailable"
    assert deliver(b["next"], instance="other")["positions"] == [1]
    assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [2, 2]

    # A new instance observes changed source data. The first still has
    # its original bag, even with a driver budget too small to fetch it.
    seed(fixture | {"reservations": [("r4", "west", "B", "X", 1, False, 0)]})
    assert send(start(), COHESIVE_QUERY_MAX_ROWS="1") == first
    other = send(start(order="B"), instance="other")
    send(other["next"], error="invalid batch ticket")
    second = send(first["next"])
    assert second["completed"] == 1 and second["positions"] == [1]
    assert [slot(k)["units"] for k in ("X", "Y")] == [2, 1]
    assert send(other["next"], instance="other")["outcome"] == "Unavailable"
    prior = journal.read_bytes()
    assert send(first["next"]) == send() == second
    assert journal.read_bytes() == prior

    final = send(second["next"])
    assert final["outcome"] == "Packed" and final["completed"] == 2 and "next" not in final
    assert send(second["next"]) == send(start()) == final
    assert slot("X") == {"orderId": "A", "units": 5}
    assert send(instance="other")["outcome"] == "Unavailable"

    # Reseal malformed histories to test semantic restore beyond SHA-256.
    good = journal.read_bytes()
    journal.write_bytes(good.replace(b"packing", b"broken", 1))
    send(error="SHA-256 mismatch")
    for change, message in [
            (lambda h: h.update(format="future"), "unsupported journal format"),
            (lambda h: h.update(projection="stale"), "entity projection mismatch"),
            (lambda h: h.update(revision="stale"), "revision or physical pins"),
            (lambda h: h.update(pins={}), "revision or physical pins"),
            (lambda h: h["events"][0]["registered"]["rows"][0].update(sku="Y"), "invalid journal registration"),
            (lambda h: h["events"][2]["committed"].update(positions=[0, 1]), "inconsistent journal batch"),
            (lambda h: h["events"][-1]["committed"].update(result=None), "inconsistent journal batch"),
            (lambda h: h["events"].append(h["events"][-1]), "already terminal")]:
        history = json.loads(good)["model"]
        change(history)
        write_model(journal, history)
        send(error=message)
    journal.write_bytes(good)
    assert send() == final
    print(f"{deployment.stem} inline and child packing each matched {len(cases)} Lean runs. "
          "Restart, retries, interleaving, locks and corrupt history passed.")
