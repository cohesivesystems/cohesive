"""Conformance tests for the planner and its bounded fixture transport."""
import copy
import hashlib
import json
from pathlib import Path
import sqlite3
import subprocess

EXAMPLES = Path("Examples/Placement")


def page_binding(provider):
    deployment = json.loads((EXAMPLES / (provider + ".json")).read_text())
    deployment["bindings"][0]["adapter"]["pageAccess"] = {
        "uniqueWithinPartition": ["orderId", "id"], "asciiFields": ["id"], "orderedIndexes": []}
    return deployment


def joined_binding(provider):
    deployment = page_binding(provider)
    deployment["bindings"][0]["adapter"]["pageAccess"]["asciiFields"].append("sku")
    deployment["bindings"][1]["adapter"]["pageAccess"] = {
        "uniqueWithinPartition": ["sku"], "asciiFields": [], "orderedIndexes": []}
    return deployment


def check_composed_pages(provider, path, suites, package, explain):
    config = joined_binding(provider)
    driver, right = config["bindings"][:2]
    package(path, suites["fulfillment/stock-page"]["model"])
    plan = explain(config)
    stage = plan["stages"][0]
    assert " LEFT JOIN " in stage["statement"] and " OFFSET " not in stage["statement"]
    assert plan["pageIndex"]["keys"][-2:] == [["quantity", "desc"], ["id", "asc"]]
    probe = plan["pageInputs"]["root.input.right"]["joinLookup"]["index"]
    assert probe["covered"] and probe["keys"] == [["partition", "asc"], ["sku", "asc"]]
    right["indexes"] = []
    missing = explain(config, "missing scoped index")
    assert not missing["pageInputs"]["root.input.right"]["joinLookup"]["index"]["covered"]
    right["adapter"]["pageAccess"]["orderedIndexes"] = [probe["keys"]]
    assert explain(config)["stages"] == [stage]
    right["domain"] = "other"
    explain(config, "one execution domain")
    config = joined_binding(provider)
    driver, right = config["bindings"][:2]
    right["adapter"]["pageAccess"]["uniqueWithinPartition"] = ["sku", "available"]
    assert explain(config, "partition-unique right")["rejected"][0]["node"] == "root.input.right"
    del right["adapter"]["pageAccess"]
    package(path, suites["joinAfterSum"]["model"])
    explain(config, "partition-unique right")
    # The same multiplicity is legal when the group consumes every match.
    package(path, suites["sumAfterJoin"]["model"])
    assert len(explain(config)["pageInputs"]) == 2
    package(path, suites["untiedDemand"]["model"])
    explain(config, "varying group key")
    package(path, suites["fulfillment/demand-page"]["model"])
    access = driver["adapter"]["pageAccess"]
    access["asciiFields"] = ["product"]
    explain(config, "ASCII")
    access["asciiFields"] = ["sku"]
    # Grouping establishes uniqueness even without a unique driver key.
    access["uniqueWithinPartition"] = []
    plan = explain(config)
    assert "pageIndex" not in plan
    stage = plan["stages"][0]
    assert "aggregate" in stage and "GROUP BY" in stage["statement"]
    group = next(iter(plan["pageInputs"].values()))["groupInput"]["index"]
    assert group["keys"] == [[k, "asc"] for k in ("partition", "orderId", "released", "sku")]
    assert not group["covered"] and "total" not in group["keySql"]
    driver["indexes"] = []
    assert explain(config, "missing scoped index")["pageInputs"] == plan["pageInputs"]
    access["orderedIndexes"] = [group["keys"]]
    covered = explain(config)
    assert next(iter(covered["pageInputs"].values()))["groupInput"]["index"]["covered"]
    assert covered["physical"] != plan["physical"] and covered["stages"] == [stage]


