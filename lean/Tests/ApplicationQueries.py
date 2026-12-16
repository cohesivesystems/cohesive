"""One linked application, two database drivers and two protocol projections."""
import json
import subprocess

from Aggregates import tables
from Runtime import CLI, RUNTIME, post, run, serve, wait_for, write_model
from pathlib import Path


def inline_packing(source):
    return source.replace("import Examples.Shared.Packing", Path("Examples/Shared/Packing.lean").read_text())


def build(directory):
    app = directory / "orders.cohesive"
    run(CLI, "build", "Examples/OrderQueries.lean", app)
    run("lake", "build", "Examples.OrderQueries")
    oracle = run("lake", "env", "lean", "-DwarningAsError=true", "Tests/OrderQueries.lean")
    cases = [json.loads(line) for line in oracle.stdout.splitlines()]
    assert len(cases) == 44
    # The generated client must never silently round the catalog's i64 fields.
    run(CLI, "types", app, error="unbounded integer")
    run(RUNTIME, "stdio", app, error="unbound application queries")
    bad = directory / "bad.cohesive"
    model = json.loads(app.read_bytes())["model"]
    step = model["workflows"][0][1]["entry"]["perform"][0]["someRows"]
    step[1]["minimum"] = {"input": "orderId"}
    write_model(bad, model)
    run(RUNTIME, "stdio", bad, error="expected Integer")
    step[0]["revision"] += 1
    write_model(bad, model)
    run(RUNTIME, "stdio", bad, error="unresolved target")
    # The wire decoder must enforce scope and type even for corrupted IR.
    def reject(change, diagnostic, workflow=3):
        model = json.loads(app.read_bytes())["model"]
        entry = model["workflows"][workflow][1]["entry"]
        change(entry)
        write_model(bad, model)
        run(RUNTIME, "stdio", bad, error=diagnostic)

    def guard(entry):
        return entry["fetch"][3]["nonempty"]

    def loop(entry):
        return guard(entry)[2]["forEach"]

    def assignments(entry):
        return loop(entry)[3]["forEach"]

    def command(entry):
        return assignments(entry)[2]["perform"][0]["invokeTransition"]

    original = json.loads(app.read_bytes())["model"]["workflows"][3][1]["entry"]
    assert loop(original)[1] == "sequential"
    assert assignments(original)[1] == {"parallel": {"limit": 4}}
    for limit in (0, -1, 2**32, 1.5):
        reject(lambda e: assignments(e)[1]["parallel"].update(limit=limit), "invalid process node")
    reject(lambda e: assignments(e)[1]["parallel"].update(policy="unbounded"), "unknown field")

    # The selector belongs to the query result and is required. Forged
    # policies must never fall back to unkeyed execution.
    packing = json.loads(app.read_bytes())["model"]["workflows"][4][1]["entry"]
    assert loop(packing)[1] == {"partitioned": {"key": "sku", "limit": 2}}
    for field, reason in (("missing", "unknown field"), ("capacity", "unknown field"),
                          ("quantity", "expected Text"), (None, "invalid process node")):
        reject(lambda e: loop(e)[1]["partitioned"].update(key=field), reason, workflow=4)
    reject(lambda e: loop(e)[1]["partitioned"].pop("key"), "missing field", workflow=4)
    reject(lambda e: loop(e)[1]["partitioned"].update(limit=0), "invalid process node", workflow=4)

    fork = json.loads(app.read_bytes())["model"]["workflows"][1][1]["entry"]
    reject(lambda e: assignments(e).__setitem__(2, fork), "nested parallel work is unsupported")
    reject(lambda e: guard(e).__setitem__(0, "unknown"), "unbound query result")
    reject(lambda e: loop(e).__setitem__(0, "unknown"), "unbound query result")
    reject(lambda e: e["fetch"][3]["one"].__setitem__(0, "unknown"), "unbound query result", workflow=2)
    reject(lambda e: e["fetch"][3]["one"].__setitem__(3, "advance"), "advance outside iteration", workflow=2)
    reject(lambda e: command(e).__setitem__(1, "$row.units"), "expected Text")
    reject(lambda e: command(e)[2].update(units={"input": "$row.sku"}), "expected Integer")
    reject(lambda e: command(e)[2].update(units={"input": "$row.total"}), "unknown field")
    reject(lambda e: e["fetch"][2].update(orderId={"input": "$row.sku"}), "unknown field")
    reject(lambda e: e["fetch"].__setitem__(3, "advance"), "advance outside iteration")
    standalone = []
    for entry in ("Queries", "ActiveDemand"):
        path = directory / (entry + ".cohesive")
        run(CLI, "query", f"Examples/{entry}.lean", path)
        standalone.append(path)
    # A legal but conflicting binding uses the same input key for every SKU.
    # A limit of one still requires independence across batches.
    conflict = directory / "conflict.cohesive"
    source = Path("Examples/OrderQueries.lean").read_text()
    variant = directory / "Conflict.lean"
    variant.write_text(inline_packing(source).replace("assign(line.sku)", "assign(request.orderId)")
                       .replace("packLine(line.sku)", "packLine(request.orderId)")
                       .replace("limit 4 do", "limit 1 do"))
    run(CLI, "build", variant, conflict)
    shared = directory / "shared.cohesive"
    variant.write_text(source.replace("      require call assign(line.sku)",
        "      require exists pickSummary(request.orderId) else .unavailable\n"
        "      require call assign(line.sku)"))
    run(CLI, "build", variant, shared)
    return app, cases, standalone, conflict, shared


