"""Run from lean/ with the release binaries on PATH. Never edit the real application."""
import concurrent.futures
import contextlib
import copy
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import threading
import time

CLI = shutil.which("cohesive")
RUNTIME = shutil.which("cohesive-runtime")
EXAMPLES = Path("Examples")
FLEET = EXAMPLES / "Fleet.lean"
ORDERS = EXAMPLES / "Orders.lean"
STOCK = EXAMPLES / "Stock.lean"
SOURCE = FLEET.read_text()
GUARD = 'require entity.RemainingBlockers == 0 else "blocked";'


# Send actual replies back through Lean in one batch, outside host timing checks.
captures = []


def run(*args, error=None):
    p = subprocess.run(args, capture_output=True, text=True, timeout=60)
    if error is None:
        assert p.returncode == 0, p.stderr
    else:
        assert p.returncode != 0 and error in p.stderr, p.stderr
    return p


def wait_for(proc, log, marker, start=0):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        text = log.read_text()[start:]
        if marker in text:
            return text
        if proc.poll() is not None:
            break
        time.sleep(0.01)
    raise AssertionError(f"expected {marker} in {log.read_text()}")


@contextlib.contextmanager
def serve(directory, *args, environment=None):
    env = dict(os.environ if environment is None else environment, COHESIVE_ADDR="127.0.0.1:0")
    if args[0] == RUNTIME:
        env["PATH"] = ""  # No Lean, Z3, cargo or other executables.
    log = directory / "server.log"
    started = time.perf_counter()
    with log.open("w") as out, subprocess.Popen(args, env=env, stderr=out) as proc:
        try:
            # Rust can write the address in fragments. The startup timing
            # follows the complete port, even when its digits arrive separately.
            text = wait_for(proc, log, " startup=")
            print(text.strip(), f"process_to_observed_ready={time.perf_counter()-started:.3f}s")
            port = int(re.search(r"127\.0\.0\.1:(\d+)", text)[1])
            yield proc, log, port
        finally:
            proc.terminate()
            proc.wait(timeout=5)


def post(port, key, cmd, path="/drivers/{id}/activate"):
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
    try:
        conn.request("POST", path.format(id=key), cmd if isinstance(cmd, bytes) else json.dumps(cmd),
                     {"Content-Type": "application/json"})
        r = conn.getresponse()
        return r.status, json.loads(r.read()), r.getheader("x-cohesive-revision")
    finally:
        conn.close()


def write_model(path, model):
    # Compiler test only. Issue a fresh digest so negative cases reach the planner.
    raw = json.dumps(model, separators=(",", ":")).encode()
    path.write_bytes(b'{"sha256":"' + hashlib.sha256(raw).hexdigest().encode() +
                     b'","model":' + raw + b'}')


def decision_parts(model):
    module, = model["entities"]
    command, = module["transitions"]
    route, = (e["decision"] for e in model["endpoints"] if "decision" in e)
    return module["state"], command, route


def write_decision(path, model, changes):
    """Mutate one part of a linked example without changing the original fixture."""
    candidate = copy.deepcopy(model)
    state, command, route = decision_parts(candidate)
    for key, value in changes.items():
        if key == "post":
            route[1] = value
        elif key == "responses":
            route[3] = value
        elif key in state:
            state[key] = value
        else:
            command[key] = value
    write_model(path, candidate)


def check_artifact(directory, original):
    doc = json.loads(original)
    model = doc["model"]
    state, op, route = decision_parts(model)
    path = directory / "case.cohesive"
    path.write_bytes(original.replace(b"Driver", b"DrivEr"))
    run(RUNTIME, "run", path, error="SHA-256 mismatch")
    # The old flat format has no application identity or link table.
    write_model(path, state | op | {"post": route[1], "responses": route[3]})
    run(RUNTIME, "run", path, error="application: unknown field")
    stale = copy.deepcopy(model)
    decision_parts(stale)[2][2]["revision"] += 1
    write_model(path, stale)
    run(RUNTIME, "run", path, error="unresolved target")
    for change, diagnostic in [
        ({"version": 999}, "unsupported IR version"),
        ({"repository": "durableAtomicEntity"}, "journal requires workflow"),
        ({"verification": "pending"}, "verification"),
        ({"future": 0}, "unknown field"),
        ({"textOutcomes": ["stale", "stale"]}, "duplicate text outcome"),
        ({"responses": route[3][1:]}, "one HTTP response per"),
        ({"body": {"async": "x"}}, "unknown variant"),
        ({"body": {"ret": "unmapped"}}, "undeclared outcome"),
        ({"guards": [[{"entity": "Absent"}, "blocked"]]}, "unknown field"),
        ({"guards": [[{"lit": 1}, "blocked"]]}, "expected Flag"),
        ({"invariant": {"command": "ExpectedBlockers"}}, "unknown field"),
        ({"state": state["state"] * 2}, "duplicate field"),
        ({"post": "/drivers/{id}/{id}"}, "unsupported POST"),
    ]:
        write_decision(path, model, change)
        run(RUNTIME, "run", path, error=diagnostic)

    # Native-only i64 remains available. Browser admission requires evidence on both rows.
    for field, message in [("state", "state.RemainingBlockers"), ("command", "command.ExpectedBlockers")]:
        write_decision(path, model, {"refinements": op["refinements"] | {field: []}})
        run(CLI, "types", path, error=message)
    unbounded = directory / "Native.lean"
    unbounded.write_text(SOURCE.replace("ExpectedBlockers : BlockerCount", "ExpectedBlockers : integer"))
    run(CLI, "build", unbounded, path)
    previous = path.read_bytes()
    run(CLI, "build", "--browser", unbounded, path, error="command.ExpectedBlockers")
    assert path.read_bytes() == previous

    for edit, diagnostic in [
        ('("stale", 204)', "invalid HTTP status"),
        ('("typo", 409)', "expected one status"),
    ]:
        unbounded.write_text(SOURCE.replace('("stale", 409)', edit))
        run(CLI, "verify", unbounded, error=diagnostic)
    check_cases(directory, model, FLEET, 12)


def check_cases(directory, model, entry, count):
    _, _, route = decision_parts(model)
    path = directory / "cases.cohesive"
    cases = [json.loads(line) for line in run("lake", "env", "lean", "--run",
             entry, "fixtures").stdout.splitlines()]
    assert len(cases) == count
    seeds = [[str(i), case["before"]] for i, case in enumerate(cases)]
    write_decision(path, model, {"seeds": seeds})
    with serve(directory, RUNTIME, "run", path) as (_, _, port):
        for i, case in enumerate(cases):
            code, result, _ = post(port, i, case.pop("command"), route[1])
            case.pop("before")
            captures.append(("decision", result))
            assert result == case, (result, case)
            assert code == dict(route[3])[case["outcome"]]
    print(f"{len(cases)} Lean decisions matched Rust HTTP responses")


def inline_shared(entry):
    # The watcher observes only the entry. These examples already import Cohesive.Portable.
    def source(match):
        module = (EXAMPLES / "Shared" / (match[1] + ".lean")).read_text()
        # Keep scoped syntax and open namespaces local to the inlined module,
        # just as Lean does at the original import boundary.
        body = re.sub(r"^import .*\n", "", expand(module), flags=re.M)
        return f"section\n{body}\nend\n"
    def expand(text):
        return re.sub(r"^import Examples\.Shared\.(\w+)$", source, text, flags=re.M)
    return expand(entry.read_text())


