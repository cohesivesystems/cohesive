"""Compare one Lean mapping over caller snapshots and independently updated SQLite files."""
import argparse
from contextlib import closing, contextmanager
from http.client import HTTPConnection
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]


@contextmanager
def listener(host, plan, resources):
    """Start a fresh pinned listener and reap it on any assertion failure."""
    env = resources | {"COHESIVE_ADDR": "127.0.0.1:0"}
    with subprocess.Popen([host, "mapping-serve", plan], env=env, stderr=subprocess.PIPE, text=True) as server:
        try:
            ready = server.stderr.readline()
            assert ready.startswith("listening http://127.0.0.1:"), ready
            address = ready.split()[1].removeprefix("http://")

            def request(query="", status=200, *, method="GET", path="/results", headers=None):
                """Require revision and cache headers on failures too."""
                with closing(HTTPConnection(address, timeout=5)) as client:
                    client.request(method, path + query, headers=headers or {})
                    response = client.getresponse()
                    assert response.status == status, (query, response.status)
                    assert response.getheader("cache-control") == "no-store"
                    assert response.getheader("x-cohesive-revision") == plan.name
                    if status == 405:
                        assert response.getheader("allow") == "GET"
                    return json.load(response)

            yield request
        finally:
            server.terminate()
            server.wait(timeout=5)


def continuation(host, package, resources, ops):
    """The next page follows the last key, across edits and host lifetimes."""
    def artifact(mode):
        """Compile the independent Lean page declarations."""
        return package(subprocess.check_output(
            ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Rooted.lean", mode],
            cwd=ROOT / "lean").strip())

    with listener(host, artifact("number"), resources) as request:
        assert request("?page=1") == request()
        assert [row["key"] for row in request("?page=2&take=2")] == ["a"]
        for query in ("?page=0", "?page=3&take=2", "?page=2&offset=0", "?page=2&page=2"):
            assert request(query, 400) == {"code": "bad-query"}
    with listener(host, artifact("skip"), resources) as request:
        assert [row["key"] for row in request("?skip=1&wanted=West")] == ["a"]

    plan = artifact("cursor")
    env = resources | {"COHESIVE_CURSOR_KEY": "a4" * 32}
    failure = subprocess.run([host, "mapping-serve", plan], env=resources | {"COHESIVE_CURSOR_KEY": ""},
                             capture_output=True, timeout=5)
    assert failure.returncode and b"COHESIVE_CURSOR_KEY" in failure.stderr
    with listener(host, plan, env) as request:
        first = request("?wanted=West")
        token = first["pageInfo"]["endCursor"]
        assert [r["key"] for r in first["items"]] == ["z"]
        assert first["pageInfo"] == dict(hasNextPage=True, startCursor=token, endCursor=token, limit=1)
        resume = f"?after={token}&wanted=West"
        for query in ("?after=", "?after=x", f"?after={token}", f"?after={token}&wanted=",
                      resume + "&after=x", resume.replace("West", "East"),
                      resume.replace(token, token[:-1] + ("1" if token[-1] == "0" else "0"))):
            assert request(query, 400) == {"code": "bad-cursor"}
        assert request(resume + "&offset=1", 400) == {"code": "bad-query"}
        expected = request(resume + "&take=2")
        assert [r["key"] for r in expected["items"]] == ["a"]
        assert not expected["pageInfo"]["hasNextPage"]
        last = expected["pageInfo"]["endCursor"]
        assert request(f"?wanted=West&after={last}") == dict(
            items=[], pageInfo=dict(hasNextPage=False, startCursor=None, endCursor=None, limit=1))
    with sqlite3.connect(ops) as db:
        db.execute("DELETE FROM roots WHERE id='z'")
        db.execute("INSERT INTO roots VALUES ('before','X',-7)")
        db.execute("INSERT INTO roots VALUES ('earlier','X',0)")
    with listener(host, plan, env) as request:
        assert request(resume + "&take=2") == expected
        negative = request()["pageInfo"]["endCursor"]
        assert request("?after=" + negative)["items"][0]["key"] == "earlier"
        with sqlite3.connect(ops) as db:
            db.execute("UPDATE roots SET link_id='gone' WHERE id='before'")
        assert request(resume, 422)["referenceId"] == "gone"
    with listener(host, plan, env | {"COHESIVE_CURSOR_KEY": "55" * 32}) as request:
        assert request(resume, 400) == {"code": "bad-cursor"}
    model = json.loads(plan.read_bytes())["model"]
    model["page"]["maxSize"] = 3
    with listener(host, package(json.dumps(model).encode()), env) as request:
        assert request(resume, 400) == {"code": "bad-cursor"}
    with sqlite3.connect(ops) as db:
        db.execute("DELETE FROM roots WHERE ordinal < 1")
        db.execute("INSERT INTO roots VALUES ('z','X',1)")


