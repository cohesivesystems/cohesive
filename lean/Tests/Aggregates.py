"""Compare complete SQL observations with Lean, including failure labels."""
import copy
import json
import sqlite3
import subprocess

from Placement import EXAMPLES, literal, run_postgres


def values(case, stage):
    args = case["request"]["args"]
    return [case["partition"] if p == "partition" else args[p["argument"]]
            for p in stage["parameters"]]


def reservations(case):
    return [(r["id"], r["partition"], r["orderId"], r["sku"], r["quantity"], r["released"], i)
            for i, r in enumerate(case["request"]["rows"]["example/reservation"])]


def tables(case):
    snapshot = case["request"]["rows"]
    return {
        "reservations": reservations(case),
        "inventory": [(r["sku"], r["partition"], r["available"], i)
                      for i, r in enumerate(snapshot["example/inventory"])],
        "orders": [(r["id"], r["partition"], r["status"], i)
                   for i, r in enumerate(snapshot["example/order"])],
    }


def compare(name, case, actual):
    expected = case["expected"]
    assert json.dumps(actual, sort_keys=True) == json.dumps(expected, sort_keys=True), (
        name, case, actual)


def check(runtime, path, suites, package, postgres):
    config = path.with_suffix(".json")
    pg = json.loads((EXAMPLES / "postgres.json").read_text())
    sqlite = json.loads((EXAMPLES / "sqlite.json").read_text())
    split = json.loads((EXAMPLES / "split.json").read_text())

    def explain(binding, failure=None):
        config.write_text(json.dumps(binding))
        p = subprocess.run([runtime, "explain", path, config], capture_output=True, text=True, timeout=10)
        assert p.stdout, p.stderr
        plan = json.loads(p.stdout)
        if failure:
            assert p.returncode and not plan["stages"] and failure in {
                r["code"] for r in plan["rejected"]}, plan
            return
        assert p.returncode == 0 and plan["location"] == "database", plan
        assert len(plan["stages"]) == 1 and all(n["stage"] == 0 for n in plan["requirements"])
        stage = plan["stages"][0]
        assert stage["operation"] == "statement" and stage["aggregate"]["result"] == "queryResult"
        contract = stage["aggregate"]
        ops = {n["node"]: n["op"] for n in plan["requirements"]}
        assert contract["boundedInputs"] and all(ops[path] in ("scan", "orderedLeftJoin")
                                                  for path in contract["boundedInputs"])
        correlated = any(op in ("collect", "exists", "scalarOrCardinalityError") for op in ops.values())
        assert contract["correlation"] == ("parentOccurrence" if correlated else None)
        assert stage["parameters"][0] == "partition"
        assert "west" not in stage["statement"]
        return stage

    batches = []
    simple = ("active", "counts", "filtered", "stats", "spread", "mean", "global")
    for name in (*simple, "selectedOrders", "correlated", "joined", "lineCount", "scalar", "joinSingle",
                 "fulfillment/order-coverage", "joinedTotals", "rawTotals", "byParent", "repeated", "exists", "perOrder"):
        suite = suites[name]
        if name == "active":
            subprocess.run(["cohesive", "query", "Examples/ActiveDemand.lean", path],
                           check=True, timeout=120, capture_output=True)
            assert json.loads(path.read_text())["model"]["plan"] == json.loads(suite["model"])["plan"]
        else:
            package(path, suite["model"])
        profiles = [pg, sqlite]
        if name in ("exists", "perOrder"):
            for deployment in profiles:
                explain(deployment, "partitionDriver")
            profiles = copy.deepcopy(profiles)
            for deployment in profiles:
                deployment["bindings"][2]["adapter"]["allowPartitionDriver"] = True
        native, local = map(explain, profiles)
        assert native["aggregate"]["accumulator"] == "numeric"
        assert local["aggregate"]["accumulator"] == "signedLimbs32"
        assert local["parameters"] == native["parameters"]
        if name == "counts":
            assert native["parameters"] == ["partition", {"argument": "orderId"}]
        if name in simple:
            assert explain(split) == native
        batches.append((name, suite["cases"], native, local))

    package(path, suites["active"]["model"])
    for deployment in (pg, sqlite):
        for missing in ("orderId", "released", "quantity", "sku"):
            changed = copy.deepcopy(deployment)
            cols = changed["bindings"][0]["adapter"]["columns"]
            cols[:] = [c for c in cols if c["field"] != missing]
            explain(changed, "missingColumn")
        for bad in (0, 1_000_001):
            changed = copy.deepcopy(deployment)
            changed["bindings"][0]["adapter"]["maxAggregateRows"] = bad
            explain(changed, "aggregateLimit")
    reader = copy.deepcopy(split)
    reader["bindings"][0]["adapter"] = reader["bindings"][1]["adapter"]
    explain(reader, "aggregateUnavailable")
    package(path, suites["unindexed"]["model"])
    for deployment in (pg, sqlite):
        explain(deployment, "aggregateScope")
    package(path, suites["lineCount"]["model"])
    explain(split, "aggregateUnavailable")
    other = copy.deepcopy(pg)
    other["bindings"][1]["domain"] = "remote"
    explain(other, "aggregateAffinity")
    crossed = copy.deepcopy(pg)
    crossed["bindings"][1]["adapter"] = sqlite["bindings"][1]["adapter"]
    explain(crossed, "aggregateAffinity")
    package(path, suites["fulfillment/order-coverage"]["model"])
    for deployment in (pg, sqlite):
        for index in range(3):
            missing = copy.deepcopy(deployment)
            missing["bindings"][index]["indexes"] = []
            explain(missing, "scopedIndex")
        missing = copy.deepcopy(deployment)
        missing["bindings"][1]["adapter"]["columns"].pop()
        explain(missing, "missingColumn")
        assert explain(deployment) == explain(deployment | {"bindings": deployment["bindings"][::-1]})
    package(path, suites["counts"]["model"])
    narrow = copy.deepcopy(sqlite)
    binding = narrow["bindings"][0]
    binding["guarantees"].remove("exactI64")
    binding["adapter"]["columns"] = [c for c in binding["adapter"]["columns"]
                                     if c["field"] not in ("id", "quantity")]
    explain(narrow)
    package(path, suites["active"]["model"])
    for deployment in (pg, sqlite):
        deployment["bindings"][0]["adapter"]["maxAggregateRows"] = 2
    full = suites["active"]["cases"][0]
    assert len(reservations(full)) > 2
    batches.append(("probe", [full | {"expected": {"error": {"workLimit": 2}}}],
                    explain(pg), explain(sqlite)))

    for deployment in (pg, sqlite):
        deployment["bindings"][0]["adapter"]["maxAggregateRows"] = 3
    batches.append(("atLimit", [full], explain(pg), explain(sqlite)))

    # A probe must count the full join fan-out or all correlated matches
    # across parents, even if the final aggregate would return one row.
    for name, cap, binding in (("joinedTotals", 1, 1), ("byParent", 4, 0)):
        package(path, suites[name]["model"])
        for deployment in (pg, sqlite):
            deployment["bindings"][0]["adapter"].pop("maxAggregateRows", None)
            deployment["bindings"][1]["adapter"].pop("maxAggregateRows", None)
            deployment["bindings"][binding]["adapter"]["maxAggregateRows"] = cap
        case = suites[name]["cases"][-1 if name == "joinedTotals" else 0]
        stages = explain(pg), explain(sqlite)
        assert all(s["aggregate"]["maxInputRows"] == cap for s in stages)
        batches.append((name + "Probe", [case | {"expected": {"error": {"workLimit": cap}}}], *stages))

    with sqlite3.connect(":memory:") as db:
        db.executescript('''
            CREATE TABLE reservations (id TEXT, partition TEXT, orderId TEXT, sku TEXT COLLATE NOCASE,
                quantity INTEGER, released INTEGER, __ordinal INTEGER NOT NULL, "false" INTEGER DEFAULT 1);
            CREATE INDEX scoped_order ON reservations (partition, orderId);
            CREATE TABLE inventory (sku TEXT, partition TEXT, available INTEGER, __ordinal INTEGER);
            CREATE INDEX scoped_inventory ON inventory (partition, sku);
            CREATE TABLE orders (id TEXT, partition TEXT, status TEXT, __ordinal INTEGER);
            CREATE INDEX scoped_parent ON orders (partition, id);
        ''')
        for name, cases, _, stage in batches:
            for case in cases:
                fixture = tables(case)
                for table in fixture:
                    db.execute(f"DELETE FROM {table}")
                for table in ("inventory", "orders"):
                    db.executemany(f"INSERT INTO {table} VALUES (?,?,?,?)", fixture[table])
                # An unrelated column named "false" must not shadow flag literals.
                db.executemany("INSERT INTO reservations (id, partition, orderId, sku, quantity, "
                               "released, __ordinal) VALUES (?,?,?,?,?,?,?)", fixture["reservations"])
                rows = db.execute(stage["statement"], values(case, stage)).fetchall()
                assert len(rows) == 1
                compare(name, case, json.loads(rows[0][0]))
    db.close()
    count = sum(len(cases) for _, cases, _, _ in batches) - 3
    print(f"SQLite matched {count} Lean aggregate observations and three work probes.")
    if postgres:
        check_postgres(batches)
        print(f"PostgreSQL matched {count} Lean aggregate observations and three work probes.")


