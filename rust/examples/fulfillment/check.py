"""Run the local PostgreSQL checks and optionally the pinned public G0 suite."""
from contextlib import contextmanager
import argparse
import hashlib
import http.client
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "lean/Tests"))
from Live import temporary_postgres

PIN = "2859341b0836965113c317177d35351e05facae5"
TEST = "cross-layer/order-fulfillment/conditions/conventional/tests/contract_tests.py"


def visible(repo, tmp):
    """Materialize just the shared visible suite and its two transport modules."""
    for path in (TEST, "cohesive_evals/errors.py", "cohesive_evals/http_client.py"):
        dest = tmp / path
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(subprocess.check_output(["git", "-C", repo, "show", f"{PIN}:{path}"]))

    def run(argument):
        output = subprocess.check_output([sys.executable, tmp / TEST, argument],
                                         env=dict(os.environ, PYTHONPATH=str(tmp)), timeout=120)
        return json.loads(output)
    return run


@contextmanager
def serve(args, tmp, url, seed, artifact=None, *, crash=False, coordinator="primary"):
    """Launch a verified deployment, optionally reopening the same store without setup."""
    command = [args.host, "serve", artifact or args.artifact]
    env = dict(os.environ, COHESIVE_ADDR="127.0.0.1:0")
    env[f"COHESIVE_RESOURCE_{coordinator}"] = url
    env.pop("COHESIVE_SETUP", None)
    if seed is not None:
        file = tmp / "seed.json"
        file.write_text(json.dumps(seed))
        subprocess.run([args.host, "seed", artifact or args.artifact, file], env=dict(env, COHESIVE_SETUP="1"),
                       check=True, timeout=60)
    with subprocess.Popen(command, stdout=subprocess.PIPE, env=env, text=True) as process:
        try:
            line = process.stdout.readline().strip()
            assert line.startswith("listening http://127.0.0.1:"), line
            yield line.split()[1]
        finally:
            if crash:
                process.kill()
            else:
                process.terminate()
            process.wait(timeout=10)


def send(url, method, path, code, body=None):
    conn = http.client.HTTPConnection(url.removeprefix("http://"), timeout=10)
    try:
        conn.request(method, path, None if body is None else json.dumps(body),
                     {"Content-Type": "application/json"})
        r = conn.getresponse()
        value = json.loads(r.read() or b"null")
        assert r.status in (code if isinstance(code, tuple) else (code,)), (path, r.status, value)
        return value
    finally:
        conn.close()


def check(url, sql):
    def request(method, path, code, body=None):
        return send(url, method, path, code, body)

    # Setup is offline. Both reference hosts give unknown paths an empty 404.
    assert request("POST", "/seed", 404, {}) is None
    # Match both reference hosts for invalid identities, including decode errors.
    valid = dict(requestId="invalid", orderId="fault", sku="widget", quantity=2)
    for overrides in [dict(requestId=""), dict(orderId=""), dict(sku=None),
                      dict(quantity=2**31), dict(quantity=1.5), dict(extra=True)]:
        assert request("POST", "/fulfillment", 400, valid | overrides) == {"code": "InvalidRequest"}

    # Invalid inputs and stale callers must not allocate one of the four slots.
    for headers, body, expected in [
        ({"Content-Type": "text/plain"}, json.dumps(valid), 415),
        ({"Content-Type": "application/json"}, '{"requestId":"duplicate",' + json.dumps(valid)[1:], 400),
        ({"Content-Type": "application/json", "x-cohesive-revision": "stale"}, json.dumps(valid), 412),
    ]:
        conn = http.client.HTTPConnection(url.removeprefix("http://"), timeout=10)
        try:
            conn.request("POST", "/fulfillment", body, headers)
            response = conn.getresponse()
            assert response.status == expected and response.getheader("cache-control") == "no-store"
        finally:
            conn.close()

    def run(order, code, expected):
        req = dict(requestId=order, orderId=order, sku="widget", quantity=2)
        admission = request("POST", "/fulfillment", 202, req)
        for _ in range(200):
            state = request("GET", admission["resultUrl"], (202, code))
            if state:
                break
            time.sleep(0.02)
        assert state == expected, state
        assert request("POST", "/fulfillment", 202, req) == admission
        assert request("GET", admission["resultUrl"], code) == expected
        return admission["operationId"]

    def stock():
        return request("GET", "/inventory/widget", 200)["available"]

    # The PostgreSQL profile accepts opaque keys outside the ASCII route
    # subset used by the development host.
    assert request("GET", "/orders/Caf%C3%A9%201", 200) == dict(id="Café 1", status="Submitted")
    assert request("POST", "/orders/fault/submit", 400, {})["code"] == "unexpectedBody"
    assert request("GET", "/orders/fault/submit", 405)["code"] == "methodNotAllowed"
    assert request("POST", "/orders/missing/submit", 404) is None
    assert request("GET", "/orders/fault", 200) == dict(id="fault", status="Draft")
    run("Café 1", 200, dict(status="Rejected", outcome="OrderRejected"))
    assert stock() == 5
    run("submitted", 200, dict(status="Rejected", outcome="OrderRejected"))
    assert stock() == 5
    key = request("POST", "/orders", 201)["id"]
    run(key, 200, dict(status="Submitted", outcome="ReservedAndSubmitted"))
    assert stock() == 3
    assert request("GET", f"/orders/{key}/availability", 200) == [
        dict(reservationId=key, sku="widget", quantity=2, availableStock=3)]
    # Fault the receipt insert after a reservation insert. Both must roll
    # back while the earlier stock and order transactions remain committed.
    sql("ALTER TABLE cohesive.receipts ADD CHECK (operation <> 'fulfillment/record') NOT VALID;")
    op = run("fault", 500, dict(code="ExecutionFailed"))
    assert stock() == 1
    assert request("GET", "/orders/fault/details", 200) == dict(
        id="fault", status="Submitted", reservations=[])
    instance = sql("SELECT instance FROM cohesive.invocations WHERE input->>'orderId'='fault';").strip()
    receipts = sql("SELECT instance FROM cohesive.receipts ORDER BY step;").splitlines()
    assert instance and instance != op and receipts.count(instance) == 2 and op not in receipts
    # Four distinct requests exhausted this deployment's lifetime limit.
    request("POST", "/fulfillment", 503,
            dict(requestId="fifth", orderId="fault", sku="widget", quantity=2))
    print("PostgreSQL compensation, success, replay, admission limit and receipt rollback passed")


