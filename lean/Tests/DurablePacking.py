"""One OS process per delivery, with no worker or database session surviving restart."""
import fcntl
import json
import resource
import subprocess

from Aggregates import tables
from Runtime import CLI, RUNTIME, run, write_model


def build(directory):
    run("lake", "build", "Examples.Shared.DurablePacking")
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

    reject(lambda w: w.update(entry={"return": "Packed"}), "coordinator requires an initial fetch")
    reject(lambda w: w.update(recovery="ephemeral"), "expected continueAttempt")
    reject(lambda w: w.update(durability="required"), "cannot recover durable admissions")
    reject(lambda w: loop(w).__setitem__(1, {"parallel": {"limit": 2}}), "partitioned parallel for")
    reject(lambda w: loop(w)[2]["perform"].__setitem__(0, {"someRows": [
        w["entry"]["fetch"][1], w["entry"]["fetch"][2]]}), "without additional database calls")

    def child(w):
        return loop(w)[2]["invokeProcess"]

    reject(lambda w: child(w)[0].update(revision=2), "unresolved target", 1)
    reject(lambda w: child(w).__setitem__(2, "Unknown"), "declared return case", 1)
    reject(lambda w: child(w)[1].update(units={"input": "$row.sku"}), "expected Integer", 1)
    reject(lambda w: loop(w).__setitem__(1, {"parallel": {"limit": 2}}), "durable partitioned row", 1)
    def timer(w):
        return next(b["timer"] for _, b in w["continuations"] if "timer" in b)

    def signal(w):
        return next(b["awaitMatch"] for _, b in w["continuations"] if "awaitMatch" in b)

    reject(lambda w: timer(w)["next"].update(target="unknown"), "missing child continuation", 4)
    reject(lambda w: timer(w)["next"].update(target=w["continuations"][0][0]),
           "cyclic child continuation", 4)
    reject(lambda w: w["continuations"].append(["extra", {"return": "Confirmed"}]),
           "unreachable child continuation", 4)
    reject(lambda w: w["continuations"].append(w["continuations"][0]),
           "duplicate child continuation", 4)
    reject(lambda w: timer(w)["dueAt"].update(fields=["sku"]), "expected Integer", 4)
    reject(lambda w: signal(w)["clauses"][0].update(priority=1), "wait policy", 4)
    reject(lambda w: signal(w)["policy"].update(late="accept"), "unknown variant", 4)
    reject(lambda w: signal(w)["policy"].update(late="observe"), "wait policy", 4)
    reject(lambda w: signal(w)["policy"].update(retentionMs=0), "wait policy", 4)
    reject(lambda w: signal(w)["clauses"].pop(), "two child wait clauses", 4)
    reject(lambda w: timer(w)["dueAt"].update(fields=[]), "direct child deadline", 4)
    reject(lambda w: timer(w)["next"].pop("output"), "missing field", 4)
    reject(lambda w: timer(w)["next"].update(output={"name": "x", "schema": {"id": "x", "revision": 1}}),
           "continuation binding", 4)
    reject(lambda w: signal(w)["clauses"][0]["source"]["interaction"].update(obligation="reply"),
           "unguarded child signal", 4)
    reject(lambda w: signal(w)["clauses"][0]["source"]["interaction"]["contract"].update(revision=2),
           "signal binding", 4)
    model = json.loads(app.read_bytes())["model"]
    child(model["workflows"][1][1])[1]["sku"] = {"lit": "X"}
    write_model(directory / "child-conflict.cohesive", model)
    model = json.loads(app.read_bytes())["model"]
    model["workflows"][2][1]["entry"]["perform"][1] = {"fail": "Packed"}
    write_model(directory / "child-failure.cohesive", model)
    # Compiler fixture with a write on the resumed branch. The normal
    # example intentionally commits before the first wait.
    model = json.loads(app.read_bytes())["model"]
    workflow = model["workflows"][4][1]
    task, workflow["entry"], declined = workflow["entry"]["perform"]
    success = next(block for block in workflow["continuations"] if "return" in block[1])
    success[1] = {"perform": [task, success[1], declined]}
    write_model(directory / "after-scan.cohesive", model)
    run("lake", "build", "Examples.DurablePacking")
    oracle = run("lake", "env", "lean", "-DwarningAsError=true", "Tests/ChildWait.lean")
    observations = [json.loads(line) for line in oracle.stdout.splitlines()]
    assert len(observations) == 54
    return app, observations