def check_enums(directory):
    print(run("lake", "env", "lean", "--run", "Tests/Enums.lean").stdout.strip())
    path = directory / "orders.cohesive"
    run(CLI, "build", ORDERS, path)
    model = json.loads(path.read_bytes())["model"]
    _, op, route = decision_parts(model)
    assert op["version"] == 2 and len(op["enums"]) == 1
    check_cases(directory, model, ORDERS, 16)
    schema, = op["enums"]
    def submit(expected):
        return post(port, "example", {"expected": expected}, route[1])

    with serve(directory, RUNTIME, "run", path) as (_, _, port):
        for invalid in ["draft", 0, "unknown"]:
            assert submit(invalid)[0] == 400
        assert submit("Draft")[1]["after"]["status"] == "Submitted"
    # A v3 input can reference the same enum catalog as a v2 application.
    input_spec = {"defaults": [["expected", "missing", "Draft"]], "rules": []}
    write_decision(path, model, {"version": 3, "validation": input_spec})
    with serve(directory, RUNTIME, "run", path) as (_, _, port):
        for invalid, error in [("draft", "enum"), (0, "type"), (None, "null")]:
            status, body, _ = submit(invalid)
            assert status == 422 and body["errors"][0]["code"] == error
        assert post(port, "example", {}, route[1])[1]["outcome"] == "submitted"
    # Changing the code for a non-seed case must still invalidate retained state.
    entry = directory / "Orders.lean"
    source = inline_shared(ORDERS)
    entry.write_text(source)
    with serve(directory, CLI, "dev", entry) as (proc, log, port):
        code, _, revision = post(port, "example", {"expected": "Draft"}, route[1])
        assert code == 200
        start = len(log.read_text())
        entry.write_text(source.replace('submitted => "Submitted"', 'submitted => "Sent"'))
        wait_for(proc, log, "incompatible", start)
        code, reply, retained = post(port, "example", {"expected": "Submitted"}, route[1])
        assert retained == revision and code == 409 and reply["outcome"] == "not-draft"

    for change, diagnostic in [
        ({"version": 1}, "incompatible enum catalog"),
        ({"enums": [schema, schema]}, "duplicate enum"),
        ({"enums": [schema | {"revision": 0}]}, "invalid or duplicate enum"),
        ({"enums": [schema | {"cases": [["a", "A"], ["b", "A"]]}]}, "duplicate case"),
        ({"enums": [schema | {"cases": [["a", "A"], ["a", "B"]]}]}, "duplicate case"),
        ({"state": [["status", {"enum": "missing"}]]}, "unknown enum"),
        ({"body": {"set": ["status", {"lit": "Draft"}, {"ret": "submitted"}]}}, "expected Enum"),
        ({"body": {"set": ["status", {"case": [schema["id"], "bad"]}, {"ret": "submitted"}]}}, "unknown case"),
        ({"enums": [schema, schema | {"id": "other"}],
          "command": [["expected", {"enum": "other"}]]}, "expected Enum"),
    ]:
        write_decision(path, model, change)
        run(RUNTIME, "run", path, error=diagnostic)


def check_entities(directory):
    entry = EXAMPLES / "Fulfillment.lean"
    run("lake", "build", "Examples.Fulfillment")
    run("lake", "env", "lean", "Tests/Entities.lean")
    path = directory / "fulfillment.cohesive"
    run(CLI, "build", entry, path)
    original = path.read_bytes()
    run(CLI, "build", entry, path)
    assert path.read_bytes() == original
    model = json.loads(original)["model"]
    state, op, route = decision_parts(model)
    assert op["version"] == 6 and "state" not in state
    domain = state["domain"]
    inventory, order, root = domain["entities"]
    assert inventory["identity"] == "sku" and root["id"] == state["entity"]
    assert len(domain["references"]) == 2
    cases = [json.loads(line) for line in run("lake", "env", "lean", "--run",
             entry, "fixtures").stdout.splitlines()]
    assert len(cases) == 8
    spec = op["outputs"]
    assert spec["event"][-1] == op["command"][0]
    assert spec["outcome"] == "reservation/result"
    assert route[3] == [["marked", 200], ["alreadyMarked", 409]]
    def mark(partition, cmd=cases[0]["command"]):
        return post(port, "r1", cmd, route[1].replace("{partition}", partition))
    unsafe_event = json.loads(original)["model"]
    fields = decision_parts(unsafe_event)[1]["body"]["set"][2]["emit"][0]
    next(field for field in fields if field[0] == "quantity")[1] = {"lit": 2**53}
    unprojectable = directory / "wide-event.cohesive"
    write_model(unprojectable, unsafe_event)
    run(CLI, "types", unprojectable, error="event.quantity")
    # A fresh repository for each reason lets both partitions exercise success and rejection.
    for reason in ("OrderCancelled", "ReservationExpired"):
        with serve(directory, RUNTIME, "run", path) as (_, _, port):
            assert mark("absent")[0] == 404
            assert mark("bad/segment")[0] == 404
            for invalid in [{}, {"reason": "cancelled"}, {"reason": "Cancelled"}, {"reason": 0}]:
                status, response, _ = mark("west", invalid)
                assert status == 422 and response["errors"][0]["path"] == "/reason"
            for case in cases:
                if case["command"]["reason"] != reason:
                    continue
                partition = case["before"]["partition"]
                status, actual, _ = mark(partition, case["command"])
                captures.append(("decision", actual))
                expected = {k: v for k, v in case.items() if k not in ("command", "before")}
                assert status == (200 if case["applied"] else 409) and actual == expected, (case, actual)
                if case["applied"]:
                    event, = actual["emissions"]
                    assert actual["outcome"] == "Marked" and event["reason"] == reason
                    assert (event["partition"], event["reservationId"]) == (partition, case["before"]["id"])
                else:
                    assert actual["outcome"] == "AlreadyMarked" and not actual["emissions"]
    first, second = domain["references"]
    def entities(*items):
        return {"domain": domain | {"entities": items}}
    def links(*items):
        return {"domain": domain | {"references": items}}
    bad = directory / "broken.cohesive"
    # A shared layout must have exactly one owner. An override on the
    # command fails decoding, while conflicting shared layouts fail admission.
    ambiguous = copy.deepcopy(model)
    decision_parts(ambiguous)[0]["state"] = root["fields"]
    write_model(bad, ambiguous)
    run(RUNTIME, "run", bad, error="invalid shared state")
    without_outputs = copy.deepcopy(model)
    del decision_parts(without_outputs)[1]["outputs"]
    write_model(bad, without_outputs)
    run(RUNTIME, "run", bad, error="typed outputs require v6")
    event, ret = op["body"]["set"][2]["emit"]
    def emit(fields):
        return {"body": {"emit": [fields, ret]}}
    for patch, diagnostic in [
        ({"version": 5}, "typed outputs require v6"),
        ({"outputs": None}, "invalid type: null"),
        ({"outputs": spec | {"outcome": "missing"}}, "unknown outcome enum"),
        ({"outputs": spec | {"event": spec["event"] * 2}}, "duplicate field"),
        ({"responses": route[3][:1]}, "one HTTP response per"),
        ({"responses": route[3] + [["extra", 200]]}, "one HTTP response per"),
        ({"responses": [["marked", 200], ["marked", 409]]}, "one HTTP response per"),
        ({"responses": [["marked", 204], ["alreadyMarked", 409]]}, "invalid or duplicate response"),
        ({"body": {"ret": "Marked"}}, "undeclared outcome"),
        (emit({"lit": "legacy"}), "emission does not match"),
        (emit(event[:-1]), "event field count"),
        (emit(event[::-1]), "expected field"),
        (emit(event[:-1] + [["reason", {"lit": "OrderCancelled"}]]), "event.reason: expected Enum"),
        (emit(event[:-1] + [["reason", {"case": ["orders/status", "cancelled"]}]]),
         "event.reason: expected Enum"),
        ({"version": 4}, "state for v1-v4"),
        ({"state": root["fields"]}, "unknown field `state`"),
        ({"post": "/reservations/{id}"}, "partitioned POST requires"),
        ({"seeds": state["seeds"] * 2}, "duplicate or unsafe seed"),
        ({"seeds": [["other", state["seeds"][0][1]]]}, "invalid entity key"),
        ({"entity": "absent"}, "unknown root entity"),
        (entities(inventory, order, root, root), "duplicate entity"),
        (entities(inventory, order, root | {"partition": "id"}), "identity and partition"),
        (entities(inventory | {"identity": "available"}, order, root), "selector requires text"),
        (links(first | {"revision": 42}, second), "unresolved reference"),
        (links(first | {"target": "absent"}, second), "unresolved reference"),
        (links(first | {"field": "quantity"}, second), "selector requires text"),
        (links(first, first), "duplicate reference"),
        ({"body": {"set": ["partition", {"lit": "east"}, {"ret": "marked"}]}}, "cannot write key"),
    ]:
        write_decision(bad, model, patch)
        run(RUNTIME, "run", bad, error=diagnostic)
    # Verify the Lean gate independently of the Rust decoder.
    temp = directory / "Fulfillment.lean"
    source = inline_shared(entry)
    temp.write_text(source.replace("set released := true;", 'set id := "moved";'))
    run(CLI, "verify", temp, error="cannot write key field 'id'")
    temp.write_text(source.replace('"example/inventory" 4', '"example/order" 4'))
    run(CLI, "verify", temp, error="conflicting definitions for entity")
    temp.write_text(source)
    with serve(directory, CLI, "dev", temp) as (proc, log, port):
        active = mark("west")[2]
        for before, after in [('"example/inventory" 4', '"example/inventory" 5'),
                              ('submitted => "Submitted"', 'submitted => "Sent"')]:
            start = len(log.read_text())
            temp.write_text(source.replace(before, after))
            wait_for(proc, log, "incompatible", start)
            status, result, revision = mark("west")
            assert revision == active and status == 409 and result["outcome"] == "AlreadyMarked"
    print("8 Lean release decisions, typed contracts, references and partition isolation passed")