def pages(host, package, resources, ops, directory):
    """Use renamed controls and mapped errors over an actual HTTP listener."""
    raw = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Rooted.lean", "http"],
        cwd=ROOT / "lean").strip()
    plan = package(raw)
    info = json.loads(subprocess.check_output([host, "mapping-explain", plan]))
    assert info["textParameters"] == ["wanted"] and info["page"]["offset"] == "skip"
    for overrides in [
        dict(path="/a//b"), dict(path="/{id}"), dict(path="/../x"), dict(offset="WANTED"),
        dict(pageSize="skip"), dict(maxSize=0), dict(defaultSize=3), dict(maxOffset=2**31),
        dict(invalidQuery=dict(status=200, code="ok")), dict(missingRelation=dict(status=422, code="")),
    ]:
        model = json.loads(raw)
        model["page"].update(overrides)
        bad = package(json.dumps(model).encode())
        result = subprocess.run([host, "mapping-explain", bad], capture_output=True, timeout=5)
        assert result.returncode and not result.stdout, overrides
    with listener(host, plan, resources) as request:
        assert [r["key"] for r in request()] == ["z"]
        assert [r["key"] for r in request("?WANTED=W%65st&Skip=01&take=2")] == ["a"]
        assert request("?wanted") == request("?wanted=west") == request("?skip=2147483647") == []
        for q in ("?skip=", "?skip=+1", "?skip=%2B1", "?skip=2147483648", "?skip=-0",
                  "?wanted=%FF", "?wanted=%", "?wanted=a&%57anted=b", "?take=0&skip=x"):
            assert request(q, 400) == {"code": "bad-query"}
        for q in ("?take=0", "?take=3", "?take=1&TAKE=1", "?wanted=x&wanted=y&take=1.5"):
            assert request(q, 400) == {"code": "bad-count"}
        request(status=405, method="POST")
        request(status=404, path="/results/extra")
        request(status=412, headers={"x-cohesive-revision": "old"})
        with sqlite3.connect(directory) as db:
            db.execute("UPDATE links SET value='Å +&='")
        assert len(request("?wanted=%C3%85+%2B%26%3D&take=2")) == 2
        with sqlite3.connect(ops) as db:
            db.execute("UPDATE roots SET link_id='gone' WHERE id='a'")
        # The last root invalidates an already full page.
        assert request(status=422) == {"code": "missing", "relationship": "link", "referenceId": "gone"}
        with sqlite3.connect(directory) as db:
            db.execute("DROP TABLE links")
        assert request("?take=0", 400) == {"code": "bad-count"}
        assert request(status=503)["code"] == "queryUnavailable"


def edits(host, package, tmp):
    """Check the exact update boundary independently through Python SQLite."""
    raw = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Rooted.lean", "update"],
        cwd=ROOT / "lean").strip()
    plan = package(raw)
    info = json.loads(subprocess.check_output([host, "mapping-update-explain", plan]))
    assert info["columns"] == ["id", "the note", "rank", "active"]
    path = tmp / "write.db"
    env = dict(os.environ, COHESIVE_RESOURCE_ops=str(path))
    row = dict(id="Z", ref="  Gate '4' — ?1  ", rank=-7, active=True)

    def invoke(*records, reject=False, artifact=plan, mode="mapping-update"):
        """Use one process for a series of separately committed edits."""
        body = "".join((r if isinstance(r, str) else json.dumps(r)) + "\n" for r in records)
        result = subprocess.run([host, mode, artifact], input=body, text=True, env=env,
                                capture_output=True, timeout=10)
        if reject:
            assert result.returncode and not result.stdout, result
        else:
            assert result.returncode == 0, result
            return [json.loads(line) for line in result.stdout.splitlines()]

    invoke(row, reject=True)
    assert not path.exists()
    with closing(sqlite3.connect(path, isolation_level=None)) as db:
        db.executescript("""
            CREATE TABLE roots(id TEXT PRIMARY KEY COLLATE NOCASE, "the note" TEXT,
                               rank INTEGER CHECK(rank < 10), active INTEGER, untouched TEXT);
            INSERT INTO roots VALUES ('Z','prior',1,0,'stay'), ('B','other',2,1,'keep');
        """)
        def stored():
            return db.execute("SELECT * FROM roots ORDER BY id").fetchall()

        before = stored()
        assert invoke(row, row, row | dict(id="z"), row | dict(id="' OR 1=1 --")) == [True, True, False, False]
        assert stored() == [before[0], ("Z", row["ref"], -7, 1, "stay")]
        for note in [None, ""]:
            assert invoke(row | dict(ref=note)) == [True]
            assert stored()[-1][1] == note
        after = stored()
        for invalid in [row | dict(id=None), row | dict(rank=10), row | dict(active=1),
                        row | dict(extra=1), dict(id="Z", rank=1, active=True),
                        '{"id":"Z","id":"B","ref":null,"rank":1,"active":true}']:
            invoke(invalid, reject=True)
        invoke(row, mode="mapping-live", reject=True)
        for binding in [dict(rename=[["note", "ID"]]), dict(ordinal="rank"), dict(input="wrong")]:
            model = json.loads(raw)
            model["sqlite"].update(binding)
            invoke(row, artifact=package(json.dumps(model).encode()), mode="mapping-update-explain", reject=True)
        assert stored() == after
        db.execute("CREATE TRIGGER skip BEFORE UPDATE ON roots BEGIN SELECT RAISE(IGNORE); END")
        invoke(row, reject=True)
        db.execute("ALTER TABLE roots RENAME TO prior")
        db.execute("CREATE TABLE roots AS SELECT * FROM prior")
        invoke(row, reject=True)
        assert stored() == after