def check(bundle, deployment, env, suites, seed, cases):
    app, observations = bundle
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
        # The same Lean cases cover empty captures, declined and successful
        # exits through both checkpoint cursor variants.
        report = send("compact", folder=folder)
        assert report.pop("compaction")["covered"] > 0 and report == status
        assert send(folder=folder) == status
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
        send("compact", error="instance lock")
    send({"advance": first["next"]["advance"] | {"batch": 1}}, error="invalid batch ticket")
    send(start(6), error="conflicting instance request")
    assert journal.read_bytes() == original

    # Limit only this process's file writes. A partial temporary file
    # must never be mistaken for a published delivery on restart.
    def interrupt(message, folder, artifact=app):
        def interrupt_write():
            resource.setrlimit(resource.RLIMIT_FSIZE, (1, 1))

        p = subprocess.run([RUNTIME, "resume", artifact, folder, "packing", deployment, pins],
                           input=json.dumps(message), text=True, env=env,
                           capture_output=True, timeout=15, preexec_fn=interrupt_write)
        assert p.returncode and not p.stdout
        assert any(p.stat().st_size == 1 for p in folder.glob(".application.*.tmp"))

    interrupt(first["next"], root)
    assert journal.read_bytes() == original and send() == first
    assert slot("X")["units"] == 0

    # Register only the current bounded batch. Complete Y before X in
    # separate processes, then retry each delivery around the join.
    folder = root / "children"

    def deliver(msg=None, **options):
        return send(msg, folder=folder, **options)

    def child_start(capacity):
        return {"start": start(capacity)["start"] | {"method": "packByChild"}}

    # The coordinator must validate before query acquisition. A child input
    # comes from a captured row, so all children (including later batches)
    # must validate before registration publishes any work.
    constrained = json.loads(app.read_bytes())["model"]
    for index, field in [(1, "capacity"), (2, "units")]:
        constrained["workflows"][index][1]["refinements"] = {
            "schemas": [{"id": "packing/" + field, "revision": 1, "code": field + ".range",
                         "message": "Outside packing bounds", "bounds": {"range": [1, 2]}}],
            "command": [[field, "packing/" + field]], "state": []}
    artifact = root / "refined.cohesive"
    write_model(artifact, constrained)
    refined = root / "refined"
    send(child_start(0), folder=refined, artifact=artifact, error="capacity.range",
         COHESIVE_QUERY_MAX_ROWS="1")
    send(child_start(2), folder=refined, artifact=artifact, error="units.range")
    assert not (refined / "application.journal").exists()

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
    assert failed["outcome"] == "Unavailable" and "failed" not in failed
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
    interrupt(x["next"], folder)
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
    deliver("compact")
    assert deliver() == a and deliver(instance="other") == b
    assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [2, 1]
    assert deliver(a["next"])["outcome"] == "Unavailable"
    assert deliver(b["next"], instance="other")["positions"] == [1]
    assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [2, 2]

    check_waits(root, send, slot, observations, interrupt)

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
    # Preserve an in-progress inline batch with a second, terminal instance.
    inline = root / "inline"
    inline.mkdir()
    (inline / journal.name).write_bytes(journal.read_bytes())
    send("compact", folder=inline)
    assert send(first["next"], folder=inline) == second
    assert send(instance="other", folder=inline)["outcome"] == "Unavailable"
    prior = journal.read_bytes()
    assert send(first["next"]) == send() == second
    assert journal.read_bytes() == prior

    final = send(second["next"])
    assert final["outcome"] == "Packed" and final["completed"] == 2 and "next" not in final
    assert send(second["next"], folder=inline, COHESIVE_QUERY_MAX_ROWS="1") == final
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
    send("compact")
    assert send(first["next"], COHESIVE_QUERY_MAX_ROWS="1") == final
    assert send(instance="other")["outcome"] == "Unavailable"
    send(start(6), error="conflicting instance request")
    run("lake", "env", "lean", "--run", "Tests/JournalCodecs.lean", journal)
    check_periodic(root, send, fixture, seed, interrupt)
    print(f"{deployment.stem} matched {len(observations)} Lean wait decisions and child restart checks.")
    print(f"{deployment.stem} inline and child packing each matched {len(cases)} Lean runs. "
          "Restart, retries, interleaving, locks and corrupt history passed.")


