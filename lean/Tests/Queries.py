"""Run in the unpacked SDK. Only Lean computes the expected query observations."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

import Aggregates
import Placement

RUNTIME = shutil.which("cohesive-runtime")


def run(*args):
    p = subprocess.run(args, capture_output=True, text=True, timeout=120)
    assert p.returncode == 0, (args, p.stdout, p.stderr)
    return p.stdout


def package(path, raw):
    # Hash exactly the bytes produced by Lean, including for compiler-negative fixtures.
    digest = hashlib.sha256(raw.encode()).hexdigest()
    path.write_text('{"sha256":"' + digest + '","model":' + raw + '}')


def execute(path, partition, requests, error=None):
    lines = "".join(json.dumps(r) + "\n" for r in requests)
    result = subprocess.run([RUNTIME, "query", path, partition], input=lines, text=True,
                            capture_output=True, timeout=30, env=dict(os.environ, PATH=""))
    if error:
        assert result.returncode and error in result.stderr and not result.stdout, (error, result)
        return
    assert result.returncode == 0, result.stderr
    return [json.loads(line) for line in result.stdout.splitlines()]


def compare(path, suite):
    model = json.loads(suite["model"])
    name = model["query"]["id"]
    examples = {"fulfillment/order-coverage": "Queries.lean",
                "fulfillment/stock-page": "StockPage.lean",
                "fulfillment/demand-page": "DemandPage.lean",
                "fulfillment/reservation-page": "ReservationPage.lean"}
    if name in examples:
        source = examples[name]
        run("cohesive", "query", "Examples/" + source, path)
        built = json.loads(path.read_text())["model"]
        assert built.pop("source").startswith(source + ":")
        model.pop("source")
        assert built == model
        original = path.read_bytes()
        run("cohesive", "query", "Examples/" + source, path)
        assert path.read_bytes() == original
    else:
        package(path, suite["model"])
    for partition in sorted({c["partition"] for c in suite["cases"]}):
        cases = [c for c in suite["cases"] if c["partition"] == partition]
        actual = execute(path, partition, [c["request"] for c in cases])
        assert len(actual) == len(cases), (name, partition, len(actual), len(cases))
        for got, case in zip(actual, cases):
            # JSON serialization distinguishes booleans from 0/1 and preserves array order.
            assert json.dumps(got, sort_keys=True) == json.dumps(case["expected"], sort_keys=True), (
                name, partition, case, got)


def rejected(path, suites):
    for change, message in [
        (lambda q, p: q["requires"].remove("pagination"), "capability profile"),
        (lambda q, p: p.update(limit=0), "page bounds"),
        (lambda q, p: p.update(offset=1), "no offset"),
        (lambda q, p: p.update(orderBy=[]), "page keys"),
        (lambda q, p: p["orderBy"][1].pop("boundary"), "incomplete page boundary"),
        (lambda q, p: p["orderBy"][1].update(boundary=["minimum"]), "page boundary type"),
        (lambda q, p: p["orderBy"][1].update(field=["quantity"]), "distinct integer"),
    ]:
        query = json.loads(suites["nextPage"]["model"])
        change(query, query["plan"]["page"][1])
        package(path, json.dumps(query))
        execute(path, "west", [], message)

    for change, message in [
        (lambda q, w: q["requires"].remove("relational-windows"), "capability profile"),
        (lambda q, w: q["requires"].remove("projected-joins"), "capability profile"),
        (lambda q, w: w[2].append("bad"), "non-required"),
        (lambda q, w: w[3][0].update(direction="desc"), "partition direction"),
        (lambda q, w: w[4][1].update(field=["sku"]), "repeated window key"),
        (lambda q, w: w[4][0].update(boundary=["minimum"]), "window key"),
        (lambda q, w: w[1]["join"][4].pop(), "join fallback"),
    ]:
        query = json.loads(suites["strictPrefix"]["model"])
        change(query, query["plan"]["sumOver"])
        package(path, json.dumps(query))
        execute(path, "west", [], message)

    raw = suites["active"]["model"]
    package(path, raw)
    path.write_text(path.read_text().replace('"active"', '"different"'))
    execute(path, "west", [], "SHA-256 mismatch")
    for name, before, after, message in [
        ("active", '"ordered-bags"', '"unordered"', "capability profile"),
        ("active", '"revision":4', '"revision":8', "unresolved source"),
        ("active", '"entity":["quantity"]', '"entity":["missing"]', "unknown field"),
        ("active", '"sum":{"entity":["quantity"]}', '"sum":{"entity":["sku"]}', "expected Integer"),
        ("active", '"result":[', '"result":[["extra","text"],', "inferred shape"),
        ("active", '"filter":[', '"unknown":[', "unknown variant"),
        ("active", '"key":["sku"]', '"key":["bad"]', "unknown field"),
        ("correlated", '"entity":["totals","units"]', '"entity":["totals","bad"]', "unknown field"),
        ("report", '"entity":["stock"]', '"entity":["stock","available"]', "non-required"),
        ("joined", '"stock",{"filter"', '"sku",{"filter"', "shadowed"),
        ("joined", '"entity":["units"]', '"entity":[]', "empty path"),
    ]:
        source = suites[name]["model"]
        assert before in source, before
        package(path, source.replace(before, after, 1))
        execute(path, "west", [], message)

    package(path, raw)
    request = suites["active"]["cases"][0]["request"]
    execute(path, "", [request], "empty query partition")
    execute(path, "west", [request | {"args": {}}], "argument count")
    execute(path, "west", [request | {"rows": {}}], "missing source")
    execute(path, "west", [request | {"rows": request["rows"] | {"other": []}}], "unknown source")
    for patch, message in [({"quantity": True}, "Integer"), ({"quantity": 2**63}, "Integer"),
                           ({"released": None}, "Null")]:
        rows = request["rows"].copy()
        rows["example/reservation"] = [rows["example/reservation"][0] | patch]
        execute(path, "west", [request | {"rows": rows}], message)

    # Query-specific target limits must fail without truncating or wrapping.
    package(path, suites["orders"]["model"])
    execute(path, "west", [request | {"args": {"orderId": "A", "minimum": 2**63 - 1}}],
            "addition overflow")
    package(path, suites["historical"]["model"])
    historical = suites["historical"]["cases"][0]["request"]
    rows = historical["rows"].copy()
    rows["example/reservation"] = [rows["example/reservation"][0]] * 1000
    rows["example/inventory"] = [rows["example/inventory"][0]] * 1000
    execute(path, "west", [historical | {"rows": rows}], "work limit exceeded")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--postgres", action="store_true", help="also run SQL in local postgres:16-alpine")
    parser.add_argument("--live", action="store_true", help="also test native SQLx drivers")
    options = parser.parse_args()
    run("lake", "build", "Examples.Proofs.Demand", "Examples.Queries")
    output = run("lake", "env", "lean", "--run", "Tests/Queries.lean")
    suites = {}
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "query.cohesive"
        for line in output.splitlines():
            suite = json.loads(line)
            name = json.loads(suite["model"])["query"]["id"]
            assert name not in suites and suite["cases"]
            suites[name] = suite
            compare(path, suite)
        rejected(path, suites)
        Aggregates.check(RUNTIME, path, suites, package, options.postgres)
        Placement.check(RUNTIME, path, suites, package, options.postgres)
        if options.live:
            import Live
            Live.check(RUNTIME, path, suites, package, options.postgres)
    print(f"{sum(len(s['cases']) for s in suites.values())} Lean decisions matched "
          f"{len(suites)} Rust query plans. Admission and input checks passed.")


if __name__ == "__main__":
    main()