def backfill(host, package):
    """Prove bounded page commits, revision isolation and cold reads over PostgreSQL."""
    from fulfillment.check import temporary_postgres

    raw = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Rooted.lean", "backfill"],
        cwd=ROOT / "lean").strip()
    plan = package(raw)
    with temporary_postgres("postgres:17-alpine") as (url, sql):
        def call(*args, artifact=plan, error=None, message=None):
            """Launch a fresh process for every request, including retries."""
            result = subprocess.run([host, "mapping-backfill", artifact, *args], timeout=15, input=message,
                                    env=dict(os.environ, COHESIVE_RESOURCE_ops=url),
                                    capture_output=True, text=True)
            if error:
                assert result.returncode and error in result.stderr, result
            else:
                assert not result.returncode, result.stderr
                if result.stdout:
                    return json.loads(result.stdout)

        for path, value, reason in [
            (["tables", 0, "domain"], "other", "one PostgreSQL"),
            (["tables", 0, "ordinal"], "pos", "identity"),
            (["tables", 1, "rename"], [["fk", "id"]], "ambiguous"),
            (["maxRoots"], 0, "bounds"), (["sourceRows"], 2**31-1, "bounds")
        ]:
            spec = json.loads(raw)
            item = spec
            for slot in path[:-1]:
                item = item[slot]
            item[path[-1]] = value
            call("explain", artifact=package(json.dumps(spec).encode()), error=reason)

        explain = call("explain")
        assert 'COLLATE "C"' in explain["after"] and "ANY($1)" in explain["rounds"][0]["postgres"]
        call("init")
        call("init")
        assert call("status", "v") == {"name": "v", "revision": explain["revision"]}
        call("status", " ", error="named view")
        call("get", "v", "A", error="no published")
        for size in ("0", "3"):
            call("build", "v", size, error="page size")
        sql("create table roots(id text, ref text); create table items(id text, parent text, n int)")
        call("build", "v", "1", error="primary key")
        sql("alter table roots add primary key(id)")
        call("build", "v", "1")
        assert call("get", "v", "A") is None
        first = call("status", "v")
        assert first["published"] and "pending" not in first
        sql("""
            create function suppress() returns trigger language plpgsql as $$
            begin return null; end $$;
            create trigger lost_row before insert on cohesive_paged_documents
                for each row when (new.root='D') execute function suppress();
            insert into roots(id) values('A'), ('D'), ('E');
            insert into items values ('b','A',3), ('a','A',3), ('c','A',-1), ('d','A',4),
                                     ('lost','missing',0);
        """)
        call("build", "v", "2", error="incomplete rooted page")
        empty = call("status", "v")
        generation = empty["pending"]["generation"]
        assert empty == dict(first, pending={"generation": generation})
        assert sql("select count(*) from cohesive_paged_documents") == "0"
        sql("""drop trigger lost_row on cohesive_paged_documents;
               create trigger lost_checkpoint before update of last_root on cohesive_paged_generations
               for each row when (new.last_root='D') execute function suppress()""")
        call("build", "v", "2", error="checkpoint was not persisted")
        assert call("status", "v") == empty
        assert sql("select count(*) from cohesive_paged_documents") == "0"
        sql("""drop trigger lost_checkpoint on cohesive_paged_generations;
               alter table cohesive_paged_documents add constraint fault check (root <> 'E')""")
        call("build", "v", "2", error="23514")
        progress = "select last_root from cohesive_paged_generations where last_root is not null"
        assert sql(progress) == "D" and call("get", "v", "A") is None
        assert call("status", "v") == dict(first, pending={"generation": generation, "lastRoot": "D"})
        # Deliberately advance the marker past an uncommitted page. Only
        # the fixture may repair the tampered cursor before a safe retry.
        sql("update cohesive_paged_generations set last_root='E' where last_root='D'")
        call("build", "v", "1", error="checkpoint does not match staged documents")
        sql("""update cohesive_paged_generations set last_root='D' where last_root='E';
               alter table cohesive_paged_documents drop constraint fault;
               alter table cohesive_paged_documents add constraint retry check(root='E') not valid;
               create trigger lost_cutover before update of last_root on cohesive_paged_generations
               for each row when (new.last_root is null) execute function suppress()""")
        call("build", "v", "1", error="checkpoint was not persisted")
        assert call("status", "v") == dict(first, pending={"generation": generation, "lastRoot": "E"})
        assert call("get", "v", "A") is None
        sql("drop trigger lost_cutover on cohesive_paged_generations")
        call("build", "v", "1")
        assert call("status", "v") == dict(first, published=generation)
        sql("alter table cohesive_paged_documents drop constraint retry")
        expected = {"key": "A", "items": [{"item": k} for k in "cabd"]}
        assert call("get", "v", "A") == expected
        assert call("get", "v", "E") == {"key": "E", "items": []}
        assert call("get", "v", "missing") is None
        other = json.loads(raw)
        other["mapping"]["target"]["revision"] += 1
        alternate = package(json.dumps(other).encode())
        call("get", "v", "A", error="no published", artifact=alternate)
        assert set(call("status", "v", artifact=alternate)) == {"name", "revision"}
        sql("delete from roots where id='A'; insert into items select i::text,'E',i from generate_series(1,5) i")
        call("build", "v", "1", error="source row limit")
        assert sql(progress) == "D" and call("get", "v", "A") == expected
        stale = json.dumps({"input": "roots", "after": {"id": "A", "ref": None}})
        call("apply", "v", "1", message=stale, error="rebuild in progress")
        sql("delete from items where id='5'")
        call("build", "v", "1")
        call("apply", "v", "1", message=stale)
        # The second branch exceeds its own limit. Neither branch may
        # publish until the retry fits, even though the first is valid.
        batch = package(subprocess.check_output(
            ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Rooted.lean", "batch"],
            cwd=ROOT / "lean").strip())
        sql("""create table extras (like items);
               insert into extras select 'x'||i,'D',i from generate_series(1,5) i""")
        call("build", "batch", "2", artifact=batch, error="source row limit")
        assert set(call("status", "batch", artifact=batch)["pending"]) == {"generation"}
        sql("delete from extras where id='x5'")
        call("build", "batch", "2", artifact=batch)
        # Eight rows fit across two independent limits of four.
        for root, label, empty, prefix in [("D", "extras", "items", "x"), ("E", "items", "extras", "")]:
            row = call("get", "batch", root, artifact=batch)
            assert row[empty] == []
            assert row[label] == [{"item": prefix + str(i)} for i in range(1, 5)]
        sql("drop table roots,items,extras")
        assert call("get", "v", "A") is None
        assert len(call("get", "v", "E")["items"]) == 4
        assert sql("select count(*) from cohesive_paged_generations") == "2"
        local_lookups(host, package, call, sql)


