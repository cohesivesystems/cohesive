"""Independently restartable tender roles. Only the listener has journal access."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from copy import deepcopy
import json
import os
import secrets
import select
import sqlite3
import subprocess
from urllib.error import HTTPError
from urllib.request import Request, urlopen


def participants(binary, artifact, tmp, pg, sql, vectors):
    broker, carrier, manager = [p["role"]["id"] for p in vectors["program"]["participants"]]
    # A second database and a login without privileges on the coordinator tables.
    password = secrets.token_hex(24)
    sql(f"CREATE ROLE carrier LOGIN PASSWORD '{password}'; CREATE DATABASE carrier OWNER carrier;")
    carrier_url = f"postgres://carrier:{password}@" + pg.split("@", 1)[1].replace("/postgres?", "/carrier?")
    stores = {broker: ("broker", tmp / "broker.db"), carrier: ("carrier", carrier_url),
              manager: ("pricing", tmp / "pricing.db"), None: ("tenders", pg)}
    for role in (broker, manager):
        stores[role][1].touch()
    base = [binary, "protocol", artifact]

    def env(role):
        alias, resource = stores[role]
        clean = {k: v for k, v in os.environ.items() if not k.startswith("COHESIVE_")}
        return clean | {"COHESIVE_RESOURCE_" + alias: str(resource)}

    def run(op, who=None, *args, body=None, error=None):
        auth = op in ("exchange", "start", "timeout", "status")
        cmd = base + [op, instance] + ([who] if who else []) + list(args)
        r = subprocess.run(cmd, input=json.dumps(body), capture_output=True,
                           env=env(None if auth else who), timeout=20, text=True)
        if error:
            assert r.returncode and error in r.stderr, (op, r.stderr)
        else:
            assert r.returncode == 0, (op, r.stderr)
            return json.loads(r.stdout)

    def intent(flow):
        # Pick the first admitted occurrence of this direction from Lean.
        accepted = (step["observation"] for step in vectors["paths"][0]["steps"]
                    if "expected" in step and step["observation"]["input"] != "timeout")
        o = deepcopy(next(o for o in accepted if o["input"]["message"]["flow"]["id"] == flow))
        del o["timeMs"]
        o["ticket"]["instanceId"] = instance
        return o

    @contextmanager
    def listener(who):
        token = secrets.token_hex(24)
        with subprocess.Popen(base + ["listen", instance, who, "0"], stdout=subprocess.PIPE,
                              text=True, env=env(None) | {"COHESIVE_PROTOCOL_TOKEN": token}) as p:
            try:
                assert select.select([p.stdout], [], [], 10)[0], "listener startup timed out"
                url = p.stdout.readline().strip()
                assert url.startswith("http://127.0.0.1:"), url

                def send(body, credential=token, error=None):
                    headers = {"Authorization": "Bearer " + credential, "Content-Type": "application/json"}
                    try:
                        with urlopen(Request(url, json.dumps(body).encode(), headers), timeout=10) as r:
                            assert error is None and r.headers["Cache-Control"] == "no-store"
                            return json.load(r)
                    except HTTPError as exc:
                        assert exc.code == error, (error, exc.code)
                yield send
            finally:
                p.terminate()
                p.wait(timeout=10)

    def sync(role, time="10"):
        req = run("request", role)
        reply = run("exchange", role, time, body=req)
        return run("confirm", role, body=reply)["latest"]

    instance = "roles"
    run("start", None, "10")
    offer = intent("tender/offer")
    run("stage", broker, body=offer, error="pollFirst")
    initial = sync(broker)
    run("stage", broker, body=offer)
    run("stage", broker, body=offer)
    forged = deepcopy(offer)
    forged["input"]["message"]["id"] = "different"
    run("stage", broker, body=forged, error="busy")
    run("confirm", broker, body=initial, error="unmatchedReply")
    req = run("request", broker)
    with listener(broker) as send:
        send(req, credential="bad", error=401)
        send(run("request", manager), error=422)
        send(dict(req, pin="changed"), error=422)
        ack = send(req)
    # Lose the response and restart both processes. The sender's ticket
    # and coordinator time must survive the retry.
    assert run("request", broker) == req
    with listener(broker) as send:
        assert send(req) == ack
    with sqlite3.connect(stores[broker][1], isolation_level=None) as db:
        db.execute("""CREATE TRIGGER fail BEFORE UPDATE ON cohesive_sync_heads
                      BEGIN SELECT RAISE(ABORT, 'injected failure'); END""")
        run("confirm", broker, body=ack, error="failed")
        db.execute("DROP TRIGGER fail")
    assert run("request", broker) == req
    damaged = deepcopy(ack)
    damaged["view"]["messages"] = []
    run("confirm", broker, body=damaged, error="missingReceipt")
    run("confirm", manager, body=ack, error="wrongTarget")
    run("confirm", broker, body=ack)
    run("confirm", broker, body=ack)
    run("confirm", broker, body=initial, error="regression")
    assert run("inbox", broker) == {"latest": ack}
    assert not sync(manager)["view"]["messages"]
    view = sync(carrier)["view"]
    assert len(view["messages"]) == 1
    proposal = intent("tender/counter")
    forged = deepcopy(proposal)
    forged["input"]["message"]["id"] = "quote"
    run("stage", carrier, body=forged)
    assert sync(carrier, str(view["deadlineMs"]))["rejection"] == "conflict"
    run("stage", carrier, body=proposal)
    with listener(carrier) as send:
        request = run("request", carrier)
        with ThreadPoolExecutor(max_workers=2) as workers:
            first, second = workers.map(send, [request, request])
        assert first == second
        run("confirm", carrier, body=first)
    forward = sync(broker)["view"]["forward"]
    ask = intent("rate/review")
    assert ask["input"]["message"]["payload"] == forward
    forged = deepcopy(ask)
    forged["input"]["message"]["payload"]["cents"] += 1
    run("stage", broker, body=forged, error="changedPayload")
    run("stage", broker, body=ask)
    sync(broker, str(view["deadlineMs"]))
    task = sync(manager)["view"]
    assert len(task["messages"]) == 1 and "deadlineMs" not in task
    run("stage", manager, body=intent("rate/approve"))
    sync(manager, str(view["deadlineMs"] + 365 * 86400000))
    assert run("status")["state"]["finish"]["outcome"] == "approved"
    assert len(sync(carrier)["view"]["messages"]) == 2

    instance = "disconnected"
    run("start", None, "10")
    sync(broker)
    run("stage", broker, body=intent("tender/offer"))
    sync(broker, "20")
    view = sync(carrier)["view"]
    run("stage", carrier, body=intent("tender/counter"))
    late = run("request", carrier)
    run("exchange", carrier, str(view["deadlineMs"] + 1), body=late, error="late")
    assert run("request", carrier) == late
    run("timeout", body={"ticket": view["ticket"], "input": "timeout", "timeMs": view["deadlineMs"]})
    lost = sync(carrier, str(view["deadlineMs"] + 2))
    assert lost["rejection"] == "stale" and len(lost["view"]["messages"]) == 1
    assert "pending" not in run("inbox", carrier)
    assert run("status")["state"]["finish"]["outcome"] == "expired"
    print("Role-local SQLite/PostgreSQL recovery, HTTP retries and offline timeout passed")
