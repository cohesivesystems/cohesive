"""Conformance tests for the planner and its bounded fixture transport."""
import copy
import json
from pathlib import Path
import subprocess

EXAMPLES = Path("Examples/Placement")


def check(runtime, path, suites, postgres=False):
    database = json.loads((EXAMPLES / "postgres.json").read_text())
    split = json.loads((EXAMPLES / "split.json").read_text())
    config = path.with_suffix(".json")

    def explain(binding=None, reason=None):
        cmd = [runtime, "explain", path]
        if binding is not None:
            config.write_text(json.dumps(binding))
            cmd.append(config)
        p = subprocess.run(cmd, text=True, capture_output=True, timeout=15)
        assert (p.returncode != 0) == bool(reason), (p, reason)
        report = json.loads(p.stdout)
        assert report["source"] and report["physical"] != report["logical"]
        if reason:
            assert report["location"] == "unavailable" and not report["stages"]
            assert any(reason in r["reason"] for r in report["rejected"]), (report, reason)
        return report

    # Full aggregate and correlated plans remain eligible in memory. A
    # database policy cannot accidentally execute a per-parent remote loop.
    demands = explain()["requirements"]
    assert any("exactSumI64" in n.get("requires", []) for n in demands)
    assert any(n["op"] == "collect" for n in demands)
    explain(database, "correlated")

    subprocess.run(["cohesive", "query", "Examples/ReservationAvailability.lean", path],
                   check=True, capture_output=True, timeout=120)
    cases = suites["historical"]["cases"]
    memory, sql, mixed = explain(), explain(database), explain(split)
    assert [x["location"] for x in [memory, sql, mixed]] == ["memory", "database", "mixed"]
    assert len({x["physical"] for x in [memory, sql, mixed]}) == 3
    assert memory["logical"] == sql["logical"] == mixed["logical"] == json.loads(path.read_text())["sha256"]
    assert [n["stage"] for n in mixed["requirements"]] == [0, 0, 3, 4]
    assert all(n["decision"] == "constrained" for n in sql["requirements"])
    assert mixed["profiles"]["partitionBatchV1"]["methods"] == ["partitionBatch"]
    assert sql == explain(database | {"bindings": database["bindings"][::-1]})
    assert mixed["stages"][1]["fields"] == ["id", "sku", "quantity", "released"]
    assert mixed["stages"][3]["fields"] == ["sku", "available"]
    assert "execution domain" in mixed["rejected"][0]["reason"]
    assert sql["stages"][0]["parameters"] == ["$partition", "id"]
    assert "west" not in json.dumps(mixed)
    assert explain(database | {"policy": split["policy"]})["location"] == "database"
    explain(split | {"policy": "databaseOnly"}, "databaseOnly")
    explain(split | {"consistency": "singleSnapshot"}, "single snapshot")
    explain(database | {"bindings": database["bindings"][:1]}, "unbound source")
    for original, index, patch, reason in [
        (database, 1, {"domain": "another"}, "execution domain"),
        (database, 0, {"schema": "changed"}, "stale source schema"),
        (database, 1, {"relation": "bad.name"}, "identifier"),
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
    if postgres:
        check_postgres(sql["stages"][0]["statement"], mixed["stages"][0]["statement"], cases)
    print("Placement, transfer, pinning and mixed Lean comparisons passed.")


def check_postgres(statement, driver, cases):
    """Run both generated statements in a disposable PostgreSQL 16 instance.
    Only synthetic fixture values are used for the test SQL literals."""
    def literal(value):
        if isinstance(value, str):
            return "'" + value.replace("'", "''") + "'"
        return json.dumps(value)

    sql = ['''
        CREATE TABLE reservations (id text, partition text, "orderId" text, sku text,
          quantity bigint, released boolean, __ordinal bigint NOT NULL);
        CREATE TABLE inventory (sku text, partition text, available bigint, __ordinal bigint NOT NULL);
        CREATE INDEX ON reservations (partition COLLATE "C", "orderId" COLLATE "C");
        CREATE INDEX ON inventory (partition COLLATE "C", sku COLLATE "C");
    ''', f"PREPARE whole(text,text) AS {statement};", f"PREPARE driver(text,text) AS {driver};"]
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
        sql.append(f"EXECUTE driver{args};")
        expected.extend("|".join([r["id"], r["sku"], str(r["quantity"]), "t" if r["released"] else "f"])
                        for r in req["rows"]["example/reservation"]
                        if r["partition"] == part and r["orderId"] == req["args"]["id"])
        sql.append("SELECT 'end';")
        expected.append("end")
    command = """set -eu
        initdb -D /tmp/data -A trust >/dev/null
        pg_ctl -D /tmp/data -o "-k /tmp -c listen_addresses=''" -w start >/dev/null
        psql -h /tmp -XAtq -v ON_ERROR_STOP=1 postgres
    """
    p = subprocess.run(["docker", "run", "-i", "--rm", "--pull=never", "--network=none",
                        "--user=postgres", "--entrypoint=sh", "postgres:16-alpine", "-c", command],
                       input="\n".join(sql), text=True, capture_output=True, timeout=60)
    assert p.returncode == 0, p.stderr
    actual = [json.loads(line) if line.startswith("{") else line for line in p.stdout.splitlines()]
    assert actual == expected, (actual, expected)
    print("PostgreSQL 16 ordered join and projected driver matched.")