def check_schedule(directory):
    import fcntl
    entry = EXAMPLES / "Scheduled" / "Shipping.lean"
    path = directory / "shipping.cohesive"
    run(CLI, "schedule", entry, path)
    doc = json.loads(path.read_bytes())
    revision, model = doc["sha256"], doc["model"]
    fixtures = json.loads(run("lake", "env", "lean", "--run", entry, "fixtures").stdout)
    start = {"start": {"order": "42", "dueAt": 100}}
    accept = {"settle": {"case": model["accept"], "receipt": "receipt-42"}}
    delivered = {"delivered": {"contract": model["signal"], "at": 100}}
    inputs = {"accept": accept, "refuse": {"settle": {"case": model["refuse"]}},
              "delivered": delivered, "expired": {"clock": 100}, "published": "published",
              "cancel": "cancel", "cleaned": {"finalize": model["cleanup"]["returned"]},
              "reconcile": {"finalize": model["cleanup"]["failed"]}}

    # Every call boots a fresh process without Lean, Z3 or a prior memory image.
    def resume(instance, key=None, action=None, *, error=None, pin=revision, artifact=path):
        body = None if key is None else {"revision": pin, "record": {"id": key, "action": action}}
        p = subprocess.run([RUNTIME, "resume", artifact, directory, instance], text=True,
                           input=json.dumps(body), capture_output=True, timeout=10,
                           env=dict(os.environ, PATH=""))
        if error:
            assert p.returncode and error in p.stderr, (error, p.stderr)
        else:
            assert not p.returncode, p.stderr
            status = json.loads(p.stdout)
            captures.append(("schedule", status))
            return status

    outcomes = set()
    for index, (events, phases) in enumerate(fixtures):
        instance = f"trace{index}"
        state = resume(instance, "begin", start, pin=None)
        assert state["phase"] == phases[0] and state["pending"][0]["input"] == start["start"]
        for i, event in enumerate(events, 1):
            state = resume(instance, event, inputs[event])
            assert state["phase"] == phases[i] and state["version"] == i + 1
            assert state == resume(instance)
            if event == "accept":
                publish, wait = state["pending"]
                assert publish["receipt"] == "receipt-42" and wait["dueAt"] == 100
                assert publish["key"] != wait["key"]
            if event == "cancel":
                assert state["pending"][0]["child"] == model["cleanup"]["process"]
        assert state["pending"] == [] and state["outcome"]
        outcomes.add(state["outcome"])
        # Retried IDs return current work without entering a second activation.
        assert resume(instance, "begin", start, pin=None) == state
        assert resume(instance, events[-1], inputs[events[-1]]) == state
    assert outcomes == {"Confirmed", "Refused", "Expired", "cancelled", "reconcile"}
    journals = [directory / f"trace{i}.journal" for i in range(len(fixtures))]
    run("lake", "env", "lean", "--run", "Tests/JournalCodecs.lean", *journals)

    resume("probe", "begin", {"start": {"order": "42", "dueAt": "bad"}}, error="expected Integer")
    resume("probe", "begin", start)
    resume("probe", "settle", accept, pin="stale", error="revision")
    pending = resume("probe", "settle", accept)
    journal = directory / "probe.journal"
    previous = journal.read_bytes()
    resume("probe", "settle", "cancel", error="conflicting")
    resume("probe", "early", {"clock": 99}, error="unsupported")
    resume("probe", "late", {"delivered": delivered["delivered"] | {"at": 101}}, error="late")
    resume("probe", "bad", {"delivered": {"contract": model["event"], "at": 1}}, error="unsupported")
    with (directory / "probe.lock").open("r+") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        resume("probe", "blocked", "published", error="instance lock")
    assert journal.read_bytes() == previous and resume("probe") == pending
    journal.write_bytes(previous.replace(b"receipt-42", b"receipt-43"))
    resume("probe", error="SHA-256")
    journal.write_bytes(previous)
    alternate = directory / "alternate.cohesive"
    write_model(alternate, model | {"deliveryFirst": False})
    resume("probe", artifact=alternate, error="revision mismatch")
    model["machine"]["states"][0][1][0][1] = model["machine"]["initial"]
    write_model(alternate, model)
    resume("probe", artifact=alternate, error="invalid schedule edges")
    # A local journal cannot enforce database lease and retry contracts.
    run(CLI, "schedule", EXAMPLES / "Scheduled" / "Effects.lean", alternate)
    handlers = run(CLI, "effect-types", "typescript", alternate).stdout
    assert 'readonly "dueAt": bigint' in handlers and '"shipping/cancellation"' in handlers
    worker = run(CLI, "effect-types", "rust", alternate).stdout
    assert "pub field_due_at: i64" in worker and "shipping/receipt" in worker
    resume("effects", "begin", start, pin=None, artifact=alternate, error="require PostgreSQL")
    assert not (directory / "effects.journal").exists()
    print(f"{len(fixtures)} Lean schedules matched restart, duplicate, cancellation and deadline checks")


