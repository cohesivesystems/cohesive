"""Exercise process and import transaction scopes on disposable PostgreSQL."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile

from check import ROOT, qualify, temporary_postgres


def exercise(binaries, tmp):
    def build(name):
        path = tmp / f"{name}.cohesive"
        subprocess.run([binaries / "cohesive", "deployment", f"Examples/{name}.lean", path],
                       cwd=ROOT / "lean", check=True)
        return path

    with temporary_postgres("postgres:17-alpine") as (url, _):
        qualify("live_atomic_process", url, build("Atomic"))

    with temporary_postgres("postgres:17-alpine") as (url, _):
        scoped = build("Scoped")
        qualify("live_lexical_scopes", url, scoped)
        report = json.loads(subprocess.check_output(
            [binaries / "cohesive-runtime", "inspect-infra", scoped], timeout=15,
            env=dict(os.environ, COHESIVE_RESOURCE_primary=url)))
        target = json.loads(scoped.read_bytes())["model"]["program"]["workflows"][0][0]
        assert report["deployment"]["atomicWorkflows"] == [
            [target, "snapshot"], [target, "serializable"]]

    with temporary_postgres("postgres:17-alpine") as (url, _):
        saga = build("Saga")
        qualify("live_durable_saga", url, saga)

    initial = build("BenchmarkDeployment")
    batches = build("Batched")
    delivery = build("Import")

    # Re-hash variations so deployment admission must check the requested
    # policy independently. Route by identity to exercise nonadjacent keys.
    def variant(base, unit=None, isolation="readCommitted", *, by_sku=False, journal=False):
        model = json.loads(base.read_bytes())["model"]
        infra = model["infrastructure"]
        if journal:
            deployment = json.loads(saga.read_bytes())["model"]["infrastructure"]
            for key in ("processes", "admission"):
                infra[key] = deployment[key]
        if unit is not None:
            for mapping in infra["imports"]:
                mapping["scope"] = dict(unit=unit, isolation=isolation)
        if by_sku:
            subject = json.loads(batches.read_bytes())["model"]["infrastructure"]["imports"][0]["subject"]
            infra["placements"] = [dict(subject=subject, components=["identity"], independent=[], resource="primary")]
        raw = json.dumps(model, ensure_ascii=False, separators=(",", ":"))
        digest = hashlib.sha256(raw.encode()).hexdigest()
        path = tmp / digest
        path.write_text('{"sha256":"' + digest + '","model":' + raw + '}')
        return path

    with temporary_postgres("postgres:17-alpine") as (url, _):
        qualify("live_durable_blocks", url, variant(scoped, journal=True))

    host = binaries / "cohesive-runtime"
    seed = dict(orders=[], reservations=[], inventory=[dict(sku=k, available=10) for k in "AB"])

    def run(plan, doc, error=None, command="import"):
        path = tmp / "input.json"
        path.write_text(json.dumps(doc))
        result = subprocess.run([host, command, plan, path], timeout=20, capture_output=True,
                                env=dict(os.environ, COHESIVE_SETUP="1", COHESIVE_RESOURCE_primary=url))
        assert (result.returncode != 0) == (error is not None), result.stderr
        if error:
            assert error in result.stderr, result.stderr

    def line(n, quantity, sku="A"):
        return dict(id=str(n), orderId="O", sku=sku, quantity=quantity)

    def stock():
        return sql("SELECT body->>'available' FROM cohesive.entities WHERE key IN ('A','B') ORDER BY key")

    with temporary_postgres("postgres:17-alpine") as (url, sql):
        run(variant(initial, "row"), seed, b"seed cannot", "seed")
        run(initial, seed, command="seed")
        run(variant(batches, {"batch": 0}), dict(lines=[]), b"invalid import batch")
        sql("ALTER TABLE cohesive.receipts ADD CONSTRAINT isolated "
            "CHECK (current_setting('transaction_isolation')='repeatable read')")
        # Invalid input is caught even in a later group before the first commit.
        doc = dict(lines=[line(1, 1), line(2, 2), line(3, 1), line(4, 99), line(5, 1)])
        run(batches, dict(lines=doc["lines"] + [line(6, 2**31)]), b"quantity.range")
        assert stock() == "10\n10"
        run(batches, doc, b"1 earlier committed")
        assert stock() == "7\n10"
        assert sql("SELECT count(*) FROM cohesive.receipts") == "2"
        doc["lines"][3] = line(4, 1)
        run(batches, doc)
        assert stock() == "4\n10"
        assert sql("SELECT count(*) FROM cohesive.receipts") == "5"
        sql("ALTER TABLE cohesive.receipts DROP CONSTRAINT isolated")
        run(variant(batches, "row"), dict(lines=[line(6, 1), line(7, 99)]), b"1 earlier committed")
        assert stock() == "3\n10"
        # The replacement commits in its own unit even when a later insert
        # cannot resolve its required order.
        run(variant(delivery, "row"), dict(stock=[dict(sku="A", available=9)], lines=[line(8, 1)]),
            b"unresolved reference")
        assert stock() == "9\n10"
        assert sql("SELECT count(*) FROM cohesive.entities WHERE key='8'") == "0"

    with temporary_postgres("postgres:17-alpine") as (url, sql):
        run(variant(initial, by_sku=True), seed, command="seed")
        plan = variant(batches, "partition", "serializable", by_sku=True)
        run(plan, dict(lines=[line(1, 2, "B"), line(2, 1), line(3, 3, "B"), line(4, 99)]),
            b"1 earlier committed")
        assert stock() == "10\n5"
        assert sql("SELECT instance FROM cohesive.receipts ORDER BY instance") == "1\n3"

    print("Atomic workflow, lexical scopes, durable saga, document validation, row, batch and partition scopes passed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT / "rust/target/release")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        exercise(args.bin.resolve(), Path(directory))
