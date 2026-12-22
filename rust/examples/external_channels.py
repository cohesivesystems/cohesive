"""Four independently launched hosts. Only the fault injector forwards an HTTP frame."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
from copy import deepcopy
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import secrets
import select
import subprocess
import tempfile

from participant_application import EFFECT_POLICY, ROOT, package, temporary_postgres

TARGET = ROOT / "rust/target"
HOST = TARGET / "release/cohesive-runtime"
AUTHORITY = TARGET / "tendercarrier-protocol.cohesive"
APP = TARGET / "tendercarrier.cohesive"
ROLES = {name: TARGET / f"tender-{name}.cohesive" for name in ("broker", "carrier", "manager")}
CLEAN = {k: v for k, v in os.environ.items() if not k.startswith("COHESIVE_")}


def run(env, *args, body=None, error=None):
    result = subprocess.run([HOST, *args], env=CLEAN | env, input=json.dumps(body),
                            timeout=20, text=True, capture_output=True)
    if error:
        assert result.returncode and error in result.stderr, (args, result.stderr)
    else:
        assert not result.returncode, (args, result.stderr)
        if result.stdout.strip():
            return json.loads(result.stdout)


@contextmanager
def listener(authority, info, tokens, protocol=AUTHORITY):
    grants = {name: ("t1", meta["role"]) for name, meta in info.items()}
    grants["other"] = ("t2", info["broker"]["role"])
    scopes = [item for alias, (instance, role) in grants.items() for item in (instance, role, alias)]
    env = {f"COHESIVE_PROTOCOL_TOKEN_{k}": v for k, v in tokens.items()}
    with subprocess.Popen([HOST, "protocol", protocol, "serve", "0", *scopes],
                          env=CLEAN | authority | env, text=True, stdout=subprocess.PIPE) as child:
        try:
            assert select.select([child.stdout], [], [], 15)[0], "coordinator startup timed out"
            url = child.stdout.readline().strip()
            assert url.startswith("http://127.0.0.1:") and url.endswith("/exchange"), url
            yield url.removeprefix("http://").removesuffix("/exchange")
        finally:
            child.terminate()
            child.wait(timeout=10)


def lose_reply(endpoint, send):
    """Let the authoritative commit succeed, then close the connection before returning a byte."""
    committed = []

    class Drop(BaseHTTPRequestHandler):
        def do_POST(self):
            with closing(HTTPConnection(endpoint, timeout=10)) as remote:
                remote.request("POST", self.path, self.rfile.read(int(self.headers["Content-Length"])),
                               {"Authorization": self.headers["Authorization"]})
                response = remote.getresponse()
                assert response.status == 200
                committed.append(json.loads(response.read()))
            self.close_connection = True

    with HTTPServer(("127.0.0.1", 0), Drop) as proxy, ThreadPoolExecutor(1) as executor:
        proxy.timeout = 12
        forwarded = executor.submit(proxy.handle_request)
        send(f"127.0.0.1:{proxy.server_port}")
        forwarded.result()
    assert len(committed) == 1
    return committed[0]


def participants(tmp, pg, deployment, protocol, roles):
    info = {name: run({}, "participant", file, "explain") for name, file in roles.items()}
    assert {m["pin"] for m in info.values()} == {json.loads(protocol.read_text())["sha256"]}
    tokens = {role: secrets.token_hex(24) for role in [*roles, "other"]}
    local = {}
    for name, meta in info.items():
        store = tmp / (name + ".db")
        if name != "carrier":
            store.touch()
        local[name] = {"COHESIVE_RESOURCE_" + meta["resource"]: pg if name == "carrier" else str(store)}

    def inbox(name):
        return run(local[name], "participant", roles[name], "inbox", "t1")

    def stage(name, flow, payload, reply=None, error=None):
        view = inbox(name)["latest"]["view"]
        contract = next(target for target in view["send"] if target["id"] == flow)
        message = {"id": flow, "sender": view["role"], "flow": contract, "payload": payload}
        if reply is not None:
            message.update(id=f"{flow}-{view['ticket']['position']}", inReplyTo=reply)
        return run(local[name], "participant", roles[name], "stage", "t1", error=error,
                   body={"ticket": view["ticket"], "input": {"message": message}})

    def connection(name, endpoint, token=None):
        return local[name] | {"COHESIVE_PROTOCOL_TOKEN": tokens[token or name],
                              "COHESIVE_CHANNEL_" + info[name]["endpoint"]: endpoint}

    def sync(name, endpoint, token=None, error=None, owner=True):
        env = connection(name, endpoint, token)
        app = [deployment] if name == "carrier" and owner else []
        return run(env, "participant", roles[name], "sync", "t1", *app, error=error)

    return info, tokens, local, inbox, stage, connection, sync


def qualify(tmp, authority, pg, sql):
    info, tokens, local, inbox, stage, connection, sync = participants(tmp, pg, APP, AUTHORITY, ROLES)
    # A changed transport profile must fail admission before resource resolution.
    bad = tmp / "bad.cohesive"
    model = json.loads(ROLES["broker"].read_text())["model"]
    for fields, value, reason in [
        ("role/revision", 2, "unboundRole"), ("endpoint", "bad/url", "invalidEndpoint"),
        ("timeoutMs", 0, "invalidTimeout"), ("channel/settings", {"other": 1}, "invalidSettings"),
        ("channel/profile/provider/revision", 2, "unavailable adapter"),
        ("channel/profile/capabilities/requestBytes", 1, "capabilities differ"),
    ]:
        changed = deepcopy(model)
        target = changed
        *path, field = fields.split("/")
        for key in path:
            target = target[key]
        target[field] = value
        package(bad, changed)
        run({}, "participant", bad, "explain", error=reason)

    seed = tmp / "seed.json"
    seed.write_text(json.dumps({"bids": [{"id": "t1"}]}))
    run(local["carrier"] | {"COHESIVE_SETUP": "1"}, "seed", APP, seed)
    run(local["carrier"], "install-effects", APP, body=EFFECT_POLICY)
    for instance in ("t1", "t2"):
        run(authority, "protocol", AUTHORITY, "start", instance, "10")

    run(authority | {"COHESIVE_PROTOCOL_TOKEN_duplicate": tokens["broker"]},
        "protocol", AUTHORITY, "serve", "0", "t1", info["broker"]["role"], "duplicate",
        "t2", info["broker"]["role"], "duplicate", error="duplicate protocol credential")

    with listener(authority, info, tokens) as endpoint:
        run(connection("broker", endpoint) | {"COHESIVE_PROTOCOL_TOKEN": "unknown"},
            "participant", ROLES["broker"], "sync", "t1", error="exchangeStatus 401")
        sync("broker", endpoint)
        stage("broker", "tender/offer", {"cents": 20000})
        pending = inbox("broker")
        sync("broker", endpoint, token="manager", error="exchangeStatus 422")
        sync("broker", endpoint, token="other", error="exchangeStatus 422")
        sync("broker", "192.0.2.1:80", error="expectedLoopback")
        accepted = lose_reply(endpoint, lambda addr: sync("broker", addr, error="exchangeInterrupted"))
        assert accepted["request"]["pending"] == pending["pending"]
        assert inbox("broker") == pending
        sync("carrier", endpoint, owner=False, error="applicationRequired")
        # Failure of the last local write must also roll back the earlier
        # entity mutation and admission, even though HTTP returned success.
        sql("ALTER TABLE public.cohesive_sync_publications ADD CONSTRAINT fault CHECK(false) NOT VALID")
        try:
            sync("carrier", endpoint, error="23514")
        finally:
            sql("ALTER TABLE public.cohesive_sync_publications DROP CONSTRAINT fault")
        assert sql("SELECT count(*) FROM cohesive.invocations") == "0"
        assert sql("SELECT body->>'offered' FROM cohesive.entities") == "0"

    # The authority and every client restart. No shared application data,
    # transport session, pending request file or Python reply relay is used.
    with listener(authority, info, tokens) as endpoint:
        with ThreadPoolExecutor(2) as workers:
            a, b = workers.map(lambda _: sync("carrier", endpoint), range(2))
        assert a == b and a["settlements"][0][0]["applied"]
        assert sql("SELECT count(*) FROM cohesive.invocations") == "1"
        assert sql("SELECT body->>'offered' FROM cohesive.entities") == "20000"
        run(local["carrier"], "dispatch-pending", APP)
        assert sql("SELECT body->>'reviewing' FROM cohesive.entities") == "true"
        pending = inbox("carrier")
        message = pending["pending"]["input"]["message"]
        assert message["flow"]["id"] == "tender/counter" and message["payload"] == {"cents": 21000}
        accepted = lose_reply(endpoint, lambda addr: sync("carrier", addr, error="exchangeInterrupted"))
        assert accepted["request"]["pending"] == pending["pending"]
        assert inbox("carrier") == pending
        settled = sync("carrier", endpoint)
        assert "pending" not in settled
        # Restart the workflow only after delivery. Replay must use its
        # receipt even though the conversation has advanced by then.
        assert run(local["carrier"], "dispatch-pending", APP)
        assert not run(local["carrier"], "dispatch-pending", APP)
        assert inbox("carrier") == settled
        assert sql("SELECT outcome FROM cohesive.invocations") == "ok"
        # Repackage only the physical channel. A new alias and budget must
        # still be able to settle the exact intent in the old mailbox.
        moved = tmp / "moved.cohesive"
        package(moved, model | {"endpoint": "backup", "timeoutMs": 9000})
        assert run({}, "participant", moved, "explain")["pin"] == info["broker"]["pin"]
        broker = run(local["broker"] | {"COHESIVE_CHANNEL_backup": endpoint,
                                        "COHESIVE_PROTOCOL_TOKEN": tokens["broker"]},
                     "participant", moved, "sync", "t1")
        assert broker == inbox("broker")
        assert "pending" not in broker and len(broker["latest"]["view"]["messages"]) == 2
        # A passive worker sees no negotiation payloads. It must keep polling
        # during a hidden phase and admit the later request without a restart.
        with subprocess.Popen([HOST, "participant", ROLES["manager"], "follow", "t1", "100"],
                              env=CLEAN | connection("manager", endpoint),
                              text=True, stdout=subprocess.PIPE) as worker:
            def progress():
                assert select.select([worker.stdout], [], [], 15)[0], "manager stalled"
                return json.loads(worker.stdout.readline())["position"]

            try:
                assert progress() == 2
                assert inbox("manager")["latest"]["view"]["messages"] == []
                stage("broker", "rate/review", broker["latest"]["view"]["forward"])
                sync("broker", endpoint)
                assert progress() == 3
            finally:
                worker.terminate()
                worker.wait(timeout=10)
        assert len(inbox("manager")["latest"]["view"]["messages"]) == 1
        stage("manager", "rate/approve", {})
        sync("manager", endpoint)
        assert len(sync("carrier", endpoint)["latest"]["view"]["messages"]) == 2
    status = run(authority, "protocol", AUTHORITY, "status", "t1")
    assert status["state"] == {"finish": {"outcome": "approved"}}, status
    print("External tender passed with isolated roles, lost reply, rollback and restart")


def qualify_rounds(tmp, authority, pg, sql):
    app = TARGET / "tenderrounds.cohesive"
    protocol = TARGET / "tenderrounds-protocol.cohesive"
    roles = {name: TARGET / f"rounds-{name}.cohesive" for name in ROLES}
    info, tokens, local, inbox, stage, _, sync = participants(tmp, pg, app, protocol, roles)
    carrier = local["carrier"]

    # Recomputing the frame cannot make an incompatible response port valid.
    bad = tmp / "bad.cohesive"
    model = json.loads(app.read_text())["model"]
    for field in ("sender", "receiver"):
        edited = deepcopy(model)
        turn = edited["program"]["workflows"][0][1]["entry"]["perform"][1]["protocolTurn"]
        turn[3][field]["revision"] += 1
        package(bad, edited)
        run({}, "inspect-infra", bad, error="invalidReplyPort")

    seed = tmp / "seed.json"
    cases = ("t1", "t2", "t3", "t4")
    seed.write_text(json.dumps({"bids": [{"id": case} for case in cases]}))
    run(carrier | {"COHESIVE_SETUP": "1"}, "seed", app, seed)
    run(carrier, "install-effects", app, body=EFFECT_POLICY)

    def dispatch():
        return run(carrier, "dispatch-pending", app)

    def ask(cents):
        assert dispatch()
        assert not dispatch()
        message = inbox("carrier")["pending"]["input"]["message"]
        assert message["flow"]["id"] == "tender/ask" and message["payload"] == {"cents": cents}
        route = message["replyTo"]
        assert route["registration"] == message["id"] and route["message"]["id"] == "tender/revised"
        return route

    for instance in cases:
        run(authority, "protocol", protocol, "start", instance, "10")
    with listener(authority, info, tokens, protocol) as endpoint:
        sync("broker", endpoint)
        stage("broker", "tender/offer", {"cents": 20000})
        offer = inbox("broker")["pending"]
        sync("broker", endpoint)
        sync("carrier", endpoint)
        first = ask(21000)
        # A response races the lost ACK. One poll must settle both turns.
        lose_reply(endpoint, lambda addr: sync("carrier", addr, error="exchangeInterrupted"))
        sync("broker", endpoint)
        stage("broker", "tender/revised", {"cents": 20200}, first)
        sync("broker", endpoint)

    with listener(authority, info, tokens, protocol) as endpoint:
        sql("ALTER TABLE public.cohesive_sync_publications ADD CONSTRAINT fault CHECK(false) NOT VALID")
        try:
            sync("carrier", endpoint, error="23514")
        finally:
            sql("ALTER TABLE public.cohesive_sync_publications DROP CONSTRAINT fault")
        assert not dispatch() and inbox("carrier")["pending"]
        sync("carrier", endpoint)
        second = ask(20500)
        assert first != second
        sync("carrier", endpoint)
        assert not dispatch()  # An echo alone must never resume the workflow.
        sync("broker", endpoint)
        stage("broker", "tender/revised", {"cents": 20700}, first, error="protocol.wrongTarget")
        stage("broker", "tender/revised", {"cents": 20700}, second)
        sync("broker", endpoint)
        sync("carrier", endpoint)
        sync("carrier", endpoint)
        assert dispatch()
        counter = inbox("carrier")["pending"]["input"]["message"]
        assert counter["flow"]["id"] == "tender/counter" and counter["payload"] == {"cents": 20700}
        sync("carrier", endpoint)
        assert dispatch() and not dispatch()
        assert sql("SELECT count(*) FROM cohesive.invocations") == "1"
        assert sql("SELECT outcome FROM cohesive.invocations") == "ok"
        assert sql("SELECT count(*) FROM cohesive.effect_outbox WHERE ordinal=0 AND done") == "3"
        broker = sync("broker", endpoint)
        stage("broker", "rate/review", broker["latest"]["view"]["forward"])
        sync("broker", endpoint)
        sync("manager", endpoint)
        stage("manager", "rate/approve", {})
        sync("manager", endpoint)

    # Use explicit authority time for the remaining cases. A second
    # revision above the floor can still lose to a better first revision.
    role = info["carrier"]["role"]
    broker = info["broker"]["role"]

    def receive(instance, now):
        poll = run(carrier, "protocol", protocol, "request", instance, role)
        reply = run(authority, "protocol", protocol, "exchange", instance, role, str(now), body=poll)
        return run(carrier, "receive", app, instance, body=reply)

    for instance, prices, final in [("t2", [], None), ("t3", [21100], "tender/counter"),
                                    ("t4", [20900, 20600], "tender/decline")]:
        offer["ticket"]["instanceId"] = instance
        run(authority, "protocol", protocol, "send", instance, broker, body=offer | {"timeMs": 20})
        receive(instance, 30)
        assert dispatch()
        for index, cents in enumerate(prices):
            now = 40 + 30 * index
            pending = run(carrier, "protocol", protocol, "inbox", instance, role)["pending"]
            address = pending["input"]["message"]["replyTo"]
            receive(instance, now)
            assert not dispatch()
            status = run(authority, "protocol", protocol, "status", instance)
            message = {"id": f"revision-{index}", "sender": offer["input"]["message"]["sender"],
                       "flow": address["message"], "inReplyTo": address, "payload": {"cents": cents}}
            run(authority, "protocol", protocol, "send", instance, broker, body={
                "ticket": status["ticket"], "timeMs": now + 10, "input": {"message": message}})
            receive(instance, now + 20)
            assert dispatch()
        if final is None:
            receive(instance, 40)
            assert not dispatch()
            status = run(authority, "protocol", protocol, "status", instance)
            run(authority, "protocol", protocol, "timeout", instance,
                body={"input": "timeout", "ticket": status["ticket"], "timeMs": status["deadlineMs"]})
            assert "pending" not in receive(instance, status["deadlineMs"] + 1)
        else:
            pending = run(carrier, "protocol", protocol, "inbox", instance, role)["pending"]
            assert pending["input"]["message"]["flow"]["id"] == final
            receive(instance, 100)
        assert dispatch() and not dispatch()
    assert sql("SELECT count(*) FROM cohesive.invocations WHERE outcome='declined'") == "2"
    assert sql("SELECT count(*) FROM cohesive.invocations WHERE outcome='ok'") == "2"
    print("Multi-turn tender passed with stale reply, lost ACK, rollback, replay and expiry")


if __name__ == "__main__":
    for scenario in (qualify, qualify_rounds):
        with (tempfile.TemporaryDirectory() as tmp,
              temporary_postgres("postgres:17-alpine") as (coordinator, _),
              temporary_postgres("postgres:17-alpine") as (carrier, sql)):
            scenario(Path(tmp), {"COHESIVE_RESOURCE_tenders": coordinator}, carrier, sql)
