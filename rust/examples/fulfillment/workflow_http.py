"""Run a Lean-only HTTP rebind through the generated client and a real recovery worker."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from check import ROOT, send, serve, temporary_postgres
from recovery import interrupt, until

# No JSON Lines aliases, even for imported roots. A second binding for the same workflow
# tests that visibility is scoped to an admission, not just the operation type.
SOURCE = """import Examples.Shared.LocalInfra
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.RelationSyntax

def job (name path pollName pollPath : String) : Endpoint :=
  .asyncWorkflow name path durableFulfill {
    identity := "retryKey"
    pollName, pollPath
    status := fun c => if c == Outcome.member "failed" then none else some "Finished"
  }

-- Require an order record, then traverse into its collection. Mapping
-- selects in encounter order independently of the ordered item projection.
def nestedPlan := relation Fulfillment.sources fun p : Benchmark.Key => {
  from o in Order where o.id == p.orderId
  with header := scalar detailsPlan { orderId := o.id }
  select { header := o.header }
}

def nested := CatalogQuery.mk "test/nested" 1 location% nestedPlan

def nullableLine := projection lines fun r => {
  line := r.id
  available := r.stock?.available
}

def orderState := projection nested fun order => { state := order.header.status }

def summary :=
  view nested fun order => {
    ..(orderState order)
    stocks := order.header.reservations[*].stock?.available
    lines := for r in order.header.reservations orderBy r.id => nullableLine r
  }

def itemFields :=
  (projection lines fun r => { line := r.id }) ++
  (projection lines fun r => { availableStock := r.stock!.available })

def itemList :=
  view details fun order => for r in order.reservations orderBy r.id => itemFields r

def reads : Api where
  name := "reads"
  defaults := { viewLimits := { maxRows := 1 } }
  endpoints := [
    .view "summary" "/jobs/{id}/summary" summary (limits := { maxRows := 2 }),
    .getView "lines" "/items/{id}" details fun o =>
      for r in o.reservations orderBy r.id => itemFields r,
    .view "small" "/small/{id}" itemList (limits := { maxBytes := 2 }),
    .view "limited" "/limited/{id}" summary ]

def api : Application :=
  { durableService with
    revision := 20
    queries := durableService.queries ++ [CatalogQuery.Packed.pack nested]
    service? := some {
      id := "test/jobs"
      revision := 1
      operations := [.view "details" details, .admit "jobs" durableFulfill, .view "summary" nested] }
    defaults := { viewLimits := { maxBytes := 1000 } }
    apis := [
      { name := "jobs", endpoints := [
        job "start" "/jobs" "inspect" "/jobs/{id}/state",
        job "other" "/other" "observe" "/other/{id}" ] },
      reads ] }

def db := { database with connection := "jobsDb" }

abbrev Balance := shape { onHand : integer, held : integer }
abbrev Product := shape { code : text, externalId : text, stock : object Balance }
abbrev ImportedLine := shape { id : text, orderId : text, product : text, quantity : integer }

def jobImport := dataImport {
  sources {
    sales : collection (Storage.importShape Order)
    products : collection Product
    lines : collection ImportedLine
  }

  seed Order from sales

  seed InventoryItem from products as p {
    sku := p.code
    available := p.stock.onHand - p.stock.held
  }

  seed Reservation from lines as line {
    id := line.id
    orderId := line.orderId
    sku := lookup p in products
      where line.product == p.externalId
      expect exactlyOne
      select p.code
    quantity := line.quantity
    released := false
  }
}

def main : IO Unit := (realize api { localInfra with
  resources := [.postgres db]
  imports := jobImport
  processes := .postgres db
  admission := { capacity := 1 } }).exportVerified
"""

CLIENT = """import { workflows as api } from "./workflows.js";
import { views, revision } from "./views.js";
import { WorkflowHttpError, ViewHttpError } from "./runtime.js";
const request = { retryKey: "one", orderId: "A", sku: "X", quantity: 1 };

async function error(p: Promise<unknown>, status: number, code?: string) {
  try { await p; } catch (e) {
    if (e instanceof WorkflowHttpError && e.status === status && e.code === code) return;
    throw e;
  }
  throw new Error("Expected HTTP " + status);
}