def check_pages(path, suites, package, explain):
    for provider, collation in (("postgres", '"C"'), ("sqlite", "BINARY")):
        check_composed_pages(provider, path, suites, package, explain)
        deployment = page_binding(provider)
        binding = deployment["bindings"][0]
        adapter = binding["adapter"]
        access = adapter["pageAccess"]
        package(path, suites["fulfillment/reservation-page"]["model"])
        plan = explain(deployment)
        assert plan["location"] == "database" and len(plan["stages"]) == 1
        assert "orderedPage" in plan["methods"][binding["id"]]
        stage = plan["stages"][0]
        assert stage["parameters"] == ["partition", {"argument": "orderId"},
                                       {"argument": "afterQuantity"}, {"argument": "afterId"}]
        assert stage["statement"].endswith(
            f'ORDER BY l."quantity" DESC, l."id" COLLATE {collation} ASC LIMIT 2')
        keys = [["partition", "asc"], ["orderId", "asc"], ["released", "asc"],
                ["quantity", "desc"], ["id", "asc"]]
        assert plan["pageIndex"] == {
            "source": binding["id"], "keys": keys, "covered": False,
            "keySql": f'"partition" COLLATE {collation} ASC, "orderId" COLLATE {collation} ASC, '
                      f'"released" ASC, "quantity" DESC, "id" COLLATE {collation} ASC'}
        binding["indexes"] = []
        assert explain(deployment, "missing scoped index")["pageIndex"] == plan["pageIndex"]
        access["orderedIndexes"] = [keys]
        covered = explain(deployment)
        assert covered["pageIndex"]["covered"] and covered["physical"] != plan["physical"]
        assert covered["logical"] == plan["logical"] and covered["stages"] == [stage]
        access["orderedIndexes"] = [keys[:3] + [["quantity", "asc"], ["id", "desc"], ["sku", "asc"]]]
        assert explain(deployment)["pageIndex"]["covered"]
        access["orderedIndexes"] = [keys[:3] + [["quantity", "asc"], ["id", "asc"]]]
        assert not explain(deployment)["pageIndex"]["covered"]
        access["asciiFields"] = []
        explain(deployment, "ASCII")
        access["asciiFields"] = ["id"]
        for fields in ([], ["sku"], ["partition"]):
            access["uniqueWithinPartition"] = fields
            assert "pageIndex" not in explain(deployment, "uniqueWithinPartition")
        access["uniqueWithinPartition"] = ["id"]
        adapter["columns"][0]["nullable"] = True
        explain(deployment, "non-null")
        adapter["columns"][0].update(nullable=False, column='physical"id')
        renamed = explain(deployment)
        assert '"physical""id"' in renamed["pageIndex"]["keySql"]
        assert '"physical""id"' in renamed["stages"][0]["statement"]
        package(path, suites["nextPage"]["model"])
        explain(deployment, "allowPartitionDriver")
        adapter["allowPartitionDriver"] = True
        assert explain(deployment)["pageIndex"]["keys"] == [keys[0], *keys[-2:]]
        package(path, suites["tiedPage"]["model"])
        explain(deployment, "uniqueWithinPartition")
        package(path, suites["pagedGroups"]["model"])
        explain(deployment, "ASCII")
        oversized = json.loads(suites["fulfillment/reservation-page"]["model"])
        oversized["plan"]["page"][1]["limit"] = 1001
        package(path, json.dumps(oversized))
        explain(deployment, "1000 rows")