def local_lookups(host, package, call, sql):
    """Exercise a nullable PostgreSQL reference without any MongoDB resource."""
    model, grouped, indexed, request, expected = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Carriers.lean"],
        cwd=ROOT / "lean").splitlines()
    plan = package(model)
    spec = json.loads(model)
    compare_rows(host, package(json.dumps(spec["mapping"]).encode()), [request, expected])
    explain = call("explain", artifact=plan)
    batch, = explain["rounds"]
    assert not explain["mongodb"] and explain["concurrentReads"] == 1
    assert "ANY($1) LIMIT $2" in batch["postgres"]
    assert batch["tables"][0]["Lookup"]["input"] == "carriers"
    spec["mongo"] = [{"domain": "dir", "input": "carriers", "table": "directory",
                      "rename": [["id", "_id"]]}]
    call("explain", artifact=package(json.dumps(spec).encode()), error="unexpected MongoDB")
    sql("""
        create table loads(id text primary key, carrier_id text);
        create table carriers(id text, name text);
        insert into loads values ('A','shared'), ('B',null), ('C','late');
        insert into carriers values ('shared','Express'), ('other','Unused');
    """)
    # A suppressed edge must roll back even the documents for this page.
    sql("""create trigger lost_edge before insert on cohesive_paged_dependencies
           for each row when (new.root='C') execute function suppress()""")
    call("build", "local", "3", artifact=plan, error="incomplete rooted dependency write")
    pending = call("status", "local", artifact=plan)["pending"]
    assert set(pending) == {"generation"}
    assert sql(f"select count(*) from cohesive_paged_documents where scope={int(pending['generation'])}") == "0"
    assert sql("select count(*) from cohesive_paged_dependencies") == "0"
    sql("drop trigger lost_edge on cohesive_paged_dependencies")
    call("build", "local", "3", artifact=plan)
    assert [call("get", "local", key, artifact=plan) for key in "ABC"] == json.loads(expected)
    edges = "select string_agg(root||':'||lookup, ',' order by root) from cohesive_paged_dependencies"
    assert sql(edges) == "A:shared,C:late"
    sql("insert into carriers values ('late','New'), ('late','Conflict')")
    change = json.dumps({"input": "carriers", "after": {"id": "late", "name": "New"}})
    call("apply", "local", "1", artifact=plan, message=change, error="duplicate")
    assert call("get", "local", "C", artifact=plan)["CarrierName"] is None
    call("build", "local", "3", artifact=plan, error="source row limit")
    # Force a failure partway through cascading retirement. Both complete
    # edge sets must survive. Retry must only finish the switch.
    sql("""delete from carriers where name='Conflict';
           create function fail_retire() returns trigger language plpgsql as $$
           begin raise exception 'retire'; end $$;
           create trigger fail_retire before delete on cohesive_paged_dependencies
           for each row when (old.root='C') execute function fail_retire()""")
    call("build", "local", "3", artifact=plan, error="P0001")
    state = call("status", "local", artifact=plan)
    assert state["published"] == pending["generation"] and state["pending"]["lastRoot"] == "C"
    assert call("get", "local", "C", artifact=plan)["CarrierName"] is None
    assert sql(edges + " group by scope") == "A:shared,C:late\nA:shared,C:late"
    sql("drop trigger fail_retire on cohesive_paged_dependencies")
    call("build", "local", "3", artifact=plan)
    assert call("status", "local", artifact=plan)["published"] == state["pending"]["generation"]
    assert sql(edges) == "A:shared,C:late"
    assert call("get", "local", "C", artifact=plan)["CarrierName"] == "New"
    sql("update loads set carrier_id=null where id='C'")
    clear = json.dumps({"input": "loads", "after": {"id": "C", "carrierId": None}})
    call("apply", "local", "1", artifact=plan, message=clear)
    assert sql(edges) == "A:shared"
    assert call("get", "local", "C", artifact=plan)["CarrierName"] is None
    strategies(package, call, sql, grouped, indexed)