export async function check(origin: string, first: boolean) {
  if (false) {
    const result = (await views.summary(origin, "A"))!;
    const stock: number | null = result.stocks[0];
    const required: number = (await views.lines(origin, "A"))![0].availableStock;
    // @ts-expect-error absence survives collection mapping
    const bad: number = result.stocks[0];
    // @ts-expect-error optional stock can be null
    const count: number = result.lines[0].available;
    // @ts-expect-error private collection name is not published
    result.reservations;
    // @ts-expect-error the root ID was omitted
    (await views.summary(origin, "A"))?.id;
    // @ts-expect-error the child ID has a new label
    (await views.lines(origin, "A"))?.[0].reservationId;
    // @ts-expect-error no previous route is exposed
    await views.details(origin, "A");
    // @ts-expect-error a view needs a text key
    await views.lines(origin, 42);
    // @ts-expect-error the identity belongs to this binding
    await api.start(origin, { orderId: "A", sku: "X", quantity: 1 });
    // @ts-expect-error the workflow is private under its previous name
    await api.fulfill(origin, request);
  }
  if (await views.summary(origin, "missing") !== undefined) throw new Error("missing root");
  const empty = await views.small(origin, "Café /?#");
  if (!empty || empty.length) throw new Error("expected empty list at the exact byte limit");
  const current = await views.summary(origin, "A");
  if (!current || "id" in current || current.state !== (first ? "Draft" : "Submitted"))
    throw new Error("incorrect parent projection");
  if (!first) {
    const lines = await views.lines(origin, "A");
    if (lines?.length !== 1 || lines[0].line !== "A" || lines[0].availableStock !== 2 ||
        current.stocks[0] !== 2 || current.lines[0].line !== "A" || current.lines[0].available !== 2) throw new Error("item projection");
    try {
      await views.small(origin, "A");
      throw new Error("missing size rejection");
    } catch (e) {
      if (!(e instanceof ViewHttpError && e.code === "ReadResultTooLarge" && e.status === 422)) throw e;
    }
  }
  const stale = await fetch(origin + "/items/A", { headers: {"x-cohesive-revision": "stale"} });
  if (stale.status !== 412 || stale.headers.get("x-cohesive-revision") !== revision ||
      stale.headers.get("cache-control") !== "no-store") throw new Error("missing view pin");
  const { operationId: id, resultUrl } = await api.start(origin, request);
  if (resultUrl !== "/jobs/" + id + "/state") throw new Error(resultUrl);
  if (await api.observe(origin, id) !== undefined) throw new Error("cross-binding disclosure");
  const value = await api.inspect(origin, id);
  if (first) {
    if (value !== null) throw new Error("expected pending");
  } else {
    if (value?.status !== "Finished" || value.outcome !== "ReservedAndSubmitted")
      throw new Error("unexpected completion");
  }
  await error(api.start(origin, {...request, quantity: 2}), 409, "RequestIdentityConflict");
  await error(api.other(origin, request), 409, "RequestIdentityConflict");
  await error(api.start(origin, {...request, retryKey: "two"}), 503);
  if ((await api.start(origin, request)).operationId !== id) throw new Error("replay");
  return resultUrl;
}
"""


def reject_forged_views(compiler, artifact):
    """Reissue the digest so the independent Rust linker has to check the route."""
    path = artifact.with_name("invalid.cohesive")
    for index, value, reason in [
        (1, "/jobs/{id}/state", "ambiguous route"),
        (1, "/missing", "requires /{id}"),
        (2, {"id": "test/nested", "revision": 999}, "unresolved target"),
        (2, {"id": "fulfillment/submit", "revision": 3}, "requires a catalog query"),
    ]:
        model = json.loads(artifact.read_bytes())["model"]
        binding = next(e["view"] for e in model["program"]["endpoints"] if "view" in e)
        binding[index] = value
        raw = json.dumps(model, ensure_ascii=False, separators=(",", ":"))
        digest = hashlib.sha256(raw.encode()).hexdigest()
        path.write_text('{"sha256":"' + digest + '","model":' + raw + '}')
        result = subprocess.run([compiler, "view-types", path], capture_output=True, text=True)
        assert result.returncode and reason in result.stderr, result.stderr


def compile_client(tmp, compiler):
    """Compile an alternate declaration and its pinned workflow and view clients."""
    artifact = tmp / "deployment.cohesive"
    entry = tmp / "Jobs.lean"
    entry.write_text(SOURCE)
    subprocess.run(["lake", "build", "Examples.Shared.LocalInfra"], cwd=ROOT / "lean", check=True)
    subprocess.run([compiler, "deployment", entry, artifact], cwd=ROOT / "lean", check=True)
    # Only resolved limits travel to Rust. A local override must leave its
    # sibling and the other dimension untouched, even for the same query.
    endpoints = json.loads(artifact.read_bytes())["model"]["program"]["endpoints"]
    budgets = [(name, policy["maxRows"], policy["maxBytes"])
               for entry in endpoints if "view" in entry
               for name, _, _, policy in [entry["view"]]]
    assert budgets == [("summary", 2, 1000), ("lines", 1, 1000),
                       ("small", 1, 2), ("limited", 1, 1000)], budgets
    reject_forged_views(compiler, artifact)
    with (tmp / "views.ts").open("w") as file:
        subprocess.run([compiler, "view-types", artifact], stdout=file, check=True)
    with (tmp / "workflows.ts").open("w") as file:
        subprocess.run([compiler, "workflow-types", artifact], stdout=file, check=True)
    (tmp / "client.ts").write_text(CLIENT)
    (tmp / "package.json").write_text('{"type":"module"}')
    shutil.copy(ROOT / "rust/browser/runtime.ts", tmp)
    subprocess.run([os.environ.get("TSC", ROOT / "node_modules/.bin/tsc"), "--strict",
                    "--target", "ES2022", "--module", "ESNext", "--moduleResolution", "bundler",
                    "--lib", "ES2022,DOM", "--skipLibCheck", "client.ts"], cwd=tmp, check=True)
    return artifact


def client(tmp, base, first):
    """Run the generated binding over HTTP and return its observed polling link."""
    code = ('import {check} from "./client.js"; '
            'console.log(await check(process.argv[1], process.argv[2] === "first"));')
    return subprocess.check_output(["node", "--input-type=module", "-e", code, base,
                                    "first" if first else "again"], text=True, cwd=tmp, timeout=20).strip()


def main():
    """Exercise pending, isolation, recovery and retained identity at capacity."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin", type=Path, default=ROOT / "rust/target/release")
    args = parser.parse_args()
    args.host = args.bin.resolve() / "cohesive-runtime"
    with tempfile.TemporaryDirectory() as directory:
        tmp = Path(directory)
        artifact = compile_client(tmp, args.bin.resolve() / "cohesive")
        product = dict(code="X", externalId="ext1", stock=dict(onHand=5, held=2))
        seed = dict(sales=[dict(id="A", status="Draft"), dict(id="Café /?#", status="Draft"),
                           dict(id="B", status="Submitted")],
                    products=[product],
                    lines=[dict(id="seeded", orderId="B", product="ext1", quantity=1)])
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            # Failure in a later mapping cannot leave earlier rows or tables behind.
            for products, reason in [
                ([dict(product, stock=dict(onHand=0, held=1))], b"invalid stored"),
                ([dict(product, stock=dict(onHand=-(2**63), held=1))], b"subtraction overflow"),
                ([dict(product, stock=dict(onHand=1))], b"missing field 'held'"),
                ([], b"lines[0]: sku: missing lookup"),
                ([product, dict(product, code="Y")], b"lines[0]: sku: ambiguous lookup"),
            ]:
                bad = tmp / "invalid.json"
                bad.write_text(json.dumps(dict(seed, products=products)))
                result = subprocess.run([args.host, "seed", artifact, bad], timeout=10, capture_output=True,
                                        env=dict(os.environ, COHESIVE_RESOURCE_jobsDb=url, COHESIVE_SETUP="1"))
                assert result.returncode and reason in result.stderr, result.stderr
                assert sql("SELECT to_regnamespace('cohesive') IS NULL;") == "t"
            with serve(args, tmp, url, seed, artifact, crash=True, coordinator="jobsDb") as base:
                assert send(base, "GET", "/jobs/B/summary", 200) == dict(
                    state="Submitted", stocks=[3], lines=[dict(line="seeded", available=3)])
                assert sql("SELECT body->>'released' FROM cohesive.entities WHERE key='seeded'") == "false"
                interrupt(sql, "true")
                send(base, "POST", "/fulfillment", 404, {})
                send(base, "POST", "/jobs", 400, dict(requestId="r", orderId="A", sku="X", quantity=1))
                send(base, "GET", "/orders/A/details", 404)
                send(base, "GET", "/orders/A/availability", 404)
                send(base, "POST", "/items/A", 405, {})
                send(base, "GET", "/items/A", 400, {})
                path = client(tmp, base, True)
                send(base, "POST", path, 405, {})
                send(base, "GET", path, 400, {})
                until(lambda: sql("SELECT is_called FROM interrupted") == "t")
            sql("DROP TRIGGER interrupt ON cohesive.invocations;")
            with serve(args, tmp, url, None, artifact, coordinator="jobsDb") as base:
                until(lambda: send(base, "GET", path, (202, 200)))
                assert client(tmp, base, False) == path
                assert sql("SELECT count(*) FROM cohesive.invocations") == "1"
                assert send(base, "GET", "/limited/A", 422) == {"code": "ReadResultTooLarge"}
                # Simulate a missing join partner in the disposable fixture.
                sql("DELETE FROM cohesive.entities WHERE root='example/inventory' AND key='X'")
                assert send(base, "GET", "/jobs/A/summary", 200) == dict(
                    state="Submitted", stocks=[None], lines=[dict(line="A", available=None)])
                assert send(base, "GET", "/items/A", 500) == {"code": "ExecutionFailed"}
    print("Generated workflow and view clients, scoped polling and restart passed")


if __name__ == "__main__":
    main()
