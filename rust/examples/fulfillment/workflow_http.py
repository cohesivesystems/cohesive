"""Run a Lean-only HTTP rebind through the generated client and a real recovery worker."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from check import ROOT, send, serve, temporary_postgres
from recovery import interrupt, until

# No JSON Lines alias for the workflow. A second binding for the same workflow
# tests that visibility is scoped to an admission, not just the operation type.
SOURCE = """import Examples.Shared.LocalInfra
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark

def job (name path pollName pollPath : String) : Endpoint :=
  .asyncWorkflow name path durableFulfill {
    identity := "retryKey"
    pollName, pollPath
    status := fun c => if c == Outcome.member "failed" then none else some "Finished"
  }

def api : Application :=
  { durableService with
    revision := 12
    endpoints := [
      job "start" "/jobs" "inspect" "/jobs/{id}/state",
      job "other" "/other" "observe" "/other/{id}",
      .jsonLines "order" orderSummary, .jsonLines "stock" stockSummary,
      .jsonLines "reservation" byId ] }

def main : IO Unit := (realize api { localInfra with
  processes := .postgres database
  admission := { capacity := 1 } }).exportVerified
"""

CLIENT = """import { workflows as api } from "./workflows.js";
import { WorkflowHttpError } from "./runtime.js";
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
    // @ts-expect-error the identity belongs to this binding
    await api.start(origin, { orderId: "A", sku: "X", quantity: 1 });
    // @ts-expect-error the workflow is private under its previous name
    await api.fulfill(origin, request);
  }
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


def compile_client(tmp, compiler):
    """Compile an alternate declaration and its pinned workflow-only TypeScript surface."""
    artifact = tmp / "deployment.cohesive"
    entry = tmp / "Jobs.lean"
    entry.write_text(SOURCE)
    subprocess.run(["lake", "build", "Examples.Shared.LocalInfra"], cwd=ROOT / "lean", check=True)
    subprocess.run([compiler, "deployment", entry, artifact], cwd=ROOT / "lean", check=True)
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
    args.host = args.bin.resolve() / "examples/fulfillment"
    with tempfile.TemporaryDirectory() as directory:
        tmp = Path(directory)
        artifact = compile_client(tmp, args.bin.resolve() / "cohesive")
        seed = dict(orders=[dict(id="A", status="Draft")],
                    inventory=[dict(sku="X", available=3)], reservations=[])
        with temporary_postgres("postgres:17-alpine") as (url, sql):
            with serve(args, tmp, url, seed, artifact, crash=True) as base:
                interrupt(sql, "true")
                send(base, "POST", "/fulfillment", 404, {})
                send(base, "POST", "/jobs", 400, dict(requestId="r", orderId="A", sku="X", quantity=1))
                path = client(tmp, base, True)
                send(base, "POST", path, 405, {})
                send(base, "GET", path, 400, {})
                until(lambda: sql("SELECT is_called FROM interrupted") == "t")
            sql("DROP TRIGGER interrupt ON cohesive.invocations;")
            with serve(args, tmp, url, None, artifact) as base:
                until(lambda: send(base, "GET", path, (202, 200)))
                assert client(tmp, base, False) == path
                assert sql("SELECT count(*) FROM cohesive.invocations") == "1"
    print("Generated workflow client, scoped polling and restart passed")


if __name__ == "__main__":
    main()