def strategies(package, call, sql, grouped, indexed):
    """Check reverse membership and physical decisions across restarts and index drift."""
    plan = package(indexed)
    spec = json.loads(indexed)
    assert spec["dependencies"] == {"storage": "grouped", "delivery": "reliableBothImages"}
    spec["dependencies"]["delivery"] = "bestEffort"
    call("explain", artifact=package(json.dumps(spec).encode()), error="OwnerDelivery")
    routes = call("explain", artifact=plan)["sourceCandidates"]
    assert routes["carriers"]["indexes"] == [["loads", "carrier_id"]]
    assert not call("explain", artifact=package(grouped))["sourceCandidates"]
    call("init", artifact=plan)
    name = "capabilities"

    def invoke(action, *args, **kwargs):
        """Use a fresh host with a stable revision for each operation."""
        return call(action, name, *args, artifact=plan, **kwargs)

    sql("""create index ix_partial on loads(carrier_id) where carrier_id is not null;
           create index ix_trailing on loads(id,carrier_id);
           update loads set carrier_id='missing';
           create trigger lost_group before insert on cohesive_paged_groups
           for each row when (new.root='B') execute function suppress()""")
    invoke("build", "1", error="incomplete rooted dependency group")
    state = invoke("status")["pending"]
    assert state["sourceLookups"] == [] and state["lastRoot"] == "A"
    sql("""drop trigger lost_group on cohesive_paged_groups;
           create index direct on loads(carrier_id,id)""")
    invoke("build", "2")
    assert invoke("status")["sourceLookups"] == []
    assert sql("select count(*) from cohesive_paged_groups") == "3"
    sql("insert into carriers values('missing','Late')")
    insert = json.dumps({"input": "carriers", "after": {"id": "missing", "name": "Late"}})
    invoke("apply", "1", message=insert)
    assert [invoke("get", k)["CarrierName"] for k in "ABC"] == ["Late"] * 3
    sql("update loads set carrier_id=null where id='B'")
    invoke("apply", "1", message=json.dumps({"input": "loads", "after": {"id": "B", "carrierId": None}}))
    assert sql("select cardinality(keys) from cohesive_paged_groups where root='B'") == "0"
    # Both before/after keys must share one ordered scan. Start with 512
    # owners across two keys and fail the last write after 170 full pages.
    sql("""drop index direct;
           insert into carriers values('é:x','Before');
           insert into loads select 'owner-'||lpad(i::text,3,'0'),
               case when i%2=0 then 'é:x' else 'missing' end
               from generate_series(1,509) i""")
    invoke("build", "3")
    assert invoke("status")["sourceLookups"] == []
    moved = json.dumps({"input": "carriers", "before": {"id": "é:x", "name": "Before"},
                        "after": {"id": "missing", "name": "After"}})
    sql("""update carriers set name='After' where id='missing';
           delete from carriers where id='é:x';
           alter table cohesive_paged_documents add constraint fail_last
           check(root <> 'owner-509') not valid""")
    invoke("apply", "3", message=moved, error="23514")
    assert invoke("get", "A")["CarrierName"] == "Late"
    assert invoke("get", "owner-002")["CarrierName"] == "Before"
    sql("alter table cohesive_paged_documents drop constraint fail_last")
    invoke("apply", "3", message=moved)
    assert invoke("get", "owner-002")["CarrierName"] is None
    assert invoke("get", "owner-509")["CarrierName"] == "After"
    sql("""delete from loads where id like 'owner-%';
           update carriers set name='Late' where id='missing';
           create index direct on loads(carrier_id,id)""")
    # Current-owner routing must never be selected halfway through a stored build.
    invoke("build", "2")
    assert invoke("status")["sourceLookups"] == ["carriers"]
    assert sql("select count(*) from cohesive_paged_groups") == "0"
    sql("delete from carriers where id='missing'; drop index direct")
    delete = json.dumps({"input": "carriers", "before": {"id": "missing", "name": "Late"}})
    invoke("apply", "1", message=delete, error="pinned source lookup index")
    assert invoke("get", "A")["CarrierName"] == "Late"
    sql("create index direct on loads(carrier_id)")
    invoke("apply", "1", message=delete)
    assert [invoke("get", k)["CarrierName"] for k in "ABC"] == [None] * 3
    assert sql("select count(*) from cohesive_paged_dependencies") == "1"