def check_application(directory):
    run("lake", "build", "Examples.Store")
    run("lake", "env", "lean", "Tests/References.lean")
    entry = EXAMPLES / "Store.lean"
    artifact = directory / "store.cohesive"
    run(CLI, "build", "--browser", entry, artifact)
    doc = json.loads(artifact.read_bytes())
    model, revision = doc["model"], doc["sha256"]
    run(CLI, "build", entry, artifact)
    assert json.loads(artifact.read_bytes())["sha256"] == revision
    fixtures = [json.loads(line) for line in run("lake", "env", "lean", "--run",
                                                entry, "fixtures").stdout.splitlines()]
    assert [f["quantity"] for f in fixtures] == [0, 2**31, 2**31 - 1, 2, 1]
    assert [f.get("outcome") for f in fixtures] == [None, None, "Unavailable", "Submitted", "Released"]
    assert [f["inventory"]["available"] for f in fixtures] == [5, 5, 5, 3, 3]
    assert "refinements" not in model["workflows"][0][1]
    contract = model["workflows"][1][1]["refinements"]
    assert contract["command"] == [["quantity", "store/units"]]

    keys = {"order": "1", "sku": "sku1"}
    request = keys | {"quantity": 2}
    lines = [{"method": "create", "revision": "stale"}, {"method": "create"},
             {"method": "inventory/release", "id": "sku1"}, {"method": "order", "id": "1"}]
    for fixture in fixtures:
        lines.extend([{"method": "fulfill", "body": keys | {"quantity": fixture["quantity"]}}, {"method": "stock", "id": "sku1"}])
    lines.append({"method": "ready", "body": keys})
    lines.append({"method": "create", "body": None})
    requests = "bad json\n" + "".join(json.dumps(msg) + "\n" for msg in lines)
    result = subprocess.run([RUNTIME, "stdio", artifact], input=requests, capture_output=True,
                            text=True, timeout=10, check=True, env=dict(os.environ, PATH=""))
    replies = [json.loads(line) for line in result.stdout.splitlines()]
    assert [r["status"] for r in replies] == [400, 412, 201, 404, 200, 422, 200, 422, 200,
                                              200, 200, 200, 200, 200, 200, 200, 400]
    captures.extend(("line", reply) for reply in replies)
    for i, expected in [(0, "malformedRequest"), (1, "revisionMismatch"),
                        (3, "unknownMethod"), (-1, "unexpectedBody")]:
        assert replies[i]["body"]["code"] == expected
        captures.append(("problem", replies[i]))
    assert replies[-2]["body"] == {"outcome": "Present"}
    assert all(r["revision"] == revision for r in replies)
    assert replies[2]["body"] == {"id": "1"} and replies[4]["body"]["status"] == "Draft"

    def call(path, method="GET", body=None, pin=None):
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
        try:
            conn.request(method, path, None if body is None else json.dumps(body),
                         {"x-cohesive-revision": pin or revision})
            r = conn.getresponse()
            return r.status, json.loads(r.read()), r.getheader("x-cohesive-revision")
        finally:
            conn.close()

    with serve(directory, RUNTIME, "run", artifact) as (_, _, port):
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
        try:
            conn.putrequest("POST", "/orders")
            conn.putheader("x-cohesive-revision", revision)
            conn.putheader("X-Cohesive-Revision", "stale")
            conn.endheaders()
            response = conn.getresponse()
            assert response.status == 400 and response.getheader("x-cohesive-revision") == revision
            assert json.loads(response.read())["code"] == "duplicateRevision"
        finally:
            conn.close()
        assert call("/orders", "POST") == (201, replies[2]["body"], revision)
        assert call("/orders/1") == (200, replies[4]["body"], revision)
        for (status, problem, pin), expected in [
            (call("/orders/1", "POST"), "methodNotAllowed"),
            (call("/orders/missing"), "unknownEntity"),
            (call("/inventory/sku1/release", "POST"), "unknownRoute"),
            (call("/fulfill", "POST", request, "stale"), "revisionMismatch"),
            (call("/ready", "POST", {"order": "1"}), "invalidInput"),
            (call("/orders", "POST", "a" * (2 * 1024 * 1024)), "bodyTooLarge"),
        ]:
            assert pin == revision and problem["code"] == expected, (status, problem)
            captures.append(("problem", {"status": status, "revision": pin, "body": problem}))
        assert call("/inventory/sku1/reserve", "POST", {"quantity": 0})[0] == 422
        assert call("/inventory/sku1/reserve", "POST", {"quantity": 6})[:2] == (
            409, {"applied": False, "outcome": "Insufficient"})
        assert call("/inventory/sku1")[1]["available"] == 5
        assert call("/check", "POST", {"sku": "sku1"})[1] == {"outcome": "Present"}
        assert call("/check", "POST", {"sku": "missing"})[1] == {"outcome": "Unknown"}
        assert call("/ready", "POST", keys) == (200, replies[-2]["body"], revision)
        assert call("/ready", "POST", keys | {"sku": "missing"})[1] == {"outcome": "Unknown"}
        for bad in [keys, request | {"order": ""}, request | {"tenant": "other"}]:
            assert call("/fulfill", "POST", bad)[0] == 400
        assert call("/fulfill", "POST", request | {"order": "missing"})[1]["outcome"] == "UnknownOrder"
        assert call("/inventory/sku1")[1]["available"] == 5
        for i, expected in enumerate(fixtures):
            actual = call("/fulfill", "POST", keys | {"quantity": expected["quantity"]})
            reply = replies[5 + i*2]
            assert actual == (reply["status"], reply["body"], revision)
            if "error" in expected:
                code, message = expected["error"].split(": ", 1)
                assert actual[:2] == (422, {"errors": [{"code": code, "message": message,
                                                         "path": "/quantity"}], "truncated": False})
                assert call("/orders/1")[1]["status"] == "Draft"
            else:
                assert actual[:2] == (200, {"outcome": expected["outcome"]})
            stock = call("/inventory/sku1")
            assert stock == (200, replies[6 + i*2]["body"], revision)
            assert stock[1] == expected["inventory"]
        assert call("/orders/1/submit", "POST")[:2] == (409, {"applied": False, "outcome": "OrderNotDraft"})
        assert call("/orders/1")[1]["status"] == "Submitted"
        assert call("/inventory/sku1/reserve", "POST", {"quantity": 3})[0] == 200
        assert call("/fulfill", "POST", request)[1]["outcome"] == "Unavailable"
        assert call("/inventory/sku1")[1]["available"] == 0

    # Mutate only compiler fixtures, with a new digest to reach link checks.
    invalid = directory / "invalid.cohesive"
    endpoints, entities = model["endpoints"], model["entities"]
    name, path, target, statuses = endpoints[2]["http"]
    assert statuses == [["submitted", 200], ["notDraft", 409]]
    assert all("responses" not in op and "post" not in op
               for group in entities for op in group["transitions"])
    submit = entities[0]["transitions"][0]
    assert submit["outputs"]["outcome"] == "orders/submission"
    assert submit["source"].startswith("Store.lean:")
    assert submit["guards"][0][1] == "notDraft"
    for table, message in [
        ([], "one HTTP response per"),
        (statuses[::-1], "one HTTP response per"),
        ([["Submitted", 200], ["notDraft", 409]], "one HTTP response per"),
        ([["submitted", 204], ["notDraft", 409]], "invalid or duplicate response"),
    ]:
        write_model(invalid, model | {"endpoints": [{"http": [name, path, target, table]}]})
        run(RUNTIME, "run", invalid, error=message)
    # Validate field bindings and identity even on a well-digested artifact.
    def change_contract(delta):
        altered = copy.deepcopy(model)
        altered["workflows"][1][1]["refinements"].update(delta)
        write_model(invalid, altered)

    units, = contract["schemas"]
    for delta, reason in [
        ({"state": contract["command"]}, "cannot bind state"),
        ({"command": [["order", units["id"]]]}, "incompatible bounds"),
        ({"command": contract["command"] * 2}, "duplicate refinement binding"),
        ({"schemas": [units | {"revision": 9}]}, "conflicting refinement"),
        ({"schemas": []}, "unknown refinement"),
    ]:
        change_contract(delta)
        run(RUNTIME, "run", invalid, error=reason)

    # Native integers can exceed the exact browser range, even on a workflow
    # whose nested commands use a narrower contract.
    wide = units | {"id": "store/wide", "bounds": {"range": [1, 2**53]}}
    change_contract({"schemas": [wide], "command": [["quantity", wide["id"]]]})
    run(CLI, "types", invalid, error="store/wide: bounds exceed safe JavaScript integers")

    def broken_step(step):
        symbol, process = model["workflows"][0]
        node = {"perform": [step, {"return": "Present"}, {"return": "Unknown"}]}
        return {"workflows": [[symbol, process | {"entry": node}]]}

    symbol, process = model["workflows"][2]
    fork = process["entry"]["fork"]
    join = fork["join"]
    for edit, message in [
        ({"entry": {"request": {}}}, "unsupported or invalid process node"),
        ({"recovery": "continueAttempt"}, "requires a scheduler"),
        ({"finalizer": {}}, "unsupported or invalid process node"),
        ({"finalizer": {"cancellationFinalizer": {"child": {
            "process": symbol, "contract": symbol, "returned": "ok", "failed": "failed",
            "cancellation": "propagate"}}}}, "requires a scheduler"),
        ({"entry": {"fork": fork | {"branches": fork["branches"][:1] * 2}}}, "distinct ordered"),
        ({"entry": {"fork": fork | {"limits": fork["limits"] | {"maximumParallelism": 0}}}}, "fork limits"),
        *[({"entry": {"fork": fork | {"join": join | {"policy": join["policy"] | delta}}}}, error)
          for delta, error in [({"mode": {"requiredCount": {"count": 3}}}, "threshold"),
                               ({"cancellation": "cancelRemaining"}, "scheduling adapter")]],
    ]:
        write_model(invalid, model | {"workflows": [[symbol, process | edit]]})
        run(RUNTIME, "run", invalid, error=message)

    for edit, message in [
        ({"entities": [entities[0] | {"transitions": [submit | {"responses": statuses}]}, entities[1]]},
         "unknown field `responses`"),
        ({"endpoints": [{"http": ["read", "/orders/{id}", endpoints[1]["http"][2], statuses]}]},
         "only commands accept"),
        ({"entities": entities * 2}, "duplicate entity"),
        ({"entities": entities[:1]}, "unresolved target"),
        ({"endpoints": endpoints + [endpoints[-1]]}, "duplicate JSON Lines"),
        ({"endpoints": endpoints + [{"http": ["other", "/orders/one/submit", model["workflows"][0][0], []]}]},
         "ambiguous route"),
        ({"endpoints": [{"jsonLines": ["old", target | {"revision": 999}]}]}, "unresolved target"),
        (broken_step({"evaluateRelation": [target, "sku", None]}), "invalid existence step"),
        (broken_step({"invokeTransition": [endpoints[4]["http"][2], "sku", {"quantity": {"lit": 0}}]}),
         "inventory/reserve"),
    ]:
        write_model(invalid, model | edit)
        run(RUNTIME, "run", invalid, error=message)

    temp = directory / "Store.lean"
    source = inline_shared(entry)
    # Both HTTP routes and the line adapter share the exact command. A guard
    # rejection reports the same case under independent transport policies.
    alternate = directory / "routes.cohesive"
    temp.write_text(source.replace('endpoints := [', '''endpoints := [
    .post "send" "/send/{id}" submit (respond { submitted => 202, notDraft => 422 }),
    .jsonLines "send" submit,'''))
    run(CLI, "build", "--browser", temp, alternate)
    revision = json.loads(alternate.read_bytes())["sha256"]
    applied = {"applied": True, "outcome": "Submitted"}
    rejected = {"applied": False, "outcome": "OrderNotDraft"}
    with serve(directory, RUNTIME, "run", alternate) as (_, _, port):
        assert call("/orders", "POST")[0] == 201
        assert call("/send/1", "POST") == (202, applied, revision)
        assert call("/orders/1/submit", "POST") == (409, rejected, revision)
        assert call("/orders", "POST")[0] == 201
        assert call("/orders/2/submit", "POST") == (200, applied, revision)
        assert call("/send/2", "POST") == (422, rejected, revision)
    # Neither a malformed pin nor an ambiguous payload may allocate or mutate.
    malformed = [
        r'{"method":"create","revision":null}', r'{"method":"create","id":null}',
        r'{"method":"create","extra":true}', r'{"method":"create","body":null}',
        r'{"method":"create","meth\u006fd":"create"}', r'["create"]',
    ]
    requests = "\n".join(malformed) + '\n{"method":"create"}\n'
    requests += r'{"method":"send","id":"1","body":{"x":0,"\u0078":1}}' + "\n"
    requests += '{"method":"send","id":"1"}\n' * 2
    result = subprocess.run([RUNTIME, "stdio", alternate], input=requests, capture_output=True,
                            text=True, timeout=10, check=True)
    direct = [json.loads(line) for line in result.stdout.splitlines()]
    assert [r["status"] for r in direct] == [400] * len(malformed) + [201, 400, 200, 200]
    assert direct[-4]["body"] == {"id": "1"}
    assert [r["body"] for r in direct[-2:]] == [applied, rejected]
    assert all(r["revision"] == revision for r in direct)
    captures.extend(("problem" if reply["status"] == 400 else "line", reply) for reply in direct)

    # Workflow-only refinements without nested command checks. Validate both
    # fields in declaration order before even looking up the empty key.
    temp.write_text(source.replace("def StoreKeys := shape { order : text, sku : text }", """
abbrev Name : Refinement where
  id := "store/name"
  revision := 1
  code := "name.size"
  message := "Expected one to four code units."
  bounds := .length 1 4

open scoped Cohesive.Schema in
def StoreKeys := schema { order : Name, sku : Name }"""))
    run(CLI, "build", "--browser", temp, alternate)
    revision = json.loads(alternate.read_bytes())["sha256"]
    with serve(directory, RUNTIME, "run", alternate) as (_, _, port):
        status, body, _ = call("/ready", "POST", {"sku": "ab😀c", "order": ""})
        assert status == 422 and [(e["path"], e["code"]) for e in body["errors"]] == [
            ("/order", "name.size"), ("/sku", "name.size")]
        assert call("/ready", "POST", keys)[1] == {"outcome": "Unknown"}

    # A real scheduled process links in Lean. The local runtime refuses to
    # publish it even if no endpoint currently exposes that workflow.
    temp.write_text(source.replace("def store : Application", """
def pending : Workflow CheckRequest CheckResult :=
  workflow "store/pending" 1 fun item => do
    Workflow.Script.checkpoint
    require exists stockSummary(item.sku) else .unknown
    return .present
def store : Application""").replace("[check, fulfill, ready]", "[check, fulfill, ready, pending]"))
    run(CLI, "build", temp, alternate, error="requires a scheduler")

    # Compile the very same declarations as Lean's reference interpreter.
    probes = Path("Tests/References.lean").read_text().split("-- Begin shared runtime probes")[1]
    extra = probes.split("-- End shared runtime probes")[0]
    temp.write_text(source.replace("def store : Application", extra + "def store : Application")
                    .replace("workflows := [check, fulfill, ready]", "workflows := [check, fulfill, ready, batch, eitherRow]")
                    .replace("endpoints := [", '''endpoints := [
    .post "batch" "/batch" batch, .post "either" "/either" eitherRow,''')
                    .replace('row{ sku := "sku1", partition := "local", available := 5 }',
                             'row{ sku := "sku1", partition := "local", available := 5 }, '
                             'row{ sku := "sku2", partition := "local", available := 5 }'))
    run(CLI, "build", "--browser", temp, alternate, error="workflow.units: unbounded integer")
    run(CLI, "build", temp, alternate)
    revision = json.loads(alternate.read_bytes())["sha256"]
    with serve(directory, RUNTIME, "run", alternate) as (_, _, port):
        args = {"first": "sku1", "second": "sku2", "units": 2}
        assert call("/either", "POST", keys)[1] == {"outcome": "Present"}
        assert call("/ready", "POST", keys)[1] == {"outcome": "Unknown"}
        for bad in [{"second": "sku1"}, {"units": 0}, {"units": "2"}, {"first": "bad/key"}]:
            assert call("/batch", "POST", args | bad)[0] == 400
        assert call("/batch", "POST", args | {"units": 5, "second": "skip"})[1] == {"outcome": "Present"}
        assert call("/batch", "POST", args | {"units": 5})[1] == {"outcome": "Unknown"}
        assert [call("/inventory/" + sku)[1]["available"] for sku in ["sku1", "sku2"]] == [5, 5]
        assert call("/batch", "POST", args)[1] == {"outcome": "Present"}
        assert [call("/inventory/" + sku)[1]["available"] for sku in ["sku1", "sku2"]] == [3, 4]
        # The failed branch leaves the independent successful commit visible.
        assert call("/batch", "POST", args | {"second": "missing"})[1] == {"failed": True, "outcome": "Unknown"}
        assert call("/inventory/sku1")[1]["available"] == 1

    # Change each definition once. Every use must be pinned by lowering,
    # including nested steps and both protocol projections.
    updated = source.replace('workflow "store/fulfill" 2', 'workflow "store/fulfill" 9')
    updated = updated.replace('transition "inventory/reserve" 1',
                              'transition "inventory/reserve" 9')
    updated = updated.replace('query Order "orders/summary" 1', 'query Order "orders/summary" 9')
    temp.write_text(updated)
    run(CLI, "build", temp, artifact)
    linked = json.loads(artifact.read_bytes())["model"]
    workflow, body = linked["workflows"][1]
    read, present, _ = body["entry"]["perform"]
    query = read["evaluateRelation"][0]
    command = present["perform"][0]["invokeTransition"][0]
    assert workflow == {"id": "store/fulfill", "revision": 9}
    assert query == {"id": "orders/summary", "revision": 9}
    assert command == {"id": "inventory/reserve", "revision": 9}
    http_targets = {e["http"][0]: e["http"][2] for e in linked["endpoints"] if "http" in e}
    stdio = dict(e["jsonLines"] for e in linked["endpoints"] if "jsonLines" in e)
    assert http_targets["fulfill"] == stdio["fulfill"] == workflow
    assert http_targets["order"] == stdio["order"] == query
    assert http_targets["reserve"] == command

    temp.write_text(source.replace('transitions := [submit]', 'transitions := [.pack { submit with revision := 9 }]'))
    run(CLI, "verify", temp, error="stale target")
    temp.write_text(source.replace('"/check"', '"/orders/one/submit"'))
    run(CLI, "verify", temp, error="ambiguous route")
    temp.write_text(source.replace('call reserve(request.sku) { quantity := request.quantity }', 'call reserve(request.sku) { quantity := 0 }'))
    run(CLI, "verify", temp, error="invalid workflow command")
    temp.write_text(source)
    with serve(directory, CLI, "dev", temp) as (proc, log, port):
        revision = post(port, "", b"", "/orders")[2]
        assert call("/fulfill", "POST", request)[1]["outcome"] == "Submitted"
        start = len(log.read_text())
        temp.write_text(source.replace('"/inventory/{id}"', '"/stock/{id}"'))
        wait_for(proc, log, "published", start)
        status, _, current = call("/stock/sku1")
        assert status == 412
        revision = current
        assert call("/stock/sku1")[1]["available"] == 3
        assert call("/orders/1")[1]["status"] == "Submitted"
        start = len(log.read_text())
        temp.write_text(source.replace('invariant := .lit true',
                        'invariant := transitionExpr% entity.status == .draft')
                       .replace('set status := .submitted', 'set status := .draft'))
        wait_for(proc, log, "retained entity", start)
        assert call("/stock/sku1") == (200, {"sku":"sku1","available":3}, revision)
    print("Lean workflow, HTTP, JSON Lines, cross-root compensation and publication passed")