def check_waits(root, send, slot, observations, interrupt):
    """Each call runs in a fresh host. Only a registered observation can advance a child."""
    start = {"start": {"method": "confirmPacking", "body": {
        "orderId": "A", "capacity": 5, "opensAt": 10, "dueAt": 20}}}

    def resume(child, observation):
        return {"resume": child["resume"] | {"observation": observation}}

    def scan(child, at=20, revision=1):
        return resume(child, {"delivered": {
            "contract": {"id": "fulfillment/scanned", "revision": revision}, "at": at}})

    for expire in (False, True):
        folder = root / ("expired" if expire else "confirmed")
        journal = folder / "application.journal"

        def deliver(message=None, **options):
            return send(message, folder=folder, **options)

        first = deliver(start)
        active = deliver(first["next"])
        interrupt(active["next"], folder)
        assert deliver() == active and slot("X", folder=folder)["units"] == 0
        cuts = deliver(active["next"])
        x, y = cuts["children"]
        assert cuts["completed"] == 0 and "checkpoint" in x["wait"]
        assert deliver(active["next"]) == deliver(active["children"][0]["next"]) == cuts
        assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [2, 1]
        deliver({"resume": x["next"]["resume"] | {"position": 2}}, error="invalid child registration")

        # Advance Y across a timer and scan while X remains at its original cut.
        timed = deliver(y["next"])
        assert deliver(y["next"]) == timed
        timer = timed["children"][1]
        assert timer["wait"]["timer"]["dueAt"] == 10
        deliver(resume(timer, {"clock": 9}), error="does not match")
        deliver(scan(timer), error="does not match")
        before_clock = journal.read_bytes()
        observed = deliver(resume(timer, {"clock": 10}))
        signal = observed["children"][1]
        assert signal["wait"]["signal"]["dueAt"] == 20
        assert signal["wait"]["signal"]["retentionMs"] == 86400000
        saved = journal.read_bytes()
        deliver(resume(timer, {"clock": 11}), error="conflicting child observation")
        if not expire:
            # Fork one identical suspended history for each Lean decision.
            probe = root / "probe"
            probe.mkdir()
            fork = probe / "application.journal"
            snapshots = {}
            for case in observations:
                previous = case["previous"]
                if previous not in snapshots:
                    fork.write_bytes(before_clock)
                    ready = send(resume(timer, {"clock": previous}), folder=probe)
                    snapshots[previous] = fork.read_bytes(), ready["children"][1]
                baseline, waiting = snapshots[previous]
                fork.write_bytes(baseline)
                at = case["at"]
                msg = (resume(waiting, {"clock": at}) if case["kind"] == "clock" else
                       scan(waiting, at, revision=2 if case["kind"] == "wrongRevision" else 1))
                if case["result"] is None:
                    send(msg, folder=probe, error="does not match")
                    assert fork.read_bytes() == baseline
                else:
                    actual = send(msg, folder=probe)
                    assert actual["children"][1]["result"] == case["result"]
        deliver(scan(signal, revision=2), error="does not match")
        deliver({"resume": scan(signal)["resume"] | {"target": "injected"}}, error="unknown field")
        assert journal.read_bytes() == saved
        decision = resume(signal, {"clock": 20}) if expire else scan(signal)
        partial = deliver(decision)
        assert partial["children"][0] == x and partial["completed"] == 0
        assert partial["children"][1]["result"] == {
            "outcome": "Expired" if expire else "Confirmed", "failed": expire}
        assert deliver(decision) == deliver(start) == partial
        deliver(scan(signal, at=19), error="conflicting child observation")

        blocked = deliver(partial["next"])
        assert blocked["waiting"] and "next" not in blocked and "outcome" not in blocked
        captures = folder / "parent-replies.json"
        captures.write_text(json.dumps([("parent", s) for s in (
            first, active, cuts, timed, partial, blocked,
            deliver({"read": {"method": "pick", "id": "X"}}))]))
        run("lake", "env", "lean", "--run", "Tests/RuntimeCodecs.lean", captures)
        assert deliver(active["next"]) == blocked
        ready = deliver(resume(blocked["children"][0], {"clock": 11}))
        assert ready["waiting"]
        joined = deliver(scan(ready["children"][0], at=12))
        assert joined["completed"] == 1 and deliver(decision) == joined
        if expire:
            deliver("compact")
            assert deliver(decision) == joined
            assert joined["outcome"] == "Unavailable" and slot("X", folder=folder)["units"] == 2
            continue

        assert joined["positions"] == [1]
        second = deliver(joined["next"])
        cut = deliver(second["next"])
        again = deliver(cut["next"])
        final = deliver(resume(again["children"][0], {"clock": 10}))
        closed = deliver(scan(final["children"][0]))
        assert closed["outcome"] == "Packed" and deliver(y["next"]) == closed
        # The earlier batch is gone from working state. Exact retries still
        # succeed, conflicting observations still fail, and neither appends.
        receipts = journal.read_bytes()
        assert deliver(decision) == closed
        deliver(scan(signal, at=19), error="conflicting child observation")
        assert journal.read_bytes() == receipts
        assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [5, 1]

        # Recompute the outer digest so semantic replay must detect the edit.
        good = journal.read_bytes()
        for change, error in [
            (lambda events: events[3]["resolved"]["waits"][0][1]["timer"].update(dueAt=11),
             "inconsistent child reply"),
            (lambda events: events[4]["resolved"]["resume"][1].update(clock=9), "does not match"),
            (lambda events: events.insert(5, events[4]), "inconsistent child reply"),
            (lambda events: events.pop(3), "invalid child registration"),
        ]:
            history = json.loads(good)["model"]
            change(history["events"])
            write_model(journal, history)
            deliver(error=error)
        # An exact retry in the prefix must not bypass validation of the suffix.
        history = json.loads(good)["model"]
        history["events"][-1]["resolved"]["result"][0] = "Unavailable"
        write_model(journal, history)
        deliver(decision, error="inconsistent child reply")
        journal.write_bytes(good)
        assert deliver() == closed

        # Fork a real v1 history. Compact with X at a cut and Y awaiting a
        # scan, then use the identical deliveries as the full replay branch.
        folder = root / "compacted"
        folder.mkdir()
        journal = folder / "application.journal"
        journal.write_bytes(saved)
        interrupt("compact", folder)
        assert journal.read_bytes() == saved and deliver() == observed
        report = deliver("compact")
        captures.write_text(json.dumps([("parent", s) for s in (closed, report)]))
        run("lake", "env", "lean", "--run", "Tests/RuntimeCodecs.lean", captures)
        assert report["compaction"]["receipts"] == 2
        deliver("compact", instance="missing", error="unknown instance")
        compacted = journal.read_bytes()
        assert deliver("compact") == report and journal.read_bytes() == compacted
        assert deliver(resume(timer, {"clock": 10})) == observed
        deliver(resume(timer, {"clock": 11}), error="conflicting child observation")
        deliver(scan(signal, at=9), error="does not match")
        assert deliver(decision) == partial
        assert deliver(partial["next"]) == blocked
        suffix = journal.read_bytes()
        # Resolve the actual v1 and v2 bodies through the Lean types. The
        # compacted journal retains a live wait and a non-empty replay tail.
        run("lake", "env", "lean", "--run", "Tests/JournalCodecs.lean",
            root / "confirmed" / journal.name, journal)
        for change, error in [
            (lambda h: h["checkpoint"]["receipts"].clear(), "invalid journal checkpoint"),
            (lambda h: h["checkpoint"]["changes"][0]["state"].update(units=4),
             "invalid journal checkpoint"),
            (lambda h: h["checkpoint"]["instances"].clear(), "invalid journal checkpoint"),
            (lambda h: h.update(format="keyed-batches-v1"), "unsupported journal format"),
            (lambda h: h.update(pins={}), "revision or physical pins"),
            (lambda h: h["events"][-1]["resolved"].update(waits=[]), "inconsistent child reply"),
            (lambda h: h["checkpoint"].update(invented=True), "unknown field"),
            (lambda h: h["events"][-1]["resolved"].pop("result"), "missing field"),
            (lambda h: h["events"][-1]["resolved"].update(resume=None), "invalid type"),
        ]:
            history = json.loads(suffix)["model"]
            change(history)
            write_model(journal, history)
            # A retry in the compacted prefix cannot hide an invalid suffix.
            deliver(y["next"], error=error)
            deliver("compact", error=error)
        journal.write_bytes(suffix)
        assert deliver(resume(blocked["children"][0], {"clock": 11})) == ready
        assert deliver(scan(ready["children"][0], at=12)) == joined
        deliver("compact")
        assert deliver(decision) == joined
        assert deliver(joined["next"]) == second
        assert deliver(second["next"]) == cut
        assert deliver(cut["next"]) == again
        assert deliver(resume(again["children"][0], {"clock": 10})) == final
        assert deliver(scan(final["children"][0])) == closed
        deliver("compact")
        assert journal.stat().st_size < len(good)
        assert deliver(decision) == closed
        deliver(scan(signal, at=19), error="conflicting child observation")
        assert [slot(k, folder=folder)["units"] for k in ("X", "Y")] == [5, 1]

    # Interrupt publication after a scan has selected its continuation.
    # The original registration and its unmodified slot must survive together.
    path = root.parent / "after-scan.cohesive"
    options = {"artifact": path, "folder": root / "after-scan"}
    state = send(start, **options)
    while "next" in state:
        state = send(state["next"], **options)
    ready = send(resume(state["children"][0], {"clock": 10}), **options)
    decision = scan(ready["children"][0])
    interrupt(decision, options["folder"], path)
    assert send(**options) == ready and slot("X", **options)["units"] == 0
    partial = send(decision, **options)
    assert partial["children"][0]["result"]["outcome"] == "Confirmed"
    assert send(decision, **options) == partial and slot("X", **options)["units"] == 2

    # A decline cannot cancel an admitted sibling. Y can commit its first
    # write on a later resume, even after X has returned Declined.
    options["folder"] = root / "late-sibling"
    small = {"start": start["start"] | {"body": start["start"]["body"] | {"capacity": 1}}}
    state = send(small, **options)
    while "next" in state:
        state = send(state["next"], **options)
    ready = send(resume(state["children"][0], {"clock": 10}), **options)
    declined = send(scan(ready["children"][0]), **options)
    assert declined["waiting"] and "outcome" not in declined
    assert declined["children"][0]["result"] == {"outcome": "Declined", "failed": False}
    assert slot("Y", **options)["units"] == 0
    later = send(resume(declined["children"][1], {"clock": 10}), **options)
    joined = send(scan(later["children"][1]), **options)
    assert joined["outcome"] == "Unavailable" and "failed" not in joined
    assert [slot(k, **options)["units"] for k in ("X", "Y")] == [0, 1]


