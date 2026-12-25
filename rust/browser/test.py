"""Test the packaged browser SDK with a real browser, Lean fixtures and a native host."""
from contextlib import contextmanager
from functools import partial
from http.client import HTTPConnection
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
from queue import Queue
import re
import shutil
import subprocess
import tempfile
import threading

ROOT = Path(__file__).resolve().parents[2]
TARGET = ROOT / "rust/target"
CHROME = os.environ.get("CHROME") or shutil.which("google-chrome") or "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
reports = Queue()


class Handler(SimpleHTTPRequestHandler):
    def do_GET(self):
        if "x-cohesive-revision" in self.headers:
            return self.proxy(None)
        super().do_GET()

    def do_POST(self):
        data = self.rfile.read(int(self.headers["Content-Length"]))
        if self.path == "/report":
            self.send_response(204)
            self.end_headers()
            reports.put(data.decode())
            return
        self.proxy(data)

    def proxy(self, data):
        port = self.server.ports.get(self.headers["x-cohesive-revision"])
        if port is None:
            self.send_error(502, "unmapped test revision")
            return
        conn = HTTPConnection("127.0.0.1", port, timeout=5)
        try:
            header = "x-cohesive-revision"
            conn.request(self.command, self.path, data, {header: self.headers[header]})
            response = conn.getresponse()
            self.send_response(response.status)
            self.send_header(header, response.getheader(header))
            self.end_headers()
            self.wfile.write(response.read())
        finally:
            conn.close()


def check(folder, fleet, stock, fulfillment, inventory, events, orderservice, store):
    public = folder / "public"
    public.mkdir()
    subprocess.run(["tar", "xzf", TARGET / "cohesive-browser.tar.gz"], cwd=public, check=True)
    # Generate additional bindings against the same Wasm binary.
    for name in ["orders", "stock", "fulfillment", "inventory", "events", "orderservice", "store"]:
        artifact = public / (name + ".cohesive")
        shutil.copy(TARGET / artifact.name, artifact)
        with artifact.with_suffix(".ts").open("w") as module:
            subprocess.run([TARGET / "release/cohesive", "types", artifact], stdout=module, check=True)
    shutil.copy(Path(__file__).with_name("types.test.ts"), public)
    tsc = os.environ.get("TSC", ROOT / "node_modules/.bin/tsc")
    subprocess.run([tsc, "--strict", "--target", "ES2022", "--module", "ESNext",
                    "--moduleResolution", "bundler", "--skipLibCheck", "types.test.ts"],
                   cwd=public, check=True)
    # Exercise the same packaged page with the generated stock binding as its application.
    demo = public / "stock"
    demo.mkdir()
    for name in ["index.html", "cohesive.wasm", "runtime.js"]:
        shutil.copy(public / name, demo)
    for ext in ["js", "cohesive"]:
        shutil.copy(public / ("stock." + ext), demo / ("application." + ext))
    with (demo / "preview.json").open("w") as data:
        subprocess.run([TARGET / "release/cohesive", "preview-data", demo / "application.cohesive"], stdout=data, check=True)
    for app, filename in [("Fleet", "fixtures.json"), ("Orders", "orders.json"), ("Stock", "stock.json"), ("Fulfillment", "fulfillment.json"), ("Inventory", "inventory.json"), ("Events", "events.json"), ("OrderService", "orderservice.json"), ("Store", "store.json")]:
        fixtures = subprocess.check_output(["lake", "env", "lean", "--run", "Examples/" + app + ".lean", "fixtures"],
                                           cwd=ROOT / "lean", text=True)
        (public / filename).write_text(json.dumps([json.loads(s) for s in fixtures.splitlines()]))
    shutil.copy(Path(__file__).with_name("test.mjs"), public)
    (public / "test.html").write_text('<!doctype html><body><script type="module" src="test.mjs"></script>')
    with ThreadingHTTPServer(("127.0.0.1", 0), partial(Handler, directory=str(public))) as server:
        def revision(name):
            data = subprocess.check_output([TARGET / "release/cohesive", "inspect", public / (name + ".cohesive")])
            return json.loads(data)["revision"]

        server.ports = {revision(name): port
                        for name, port in [("application", fleet), ("stock", stock), ("fulfillment", fulfillment), ("inventory", inventory), ("events", events), ("orderservice", orderservice), ("store", store)]}
        # Deliberate stale-client fixture. Every other unknown revision fails closed.
        server.ports["0" * 64] = fleet
        threading.Thread(target=server.serve_forever, daemon=True).start()
        url = f"http://127.0.0.1:{server.server_port}/test.html"
        with subprocess.Popen([CHROME, "--headless", "--disable-background-networking",
                               "--no-first-run", f"--user-data-dir={folder}/profile", url]) as browser:
            try:
                result = reports.get(timeout=30)
                assert result == "passed", result
                print("Chrome passed 69 Lean decisions, 60 validation fixtures, browser preview, ABI checks and native commits")
            finally:
                browser.terminate()
                browser.wait(timeout=10)
                server.shutdown()


@contextmanager
def serve(name):
    with subprocess.Popen([TARGET / "release/cohesive-runtime", "run", TARGET / (name + ".cohesive")],
                          env=dict(os.environ, COHESIVE_ADDR="127.0.0.1:0"),
                          stderr=subprocess.PIPE, text=True) as host:
        try:
            for line in host.stderr:
                if match := re.search(r"listening http://127\.0\.0\.1:(\d+)", line):
                    yield int(match[1])
                    break
            else:
                raise RuntimeError("native host did not start")
        finally:
            host.terminate()
            host.wait(timeout=5)


with tempfile.TemporaryDirectory() as tmp, serve("browser/application") as fleet, serve("stock") as stock, serve("fulfillment") as fulfillment, serve("inventory") as inventory, serve("events") as events, serve("orderservice") as orderservice, serve("store") as store:
    check(Path(tmp), fleet, stock, fulfillment, inventory, events, orderservice, store)