def lookup_paths(host, package):
    """Match chained projections and reject cyclic, dangling and unused prefixes."""
    model, *vectors = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/LookupPaths.lean"],
        cwd=ROOT / "lean").splitlines()
    assert len(vectors) == 13
    backfill = package(vectors[10])
    command = [host, "mapping-backfill", backfill]
    explained = json.loads(subprocess.check_output([*command, "explain"]))
    # The remote target has a local referring column. Its own children
    # cannot be reverse-joined across MongoDB, so both retain stored keys.
    assert list(explained["sourceCandidates"]) == ["units"]
    assert explained["concurrentReads"] == 2
    first, second = explained["rounds"]
    assert first["tables"] == [{"Children": "items"}] and first["documents"] == [0]
    assert second["tables"][0]["Lookup"]["input"] == "kinds" and second["documents"] == [1]
    for change in vectors[11:]:
        request, expected = json.loads(change)
        actual = subprocess.check_output([*command, "impact"], input=json.dumps(request).encode())
        assert json.loads(actual) == expected
    compare_rows(host, package(model), vectors[:10])
    edges = json.loads(model)["optional"]
    assert [(e["input"]["name"], e.get("parent")) for e in edges] == [
        ("units", None), ("kinds", "units"), ("profiles", "units")]
    assert not edges[0]["input"]["columns"]
    for slot, parent in [(0, "units"), (0, "profiles"), (1, "items"), (2, "absent")]:
        forged = json.loads(model)
        forged["optional"][slot]["parent"] = parent
        run = subprocess.run([host, "mapping", package(json.dumps(forged).encode())],
                             input=vectors[0], capture_output=True, timeout=10)
        assert run.returncode and b"lookup parent" in run.stderr, run
    unused = json.loads(model)
    unused["optional"] = edges[:1]
    run = subprocess.run([host, "mapping", package(json.dumps(unused).encode())],
                         input=vectors[0], capture_output=True, timeout=10)
    assert run.returncode and b"unfiltered scalar" in run.stderr, run


def relational(host, package):
    """Compare the checked document shape and Lean evaluator with the existing Rust plan."""
    lines = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Relational.lean"],
        cwd=ROOT / "lean").splitlines()
    model, *vectors = lines
    plan = package(model)
    assert len(vectors) == 10
    compare_rows(host, plan, vectors)


def compare_rows(host, plan, vectors):
    """Require each snapshot to match Lean, including duplicate identity failures."""
    for request, expected in zip(vectors[::2], vectors[1::2]):
        run = subprocess.run([host, "mapping", plan], input=request, capture_output=True, timeout=10)
        if expected == b"null":
            assert run.returncode and b"duplicate" in run.stderr, run
        else:
            assert not run.returncode, run.stderr
            assert json.loads(run.stdout) == {"rows": json.loads(expected)}