def check_order_service(directory):
    entry = EXAMPLES / "OrderService.lean"
    artifact = directory / "orderservice.cohesive"
    run(CLI, "build", "--browser", entry, artifact)
    doc = json.loads(artifact.read_bytes())
    model, revision = doc["model"], doc["sha256"]
    module, = model["entities"]
    (_, initial), = module["creates"]
    for field, value, message in [
        ("revision", 99, "unresolved target"),
        ("initial", initial | {"partition": "other"}, "initializer key"),
        ("initial", initial | {"id": "chosen"}, "initializer key"),
        ("initial", initial | {"status": "unknown"}, "unknown orders/status"),
        ("path", "/orders/one/submit", "ambiguous route"),
        ("path", "/orders/..", "invalid literal POST path"),
        ("projection", None, "requires a point read"),
    ]:
        candidate = copy.deepcopy(model)
        create = candidate["endpoints"][1]["http"]
        if field == "initial":
            candidate["entities"][0]["creates"][0][1] = value
        elif field == "revision":
            create[2]["revision"] = value
        elif field == "path":
            create[1] = value
        else:
            decision = decision_parts(candidate)[2]
            decision[4] = decision[2]
        write_model(artifact, candidate)
        run(RUNTIME, "run", artifact, error=message)
    for edit, message in [
        ({"command": [["request", "text"]]}, "command must be empty"),
        ({"invariant": {"lit": False}}, "unsafe collection initializer"),
        ({"responses": [["submitted", 409], ["notDraft", 200]]}, "2xx success"),
    ]:
        write_decision(artifact, model, edit)
        run(RUNTIME, "run", artifact, error=message)

    def call(method, path, body=None, pin=None):
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
        try:
            conn.request(method, path, body, {"x-cohesive-revision": pin or revision})
            response = conn.getresponse()
            assert response.getheader("x-cohesive-revision") == revision
            assert response.getheader("cache-control") == "no-store"
            return response.status, json.loads(response.read())
        finally:
            conn.close()

    # The adapter must skip a colliding seed without replacing it.
    seed = initial | {"id": "1", "status": "Submitted"}
    write_decision(artifact, model, {"seeds": [["1", seed]]})
    revision = json.loads(artifact.read_bytes())["sha256"]
    with serve(directory, RUNTIME, "run", artifact) as (_, _, port):
        assert call("POST", "/orders", pin="stale")[0] == 412
        assert call("POST", "/orders", b'{"partition":"other"}')[0] == 400
        assert call("GET", "/orders")[0] == 405
        assert call("GET", "/orders/missing")[0] == 404
        assert call("POST", "/orders/missing/submit")[0] == 404
        with concurrent.futures.ThreadPoolExecutor(max_workers=12) as pool:
            created = list(pool.map(lambda _: call("POST", "/orders"), range(24)))
            assert all(status == 201 and set(body) == {"id"} for status, body in created)
            ids = {body["id"] for _, body in created}
            assert len(ids) == 24 and "1" not in ids
            assert call("GET", "/orders/1") == (200, {"id": "1", "status": "Submitted"})
            for key in ids:
                assert call("GET", f"/orders/{key}") == (200, {"id": key, "status": "Draft"})
            key = created[0][1]["id"]
            url = f"/orders/{key}"
            submit = url + "/submit"
            assert call("POST", submit, b"{}")[0] == 400
            assert call("POST", submit, pin="stale")[0] == 412
            results = list(pool.map(lambda _: call("POST", submit), range(24)))
        accepted, rejected = map(json.loads, run("lake", "env", "lean", "--run", entry,
                                                "fixtures", key).stdout.splitlines())
        projected = {"id": key, "status": accepted["after"]["status"]}
        assert results.count((200, projected)) == 1
        assert results.count((409, {"code": rejected["outcome"]})) == 23
        assert call("GET", url + "?partition=other") == (200, projected)
    # Reload a new route without losing dynamic rows or resetting ID allocation.
    temp = directory / "OrderService.lean"
    source = inline_shared(entry)
    temp.write_text(source.replace('"/orders"', '"/orders/x/submit"'))
    run(CLI, "verify", temp, error="ambiguous route")
    temp.write_text(source)
    with serve(directory, CLI, "dev", temp) as (proc, log, port):
        def create(path):
            status, result, rev = post(port, "", b"", path)
            assert status == 201
            return result["id"], rev
        key, previous = create("/orders")
        start = len(log.read_text())
        temp.write_text(source.replace('"/orders"', '"/new"'))
        wait_for(proc, log, "published", start)
        new, revision = create("/new")
        assert new != key and revision != previous
        assert call("GET", f"/orders/{key}") == (200, {"id": key, "status": "Draft"})
        assert call("POST", "/new", pin=previous)[0] == 412
    print("Order creation, scoped projection, direct submission, concurrency and reload passed")


