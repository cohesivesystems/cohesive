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
        artifact = Path(tmp) / "summary.cohesive"
        subprocess.run([host.with_name("cohesive"), "migration", "Examples/Migration.lean", artifact],
                       cwd=LEAN, check=True, timeout=90)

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

        vectors = subprocess.check_output(["lake", "env", "lean", "-DwarningAsError=true",
                                          "Tests/Migration.lean"], cwd=LEAN, text=True).splitlines()
        assert len(vectors) == 8
        for line in vectors:
            snapshot, expected = json.loads(line)
            if expected is None:
                run("preview", data=json.dumps(snapshot), error="Error")
            else:
                preview = run("preview", data=json.dumps(snapshot))
                assert preview["rows"] == {row["id"]: row for row in expected}
        snapshot, expected = json.loads(vectors[0])
        baseline = run("preview", data=json.dumps(snapshot))
        snapshot["orders"].reverse()
        assert run("preview", data=json.dumps(snapshot)) == baseline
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