def check(runtime, path, suites, package, postgres=False):
    database = json.loads((EXAMPLES / "postgres.json").read_text())
    split = json.loads((EXAMPLES / "split.json").read_text())
    config = path.with_suffix(".json")
    reports = {}

    def explain(binding=None, reason=None):
        cmd = [runtime, "explain", path]
        if binding is not None:
            config.write_text(json.dumps(binding))
            cmd.append(config)
        p = subprocess.run(cmd, text=True, capture_output=True, timeout=15)
        assert (p.returncode != 0) == bool(reason), (p, reason)
        report = json.loads(p.stdout)
        assert report["source"] and report["physical"] != report["logical"]
        evidence = {k: v for k, v in report.items() if k != "physical"}
        canonical = json.dumps(evidence, sort_keys=True, ensure_ascii=False, separators=(",", ":"))
        assert hashlib.sha256(canonical.encode()).hexdigest() == report["physical"]
        reports[report["physical"]] = report
        if reason:
            assert all(r["node"].startswith("root") and r["code"] for r in report["rejected"])
            assert report["location"] == "unavailable" and not report["stages"]
            assert any(reason in r["reason"] for r in report["rejected"]), (report, reason)
        return report

    # A database index alone cannot prove the unique order and error semantics.
    package(path, suites["nextPage"]["model"])
    demand = explain()["requirements"][-1]
    assert demand["op"] == "orderedPage" and demand["keyset"] and demand["limit"] == 2
    for target in (database, json.loads((EXAMPLES / "sqlite.json").read_text()), split):
        report = explain(target, "ordered pages")
        assert report["rejected"][0]["code"] == "pagination"

    check_pages(path, suites, package, explain)

    # The complete fulfillment query is one database stage across all parents.
    package(path, suites["fulfillment/order-coverage"]["model"])
    demands = explain()["requirements"]
    assert any("exactSumI64" in n.get("requires", []) for n in demands)
    assert any(n["op"] == "collect" for n in demands)
    coverage = explain(database)
    assert coverage["location"] == "database" and len(coverage["stages"]) == 1

    subprocess.run(["cohesive", "query", "Examples/ReservationAvailability.lean", path],
                   check=True, capture_output=True, timeout=120)
    cases = suites["historical"]["cases"]
    memory, sql, mixed = explain(), explain(database), explain(split)
    assert [x["location"] for x in [memory, sql, mixed]] == ["memory", "database", "mixed"]
    # v4 pins from the pre-generation runtime at 6f832b92. Changing these
    # affects existing approvals and durable histories for this exact artifact.
    sqlite_plan = explain(json.loads((EXAMPLES / "sqlite.json").read_text()))
    assert [x["physical"] for x in [memory, sql, sqlite_plan, mixed]] == [
        "1ab1884b596d5758bf3f47c3ae6021fb16da39b5e67e8e2aa8aee06ac6dd7022",
        "5ae57097c588bf1bc8f89f56dfd2e5447d477178d30696404551626b31c5fd65",
        "7ab0bd07f0c8fc72975e4f4b3c3c35bdf74bb21e6498879d060fe0f6e1a1c6a4",
        "df11e9af840c42b01d7057881a16a1eff35deb49b8583d183422859a520d6a84",
    ]
    assert memory["logical"] == sql["logical"] == mixed["logical"] == json.loads(path.read_text())["sha256"]
    assert [n["stage"] for n in mixed["requirements"]] == [0, 0, 3, 4]
    assert all(n["decision"] == "constrained" for n in sql["requirements"])
    assert mixed["methods"]["example/inventory"] == ["partitionBatch"]
    assert sql == explain(database | {"bindings": database["bindings"][::-1]})
    permuted = copy.deepcopy(database)
    permuted["bindings"][0]["adapter"]["columns"].reverse()
    permuted["bindings"][0]["guarantees"].reverse()
    permuted["bindings"][0]["adapter"]["allowPartitionDriver"] = False
    permuted["bindings"][0]["transfer"] = []
    assert sql == explain(permuted)
    assert mixed["stages"][1]["fields"] == ["id", "sku", "quantity", "released"]
    assert mixed["stages"][3]["fields"] == ["sku", "available"]
    assert "execution domain" in mixed["rejected"][0]["reason"]
    assert sql["stages"][0]["parameters"] == ["partition", {"argument": "id"}]
    assert "west" not in json.dumps(mixed)
    assert explain(database | {"policy": split["policy"]})["location"] == "database"
    explain(split | {"policy": "databaseOnly"}, "databaseOnly")
    explain(split | {"consistency": "singleSnapshot"}, "single snapshot")
    explain(database | {"bindings": database["bindings"][:1]}, "unbound source")
    for original, index, patch, reason in [
        (split, 1, {"domain": "orders"}, "independent execution domains"),
        (database, 1, {"domain": "another"}, "execution domain"),
        (database, 0, {"schema": "changed"}, "stale source schema"),
        (database, 1, {"relation": "é" * 32}, "identifier"),
        (split, 0, {"transfer": ["id", "sku"]}, "transfer denied"),
        (split, 1, {"transfer": ["available"]}, "transfer denied"),
        (split, 0, {"indexes": [["orderId", "partition"]]}, "scoped index"),
    ]:
        changed = copy.deepcopy(original)
        changed["bindings"][index].update(patch)
        explain(changed, reason)
    for g in database["bindings"][0]["guarantees"]:
        changed = copy.deepcopy(database)
        changed["bindings"][0]["guarantees"].remove(g)
        explain(changed, g)

    # Exact failures remain attached to the logical occurrence, including
    # fields used only in the predicate, and the presence/ordering witness.
    for edit, code, reason in [
        (lambda a: a["ordinal"].update(nullable=True), "orderEvidence", "non-null"),
        (lambda a: a["ordinal"].update(uniqueWithinPartition=False), "orderEvidence", "unique"),
        (lambda a: a["columns"].pop(2), "missingColumn", "orderId"),
        (lambda a: a["columns"][3].update(nullable=True), "columnContract", "sku"),
        (lambda a: a["columns"][4].update(encoding="text"), "columnContract", "quantity"),
        (lambda a: a["columns"][5].update(encoding="zeroOne"), "columnContract", "released"),
        (lambda a: a["columns"][0].update(column="__ordinal"), "columnCollision", "ambiguous"),
        (lambda a: a["columns"].append(a["columns"][1]), "columnCollision", "ambiguous"),
    ]:
        changed = copy.deepcopy(database)
        edit(changed["bindings"][0]["adapter"])
        rejection = explain(changed, reason)["rejected"][0]
        assert (rejection["code"], rejection["node"]) == (code, "root.left.input"), rejection
    exact = copy.deepcopy(database)
    exact["bindings"][0]["relation"] = "é" * 31 + "x"
    assert explain(exact)["location"] == "database"

    def simulate(binding, case, error=None, pin=None):
        plan = explain(binding)
        p = subprocess.run([runtime, "simulate", path, config, pin or plan["physical"], case["partition"]],
                           text=True, input=json.dumps(case["request"]) + "\n",
                           timeout=15, capture_output=True)
        if error:
            assert p.returncode and error in p.stderr and not p.stdout, p
            return
        assert p.returncode == 0, p.stderr
        result = json.loads(p.stdout)
        assert result["physical"] == plan["physical"]
        assert json.dumps(result["result"], sort_keys=True) == json.dumps(case["expected"], sort_keys=True)
        return result["fixture"]

    observations = [simulate(split, case) for case in cases]
    # X repeats in the driver and twice on the right. Y is absent in west.
    first = observations[0]
    assert (first["distinctKeys"], first["rows"], first["roundTrips"],
            first["fanOut"], first["outputRows"]) == (2, 6, 2, 2, 7), first
    for seen, case in zip(observations, cases):
        if not case["expected"]["rows"]:
            assert seen["distinctKeys"] == 0 and seen["roundTrips"] == 1

    def limited(**limits):
        return split | {"policy": {"boundedMixed": split["policy"]["boundedMixed"] | limits}}

    assert simulate(limited(batchSize=1), cases[0])["roundTrips"] == 3
    assert simulate(limited(bytes=first["bytes"]), cases[0]) == first
    for cap, reason in [({"rows": 5}, "row limit"), ({"bytes": first["bytes"] - 1}, "byte limit"),
                        ({"batchSize": 1, "roundTrips": 2}, "round trip limit"),
                        ({"fanOut": 1}, "fan out limit"), ({"outputRows": 6}, "output row limit")]:
        simulate(limited(**cap), cases[0], reason)
    explain(limited(batchSize=0), "positive limits")
    simulate(limited(rows=10), cases[0] | {"request": None}, "stale physical", mixed["physical"])
    explain(limited(batchSize=101), "reader capacity")
    assert mixed["stages"][0]["statement"].endswith(" LIMIT 1001")
    large = copy.deepcopy(cases[0])
    large["request"]["rows"]["example/reservation"][0]["sku"] = "界" * 86
    simulate(split, large, "key byte limit")
    changed = copy.deepcopy(split)
    changed["bindings"][1]["adapter"]["maxKeyBytes"] = 255
    simulate(changed, cases[0], "stale physical", mixed["physical"])

    # The same plan and policy can select a different SQL implementation.
    sqlite = copy.deepcopy(database)
    for b in sqlite["bindings"]:
        b["adapter"].update(profile="sqliteOrderedV1", namespace="main")
    sqlite["bindings"][0]["adapter"]["columns"][-1]["encoding"] = "zeroOne"
    sqlite["bindings"][0]["adapter"]["columns"][2]["column"] = 'order "key"'
    sqlite["bindings"][1]["adapter"]["ordinal"]["column"] = "seq"
    other = explain(sqlite)
    assert other["logical"] == sql["logical"] and other["physical"] != sql["physical"]
    assert other["stages"][0]["parameters"] == sql["stages"][0]["parameters"]
    crossed = copy.deepcopy(database)
    crossed["bindings"][1] = sqlite["bindings"][1]
    explain(crossed, "execution domain")
    collision = copy.deepcopy(sqlite)
    collision["bindings"][0]["adapter"]["columns"][0]["column"] = "SKU"
    explain(collision, "ambiguous mapping")
    sqlite_split = copy.deepcopy(split)
    sqlite_split["bindings"][0]["adapter"] = sqlite["bindings"][0]["adapter"]
    driver = explain(sqlite_split)
    assert simulate(sqlite_split, cases[0]) == first
    # Demand-scoped evidence. The ID query must need neither inventory
    # nor a proof for an integer or Boolean column it never observes.
    def narrow(binding):
        driver = copy.deepcopy(binding["bindings"][0])
        driver["adapter"]["columns"] = driver["adapter"]["columns"][:3]
        driver["guarantees"].remove("exactI64")
        return binding | {"bindings": [driver]}

    renamed = copy.deepcopy(database)
    renamed["bindings"][1]["adapter"]["columns"][-1]["column"] = 'qty."left"'
    renamed["bindings"][1]["adapter"]["ordinal"]["column"] = "seq"
    pg_join = explain(renamed)["stages"][0]["statement"]
    package(path, suites["reservationIds"]["model"])
    ids_cases = suites["reservationIds"]["cases"]
    assert len(cases) == len(ids_cases)
    for case, ids in zip(cases, ids_cases):
        assert all(case[k] == ids[k] for k in ("partition", "request"))
        case["ids"] = ids["expected"]["rows"]
    check_sqlite(other["stages"][0]["statement"], driver["stages"][0]["statement"],
                 explain(narrow(sqlite))["stages"][0]["statement"], cases)
    if postgres:
        check_postgres(pg_join, mixed["stages"][0]["statement"],
                       explain(narrow(database))["stages"][0]["statement"], cases)
    # Exercise both directions against actual planner output, including
    # correlated SQL, unavailable deployments and all six stage variants.
    evidence_file = path.with_suffix(".reports.json")
    evidence_file.write_text(json.dumps(list(reports.values())))
    subprocess.run(["lake", "build", "Cohesive.Portable.PlacementWire"], check=True, timeout=120)
    subprocess.run(["lake", "env", "lean", "--run", "Tests/PlacementCodecs.lean", evidence_file],
                   check=True, timeout=120)
    print(f"{len(reports)} physical manifests round-tripped through Lean.")
    print("Placement, transfer, pinning and mixed Lean comparisons passed.")