def check_postgres(batches):
    # Use an exact prepared template for every plan. Only synthetic fixture
    # data is interpolated into this isolated test database's setup commands.
    sql = ['''CREATE TABLE reservations (id text, partition text, "orderId" text, sku text,
             quantity bigint, released boolean, __ordinal bigint NOT NULL);
             CREATE INDEX ON reservations (partition COLLATE "C", "orderId" COLLATE "C");
             CREATE TABLE inventory (sku text, partition text, available bigint, __ordinal bigint);
             CREATE INDEX ON inventory (partition COLLATE "C", sku COLLATE "C");
             CREATE TABLE orders (id text, partition text, status text, __ordinal bigint);
             CREATE INDEX ON orders (partition COLLATE "C", id COLLATE "C");''']
    expected = []
    previous = None
    for i, (name, cases, stage, _) in enumerate(batches):
        sql.append(f"PREPARE q{i} AS {stage['statement']};")
        for case in cases:
            fixture = tables(case)
            if fixture != previous:
                for table, records in fixture.items():
                    sql.append(f"DELETE FROM {table};")
                    for row in records:
                        sql.append(f"INSERT INTO {table} VALUES (" + ",".join(map(literal, row)) + ");")
                previous = fixture
            args = ",".join(map(literal, values(case, stage)))
            sql.append(f"EXECUTE q{i}({args});")
            expected.append((name, case))
    rows = run_postgres(sql)
    assert len(rows) == len(expected), (len(rows), len(expected))
    for (name, case), row in zip(expected, rows):
        compare(name, case, json.loads(row))