def check_inventory(directory):
    entry = EXAMPLES / "Inventory.lean"
    run("lake", "build", "Examples.Proofs.Inventory")
    path = directory / "inventory.cohesive"
    run(CLI, "build", entry, path)
    original = path.read_bytes()
    model = json.loads(original)["model"]
    _, op, route = decision_parts(model)
    assert op["version"] == 7
    cases = [json.loads(line) for line in run("lake", "env", "lean", "--run",
             entry, "fixtures").stdout.splitlines()]
    assert len(cases) == 28
    assert [row["after"]["available"] for row in cases[:2]] == [3, 5]
    status = {"Reserved": 200, "Released": 200, "InvalidQuantity": 422,
              "InsufficientStock": 409, "CapacityExceeded": 409}
    assert {case["outcome"] for case in cases} == set(status)
    present, absent = map(json.loads, run("lake", "env", "lean", "--run", entry, "reads").stdout.splitlines())
    assert present == {"sku": "sku1", "available": 5} and absent is None
    revision = json.loads(original)["sha256"]

    def get(url="/inventory/sku1", expected=None):
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
        try:
            conn.request("GET", url, headers={"x-cohesive-revision": revision if expected is None else expected})
            r = conn.getresponse()
            assert r.getheader("x-cohesive-revision") == revision
            if r.status == 200:
                assert r.getheader("cache-control") == "no-store"
            return r.status, json.loads(r.read())
        finally:
            conn.close()

    def adjust(partition, cmd):
        return post(port, "sku1", cmd, route[1].replace("{partition}", partition))

    with serve(directory, RUNTIME, "run", path) as (_, _, port):
        assert get() == (200, present)
        assert get("/inventory/missing")[0] == 404
        assert get("/inventory/sku1?partition=east") == (200, present)
        assert get("/inventory/east/sku1")[0] == 404
        assert get(expected="stale")[0] == 412
        assert post(port, "sku1", {}, "/inventory/{id}")[0] == 405
        for qty in [2**31, -2**31 - 1, 2**63]:
            code, result, _ = adjust("west", {"change": "Release", "quantity": qty})
            assert code == 422 and result["errors"][0]["path"] == "/quantity"
        for case in cases:
            projection = case.pop("read")
            before, cmd = case.pop("before"), case.pop("command")
            code, actual, _ = adjust(before["partition"], cmd)
            assert code == status[case["outcome"]] and actual == case, (case, actual)
            assert get() == (200, projection)
            assert 0 <= actual["after"]["available"] < 2**31
            if not actual["applied"]:
                assert actual["after"] == before and not actual["emissions"]
        # The west partition finishes at five. Only two concurrent reservations of two can succeed.
        start = threading.Barrier(10, timeout=10)

        def reserve(_):
            start.wait()
            return adjust("west", {"change": "Reserve", "quantity": 2})

        def observe():
            start.wait()
            values = []
            for _ in range(8):
                code, row = get()
                assert code == 200 and row == {"sku": "sku1", "available": row["available"]}
                values.append(row["available"])
            # Each reader issues sequential requests. A completed reserve cannot disappear.
            assert set(values) <= {5, 3, 1} and values == sorted(values, reverse=True), values

        with concurrent.futures.ThreadPoolExecutor(10) as pool:
            readers = [pool.submit(observe) for _ in range(2)]
            results = list(pool.map(reserve, range(8)))
            for reader in readers:
                reader.result()
        assert sorted(r[1]["after"]["available"] for r in results if r[0] == 200) == [1, 3]
        assert sum(r[0] == 409 for r in results) == 6
        assert get() == (200, {"sku": "sku1", "available": 1})

    query, = model["entities"][0]["queries"]
    bad = directory / "read.cohesive"
    for patch, error in [
        ({"partition": ""}, "application requires a partition"),
        ({"path": "/stock"}, "GET requires /{id}"),
        ({"query": query | {"id": ""}}, "requires an identity"),
        ({"query": query | {"revision": 0}}, "requires an identity"),
        ({"path": "/{partition}/{id}"}, "unsupported GET path"),
        ({"path": "/a/../{id}"}, "unsupported GET path"),
        ({"query": query | {"targetRevision": 99}}, "unresolved root"),
        ({"query": query | {"target": "another"}}, "unresolved root"),
        ({"query": query | {"columns": []}}, "expected exactly one nonempty point projection"),
        ({"query": query | {"columns": [["sku", "missing"]]}}, "unknown field"),
        ({"query": query | {"columns": [["a", "sku"], ["a", "available"]]}}, "duplicate field"),
    ]:
        candidate = copy.deepcopy(model)
        if "query" in patch:
            candidate["entities"][0]["queries"][0] = patch["query"]
        elif "path" in patch:
            candidate["endpoints"][0]["http"][1] = patch["path"]
        else:
            candidate.update(patch)
        write_model(bad, candidate)
        run(RUNTIME, "run", bad, error=error)

    # Rebind the same root, rename a projected field and change the route in Lean only.
    source = entry.read_text()
    alternate = directory / "East.lean"
    alternate.write_text(source.replace('  partition := "west"\n', '  partition := "east"\n')
                         .replace('"/inventory/{id}"', '"/count/{id}"')
                         .replace("select { sku := entity.sku, available := entity.available }",
                                  "select { sku := entity.sku, units := entity.available }"))
    run(CLI, "build", alternate, bad)
    with serve(directory, RUNTIME, "run", bad) as (_, _, port):
        revision = json.loads(bad.read_bytes())["sha256"]
        assert get()[0] == 404
        east = json.loads(run("lake", "env", "lean", "--run", alternate, "reads").stdout.splitlines()[0])
        assert east == {"sku": "sku1", "units": 2**31 - 1}
        assert get("/count/sku1") == (200, east)

    # Both templates match this URL. GET uses the fixed partition and POST uses its key.
    shared = "/partitions/west/inventory/{id}/adjust"
    candidate = copy.deepcopy(model)
    candidate["endpoints"][0]["http"][1] = shared
    write_model(bad, candidate)
    with serve(directory, RUNTIME, "run", bad) as (_, _, port):
        revision = json.loads(bad.read_bytes())["sha256"]
        assert get(shared.format(id="sku1")) == (200, present)
        assert adjust("west", {"change": "Reserve", "quantity": 2})[0] == 200
        assert get(shared.format(id="sku1")) == (200, {"sku": "sku1", "available": 3})

    # An unsafe edit produces a replayed witness and cannot replace the deployed artifact.
    temp = directory / "UnsafeInventory.lean"
    temp.write_text("".join(line for line in source.splitlines(True) if "else .insufficientStock;" not in line))
    failure = run(CLI, "build", temp, path, error="invariant counterexample").stderr
    witness = json.loads(failure.split("invariant counterexample ")[1].splitlines()[0])
    n, q = witness["before"]["available"], witness["command"]["quantity"]
    assert witness["applied"] and witness["outcome"] == "Reserved" and 0 <= n < q
    assert witness["after"]["available"] == n - q < 0
    print("Replayed missing stock guard", witness)
    # The final result is mathematically unchanged, but the first addition can overflow.
    temp.write_text(source.replace("entity.available - cmd.quantity",
        "(entity.available + 9223372036854775807) - 9223372036854775807 - cmd.quantity"))
    run(CLI, "build", temp, path, error="possible signed 64-bit overflow")
    assert original == path.read_bytes()

    # Re-hash corrupt test models to reach admission and the defensive execution checks.
    bad = directory / "arithmetic.cohesive"
    for patch, error in [
        ({"version": 6}, "arithmetic requires a v7 transition"),
        ({"invariant": {"le": [{"add": [{"lit": 0}, {"lit": 1}]}, {"lit": 2}]}},
         "arithmetic requires a v7 transition"),
        ({"body": {"set": ["available", {"sub": [{"lit": 1}, {"lit": True}]}, {"ret": "reserved"}]}},
         "expected Integer"),
    ]:
        write_decision(bad, model, patch)
        run(RUNTIME, "run", bad, error=error)
    for operator, limit, name in [("add", 2**63 - 1, "addition"), ("sub", -2**63, "subtraction")]:
        # First candidate write must not leak if the next one fails.
        fail = {"set": ["available", {"lit": 0}, {"set": ["available",
                {operator: [{"lit": limit}, {"command": "quantity"}]}, {"ret": "reserved"}]}]}
        body = {"branch": [{"eq": [{"command": "quantity"}, {"lit": 1}]}, fail, op["body"]]}
        write_decision(bad, model, {"body": body})
        with serve(directory, RUNTIME, "run", bad) as (_, _, port):
            code, result, _ = adjust("west", {"change": "Reserve", "quantity": 1})
            assert code == 500 and result["code"] == "executionFailed" and name + " overflow" in result["error"]
            code, result, _ = adjust("west", {"change": "Reserve", "quantity": 2})
            assert code == 200 and result["after"]["available"] == 3
    print("Projected inventory reads, 28 decisions, compensation, concurrency and overflow checks passed")


