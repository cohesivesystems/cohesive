"""Compare one Lean mapping over caller snapshots and independently updated SQLite files."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]


def exercise(host, tmp):
    """Check physical boundaries, exact selection, admission and joint transfer limits."""
    raw = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Rooted.lean", "sqlite"],
        cwd=ROOT / "lean").strip()

    def package(model):
        """Recompute the digest so forged bindings actually reach admission."""
        digest = hashlib.sha256(model).hexdigest()
        path = tmp / digest
        path.write_bytes(b'{"sha256":"' + digest.encode() + b'","model":' + model + b'}')
        return path

    plan = package(raw)
    ops, directory = tmp / "ops.sqlite", tmp / "directory.sqlite"
    resources = dict(os.environ, COHESIVE_RESOURCE_ops=str(ops), COHESIVE_RESOURCE_directory=str(directory))
    with sqlite3.connect(ops) as db:
        db.executescript("""
            CREATE TABLE roots(id TEXT, link_id TEXT, ordinal INTEGER);
            CREATE TABLE children(id TEXT, fk TEXT, n INTEGER);
            INSERT INTO roots VALUES ('a','X',3), ('b',NULL,2), ('z','X',1);
            INSERT INTO children VALUES ('s','a',1);
        """)
    with sqlite3.connect(directory) as db:
        db.executescript("""
            CREATE TABLE links(id TEXT, value TEXT COLLATE NOCASE);
            INSERT INTO links VALUES ('X','West');
        """)
    explanation = json.loads(subprocess.check_output([host, "mapping-explain", plan]))
    assert [(s["domain"], s["inputs"]) for s in explanation["statements"]] == [
        ("ops", ["roots", "children"]), ("directory", ["links"])]
    assert str(tmp) not in json.dumps(explanation)
    snapshot = dict(roots=[dict(id="z", ref="X"), dict(id="b", ref=None), dict(id="a", ref="X")],
                    links=[dict(id="X", value="West")], children=[dict(id="s", fk="a", n=1)])
    requests = [{}, {"wanted": None}, {"wanted": ""}, {"wanted": "west"},
                {"wanted": "West"}, {"wanted": "West' OR 1=1 --"}]

    def run(mode, rows):
        """Send successive requests to the same prepared service."""
        body = "".join(json.dumps(row) + "\n" for row in rows)
        output = subprocess.check_output([host, mode, plan], input=body, text=True, env=resources, timeout=15)
        return [json.loads(line) for line in output.splitlines()]

    live = run("mapping-live", requests)
    assert live == run("mapping", [snapshot | args for args in requests])
    assert [[row["key"] for row in response["rows"]] for response in live] == [
        ["z", "b", "a"], ["z", "b", "a"], [], [], ["z", "a"], []]
    assert live[4]["rows"][1]["items"] == [{"item": "s"}]

    def reject(reason, *, value=None, artifact=plan, **overrides):
        """Reject the complete invocation, including after reading a valid first file."""
        request = json.dumps({} if value is None else value) + "\n"
        result = subprocess.run([host, "mapping-live", artifact], input=request, text=True,
                                capture_output=True, timeout=15, env=resources | overrides)
        assert result.returncode and not result.stdout and reason in result.stderr, result

    reject("unexpected mapping argument", value={"roots": []})
    reject("expected nullable text", value={"wanted": 1})
    reject("row limit", COHESIVE_QUERY_MAX_ROWS="4")
    reject("byte limit", COHESIVE_QUERY_MAX_BYTES="1")
    missing = tmp / "absent.db"
    reject("connection failed", COHESIVE_RESOURCE_directory=str(missing))
    assert not missing.exists()
    for path, value, reason in [
        (["sqlite", "consistency"], "singleSnapshot", "single domain"),
        (["sqlite", "tables", 1, "domain"], "", "resource name"),
        (["sqlite", "tables", 0, "rename"], [["ref", "ID"]], "ambiguous"),
        (["sqlite", "tables", 0, "rename"], [["ref", "unknown"]], "statement failed"),
        (["lookups", 0, "whereEq"], ["roots", "value"], "duplicate"),
        (["lookups", 0, "whereEq"], ["wanted", "absent"], "absent"),
    ]:
        model = json.loads(raw)
        at = model
        for part in path[:-1]:
            at = at[part]
        at[path[-1]] = value
        reject(reason, artifact=package(json.dumps(model).encode()))
    with sqlite3.connect(ops) as db:
        db.execute("UPDATE roots SET ordinal=1 WHERE id='a'")
    reject("duplicate mapping root ordinal")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT / "rust/target/release")
    with tempfile.TemporaryDirectory() as folder:
        exercise(parser.parse_args().bin.resolve() / "cohesive-runtime", Path(folder))
    print("Live SQLite mappings agree with snapshots and enforce binding and transfer limits")
