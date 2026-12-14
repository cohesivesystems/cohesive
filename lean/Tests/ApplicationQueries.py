"""One linked application, two database drivers and two protocol projections."""
import json
import subprocess

from Aggregates import tables
from Runtime import CLI, RUNTIME, post, run, serve, wait_for, write_model
from pathlib import Path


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
    standalone = []
    for entry in ("Queries", "ActiveDemand"):
        path = directory / (entry + ".cohesive")
        run(CLI, "query", f"Examples/{entry}.lean", path)
        standalone.append(path)
    return app, cases, standalone


def check(application, deployment, env, suites, seed):
    app, workflows, standalone = application
    directory = app.parent
    rev = json.loads(app.read_bytes())["sha256"]
    reports = json.loads(run(RUNTIME, "explain-queries", app, deployment).stdout)
    for path in standalone:
        report = json.loads(run(RUNTIME, "explain", path, deployment).stdout)
        assert reports[report["query"]["id"]] == report
    pins = {name: plan["physical"] for name, plan in reports.items()}
    assert len(pins) == 2 and all(p["location"] == "database" for p in reports.values())
    approved = directory / "pins.json"

    def lines(values, requests=(), failure=None, **settings):
        approved.write_text(json.dumps(values))
        cmd = [RUNTIME, "stdio", app, deployment, approved]
        data = "".join(json.dumps(r) + "\n" for r in requests)
        p = subprocess.run(cmd, env=env | settings, text=True, capture_output=True,
                           input=data, timeout=15)
        if failure:
            assert p.returncode and not p.stdout and failure in p.stderr, p.stderr
            return
        assert not p.returncode, p.stderr
        return [json.loads(line) for line in p.stdout.splitlines()]

    name = next(iter(pins))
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
        {"revision": rev, "status": 412, "body": {"error": "application revision changed"}}]
    # A provider budget failure cannot be observed as absence.
    limited = lines(pins, messages, COHESIVE_QUERY_MAX_BYTES="1")
    assert all(r["status"] == 503 and r["body"] == {"error": "database query unavailable"}
               for r in limited) and len(limited) == 2

    with serve(directory, RUNTIME, "run", app, deployment, approved, environment=env) as (_, _, port):
        def expect(route, fields, body, status=200):
            actual = post(port, "", fields, "/orders/" + route)
            assert actual == (status, body, rev), (route, fields, actual, body)

        for case in coverage:
            expect("coverage", case["request"]["args"], case["expected"])
        for case in workflows:
            for route, outcome in zip(("check", "check-both"), case["outcomes"]):
                expect(route, case["args"], {"outcome": outcome})
        for malformed in (args | {"partition": "east"}, args | {"rows": {}},
                          args | {"minimum": True}, {"orderId": "A"}):
            assert post(port, "", malformed, "/orders/demand")[0] == 422
            assert post(port, "", malformed, "/orders/check")[0] == 400

        # Change the underlying data while the host keeps the same application
        # revision and pool. Both paths must surface the exact Lean failure.
        overflow = next(c for c in suites["active"]["cases"]
                        if [r[4] for r in tables(c)["reservations"]] == [2**63 - 1, 1])
        seed(tables(overflow))
        for route in ("demand", "check", "check-both"):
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
            entry.write_text(source.replace("import Examples.Shared.Queries", changed))
            wait_for(proc, log, "stale physical plan", start)
            assert post(port, "", args, "/orders/coverage") == first
            start = len(log.read_text())
            entry.write_text(source.replace('"/orders/coverage"', '"/orders/summary"'))
            wait_for(proc, log, "published reload", start)
            status, body, new_rev = post(port, "", args, "/orders/summary")
            assert (status, body) == first[:2] and new_rev != rev
            assert post(port, "", args, "/orders/coverage")[0] == 404

    print(f"{deployment.stem} linked HTTP matched {len(coverage)} reads and "
          f"{2*len(workflows)} workflow decisions. JSON Lines, errors and pins passed.")