def qualify(test, url, artifact):
    result = subprocess.run(["cargo", "test", "--locked", "--features", "databases", "--lib",
                             test, "--", "--ignored"], cwd=ROOT / "rust",
                            env=dict(os.environ, COHESIVE_STORAGE_TEST_URL=url,
                                     COHESIVE_STORAGE_TEST_MODEL=str(artifact.resolve())),
                            stdout=subprocess.PIPE, text=True)
    print(result.stdout)
    result.check_returncode()
    assert "1 passed" in result.stdout, test


def restart_flows(args, artifact):
    """Stop the generic host while a command subscriber is unable to commit."""
    seed = dict(orders=[dict(id="a", status="Draft"), dict(id="b", status="Draft")],
                reservations=[], inventory=[dict(sku="widget", available=20)],
                planning=[dict(sku="widget")])
    first = dict(requestId="one", orderId="a", sku="widget", quantity=10)
    second = dict(requestId='["restock/depleted",3]', orderId="b", sku="widget", quantity=10)

    def wait_for(probe):
        for _ in range(200):
            if probe():
                return
            time.sleep(0.05)
        raise AssertionError("flow did not settle")

    with tempfile.TemporaryDirectory() as directory, temporary_postgres("postgres:17-alpine") as (url, sql):
        tmp = Path(directory)
        with serve(args, tmp, url, seed, artifact, crash=True) as host:
            sql("ALTER TABLE cohesive.stream_receipts ADD CONSTRAINT fault CHECK (flow_result IS NULL)")
            ack = send(host, "POST", "/fulfillment", 202, first)
            wait_for(lambda: send(host, "GET", ack["resultUrl"], (200, 202)))
            assert sql("SELECT count(*) FROM cohesive.stream_pending") == "1"
            assert send(host, "GET", "/planning/widget", 200)["lastUnits"] == 0
        sql("ALTER TABLE cohesive.stream_receipts DROP CONSTRAINT fault")
        with serve(args, tmp, url, None, artifact) as host:
            wait_for(lambda: send(host, "GET", "/planning/widget", 200)["bulk"])
            assert send(host, "POST", "/fulfillment", 202, first) == ack
            ack = send(host, "POST", "/fulfillment", 202, second)
            wait_for(lambda: send(host, "GET", "/planning/widget", 200)["requested"])
            assert send(host, "POST", "/fulfillment", 202, second) == ack
            assert sql("SELECT count(*) FROM cohesive.invocations") == "3"
            assert sql("SELECT count(*) FROM cohesive.stream_events") == "3"
    print("Generic host recovered a pending flow and admitted a private workflow")


