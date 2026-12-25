"""Qualify the bounded migration using rooted.py's disposable PG and MongoDB."""
import json
import os
from pathlib import Path
import subprocess
import tempfile

LEAN = Path(__file__).resolve().parents[2] / "lean"


def exercise(host, url, sql, directory, mongo):
    """Compare against Lean, then independently mutate and inspect the candidate."""
    with tempfile.TemporaryDirectory() as tmp:
        def build(example, count):
            artifact = Path(tmp) / f"{example}.cohesive"
            subprocess.run([host.with_name("cohesive"), "migration", f"Examples/{example}.lean", artifact],
                           cwd=LEAN, check=True, timeout=90)
            lines = subprocess.check_output(["lake", "env", "lean", "-DwarningAsError=true",
                                             f"Tests/{example}.lean"], cwd=LEAN, text=True).splitlines()
            assert len(lines) == count
            return artifact, [json.loads(line) for line in lines]

        def run(*args, error=None, data=None):
            result = subprocess.run([host, "migration", artifact, *args],
                                    env=dict(os.environ, COHESIVE_RESOURCE_sales=url,
                                             COHESIVE_RESOURCE_reports=directory),
                                    input=data, capture_output=True, text=True, timeout=25)
            if error is not None:
                assert result.returncode and error in result.stderr and not result.stdout, result
                return None
            assert not result.returncode, result.stderr
            return json.loads(result.stdout)

        def compare(vectors):
            def keyed(rows):
                return {row["id"]: row for row in rows}

            for snapshot, expected in vectors:
                if expected is None:
                    run("preview", data=json.dumps(snapshot), error="Error")
                    continue
                actual = run("preview", data=json.dumps(snapshot))
                if isinstance(expected, list):
                    assert actual["rows"] == keyed(expected)
                else:
                    assert actual["extents"] == {name: keyed(rows) for name, rows in expected.items()}
            snapshot, _ = vectors[0]
            baseline = run("preview", data=json.dumps(snapshot))
            reversed_input = {name: rows[::-1] for name, rows in snapshot.items()}
            assert run("preview", data=json.dumps(reversed_input)) == baseline
            return baseline

        artifact, vectors = build("Migration", 8)
        baseline = compare(vectors)
        expected = vectors[0][1]
        assert run("explain")["authority"] == "source"

        sql("""
            CREATE TABLE orders(id text PRIMARY KEY, customer text NOT NULL);
            CREATE TABLE customers(id text PRIMARY KEY, region text NOT NULL);
            CREATE TABLE regions(id text PRIMARY KEY, code text NOT NULL);
            INSERT INTO orders VALUES ('18','C'),('17','C');
        """)
        run("start", error="root 17: unresolved required relationship 'customers'")
        sql("INSERT INTO customers VALUES ('C','R')")
        run("start", error="root 17: unresolved required relationship 'regions'")
        assert mongo("db.getCollectionNames().filter(x=>x.startsWith('migration_')).length") == "0"
        sql("INSERT INTO regions VALUES ('R','WEST')")
        start = run("start")
        generation = start["generation"]
        assert start["pin"] == baseline["pin"] and start["completed"] == 1 and not start["verified"]
        run("verify", generation, error="still pending")
        collection = f"db.migration_{generation}"
        # A change outside the projection must still invalidate the source cut.
        sql("INSERT INTO regions VALUES ('unused','SOUTH')")
        run("resume", generation, error="cut or checkpoint changed")
        sql("DELETE FROM regions WHERE id='unused'")
        # Recreate the exact crash window between durable write and checkpoint.
        mongo(collection + '.insertOne({_id:"18",row:{id:"18",regionCode:"WEST"}})')
        done = run("resume", generation)
        assert done == dict(start, completed=2, verified=True)
        assert run("resume", generation) == run("verify", generation) == done
        rows = mongo('JSON.stringify(' + collection + '.find({_id:{$type:"string"}}).sort({_id:1}).toArray().map(x=>x.row))')
        assert json.loads(rows) == expected
        mongo(collection + '.updateOne({_id:"18"},{$set:{"row.regionCode":"SOUTH"}})')
        run("verify", generation, error="candidate mismatch")
        run("resume", generation, error="candidate mismatch")
        mongo(collection + '.deleteOne({_id:"18"})')
        run("verify", generation, error="incomplete candidate")
        mongo(collection + '.insertOne({_id:"19",row:{id:"19",regionCode:"WEST"}})')
        run("verify", generation, error="unexpected candidate")
        # The generation pin and checkpoint must both survive a restart.
        mongo(collection + '.updateOne({_id:0},{$set:{completed:NumberLong("9")}})')
        run("resume", generation, error="cut or checkpoint changed")
        # Root budget failure at the first row beyond the boundary.
        sql("INSERT INTO orders SELECT 'extra-' || n, 'C' FROM generate_series(1,999) n")
        run("start", error="input budget exceeded")
        print("PostgreSQL to MongoDB migration, reference parity, retry and corruption checks passed")

        artifact, vectors = build("OrderSplit", 10)
        baseline = compare(vectors)
        assert baseline["pin"]["documents"] == 4
        explanation = run("explain")
        assert len(explanation["scans"]) == 3
        assert [e["identity"] for e in explanation["extents"]] == ["derive", "preserve"]
        sql("""
            CREATE TABLE legacy_orders(id text PRIMARY KEY, customer text NOT NULL, name text NOT NULL);
            CREATE TABLE legacy_lines(id text NOT NULL, owner text NOT NULL, sequence bigint NOT NULL,
                                      sku text NOT NULL, PRIMARY KEY(owner,id));
            CREATE TABLE legacy_products(sku text PRIMARY KEY, title text NOT NULL);
            INSERT INTO legacy_orders VALUES ('19','17','Ada'),('18','17','Grace'),('17','17','Grace');
            INSERT INTO legacy_lines VALUES ('a','17',2,'A'),('b','17',2,'B'),('c','17',1,'B'),('a','18',1,'A');
            INSERT INTO legacy_products VALUES ('A','Atlas');
        """)
        generations = "db.getCollectionNames().filter(x=>x.startsWith('migration_')).length"
        before = mongo(generations)
        run("start", error="conflicting identity 17")
        sql("UPDATE legacy_orders SET name='Grace'")
        run("start", error="unresolved required relationship")
        sql("INSERT INTO legacy_products VALUES ('B','Bolt')")
        sql("INSERT INTO legacy_lines VALUES ('z','20',3,'A')")
        run("start", error="unknown owner")
        assert mongo(generations) == before
        sql("DELETE FROM legacy_lines WHERE owner='20'")
        start = run("start")
        assert start["pin"] == baseline["pin"] and start["completed"] == 1 and not start["verified"]
        generation = start["generation"]
        collection = f"db.migration_{generation}"
        sql("UPDATE legacy_products SET title='Changed' WHERE sku='A'")
        run("resume", generation, error="cut or checkpoint changed")
        sql("UPDATE legacy_products SET title='Atlas' WHERE sku='A'")
        # Replay the first order across the extent boundary after its insert
        # succeeded but the checkpoint still covers only the customer.
        first = {"_id": {"extent": "sales/orders", "key": "17"},
                 "row": baseline["extents"]["sales/orders"]["17"]}
        mongo(collection + ".insertOne(" + json.dumps(first) + ")")
        done = run("resume", generation)
        assert done == dict(start, completed=4, verified=True) == run("verify", generation)
        docs = json.loads(mongo("JSON.stringify(" + collection + '.find({_id:{$type:"object"}}).toArray())'))
        assert len(docs) == 4
        for doc in docs:
            key = doc["_id"]
            assert doc["row"] == baseline["extents"][key["extent"]][key["key"]]
        mongo(collection + '.updateOne({"_id.extent":"sales/orders","_id.key":"17"},'
              '{$set:{"row.lines.0.title":"Changed"}})')
        run("verify", generation, error="candidate mismatch")
        print("Split, shared scans, child joins, all-extent preflight and recovery checks passed")