def check_sqlite(statement, driver, ids, cases):
    """Exercise the shared renderer with SQLite's own Boolean and text domains."""
    db = sqlite3.connect(":memory:")
    db.executescript('''
        CREATE TABLE reservations (id TEXT, partition TEXT, "order ""key""" TEXT, sku TEXT,
          quantity INTEGER, released INTEGER CHECK(released IN (0,1)), __ordinal INTEGER NOT NULL);
        CREATE TABLE inventory (sku TEXT, partition TEXT, available INTEGER, seq INTEGER NOT NULL);
        CREATE INDEX by_order ON reservations (partition, "order ""key""");
        CREATE INDEX by_sku ON inventory (partition, sku);
    ''')
    for case in cases:
        req, part = case["request"], case["partition"]
        db.executescript("DELETE FROM reservations; DELETE FROM inventory;")
        rows = req["rows"]["example/reservation"]
        db.executemany("INSERT INTO reservations VALUES (?,?,?,?,?,?,?)", [
            (r["id"], r["partition"], r["orderId"], r["sku"], r["quantity"], r["released"], i)
            for i, r in enumerate(rows)])
        db.executemany("INSERT INTO inventory VALUES (?,?,?,?)", [
            (r["sku"], r["partition"], r["available"], i)
            for i, r in enumerate(req["rows"]["example/inventory"])])
        params = (part, req["args"]["id"])
        actual = [json.loads(line) for line, in db.execute(statement, params)]
        assert json.dumps(actual, sort_keys=True) == json.dumps(case["expected"]["rows"], sort_keys=True)
        assert [json.loads(line) for line, in db.execute(ids, params)] == case["ids"]
        assert list(db.execute(driver, params)) == [
            (r["id"], r["sku"], r["quantity"], int(r["released"]))
            for r in rows if r["partition"] == part and r["orderId"] == params[1]]
    db.close()
    print("SQLite ordered join and projected driver matched.")


