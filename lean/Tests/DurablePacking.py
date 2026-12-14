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

    def reject(edit, message):
        model = json.loads(app.read_bytes())["model"]
        edit(model["workflows"][0][1])
        bad = directory / "bad-packing.cohesive"
        write_model(bad, model)
        run(RUNTIME, "stdio", bad, error=message)

    def loop(workflow):
        return workflow["entry"]["fetch"][3]["nonempty"][2]["forEach"]

    reject(lambda w: w.update(recovery="ephemeral"), "expected continueAttempt")
    reject(lambda w: loop(w).__setitem__(1, {"parallel": {"limit": 2}}), "partitioned parallel for")
    reject(lambda w: loop(w)[2]["perform"].__setitem__(0, {"someRows": [
        w["entry"]["fetch"][1], w["entry"]["fetch"][2]]}), "without additional database calls")
    return app


def check(app, deployment, env, suites, seed, cases):
    root = app.parent / ("durable-" + deployment.stem)
    root.mkdir()
    plans = json.loads(run(RUNTIME, "explain-queries", app, deployment).stdout)
    pins = root / "pins.json"
    pins.write_text(json.dumps({k: p["physical"] for k, p in plans.items()}))

    def send(message=None, *, instance="packing", folder=root, error=None, **settings):
        folder.mkdir(exist_ok=True)
        p = subprocess.run([RUNTIME, "resume", app, folder, instance, deployment, pins],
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
    for i, case in enumerate(cases):
        folder = root / str(i)
        expected = case["packing"]
        status = send({"start": {"method": "packOrder", "body": expected["args"]}}, folder=folder)
        for batch in expected["batches"]:
            assert status["positions"] == batch["positions"]
            prior = status
            status = send(prior["next"], folder=folder)
            assert status["completed"] == prior["completed"] + 1
            assert [slot(k, folder=folder) for k in ("X", "Y")] == batch["slots"]
        assert status["outcome"] == expected["outcome"] and "next" not in status
        if not expected["batches"]:
            assert [slot(k, folder=folder) for k in ("X", "Y")] == expected["slots"]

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
    print(f"{deployment.stem} durable packing matched {len(cases)} Lean runs. "
          "Restart, retries, interleaving, locks and corrupt history passed.")