def check_validation(directory):
    artifact = directory / "stock.cohesive"
    run(CLI, "build", STOCK, artifact)
    doc = json.loads(artifact.read_bytes())
    model = doc["model"]
    state, op, route = decision_parts(model)
    assert op["version"] == 4
    specs = op["refinements"]
    quantity, note = specs["schemas"]
    assert quantity["bounds"] == {"range": [1, 10000]} and note["bounds"] == {"length": [0, 8]}
    assert specs["state"] == specs["command"] == [
        ["low", quantity["id"]], ["high", quantity["id"]], ["note", note["id"]]]
    assert [r["code"] for r in op["validation"]["rules"]] == ["limits.order", "notify.count"]
    contract = op["validation"]
    rule = contract["rules"][0]
    bad = directory / "bad.cohesive"
    for patch, diagnostic in [
        ({"schemas": [quantity, quantity, note]}, "duplicate refinement"),
        ({"schemas": [quantity | {"revision": 0}, note]}, "invalid, unordered"),
        ({"schemas": [quantity | {"bounds": {"range": [2, 1]}}, note]}, "incompatible bounds"),
        ({"command": [["high", "missing"]]}, "unknown refinement"),
        ({"state": [["note", quantity["id"]]]}, "incompatible bounds"),
        ({"state": [specs["state"][0]] * 2}, "duplicate refinement binding"),
    ]:
        write_decision(bad, model, {"refinements": specs | patch})
        run(RUNTIME, "run", bad, error=diagnostic)
    huge = quantity | {"bounds": {"range": [1, 2 ** 53]}}
    write_decision(bad, model, {"refinements": specs | {"schemas": [huge, note]}})
    run(CLI, "types", bad, error="safe JavaScript integers")
    write_decision(bad, model, {"version": 3})
    run(RUNTIME, "run", bad, error="refinements require")
    for invalid in [{"low": 0}, {"note": "too long!"}]:
        write_decision(bad, model, {"seeds": [["x", state["seeds"][0][1] | invalid]]})
        run(RUNTIME, "run", bad, error="violates refinement")
    # Even a producer claiming successful verification cannot bypass candidate checks.
    write_decision(bad, model, {"body": {"set": ["low", {"lit": 0}, {"ret": "ok"}]}})
    with serve(directory, RUNTIME, "run", bad) as (_, _, port):
        assert post(port, "ready", {"low": 1, "high": 2, "notify": [{"name": "Jo"}]}, route[1])[0] == 500
    for patch, diagnostic in [
        ({"rules": [rule | {"field": "high", "code": "quantity.range"}]}, "duplicate input rule"),
        ({"rules": [rule | {"field": "absent"}]}, "unknown field"),
        ({"rules": [rule | {"test": {"predicate": {"entity": "locked"}}}]}, "unknown field"),
        ({"rules": [rule | {"test": {"predicate": {"lit": 1}}}]}, "expected Flag"),
        ({"rules": [rule | {"test": {"length": [1, 2]}}]}, "incompatible bounds"),
        ({"rules": [rule | {"field": "notify", "test": {"count": [3, 1]}}]}, "incompatible bounds"),
        ({"rules": [rule, rule]}, "duplicate input rule"),
        ({"defaults": contract["defaults"] * 2}, "duplicate default"),
        ({"defaults": [["note", "missing", False]]}, "invalid default"),
    ]:
        write_decision(bad, model, {"validation": contract | patch})
        run(RUNTIME, "run", bad, error=diagnostic)
    write_decision(bad, model, {"version": 2, "enums": []})
    run(RUNTIME, "run", bad, error="incompatible enum catalog")
    write_decision(bad, model, {"validation": None})
    run(RUNTIME, "run", bad, error="invalid type: null")
    without_validation = copy.deepcopy(model)
    del decision_parts(without_validation)[1]["validation"]
    write_model(bad, without_validation)
    run(RUNTIME, "run", bad, error="validation requires")
    entry = directory / "Stock.lean"
    source = STOCK.read_text()
    # Isolate the solver gate. The original theorem would reject the edit first.
    application = source.split("/-- Every admitted command")[0]
    entry.write_text(application.replace("cmd.low <= cmd.high", "cmd.low <= 0")
                     + "def main : IO Unit := stockApp.exportVerified\n")
    run(CLI, "verify", entry, error="unsatisfiable input predicates")
    for before, after, diagnostic in [
        ("stock/short-note", "stock/quantity", "conflicting definitions"),
        ("set note := cmd.note;", 'set note := "too long!";', "text length preservation"),
        ("set low := cmd.low;", "set low := 0;", "verification pending"),
    ]:
        entry.write_text(source.replace(before, after))
        run(CLI, "verify", entry, error=diagnostic)
    entry.write_text(source)
    run(CLI, "build", entry, bad)
    assert bad.read_bytes() == artifact.read_bytes()
    with serve(directory, CLI, "dev", entry) as (proc, log, port):
        start = len(log.read_text())
        entry.write_text(source.replace("revision := 1", "revision := 2"))
        wait_for(proc, log, "incompatible", start)
        assert post(port, "ready", {}, route[1])[2] == doc["sha256"]
    cases = [json.loads(line) for line in run("lake", "env", "lean", "--run",
             STOCK, "fixtures").stdout.splitlines()]
    assert len(cases) == 60
    with serve(directory, RUNTIME, "run", artifact) as (_, _, port):
        def submit(cmd, key="ready"):
            code, body, revision = post(port, key, cmd, route[1])
            assert revision == doc["sha256"]
            return code, body

        for case in cases:
            code, result = submit(case["command"])
            assert code == (422 if case["codes"] else 200), (case, result)
            assert [e["code"] for e in result.get("errors", [])] == case["codes"], (case, result)
        draft = {"low": 1, "high": 2, "notify": [{"name": "Jo"}]}
        assert submit(draft)[1]["emissions"] == [""]
        assert submit(draft | {"note": None})[1]["emissions"] == ["none"]
        code, result = submit(draft, "locked")
        assert code == 409 and not result["applied"] and result["outcome"] == "locked"
        code, result = submit({"high": 0, "note": False, "notify": [{}, 5]}, "locked")
        assert code == 422 and not result["truncated"]
        assert [(e["path"], e["code"]) for e in result["errors"]] == [
            ("/low", "required"), ("/note", "type"), ("/notify/0/name", "required"),
            ("/notify/1", "type"), ("/high", "quantity.range")]
        assert submit(None)[1]["errors"][0]["path"] == ""
        assert submit(draft | {"low": None})[1]["errors"][0]["code"] == "null"
        code, result = submit(draft | {"notify": [{}] * 40})
        captures.append(("issues", result))
        assert code == 422 and result["truncated"] and len(result["errors"]) == 32
        assert result["errors"][-1]["path"] == "/notify/31/name"
        assert post(port, "ready", b"{", route[1])[0] == 400
    # Every commit locks the row in this variant. An invalid note must leave it open.
    entry.write_text(source.replace("set low := cmd.low;", "set locked := true; set low := cmd.low;"))
    run(CLI, "build", entry, artifact)
    doc = json.loads(artifact.read_bytes())
    with serve(directory, RUNTIME, "run", artifact) as (_, _, port):
        ambiguous = br'{"low":1,"high":2,"notify":[{"name":"A","n\u0061me":"B"}]}'
        assert submit(ambiguous)[0] == 400
        code, issue = submit(draft | {"low": 1.5})
        assert code == 422 and issue["errors"][0]["path"] == "/low"
        assert submit(draft | {"note": "too long!"})[0] == 422
        assert submit(draft)[0] == 200
        assert submit(draft)[0] == 409
    print("60 Lean validation fixtures matched HTTP, with defaults, error budget and guard checks")