def qualify_flows():
    """Execute Lean-authored private flows on isolated PostgreSQL authorities."""
    with tempfile.TemporaryDirectory() as directory:
        artifact = Path(directory) / "model.json"
        for test, source, count in [
            ("live_relational_flows", ["--run", "Examples/Receivers.lean"], 1),
            ("live_keyed_scan", ["Tests/StatefulFlow.lean"], 1),
            ("live_event_windows", ["Tests/WindowFlow.lean"], 1),
            ("live_change_flow", ["Tests/FlowChanges.lean"], 2),
        ]:
            models = subprocess.check_output(["lake", "env", "lean", *source],
                                             cwd=ROOT / "lean", text=True).splitlines()
            assert len(models) == count, models
            for model in models:
                artifact.write_text(model)
                with temporary_postgres("postgres:17-alpine") as (url, _):
                    qualify(test, url, artifact)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--storage", action="store_true", help="run the Rust operation conformance suite")
    parser.add_argument("--evals", type=Path, help="checkout containing the pinned G0 commit")
    parser.add_argument("--host", type=Path, default=ROOT / "rust/target/release/cohesive-runtime")
    parser.add_argument("--artifact", type=Path, default=ROOT / "rust/target/benchmark.cohesive")
    args = parser.parse_args()
    if args.storage:
        qualify_flows()
        restart_flows(args, ROOT / "rust/target/receivers.cohesive")
        with temporary_postgres("postgres:17-alpine") as (url, _):
            qualify("live_storage_contract", url, args.artifact)
        with temporary_postgres("postgres:17-alpine") as (url, _):
            qualify("live_transition_outbox", url, args.artifact)
        with temporary_postgres("postgres:17-alpine") as (url, _):
            qualify("live_serialized_commands", url, args.artifact)
    seed = dict(orders=[dict(id="submitted", status="Submitted"),
                        dict(id="Café 1", status="Submitted"), dict(id="fault", status="Draft")],
                inventory=[dict(sku="widget", available=5)], reservations=[])
    with tempfile.TemporaryDirectory() as directory:
        tmp = Path(directory)
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            env = dict(os.environ, COHESIVE_RESOURCE_primary=url, COHESIVE_ADDR="127.0.0.1:0")
            env.pop("COHESIVE_SETUP", None)

            original = json.loads(args.artifact.read_bytes())

            def variant(name, edit):
                # Recompute the test fixture's checksum to exercise semantic admission.
                model = json.loads(args.artifact.read_bytes())["model"]
                edit(model["infrastructure"])
                raw = json.dumps(model, ensure_ascii=False, separators=(",", ":"))
                digest = hashlib.sha256(raw.encode()).hexdigest()
                out = tmp / name
                out.write_text('{"sha256":"' + digest + '","model":' + raw + '}')
                return out

            def refuse(command="serve", *options, setup=False, artifact=args.artifact):
                result = subprocess.run([args.host, command, artifact, *options], timeout=10,
                                        env=dict(env, COHESIVE_SETUP="1") if setup else env,
                                        capture_output=True)
                assert result.returncode != 0, options
                return result.stderr

            def inspect(durable=(), creation=(), drift=(), artifact=args.artifact):
                result = subprocess.run([args.host, "inspect-infra", artifact],
                                        env=env, timeout=10, capture_output=True, text=True)
                assert url not in result.stdout + result.stderr
                assert result.returncode == (1 if durable or creation or drift else 0), result.stderr
                report = json.loads(result.stdout)
                assert report["profile"] == "postgres-receipts/2"
                expected = json.loads(artifact.read_bytes())
                assert report["deployment"]["fingerprint"] == expected["sha256"]
                assert report["deployment"]["infrastructure"] == expected["model"]["infrastructure"]
                assert report["deployment"]["durableWorkflows"] == []
                assert report["deployment"]["witnesses"] == expected["model"]["witnesses"]
                assert {w["strategy"] for w in report["deployment"]["witnesses"]} == {"transaction"}
                assert report["drift"] == list(drift), report["drift"]
                assert report["settings"]["version"] == 17
                assert report["model"] and report["partition"] == "local"
                demands = {d["rule"]["requirement"]: d for d in report["decisions"]}
                assert set(demands) == {"create-if-absent", "durable-receipts"}
                receipt = demands["durable-receipts"]
                assert receipt["rule"]["assumptions"] and receipt["rule"]["adapter"]
                assert receipt["missing"] == list(durable), receipt
                assert demands["create-if-absent"]["missing"] == list(creation)
                return report

            # Inspection must not bootstrap an empty database or start HTTP.
            inspect(["deploymentPin", "entityKey", "receiptKey", "invocationKey",
                     "loggedDeployment", "loggedEntities", "loggedReceipts", "loggedInvocations"],
                    ["entityKey"])
            file = tmp / "seed.json"
            file.write_text(json.dumps(seed))
            assert b"COHESIVE_SETUP" in refuse("seed", file)

            # Re-hash forgeries to exercise Rust's independent admission checks.
            for edit, reason in [
                (lambda m: m.pop(), b"one import per entity"),
                (lambda m: m[1].update(mode="insert"), b"cannot mix seed"),
                (lambda m: m[1].update(mode="merge"), b"unknown variant"),
                (lambda m: m.reverse(), b"out-of-order import root"),
                (lambda m: m[1].update(collection="orders"), b"duplicate import collection"),
                (lambda m: m[0]["subject"].update(revision=99), b"incompatible import"),
                (lambda m: m[0]["fields"].pop(), b"field count"),
                (lambda m: m[0]["input"].append(["id", "text"]), b"duplicate field"),
                (lambda m: m[0]["input"].append(["partition", "text"]), b"reserved scope"),
                (lambda m: m[0]["fields"][0][1]["value"].update(entity=["status"]), b"expected Text"),
                (lambda m: m[0]["fields"][0].__setitem__(1, {"value": {"lit": "A"}}), b"directly from the source"),
                (lambda m: m[0]["fields"][0].__setitem__(1, {"value": {"command": ["id"]}}), b"unknown field"),
                (lambda m: m[0]["enums"][0].update(revision=99), b"conflicting import enum"),
                (lambda m: m[2]["fields"][-1][1]["value"].update(lit="false"), b"expected Flag"),
            ]:
                forged = variant("forged", lambda i: edit(i["imports"]))
                error = refuse("inspect-infra", artifact=forged)
                assert reason in error, error
            disabled = variant("disabled", lambda i: i.update(imports=[]))
            assert b"declares no imports" in refuse("seed", file, setup=True, artifact=disabled)

            def unsupported(i):
                i["resources"][0]["postgres"]["durability"] = "asynchronous"
                i.update(entities="exclusiveTurns", processes={"postgresJournal": "primary"},
                         admission=dict(capacity=0))

            # Same combination and diagnostics as BenchmarkDeployment.lean.
            bad = variant("blocked", unsupported)
            error = refuse("inspect-infra", artifact=bad)
            for code in [b"durabilityConflict", b"exclusiveTurnsUnavailable", b"schedulerUnavailable", b"invalidCapacity"]:
                assert code in error, error
            blank = variant("blank", lambda i: i["admission"]["acceptLoss"].update(owner=" "))
            assert b"admissionLossUnaccepted" in refuse("inspect-infra", artifact=blank)
            wrong = variant("wrong", lambda i: i["resources"][0]["postgres"].update(version=16))
            assert b"serverVersion" in refuse("seed", file, setup=True, artifact=wrong)
            assert sql("SELECT to_regnamespace('cohesive') IS NULL;") == "t"
            stale = tmp / "stale"
            stale.write_bytes(args.artifact.read_bytes().replace(b'"capacity":1000', b'"capacity":1'))
            assert b"SHA-256 mismatch" in refuse("inspect-infra", artifact=stale)
            file.write_text(json.dumps(dict(seed, inventory=[dict(sku="widget", available=-1)])))
            assert b"invalid stored" in refuse("seed", file, setup=True)
            line = dict(id="line1", orderId="submitted", sku="widget", quantity=1)
            for fixture, reason in [
                (dict(seed, orders=seed["orders"] * 2), b"duplicate identity"),
                (dict(seed, reservations=[dict(line, sku="missing")]), b"unresolved reference"),
                (dict(seed, reservations=[dict(line, orderId="missing")]), b"unresolved reference"),
                (dict(seed, reservations=[dict(line, released=True)]), b"unexpected field"),
                (dict(seed, reservations=[dict(line, partition="other")]), b"unexpected field"),
                (dict(seed, reservations=[dict(line, quantity=0)]), b"invalid stored"),
                (dict(seed, reservations=[dict(line, quantity=1.0)]), b"floating point"),
                (dict(seed, extra=[]), b"unexpected collection"),
                (dict(orders=[], inventory=[]), b"reservations"),
                (dict(seed, inventory=[dict(sku="widget")]), b"missing field 'available'"),
            ]:
                file.write_text(json.dumps(fixture))
                assert reason in refuse("seed", file, setup=True)
            file.write_text('{"orders":[],"orders":[],"inventory":[],"reservations":[]}')
            assert b"duplicate" in refuse("seed", file, setup=True)
            assert sql("SELECT to_regnamespace('cohesive') IS NULL;") == "t"
            small = variant("small", lambda i: i["admission"].update(capacity=4))
            with serve(args, tmp, url, seed, small) as base:
                check(base, sql)
            if args.storage:
                qualify("live_workflow_replay", url, args.artifact)
            refuse("seed", file, setup=True)
            report = inspect()
            assert report == inspect()
            smaller = inspect(artifact=small)
            assert report["model"] == smaller["model"]
            assert smaller["deployment"]["fingerprint"] != original["sha256"]
            inspect(drift=["serverVersion"], artifact=wrong)
            assert b"serverVersion" in refuse(artifact=wrong)
            sql("ALTER DATABASE postgres SET default_transaction_isolation = 'serializable';")
            inspect(drift=["transactionIsolation"])
            assert b"transactionIsolation" in refuse()
            sql("ALTER DATABASE postgres RESET default_transaction_isolation;")
            pin = json.loads(sql("SELECT pin FROM cohesive.deployment;"))
            assert report["model"] == pin["model"]
            sql("ALTER DATABASE postgres SET default_transaction_read_only = on;")
            inspect(["writable"])
            assert b"writable" in refuse()
            sql("SET default_transaction_read_only = off;\n"
                "ALTER DATABASE postgres RESET default_transaction_read_only;")
            sql("ALTER TABLE cohesive.receipts SET UNLOGGED;")
            inspect(["loggedReceipts"])
            assert b"required receipt and subject guarantees" in refuse()
            sql("ALTER TABLE cohesive.receipts SET LOGGED; ALTER TABLE cohesive.entities DROP CONSTRAINT entities_pkey;")
            assert b"required receipt and subject guarantees" in refuse()
            inspect(["entityKey"], ["entityKey"])
            sql("UPDATE cohesive.deployment SET pin = '{}'::jsonb;")
            inspect(["deploymentPin", "entityKey"], ["entityKey"])
            assert b"deployment mismatch" in refuse()
            sql("ALTER TABLE cohesive.receipts DROP CONSTRAINT receipts_pkey; "
                "ALTER TABLE cohesive.receipts ADD PRIMARY KEY(step, instance); "
                "DROP TABLE cohesive.invocations;")
            inspect(["deploymentPin", "entityKey", "receiptKey", "invocationKey",
                     "loggedInvocations"], ["entityKey"])
            print("Live infrastructure qualification and drift checks passed")
        ordered = ROOT / "rust/target/serialized.cohesive"
        if args.storage or args.evals:
            with temporary_postgres("postgres:17-alpine") as (url, _):
                run = visible(args.evals, tmp) if args.evals else None
                with serve(args, tmp, url, run("--seed") if run else seed, ordered) as base:
                    report = json.loads(subprocess.check_output([args.host, "inspect-infra", ordered],
                        env=dict(os.environ, COHESIVE_RESOURCE_primary=url), timeout=10))
                    witnesses = [w for w in report["deployment"]["witnesses"]
                                 if w["obligation"]["requirement"] == "serialized-commands"]
                    assert [w["obligation"]["subject"]["id"] for w in witnesses] == [
                        "example/inventory", "example/reservation"]
                    decision, = [d for d in report["decisions"]
                                 if d["rule"]["requirement"] == "serialized-commands"]
                    assert not decision["missing"] and "transactionLocks" in decision["rule"]["checks"]
                    if run:
                        print(f"Serialized G0 public suite passed ({len(run(base))} observations)")
        durable = ROOT / "rust/target/durablefulfillment.cohesive"
        if args.storage:
            from recovery import exercise
            with temporary_postgres("postgres:17-alpine") as (url, _):
                qualify("live_durable_admission", url, durable)
            exercise(args, tmp, durable, serve, send, temporary_postgres)
        if args.evals:
            run = visible(args.evals, tmp)
            with temporary_postgres("postgres:17-alpine") as (url, _):
                with serve(args, tmp, url, run("--seed"), durable) as base:
                    report = json.loads(subprocess.check_output([args.host, "inspect-infra", durable],
                        env=dict(os.environ, COHESIVE_RESOURCE_primary=url), timeout=10))
                    target, workflow = json.loads(durable.read_bytes())["model"]["program"]["workflows"][0]
                    assert workflow["durability"] == "required" and workflow["recovery"] == "continueAttempt"
                    assert report["deployment"]["durableWorkflows"] == [target]
                    print(f"Durable G0 public suite passed ({len(run(base))} observations)")
            with temporary_postgres("postgres:17-alpine") as (url, _):
                with serve(args, tmp, url, run("--seed")) as base:
                    print(f"G0 public suite at {PIN} passed ({len(run(base))} observations)")


if __name__ == "__main__":
    main()