def check_periodic(root, send, fixture, seed, interrupt):
    """An interrupted automatic checkpoint leaves the last acknowledged tail readable."""
    folder = root / "periodic"
    journal = folder / "application.journal"
    count = 14
    seed(fixture | {"reservations": [
        (f"r{i}", "west", "A", "X", 1, False, i) for i in range(count)]})

    def deliver(message=None, **options):
        return send(message, folder=folder, **options)

    state = deliver({"start": {"method": "confirmPacking", "body": {
        "orderId": "A", "capacity": count, "opensAt": 10, "dueAt": 20}}})
    report = deliver("compact")["compaction"]
    interval = report["interval"]
    accepted = 1
    first = None
    while "outcome" not in state:
        if "next" in state:
            message = state["next"]
        else:
            child = state["children"][0]
            if "timer" in child["wait"]:
                observation = {"clock": 10}
            else:
                signal = child["wait"]["signal"]
                observation = {"delivered": {"contract": signal["contract"], "at": 20}}
            message = {"resume": child["resume"] | {"observation": observation}}
            if first is None:
                first = message
        if accepted == interval:
            before = journal.read_bytes()
            interrupt(message, folder)
            assert journal.read_bytes() == before and deliver() == state
        state = deliver(message)
        accepted += 1
        model = json.loads(journal.read_bytes())["model"]
        tail = len(model["events"])
        assert tail == (accepted - 1) % interval
        assert model["checkpoint"]["covered"] + tail == accepted
    assert state["outcome"] == "Packed" and state["completed"] == count
    assert accepted > interval * 2
    assert deliver(first) == state
    deliver({"resume": first["resume"] | {"observation": {"clock": 11}}},
            error="conflicting child observation")
    report = deliver("compact")["compaction"]
    assert report["covered"] == accepted and report["receipts"] == count * 3
    assert deliver(first) == state