def mongo_failure(host, plan, standalone):
    """Exercise a missing collection and a bad second page against disposable stores."""
    from fulfillment.check import temporary_postgres

    def docker(*args):
        """Use only local images and an ephemeral loopback port."""
        return subprocess.check_output(["docker", *args], text=True, timeout=40).strip()

    with temporary_postgres("postgres:17-alpine") as (url, sql):
        cid = docker("run", "--pull=never", "--rm", "-d", "-p", "127.0.0.1::27017", "mongo:8.0")
        try:
            port = docker("port", cid, "27017/tcp").rsplit(":", 1)[1]
            directory = f"mongodb://127.0.0.1:{port}/fixture?directConnection=true&serverSelectionTimeoutMS=5000"

            def invoke(*args, error=None, artifact=plan, message=None):
                """Cold reads and initialization omit the directory resource entirely."""
                env = dict(os.environ, COHESIVE_RESOURCE_ops=url)
                env.pop("COHESIVE_RESOURCE_directory", None)
                if args[0] in ("build", "apply"):
                    env["COHESIVE_RESOURCE_directory"] = directory
                run = subprocess.run([host, "mapping-backfill", artifact, *args], env=env, input=message,
                                     timeout=15, capture_output=True, text=True)
                if error:
                    assert run.returncode and error in run.stderr, run
                else:
                    assert not run.returncode, run.stderr
                    if run.stdout:
                        return json.loads(run.stdout)

            def edges():
                """Read generation-scoped dependencies independently of the host."""
                return sql("""select string_agg(root||':'||lookup, ',' order by root,lookup)
                    from cohesive_paged_dependencies d join cohesive_paged_generations g on g.id=d.scope
                    where g.name='v' and input_id='facilities'""")

            invoke("init")
            sql("""
                create table loads(id text primary key, reference text);
                create table stops(id text primary key, load_id text, sequence int, facility_id text);
                insert into loads values ('A','one'),('B','two');
                insert into stops values ('a','A',1,'east'),('b','B',1,'late');
            """)
            invoke("build", "v", "1", error="missing MongoDB collection")
            shell = ("exec", cid, "mongosh", "--quiet", "fixture", "--eval")
            docker(*shell, 'db.facilities.insertMany([{_id:"east",Name:"East"},{_id:"late",Name:null}])')
            invoke("build", "v", "1", error="malformed or missing BSON field")
            assert sql("select last_root from cohesive_paged_generations") == "A"
            assert sql("select root from cohesive_paged_documents") == "A"
            assert edges() == "A:east"
            invoke("get", "v", "A", error="no published generation")
            before = {"id": "a", "loadId": "A", "sequence": 1, "facilityId": "east"}
            move = json.dumps({"input": "stops", "before": before, "after": dict(before, loadId="B")})
            invoke("apply", "v", "1", message=move, error="no published generation")
            docker(*shell, 'db.facilities.deleteOne({_id:"late"})')
            # Fail after the document write, inside dependency reconciliation.
            checkpoint = invoke("status", "v")
            assert checkpoint["pending"]["lastRoot"] == "A" and "published" not in checkpoint
            sql("alter table cohesive_paged_dependencies add constraint reject_b check(root <> 'B')")
            invoke("build", "v", "1", error="23514")
            assert invoke("status", "v") == checkpoint and edges() == "A:east"
            assert sql("select root from cohesive_paged_documents") == "A"
            sql("alter table cohesive_paged_dependencies drop constraint reject_b")
            # Only the uncommitted page changed. Its missing target now yields null.
            invoke("build", "v", "1")
            assert invoke("status", "v")["published"] == checkpoint["pending"]["generation"]
            # The same projection can also drive publication, without any Load input.
            sql("alter table loads rename to saved_loads")
            invoke("build", "visits", "2", artifact=standalone)
            for load, stop in [("A", "a"), ("B", "b")]:
                item = invoke("get", "visits", stop, artifact=standalone)
                assert invoke("get", "v", load)["Stops"] == [item]
            assert invoke("get", "v", "A")["Stops"][0]["FacilityName"] == "East"
            assert invoke("get", "v", "B")["Stops"] == [{"Id": "b", "Sequence": 1, "FacilityName": None}]
            assert edges() == "A:east,B:late"
            east = json.dumps({"input": "facilities", "before": {"id": "east", "name": "East"}})
            invoke("apply", "visits", "1", artifact=standalone, message=east)
            # A would lose its last child on page one. Fail page two after that write.
            sql("alter table saved_loads rename to loads; update stops set load_id='B' where id='a'")
            docker(*shell, 'db.facilities.insertOne({_id:"late",Name:null})')
            invoke("apply", "v", "1", message=move, error="malformed or missing BSON field")
            assert edges() == "A:east,B:late"
            assert [item["Id"] for item in invoke("get", "v", "A")["Stops"]] == ["a"]
            assert [item["Id"] for item in invoke("get", "v", "B")["Stops"]] == ["b"]
            docker(*shell, 'db.facilities.deleteOne({_id:"late"})')
            for size in ("1", "2"):
                invoke("apply", "v", size, message=move)
                assert invoke("get", "v", "A")["Stops"] == []
                assert [item["Id"] for item in invoke("get", "v", "B")["Stops"]] == ["a", "b"]
            # Reassign a missing key to another missing key. Equal JSON must not
            # leave the old dependency behind. A repeated visit adds no duplicate.
            sql("""update stops set facility_id='next' where id='b';
                   insert into stops values ('c','B',2,'next')""")
            invoke("apply", "v", "1", message=move)
            assert edges() == "B:east,B:next"
            docker(*shell, 'db.facilities.insertOne({_id:"next",Name:"South"})')
            change = json.dumps({"input": "facilities", "after": {"id": "next", "name": "stale"}})
            invoke("apply", "v", "1", message=change)
            assert [item["FacilityName"] for item in invoke("get", "v", "B")["Stops"]] == [
                "East", "South", "South"]
            # Both keys share B. The same delivery also reaches C on page two.
            sql("""insert into loads values ('C','three');
                   insert into stops values ('d','C',3,'next')""")
            invoke("apply", "v", "1", message=json.dumps(
                {"input": "loads", "after": {"id": "C", "reference": "three"}}))
            docker(*shell, 'db.facilities.updateOne({_id:"next"},{$set:{Name:"New"}})')
            rename = json.dumps({"input": "facilities", "before": {"id": "east", "name": "East"},
                                 "after": {"id": "next", "name": "New"}})
            sql("alter table cohesive_paged_documents add constraint fail_c check(root <> 'C') not valid")
            invoke("apply", "v", "1", message=rename, error="23514")
            assert invoke("get", "v", "B")["Stops"][1]["FacilityName"] == "South"
            sql("alter table cohesive_paged_documents drop constraint fail_c")
            invoke("apply", "v", "1", message=rename)
            assert invoke("get", "v", "B")["Stops"][1]["FacilityName"] == "New"
            assert invoke("get", "v", "C")["Stops"][0]["FacilityName"] == "New"
            sql("delete from loads where id='B'")
            invoke("apply", "v", "1", message=move)
            assert invoke("get", "v", "B") is None
            assert edges() == "C:next"
            sql("update cohesive_paged_generations set indexed=false where name='v'")
            invoke("apply", "v", "1", message=change, error="rebuild required")
            invoke("build", "v", "1")
            invoke("apply", "v", "1", message=change)
            assert edges() == "C:next"
            # Reuse these disposable providers after all one-shot assertions.
            subprocess.run(["cargo", "test", "--locked", "--features", "mongodb", "--lib",
                            "resident_recovery", "--", "--ignored"], cwd=ROOT / "rust", check=True,
                           env=dict(os.environ, ROOTED_TEST_SQL=url, ROOTED_TEST_DIRECTORY=directory,
                                    ROOTED_TEST_ARTIFACT=str(plan)), timeout=600)
            import migration
            migration.exercise(host, url, sql, directory, lambda js: docker(*shell, js))
        finally:
            docker("rm", "-f", cid)