def check_live(directory, entry, artifact):
    cmd = {"ExpectedBlockers": 0}
    with serve(directory, CLI, "dev", entry) as (proc, log, port):
        with concurrent.futures.ThreadPoolExecutor(8) as pool:
            results = list(pool.map(lambda _: post(port, "ready", cmd), range(16)))
        outcomes = [body["outcome"] for _, body, _ in results]
        assert outcomes.count("ok") == 1 and outcomes.count("already-active") == 15
        assert post(port, "blocked", cmd)[0] == 409
        blocked = {"ExpectedBlockers": 1}
        assert post(port, "blocked", blocked)[0] == 422
        assert post(port, "absent", cmd)[0] == 404
        assert post(port, "ready", cmd | {"extra": {"ignored": True}})[0] == 200
        for bad in [{}, {"ExpectedBlockers": False}, {"ExpectedBlockers": 2**63}]:
            assert post(port, "ready", bad)[0] == 422

        def edit(source, marker):
            start = len(log.read_text())
            # Each assertion below describes one complete edit. Publish it
            # atomically so an intermediate empty file is never a test case.
            staged = entry.with_suffix(".saving")
            staged.write_text(source)
            staged.replace(entry)
            return wait_for(proc, log, marker, start)

        # A new rejection wins before the original stale guard.
        changed = SOURCE.replace("action := transition {", 'action := transition {\n    require cmd.ExpectedBlockers <= 0 else "stale";')
        started = time.perf_counter()
        print(edit(changed, "published").strip())
        code, body, revision = post(port, "blocked", blocked)
        assert code == 409 and body["outcome"] == "stale" and not body["after"]["Active"]
        assert revision != results[0][2]
        assert post(port, "ready", cmd)[1]["outcome"] == "already-active"
        print(f"edit_to_http={time.perf_counter()-started:.3f}s")

        unsafe = SOURCE.replace(GUARD, "").replace('("blocked", 422), ', '')
        tightened = SOURCE.replace("invariant := safe", "invariant := .eq (.left .here) (.lit false)")
        tightened = tightened.replace(GUARD, 'require entity.Active else "blocked";')
        for source, marker in [
            (tightened, "retained entity"),
            (SOURCE.replace("cmd.ExpectedBlockers", "cmd.NoSuchField"), "unknown field"),
            (SOURCE.replace('.external "Driver"', '.external "Other"'), "incompatible"),
            (unsafe, "invariant counterexample"),
        ]:
            message = edit(source, "retained previous revision")
            assert marker in message and entry.name in message, message
            assert post(port, "blocked", blocked) == (code, body, revision)
        witness = json.loads(message.split("invariant counterexample ", 1)[1].splitlines()[0])
        assert witness["after"]["Active"] and witness["after"]["RemainingBlockers"] != 0
        print("replayed in Lean", witness)
        previous = artifact.read_bytes()
        run(CLI, "build", entry, artifact, error="invariant counterexample")
        assert artifact.read_bytes() == previous
        edit(SOURCE, "published")
        assert post(port, "ready", cmd)[1]["outcome"] == "already-active"
        assert post(port, "blocked", blocked)[0] == 422


def main(directory):
    artifact = directory / "fleet.cohesive"
    entry = directory / "Fleet.lean"
    entry.write_text(SOURCE)
    run("lake", "build", "Cohesive.Portable")
    print(run("lake", "env", "lean", "--run", entry, "check").stdout.strip())
    run(CLI, "verify")  # Exercise the default example in the unpacked SDK.
    run(CLI, "build", entry, artifact)
    original = artifact.read_bytes()
    run(CLI, "build", entry, artifact)
    assert artifact.read_bytes() == original
    with serve(directory, RUNTIME, "run", artifact) as (_, _, port):
        status, body, revision = post(port, "ready", {"ExpectedBlockers": 0})
        assert revision == json.loads(original)["sha256"]
        assert status == 200 and body["emissions"] == ["pending", "activated"]
        assert body["after"]["Label"] == "active"
    check_artifact(directory, original)
    check_enums(directory)
    check_validation(directory)
    check_entities(directory)
    check_inventory(directory)
    check_order_service(directory)
    check_application(directory)
    if os.name == "posix":
        check_schedule(directory)
    observed = directory / "runtime-replies.json"
    observed.write_text(json.dumps(captures))
    run("lake", "env", "lean", "--run", "Tests/RuntimeCodecs.lean", observed)
    print(f"{len(captures)} runtime replies round-tripped through Lean")
    check_live(directory, entry, artifact)
    print("portable application checks passed")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=".") as tmp:
        main(Path(tmp))