def check_keyed_postgres(app, deployment, env, seed):
    """Run independent branch workers against a disposable PostgreSQL journal and fixture."""
    from concurrent.futures import ThreadPoolExecutor
    from time import sleep, time_ns

    seed({"inventory": [], "orders": [], "reservations": [
        ("r1", "west", "A", "X", 2, False, 0),
        ("r2", "west", "A", "X", 3, False, 1),
        ("r3", "west", "A", "Y", 1, False, 2)]})
    plans = json.loads(run(RUNTIME, "explain-queries", app, deployment).stdout)
    pins = app.parent / "keyed-pins.json"
    pins.write_text(json.dumps({k: p["physical"] for k, p in plans.items()}))
    settings = env | {"COHESIVE_JOURNAL_URL": env["COHESIVE_POSTGRES_URL"]}
    repo = "packing"

    def send(message=None, error=None, parent="A"):
        """Launch a fresh runtime and require a valid reply or the requested failure."""
        result = subprocess.run(
            [RUNTIME, "resume-pg", app, repo, parent, deployment, pins],
            input=json.dumps(message), env=settings, text=True, capture_output=True, timeout=20)
        if error:
            assert result.returncode and error in result.stderr, (error, result.stderr)
            return None
        assert not result.returncode, result.stderr
        return json.loads(result.stdout)

    def claim():
        """Acquire one runnable ticket, returning None when the queue is empty."""
        return send({"claim": 30000})

    def execute(job):
        """Run only a server-issued fence, leaving branch selection to the scheduler."""
        return send({"run": job["run"]})

    def units(key):
        """Read the shared projection in another process."""
        return send({"read": {"method": "pick", "id": key}})["read"]["units"]

    send("install")
    body = {"orderId": "A", "capacity": 5}
    start = {"start": {"method": "packByChild", "body": body}}
    first = send(start)
    assert first["positions"] == [0, 2]
    send(first["next"], error="requires a lease")
    lost = send({"claim": 1})
    sleep(0.02)
    retry = claim()
    assert lost["key"] == retry["key"] and lost["run"] != retry["run"]
    send({"run": lost["run"]}, error="stale branch lease")
    active = execute(retry)
    assert execute(retry) == active
    with ThreadPoolExecutor(max_workers=3) as workers:
        jobs = list(workers.map(lambda _: claim(), range(3)))
        ready = [job for job in jobs if job]
        assert sorted(j["delivery"]["execute"]["position"] for j in ready) == [0, 2]
        send({"run": ready[0]["run"]}, parent="wrong", error="stale branch lease")
        replies = list(workers.map(execute, ready))
        assert sorted(r["completed"] for r in replies) == [0, 1]
    assert send()["positions"] == [1]
    assert [units("X"), units("Y")] == [2, 1]
    execute(claim())
    last = claim()
    assert last["delivery"]["execute"]["position"] == 1
    assert claim() is None
    final = execute(last)
    assert final["outcome"] == "Packed" and units("X") == 5
    send("compact")
    assert execute(ready[0]) == send(start) == final
    assert claim() is None

    # Two independent parents share the same projection and work discovery.
    repo = "shared"
    for parent in ("A", "B"):
        send(start, parent=parent)
    with ThreadPoolExecutor(max_workers=2) as workers:
        admissions = list(workers.map(lambda _: send({"claim": 30000}, parent="*"), range(2)))
        assert sorted(job["parent"] for job in admissions) == ["A", "B"]
        for job in admissions:
            def run_once(_):
                """Simulate duplicate worker execution of the same claimed dispatch."""
                return send({"run": job["run"]}, parent=job["parent"])

            left, right = workers.map(run_once, range(2))
            assert left == right
    for _ in range(16):
        job = send({"claim": 30000}, parent="*")
        if job is None:
            break
        send({"run": job["run"]}, parent=job["parent"])
    assert send({"claim": 30000}, parent="*") is None
    outcomes = [send(parent=parent)["outcome"] for parent in ("A", "B")]
    assert sorted(outcomes) == ["Unavailable", "Unavailable"], outcomes
    assert [units("X"), units("Y")] == [4, 2]

    # Leave X leased while Y suspends twice, then compact before returning X.
    for expired in (False, True):
        repo = "expired" if expired else "scanned"
        due = 1 if expired else time_ns() // 1_000_000 + 120000
        send({"start": {"method": "confirmPacking", "body": body | {"opensAt": 0, "dueAt": due}}})
        execute(claim())
        x, y = sorted([claim(), claim()], key=lambda j: j["delivery"]["execute"]["position"])
        execute(y)
        timed = execute(claim())
        assert "timer" in timed["children"][1]["wait"]
        suspended = execute(claim())
        child = suspended["children"][1]
        assert "signal" in child["wait"]
        send("compact")
        if expired:
            state = execute(claim())
        else:
            assert claim() is None
            observed = {"delivered": {"contract": child["wait"]["signal"]["contract"], "at": due}}
            message = {"resume": child["resume"] | {"observation": observed}}
            state = send(message)
            assert send(message) == state
        assert state["completed"] == 0 and units("X") == 0 and units("Y") == 1
        state = execute(x)
        for _ in range(16):
            if "outcome" in state:
                break
            job = claim()
            if job:
                state = execute(job)
                continue
            waiting = next(c for c in state["children"] if "resume" in c)
            observed = {"delivered": {"contract": waiting["wait"]["signal"]["contract"], "at": due}}
            state = send({"resume": waiting["resume"] | {"observation": observed}})
        assert state["outcome"] == ("Unavailable" if expired else "Packed"), state
        assert claim() is None
    print("PostgreSQL keyed branch recovery, concurrent joins, fencing, timers and scans passed")

    # Existing applications must never acquire implicit cancellation semantics.
    repo = "ordinary"
    ticket = send(start)["next"]["advance"]
    send({"cancel": ticket["capture"]}, error="no keyed cancellation contract")
    assert claim()

    app = app.parent / "cancellable.cohesive"
    source = deployment.parent.parent / "CancellablePacking.lean"
    run(CLI, "build", source, app)

    # Reject malformed links before admitting any forward work.
    for field, value, diagnostic in [
        ("cancellation", "detach", "unsupported keyed compensation"),
        ("returned", "Other", "terminal contract"),
        ("process", {"id": "fulfillment/release-reservation", "revision": 2}, "unresolved target"),
    ]:
        model = json.loads(app.read_bytes())["model"]
        model["workflows"][0][1]["finalizer"]["cancellationFinalizer"]["child"][field] = value
        invalid = app.parent / "bad-finalizer.cohesive"
        write_model(invalid, model)
        run(RUNTIME, "explain-queries", invalid, deployment, error=diagnostic)

    def dispatch(message=start, parent="A"):
        """Start an isolated attempt and return its pinned cancellation request."""
        initial = send(message, parent=parent)
        capture = initial["next"]["advance"]["capture"]
        job = send({"claim": 30000}, parent=parent)
        send({"run": job["run"]}, parent=parent)
        return {"cancel": capture}

    def pair():
        """Lease the X and Y branches in deterministic source order."""
        return sorted([claim(), claim()], key=lambda j: j["delivery"]["execute"]["position"])

    repo = "early"
    capture = send(start)["next"]["advance"]["capture"]
    early = claim()
    cancelled = send({"cancel": capture})
    assert cancelled["cancellation"]["positions"] == []
    send({"run": early["run"]}, error="stale branch lease")
    assert send(start) == cancelled and claim() is None

    repo = "partial"
    cancel = dispatch()
    x, y = pair()
    execute(x)
    send({"cancel": "wrong"}, error="stale cancellation capture")
    assert units("X") == 2
    cancelled = send(cancel)
    assert cancelled["cancellation"] == {"capture": cancel["cancel"], "positions": [0],
                                         "outcome": "cancelled"}
    assert not {"positions", "children", "next", "waiting"}.intersection(cancelled)
    send({"run": y["run"]}, error="stale branch lease")
    assert execute(x) == send(cancel) == send() == cancelled
    assert units("X") == units("Y") == 0 and claim() is None

    repo = "joined"
    cancel = dispatch()
    x, y = pair()
    execute(x)
    execute(y)
    execute(claim())
    later = claim()
    send("compact")
    cancelled = send(cancel)
    assert cancelled["cancellation"]["positions"] == [2, 0]
    assert units("X") == units("Y") == 0
    send({"run": later["run"]}, error="stale branch lease")
    assert send({"read": {"method": "pick", "id": "X"}})["read"]["orderId"] == ""

    # A competing entry either commits before cancellation or loses its lease.
    # In both histories the final projection must be empty.
    repo = "competing"
    cancel = dispatch()
    x, y = pair()
    with ThreadPoolExecutor(max_workers=2) as workers:
        entry = workers.submit(subprocess.run,
            [RUNTIME, "resume-pg", app, repo, "A", deployment, pins],
            input=json.dumps({"run": x["run"]}), env=settings, text=True,
            capture_output=True, timeout=20)
        cancelled = send(cancel)
        attempt = entry.result()
    if attempt.returncode:
        assert "stale branch lease" in attempt.stderr, attempt.stderr
        assert cancelled["cancellation"]["positions"] == []
    else:
        assert cancelled["cancellation"]["positions"] == [0]
    assert units("X") == 0 and claim() is None

    repo = "decline"
    cancel = dispatch({"start": {"method": "packByChild", "body": body | {"capacity": 1}}})
    x, y = pair()
    execute(x)
    assert send(cancel)["cancellation"]["positions"] == []
    assert units("X") == 0

    repo = "suspended"
    due = time_ns() // 1_000_000 + 120000
    cancel = dispatch({"start": {"method": "confirmPacking",
                                  "body": body | {"opensAt": 0, "dueAt": due}}})
    x, y = pair()
    execute(x)
    execute(claim())
    wait = execute(claim())["children"][0]
    send("compact")
    assert send(cancel)["cancellation"]["positions"] == [0]
    observed = {"delivered": {"contract": wait["wait"]["signal"]["contract"], "at": due}}
    send({"resume": wait["resume"] | {"observation": observed}}, error="parent cancelled")
    assert units("X") == 0 and claim() is None

    repo = "acknowledged"
    cancel = dispatch({"start": {"method": "confirmPacking",
                                  "body": body | {"opensAt": 0, "dueAt": due}}})
    x, y = pair()
    execute(x)
    execute(claim())
    wait = execute(claim())["children"][0]
    scan = {"resume": wait["resume"] | {"observation": observed}}
    send(scan)
    cancelled = send(cancel)
    assert send(scan) == cancelled and units("X") == 0

    repo = "terminal"
    cancel = dispatch()
    x, y = pair()
    execute(x)
    execute(y)
    execute(claim())  # Dispatch the second X after the join.
    assert execute(claim())["outcome"] == "Packed"
    assert claim() is None
    send(cancel, error="parent already terminal")
    assert units("X") == 5

    repo = "owners"
    cancel = dispatch()
    x, y = pair()
    execute(x)
    other = dispatch(parent="B")
    b = sorted([send({"claim": 30000}, parent="B") for _ in range(2)],
               key=lambda j: j["delivery"]["execute"]["position"])
    send({"run": b[0]["run"]}, parent="B")
    assert units("X") == 4
    send(cancel)
    assert units("X") == 2
    send("compact", parent="B")
    assert send(cancel)["cancellation"]["outcome"] == "cancelled" and units("X") == 2
    send(other, parent="B")
    assert units("X") == 0

    # The second correction refuses after Y succeeded on the private projection.
    # Compile an alternate verified Lean transition to exercise atomic rollback.
    repo = "reconcile"
    refusal = app.parent / "Refusal.lean"
    refusal.write_text(source.read_text().replace(
        "require slot.orderId", "require cmd.units <= 1 else .conflict\n    require slot.orderId"))
    run(CLI, "build", refusal, app)
    cancel = dispatch()
    x, y = pair()
    execute(x)
    execute(y)
    status = send(cancel)
    assert status["cancellation"]["outcome"] == {"reconcile": {"position": 0, "reason": "Conflict"}}
    assert send(cancel) == status and claim() is None
    assert [units("X"), units("Y")] == [2, 1]
    print("Keyed cancellation, lease fencing, correction ownership and reconciliation passed")