def literal(value):
    if isinstance(value, str):
        return "'" + value.replace("'", "''") + "'"
    return json.dumps(value)


def check_postgres(statement, driver, ids, cases):
    """Run both generated statements in a disposable PostgreSQL 16 instance.
    Only synthetic fixture values are used for the test SQL literals."""
    sql = ['''
        CREATE TABLE reservations (id text, partition text, "orderId" text, sku text,
          quantity bigint, released boolean, __ordinal bigint NOT NULL);
        CREATE TABLE inventory (sku text, partition text, "qty.""left""" bigint, seq bigint NOT NULL);
        CREATE INDEX ON reservations (partition COLLATE "C", "orderId" COLLATE "C");
        CREATE INDEX ON inventory (partition COLLATE "C", sku COLLATE "C");
    ''', f"PREPARE whole(text,text) AS {statement};", f"PREPARE driver(text,text) AS {driver};",
        f"PREPARE ids(text,text) AS {ids};"]
    expected = []
    for case in cases:
        req, part = case["request"], case["partition"]
        sql.append("TRUNCATE reservations, inventory;")
        for table, entity, fields in [
            ("reservations", "reservation", ["id", "partition", "orderId", "sku", "quantity", "released"]),
            ("inventory", "inventory", ["sku", "partition", "available"]),
        ]:
            for i, row in enumerate(req["rows"]["example/" + entity]):
                values = ",".join(literal(row[k]) for k in fields)
                sql.append(f"INSERT INTO {table} VALUES ({values},{i});")
        args = f"({literal(part)}, {literal(req['args']['id'])})"
        sql.append(f"EXECUTE whole{args};")
        expected.extend(case["expected"]["rows"])
        sql.append(f"EXECUTE ids{args};")
        expected.extend(case["ids"])
        sql.append(f"EXECUTE driver{args};")
        expected.extend("|".join([r["id"], r["sku"], str(r["quantity"]), "t" if r["released"] else "f"])
                        for r in req["rows"]["example/reservation"]
                        if r["partition"] == part and r["orderId"] == req["args"]["id"])
        sql.append("SELECT 'end';")
        expected.append("end")
    actual = [json.loads(line) if line.startswith("{") else line for line in run_postgres(sql)]
    assert actual == expected, (actual, expected)
    print("PostgreSQL 16 ordered join and projected driver matched.")


def run_postgres(sql):
    """Execute fixture SQL against the same disposable, network-isolated instance profile."""
    command = """set -eu
        initdb -D /tmp/data -A trust >/dev/null
        pg_ctl -D /tmp/data -o "-k /tmp -c listen_addresses=''" -w start >/dev/null
        psql -h /tmp -XAtq -v ON_ERROR_STOP=1 postgres
    """
    p = subprocess.run(["docker", "run", "-i", "--rm", "--pull=never", "--network=none",
                        "--user=postgres", "--entrypoint=sh", "postgres:16-alpine", "-c", command],
                       input="\n".join(sql), text=True, capture_output=True, timeout=60)
    assert p.returncode == 0, p.stderr
    return p.stdout.splitlines()
