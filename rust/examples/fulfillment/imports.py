"""Exercise declared insert and upsert batches against an installed PostgreSQL store."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import subprocess
import tempfile

from check import ROOT, temporary_postgres


def exercise(binaries, tmp, url, sql):
    def compile_plan(entry):
        artifact = tmp / f"{entry}.cohesive"
        subprocess.run([binaries / "cohesive", "deployment", f"Examples/{entry}.lean", artifact],
                       cwd=ROOT / "lean", check=True)
        return artifact

    initial = compile_plan("BenchmarkDeployment")
    delivery = compile_plan("Import")
    env = dict(os.environ, COHESIVE_RESOURCE_primary=url, COHESIVE_SETUP="1")
    host = binaries / "cohesive-runtime"

    def run(command, plan, data, reason=None, setup=True):
        file = tmp / "document.json"
        file.write_text(json.dumps(data))
        result = subprocess.run([host, command, plan, file], timeout=15, capture_output=True,
                                env=env if setup else dict(env, COHESIVE_SETUP="0"))
        assert (result.returncode != 0) == (reason is not None), result.stderr
        if reason:
            assert reason in result.stderr, result.stderr
        assert url.encode() not in result.stderr

    def state():
        return sql("SELECT root,key,route,body,version,ordinal FROM cohesive.entities ORDER BY ordinal")

    stock = dict(sku="A", available=5)
    seed = dict(orders=[dict(id="O", status="Draft")], inventory=[stock], reservations=[])
    line = dict(id="R", orderId="O", sku="A", quantity=1)
    doc = dict(stock=[dict(stock, available=7), dict(sku="B", available=4)],
               lines=[line, dict(line, id="S", sku="B")])
    run("import", initial, seed, b"requires insert or upsert")
    run("seed", delivery, doc, b"requires fresh-store")
    run("import", delivery, doc, b"COHESIVE_SETUP", setup=False)
    run("import", delivery, doc, b"PostgreSQL")
    assert sql("SELECT to_regnamespace('cohesive') IS NULL") == "t"
    run("seed", initial, seed)
    ordinal = sql("SELECT ordinal FROM cohesive.entities WHERE key='A'")
    before = state()
    for bad, reason in [
        (dict(doc, lines=[dict(line, orderId="absent")]), b"lines[0].orderId: unresolved reference"),
        (dict(doc, stock=[stock, stock]), b"duplicate identity"),
        (dict(doc, lines=[dict(line, quantity=0)]), b"invalid stored"),
        (dict(doc, stock=[dict(stock, partition="other")]), b"unexpected field"),
    ]:
        run("import", delivery, bad, reason)
        assert state() == before

    # Existing order, newly created stock and replaced stock all resolve.
    run("import", delivery, doc)
    assert sql("SELECT key,version FROM cohesive.entities ORDER BY ordinal") == "O|1\nA|2\nB|1\nR|1\nS|1"
    assert sql("SELECT ordinal FROM cohesive.entities WHERE key='A'") == ordinal
    assert sql("SELECT body->>'available' FROM cohesive.entities WHERE key='A'") == "7"
    assert sql("SELECT body->>'released',body->>'partition' FROM cohesive.entities WHERE key='S'") == "false|local"
    after = state()
    run("import", delivery, dict(doc, lines=[]))
    assert state() == after  # identical upserts do not advance versions
    # A late insert conflict rolls back both an earlier replacement and a new line.
    run("import", delivery, dict(stock=[stock], lines=[dict(line, id="T"), line]),
        b"insert identity already exists")
    assert state() == after
    sql("UPDATE cohesive.deployment SET pin=pin || '{\"partition\":\"elsewhere\"}'::jsonb")
    run("import", delivery, dict(stock=[stock], lines=[]), b"mismatch")
    assert state() == after
    sql("UPDATE cohesive.deployment SET pin=pin || '{\"partition\":\"local\"}'::jsonb")

    # Two writers compete for one new identity. Only the winning stock count may commit.
    def compete(count):
        path = tmp / f"{count}.json"
        path.write_text(json.dumps(dict(stock=[dict(stock, available=count)], lines=[dict(line, id="T")])))
        result = subprocess.run([host, "import", delivery, path], env=env, timeout=15, capture_output=True)
        if result.returncode:
            assert b"insert identity already exists" in result.stderr, result.stderr
            return None
        return count

    with ThreadPoolExecutor(max_workers=2) as pool:
        winner, = [n for n in pool.map(compete, [8, 9]) if n is not None]
    assert sql("SELECT version,body->>'available' FROM cohesive.entities WHERE key='A'") == f"3|{winner}"
    assert sql("SELECT count(*) FROM cohesive.receipts") == "0"
    assert sql("SELECT count(*) FROM cohesive.invocations") == "0"
    print("Installed-store imports, rollback, pin verification and competing writers passed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT / "rust/target/release")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory, temporary_postgres("postgres:17-alpine") as (url, sql):
        exercise(args.bin.resolve(), Path(directory), url, sql)