def changes(host, plan):
    """Compare direct and reverse impact against Lean and reject incomplete or ambiguous images offline."""
    vectors = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Nested.lean", "changes"],
        cwd=ROOT / "lean").splitlines()
    command = [host, "mapping-backfill", plan, "impact"]
    assert len(vectors) == 13
    for vector in vectors:
        request, expected = json.loads(vector)
        result = subprocess.check_output(command, input=json.dumps(request).encode())
        assert json.loads(result) == expected
        direct = subprocess.run([*command[:-1], "affected"], input=json.dumps(request).encode(),
                                capture_output=True)
        if "lookup" in expected:
            assert direct.returncode and b"requires publication" in direct.stderr
        else:
            assert not direct.returncode and json.loads(direct.stdout) == expected["keys"]
    row = json.loads(vectors[0])[0]["after"]
    invalid = [{"input": "stops"}, {"input": "unknown", "after": {"id": "a", "name": "X"}},
               {"input": "facilities", "after": {"id": "a"}},
               {"input": "stops", "after": row, "before": None},
               {"input": "stops", "after": row, "extra": 1}]
    for bad in [{}, [], dict(row, sequence=True), dict(row, extra="x"),
                dict(row, loadId=""), dict(row, id="")]:
        invalid.append({"input": "stops", "before": bad, "after": row})
    for raw in [json.dumps(value) for value in invalid] + [
            '{"input":"stops","before":{"id":"a","id":"b","loadId":"A","sequence":0,"facilityId":"f"}}']:
        result = subprocess.run(command, input=raw, capture_output=True, text=True)
        assert result.returncode and not result.stdout, raw


def nested(host, package, mongo, postgres):
    """Compare optional lookups to Lean and reject forged acquisition plans before I/O."""
    result = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Nested.lean"],
        cwd=ROOT / "lean")
    grouped, driver = result.split(b"\n\n")
    raw, *vectors = grouped.splitlines()
    standalone, *own = driver.splitlines()
    assert len(vectors) == 10 and len(own) == 8
    changes(host, package(raw))
    import synchronization
    synchronization.exercise(host, package, package(raw), postgres)
    if mongo:
        mongo_failure(host, package(raw), package(standalone))
        print("MongoDB missing source, move rollback, retry, standalone and collected reads passed")
    plan = package(json.dumps(json.loads(raw)["mapping"]).encode())
    compare_rows(host, plan, vectors)
    compare_rows(host, package(json.dumps(json.loads(standalone)["mapping"]).encode()), own)

    for bad in (None, [{}], [{"id": "east", "name": None}]):
        snapshot = json.loads(vectors[0])
        if bad is None:
            del snapshot["facilities"]
        else:
            snapshot["facilities"] = bad
        run = subprocess.run([host, "mapping", plan], input=json.dumps(snapshot).encode(),
                             capture_output=True, timeout=10)
        assert run.returncode and b"facilities" in run.stderr, run

    edge = ["mapping", "children", 0, "optional", 0]
    for path, value, reason in [
        (edge + ["foreignKey"], "sequence", "incompatible key"),
        (edge + ["input", "columns", 0, 0], "Id", "duplicate"),
        (edge + ["whereEq"], ["arg", "name"], "unfiltered"),
        (["mongo"], [], "unbound lookup"),
        (["mongo", 0, "domain"], "ops", "invalid document"),
        (["mongo", 0, "rename", 0, 1], "bad", "_id"),
        (["mongo", 0, "rename", 1, 1], "$bad", "BSON field"),
        (["mongo", 0, "rename", 1, 1], "nested.name", "BSON field"),
    ]:
        spec = json.loads(raw)
        field = spec
        for part in path[:-1]:
            field = field[part]
        field[path[-1]] = value
        run = subprocess.run([host, "mapping-backfill", package(json.dumps(spec).encode()), "explain"],
                             capture_output=True, text=True, timeout=10)
        assert run.returncode and reason in run.stderr, run


def package_model(tmp, model):
    """Recompute the digest so forged bindings actually reach admission."""
    digest = hashlib.sha256(model).hexdigest()
    path = tmp / digest
    path.write_bytes(b'{"sha256":"' + digest.encode() + b'","model":' + model + b'}')
    return path


def exercise(host, tmp, postgres, mongo):
    """Check physical boundaries, exact selection, admission and joint transfer limits."""
    raw = subprocess.check_output(
        ["lake", "env", "lean", "-DwarningAsError=true", "--run", "Tests/Rooted.lean", "sqlite"],
        cwd=ROOT / "lean").strip()

    def package(model):
        return package_model(tmp, model)

    relational(host, package)
    lookup_paths(host, package)
    nested(host, package, mongo, postgres)
    if postgres:
        backfill(host, package)
        print("PostgreSQL rooted backfill and publication passed")
    edits(host, package, tmp)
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
    continuation(host, package, resources, ops)
    pages(host, package, resources, ops, directory)
    with sqlite3.connect(ops) as db:
        db.execute("UPDATE roots SET ordinal=1 WHERE id='a'")
    reject("duplicate mapping root ordinal")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT / "rust/target/release")
    parser.add_argument("--postgres", action="store_true")
    parser.add_argument("--mongo", action="store_true")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as folder:
        exercise(args.bin.resolve() / "cohesive-runtime", Path(folder), args.postgres, args.mongo)
    print("Live SQLite edits, mappings, offset, skip, page-number and signed cursor GETs passed")