def check(application, deployment, env, suites, seed):
    app, workflows, standalone, conflict, shared = application
    directory = app.parent
    rev = json.loads(app.read_bytes())["sha256"]
    reports = json.loads(run(RUNTIME, "explain-queries", app, deployment).stdout)
    for path in standalone:
        report = json.loads(run(RUNTIME, "explain", path, deployment).stdout)
        assert reports[report["query"]["id"]] == report
    pins = {name: plan["physical"] for name, plan in reports.items()}
    assert len(pins) == 3 and all(p["location"] == "database" for p in reports.values())
    # The release flag is a filter-only column of the ordered lookup.
    # An adapter cannot omit its mapping or apply that predicate locally.
    incomplete = json.loads(deployment.read_text())
    adapter = next(b["adapter"] for b in incomplete["bindings"] if b["id"] == "example/reservation")
    adapter["columns"] = [c for c in adapter["columns"] if c["field"] != "released"]
    bad = directory / "missing-flag.json"
    bad.write_text(json.dumps(incomplete))
    denied = run(RUNTIME, "explain-queries", app, bad)
    lookup = json.loads(denied.stdout)["fulfillment/active-lines"]
    assert lookup["location"] == "unavailable" and not lookup["stages"]
    assert lookup["rejected"][0]["code"] == "missingColumn"

    approved = directory / "pins.json"

    def lines(values, requests=(), failure=None, artifact=app, **settings):
        approved.write_text(values if isinstance(values, str) else json.dumps(values))
        cmd = [RUNTIME, "stdio", artifact, deployment, approved]
        data = "".join(json.dumps(r) + "\n" for r in requests)
        p = subprocess.run(cmd, env=env | settings, text=True, capture_output=True,
                           input=data, timeout=15)
        if failure:
            assert p.returncode and not p.stdout and failure in p.stderr, p.stderr
            return
        assert not p.returncode, p.stderr
        return [json.loads(line) for line in p.stdout.splitlines()]

    name = next(iter(pins))
    # A stale first approval must not disappear behind an escaped duplicate.
    repeated = json.dumps(name).replace("/", "\\/")
    lines("{" + repeated + ': "stale",' + json.dumps(pins)[1:], failure="duplicate property")
    lines({}, failure="missing physical pin")
    lines(pins | {"other": pins[name]}, failure="exactly")
    lines(pins | {name: "stale"}, failure="stale physical plan")
    lines(pins, failure="domain or dialect", COHESIVE_DATABASE_DOMAIN="other")

    coverage = [c for c in suites["fulfillment/order-coverage"]["cases"] if c["partition"] == "west"]
    fixture = tables(coverage[0])
    seed(fixture)
    args = coverage[0]["request"]["args"]
    messages = [{"method": "coverage", "body": args}, {"method": "checkDemand", "body": args}]
    rows = lines(pins, messages + [messages[0] | {"revision": "stale"}])
    assert rows == [
        {"revision": rev, "status": 200, "body": coverage[0]["expected"]},
        {"revision": rev, "status": 200, "body": {"outcome": workflows[0]["outcomes"][0]}},
        {"revision": rev, "status": 412, "body": {"code": "revisionMismatch", "error": "application revision changed"}}]
    invalid = lines(pins, [{"method": "coverage", "body": args | {"extra": True}}])
    assert invalid[0]["status"] == 422 and invalid[0]["body"]["code"] == "invalidQueryArguments"
    # A provider budget failure cannot be observed as absence.
    limited = lines(pins, messages, COHESIVE_QUERY_MAX_BYTES="1")
    assert all(r["status"] == 503 and r["body"] == {"code": "queryUnavailable", "error": "database query unavailable"}
               for r in limited) and len(limited) == 2

    # Each stdio process starts with empty local pick slots. Compare all
    # assignments with Lean, including empty demand and rejected capacity.
    def pick(case):
        return {"method": "planPicks", "body": case["picks"]["args"]}

    read_slots = [{"method": "pick", "id": key} for key in ("X", "Y")]
    vacant = {"orderId": "", "units": 0}
    for case in workflows:
        expected = case["picks"]
        replies = lines(pins, [pick(case)] + read_slots)
        assert replies[0]["status"] == 200 and replies[0]["body"] == {"outcome": expected["outcome"]}
        by_sku = {c["sku"]: c["body"] for c in expected["commands"]}
        assert [r["body"] for r in replies[1:]] == [by_sku.get(k, vacant) for k in ("X", "Y")]

        expected = case["packing"]
        replies = lines(pins, [{"method": "packOrder", "body": expected["args"]}] + read_slots)
        assert all(r["status"] == 200 for r in replies), replies
        assert replies[0]["body"] == {"outcome": expected["outcome"]}, replies
        assert [r["body"] for r in replies[1:]] == expected["slots"], replies

    # With adjacent X lines, Y can start beside the first X even if that
    # first X rejects. A second X must wait. A later failure leaves the
    # first quantity visible. Identical lines still count twice.
    def pack(capacity):
        return {"method": "packOrder", "body": {"orderId": "A", "capacity": capacity}}

    for quantities, capacity, status, units in [
            ([2, 3], 1, "Unavailable", 0), ([2, 3], 4, "Unavailable", 2),
            ([3, 2], 4, "Unavailable", 3), ([2, 2], 4, "Packed", 4)]:
        seed(fixture | {"reservations": [
            ("r1", "west", "A", "X", quantities[0], False, 0),
            ("r2", "west", "A", "X", quantities[1], False, 1),
            ("r3", "west", "A", "Y", 1, False, 2)]})
        replies = lines(pins, [pack(capacity)] + read_slots)
        assert [r["body"] for r in replies] == [
            {"outcome": status}, {"orderId": "A", "units": units} if units else vacant,
            {"orderId": "A", "units": 1}], replies

    # A bad second row must be rejected before the first assignment, even
    # when the first SKU's payload and key are valid.
    candidate = pick(workflows[5])
    for sku, units in (("Y", 0), ("invalid/key", 1)):
        seed(fixture | {"reservations": [
            ("r1", "west", "A", "X", 1, False, 0),
            ("r2", "west", "A", sku, units, False, 1)]})
        rejected = lines(pins, [candidate] + read_slots)
        assert rejected[0]["status"] == 422, rejected
        assert [r["body"] for r in rejected[1:]] == [vacant, vacant]

    # Both rows address slot X. No earlier batch may commit before the
    # conflict is found, even when the parallel limit is one.
    seed(fixture | {"reservations": [
        ("r1", "west", "X", "X", 1, False, 0),
        ("r2", "west", "X", "Y", 1, False, 1)]})
    actions = [{"method": "planPicks", "body": {"orderId": "X", "capacity": 5}}] + read_slots
    # First artifact writes X twice. The second reads X from both
    # iterations while the first writes X.
    for artifact in (conflict, shared):
        collision = lines(pins, actions, artifact=artifact)
        assert collision[0]["status"] == 422 and "positions 0 and 1" in str(collision[0]["body"]), collision
        assert [r["body"] for r in collision[1:]] == [vacant, vacant]

    # Distinct SKU keys can never grant permission to write a shared slot.
    keyed = [{"method": "packOrder", "body": actions[0]["body"]}] + read_slots
    collision = lines(pins, keyed, artifact=conflict)
    assert collision[0]["status"] == 422 and "positions 0 and 1" in str(collision[0]["body"]), collision
    assert [r["body"] for r in collision[1:]] == [vacant, vacant]

    # Sharing only reads of X allows the Y assignment to commit even
    # though the other assignment addresses a missing slot.
    seed(fixture | {"reservations": [
        ("r1", "west", "X", "MISS", 1, False, 0),
        ("r2", "west", "X", "Y", 1, False, 1)]})
    allowed = lines(pins, actions, artifact=shared)
    assert [r["body"] for r in allowed] == [
        {"outcome": "Unavailable"}, vacant, {"orderId": "X", "units": 1}], allowed

    # A business rejection drains the admitted four rows. Y commits in
    # position 3, but remains vacant in position 4 (a new batch).
    assigned = {"orderId": "A", "units": 1}
    for skus, expected_y in [
            (["X", "MISS1", "MISS2", "Y", "MISS3"], assigned),
            (["X", "MISS1", "MISS2", "MISS3", "Y"], vacant)]:
        seed(fixture | {"reservations": [
            (f"r{i}", "west", "A", sku, 1, False, i) for i, sku in enumerate(skus)]})
        partial = lines(pins, [candidate] + read_slots)
        assert [r["body"] for r in partial] == [
            {"outcome": "Unavailable"}, assigned, expected_y], partial
    seed(fixture)
    limited = lines(pins, [candidate] + read_slots, COHESIVE_QUERY_MAX_ROWS="1")
    assert limited[0]["status"] == 503 and limited[1]["body"] == vacant

    with serve(directory, RUNTIME, "run", app, deployment, approved, environment=env) as (_, _, port):
        def expect(route, fields, body, status=200):
            actual = post(port, "", fields, "/orders/" + route)
            assert actual == (status, body, rev), (route, fields, actual, body)

        for case in coverage:
            expect("coverage", case["request"]["args"], case["expected"])
        for case in workflows:
            for route, outcome in zip(("check", "check-both", "review"), case["outcomes"]):
                expect(route, case["args"], {"outcome": outcome})
        expect("pick", candidate["body"], {"outcome": "Assigned"})
        expect("pick", candidate["body"], {"outcome": "Unavailable"})
        expect("pack", pack(10)["body"], {"outcome": "Packed"})
        for malformed in (args | {"partition": "east"}, args | {"rows": {}},
                          args | {"minimum": True}, {"orderId": "A"}):
            assert post(port, "", malformed, "/orders/demand")[0] == 422
            assert post(port, "", malformed, "/orders/check")[0] == 400

        # Change the underlying data while the host keeps the same application
        # revision and pool. Both paths must surface the exact Lean failure.
        overflow = next(c for c in suites["active"]["cases"]
                        if [r[4] for r in tables(c)["reservations"]] == [2**63 - 1, 1])
        seed(tables(overflow))
        for route in ("demand", "check", "check-both", "review"):
            expect(route, overflow["request"]["args"], overflow["expected"], 422)
        seed(fixture)
        expect("coverage", args, coverage[0]["expected"])
    if deployment.stem == "sqlite":
        # Retain the old pool and routes until the replacement is fully admitted.
        entry = directory / "OrderQueries.lean"
        source = Path("Examples/OrderQueries.lean").read_text()
        entry.write_text(source)
        with serve(directory, CLI, "dev", entry, deployment, approved, environment=env) as (proc, log, port):
            first = post(port, "", args, "/orders/coverage")
            assert first == (200, coverage[0]["expected"], rev)
            start = len(log.read_text())
            declarations = Path("Examples/Shared/Queries.lean").read_text()
            changed = declarations.replace('"fulfillment/active-demand" 1', '"fulfillment/active-demand" 2')
            entry.write_text(inline_packing(source).replace("import Examples.Shared.Queries", changed))
            wait_for(proc, log, "stale physical plan", start)
            assert post(port, "", args, "/orders/coverage") == first
            start = len(log.read_text())
            entry.write_text(source.replace('"/orders/coverage"', '"/orders/summary"'))
            wait_for(proc, log, "published reload", start)
            status, body, new_rev = post(port, "", args, "/orders/summary")
            assert (status, body) == first[:2] and new_rev != rev
            assert post(port, "", args, "/orders/coverage")[0] == 404

    print(f"{deployment.stem} linked HTTP matched {len(coverage)} reads and "
          f"{3*len(workflows)} workflow decisions plus {len(workflows)} picking and {len(workflows)} packing cases. "
          "JSON Lines, errors and pins passed.")
