import { app as store, workflowInputs, revision as storeRevision } from "./store.js";
import { app as service } from "./orderservice.js";
import { app as events } from "./events.js";
import { app as inventory } from "./inventory.js";
import { app as reservations } from "./fulfillment.js";
import { app } from "./application.js";
import { app as orders } from "./orders.js";
import { app as stock } from "./stock.js";
import { bind, RuntimeProblem, ValidationError } from "./runtime.js";

function check(condition, message) {
  if (!condition) throw new Error(message);
}

async function rejects(call, pattern) {
  try { await call(); }
  catch (error) {
    if (pattern.test(error.message)) return;
    throw error;
  }
  throw new Error("Expected failure " + pattern);
}

// Lean and Rust may serialize record keys in different orders.
function canonical(value) {
  return JSON.stringify(value, (_, v) => v && typeof v === "object" && !Array.isArray(v)
    ? Object.fromEntries(Object.entries(v).sort(([a], [b]) => a.localeCompare(b))) : v);
}

function compareResident(runtime, before, command, expected) {
  const handle = runtime.pin(before);
  try {
    const {changes, ...metadata} = handle.previewDelta(command);
    const rebuilt = {...metadata, after: {...before, ...changes}};
    check(canonical(rebuilt) === canonical(expected), "resident delta mismatch");
    check(canonical(handle.preview(command)) === canonical(expected), "resident full mismatch");
    for (const key of Object.keys(changes)) {
      check(canonical(before[key]) !== canonical(changes[key]), "redundant change");
    }
  } finally {
    handle.dispose();
  }
}

function compare(runtime, cases, count) {
  check(cases.length === count, "missing Lean fixtures");
  for (const { before, command, after, emissions, applied, outcome } of cases) {
    const actual = runtime.preview(before, command);
    const expected = { applied, after, emissions, outcome };
    compareResident(runtime, before, command, expected);
    check(canonical(actual) === canonical(expected), JSON.stringify({actual, expected}));
  }
}

async function run() {
  const bytes = async path => (await fetch(path)).arrayBuffer();
  const wasm = await bytes("cohesive.wasm");
  const artifact = await bytes("application.cohesive");
  const runtime = await app.load(wasm, artifact, {binary:true});
  const cases = await (await fetch("fixtures.json")).json();
  const [fixture] = cases;
  // Inject one trap at the ABI boundary. An ordinary diagnostic must remain recoverable.
  const instantiate = WebAssembly.instantiate;
  try {
    // Inject invalid replies from the guest. Never retry corrupt bytes as JSON.
    const override = exports => {
      WebAssembly.instantiate = async (...args) => {
        const {instance} = await instantiate(...args);
        const api = instance.exports;
        function reply(bytes) {
          const ptr = api.input(bytes.length);
          new Uint8Array(api.memory.buffer, ptr, bytes.length).set(bytes);
          return bytes.length;
        }
        return {instance: {exports: {...api, ...exports(api, reply)}}};
      };
    };
    for (const [descriptor, pattern] of [
      [["other", null], /layout revision mismatch/],
      [[runtime.revision, {version: 0}], /layout version mismatch/],
      [[runtime.revision, {version: 1}], /Invalid binary layout/],
    ]) {
      override((_, reply) => ({codec_v1: () => reply(new TextEncoder().encode(JSON.stringify(descriptor)))}));
      const wrong = await app.load(wasm, artifact, {binary:true});
      const handle = wrong.pin(fixture.before);
      await rejects(() => handle.previewDelta(fixture.command), pattern);
      handle.dispose();
    }
    let layouts = 0, binaryCalls = 0, corrupt;
    override((api, reply) => ({
      codec_v1() { layouts++; return api.codec_v1(); },
      binary_delta_v1(id) { binaryCalls++; return corrupt ? reply(corrupt) : api.binary_delta_v1(id); },
    }));
    const observed = await app.load(wasm, artifact, {binary:true});
    const first = observed.pin(fixture.before);
    const second = observed.pin(fixture.before);
    check(!layouts, "eager layout");
    const expected = first.previewDelta(fixture.command);
    check(canonical(second.previewDelta(fixture.command)) === canonical(expected), "sibling handle");
    check(layouts === 1 && binaryCalls === 2, "expected one shared layout and two binary calls");
    for (const [frame, pattern] of [
      [[3], /binary decision/], [[1,255,255], /ordinal/],
      [[1,0,0,1,0,255,255], /binary slot/],
      [[1,0,0,0,0,0,0,0,0,9], /Trailing/],
      [[0,0,0,0,0,1,0,0,0], /event count/],
      [[1], /bounds|DataView/],
    ]) {
      corrupt = frame;
      await rejects(() => first.previewDelta(fixture.command), pattern);
    }
    first.dispose();
    first.dispose();
    await rejects(() => first.previewDelta(fixture.command), /disposed/);
    corrupt = null;
    check(canonical(second.previewDelta(fixture.command)) === canonical(expected), "recovery after corrupt reply");
    second.dispose();
    override(() => ({codec_v1: undefined, binary_delta_v1: undefined}));
    const older = await app.load(wasm, artifact, {binary:true});
    compareResident(older, fixture.before, fixture.command, runtime.preview(fixture.before, fixture.command));
    WebAssembly.instantiate = async (...args) => {
      const { instance } = await instantiate(...args);
      return { instance: { exports: { ...instance.exports,
        preview_v1() { throw new WebAssembly.RuntimeError("simulated trap"); },
      } } };
    };
    const broken = await app.load(wasm, artifact);
    const handle = broken.pin(fixture.before);
    await rejects(() => broken.preview({}, {}), /Wasm trapped/);
    await rejects(() => handle.previewDelta(fixture.command), /unusable after trap/);
    await rejects(() => broken.validate({}), /unusable after trap/);
  } finally {
    WebAssembly.instantiate = instantiate;
  }
  compare(runtime, cases, 12);
  compare(await app.load(wasm, artifact), cases, 12);
  const order = await orders.load(wasm, await bytes("orders.cohesive"));
  const orderCases = await (await fetch("orders.json")).json();
  compare(order, orderCases, 16);
  compare(await orders.load(wasm, await bytes("orders.cohesive"), {binary:true}), orderCases, 16);
  await rejects(() => order.preview({ status: "Draft" }, { expected: "draft" }), /unknown orders\/status/);
  await rejects(() => order.preview({ status: 0 }, { expected: "Draft" }), /expected orders\/status/);
  const reservation = await reservations.load(wasm, await bytes("fulfillment.cohesive"));
  const compact = await reservations.load(wasm, await bytes("fulfillment.cohesive"), {binary:true});
  const rows = await (await fetch("fulfillment.json")).json();
  check(rows.length === 8, "partition fixtures");
  for (const {before, command, applied, after, emissions, outcome, references} of rows) {
    const expected = {applied, after, emissions, outcome, references};
    compareResident(compact, before, command, expected);
    compareResident(reservation, before, command, expected);
    const preview = reservation.preview(before, command);
    check(canonical(preview) === canonical(expected), "release preview " + JSON.stringify(preview));
    // Execute one pair per partition, leaving the other reason for preview.
    if ((before.partition === "west") !== (command.reason === "OrderCancelled")) continue;
    const key = { id: before.id, partition: before.partition };
    const committed = await reservations.invoke(location.origin, key, command);
    check(canonical(committed) === canonical(expected), "release HTTP " + JSON.stringify(committed));
  }
  check(!reservation.validate({reason: "expired"}).valid, "accepted internal ID");
  await rejects(() => reservations.invoke(location.origin, "r1", {}), /partition/);
  await rejects(() => reservations.invoke(location.origin, {id:"r1", partition:"a/b"}, {}), /partition/);
  await rejects(() => reservation.preview({...rows[0].before, partition:""}, rows[0].command), /invariant/);
  check((await inventory.read(location.origin, "sku1")).available === 5, "initial read");
  check(await inventory.read(location.origin, "unknown") === undefined, "missing read");
  await rejects(() => inventory.read(location.origin, "a/b"), /Invalid entity ID/);
  check(await service.invoke(location.origin, "missing") === undefined, "missing order");
  const { id: orderId } = await store.createOrder(location.origin);
  const args = {order: orderId, sku: "sku1"};
  check((await store.ready(location.origin, args)).outcome === "Present", "parallel reads");
  check((await store.ready(location.origin, {...args, sku:"missing"})).outcome === "Unknown", "failed join");
  check((await store.order(location.origin, orderId)).status === "Draft", "linked read");
  const units = workflowInputs.fulfill.quantity;
  check(units.id === "store/units" && units.revision === 1 &&
    canonical(units.bounds.range) === canonical([1, 2147483647]), "workflow refinement");
  const scenarios = await (await fetch("store.json")).json();
  check(scenarios.length === 5, "missing workflow fixtures");
  for (const {quantity, outcome, error, inventory} of scenarios) {
    try {
      const result = await store.fulfill(location.origin, {...args, quantity});
      check(!error && result.outcome === outcome, "workflow outcome");
    } catch (e) {
      if (!error || !(e instanceof ValidationError)) throw e;
      const issue = e.issues.errors[0];
      check(issue.path === "/quantity" && issue.code === units.code &&
        issue.message === units.message && error === issue.code + ": " + issue.message, "workflow diagnostic");
    }
    check(canonical(await store.inventory(location.origin, args.sku)) === canonical(inventory), "workflow stock");
  }
  check(!(await store.submit(location.origin, orderId)).applied, "linked rejection");
  await rejects(() => store.reserve(location.origin, args.sku, {quantity:0}), /quantity/);
  await rejects(() => store.order(location.origin, "../bad"), /Invalid entity ID/);
  const { id } = await service.create(location.origin);
  const orderRuntime = await service.load(wasm, await bytes("orderservice.cohesive"));
  const submissions = await (await fetch("orderservice.json")).json();
  check(submissions.length === 2, "missing submission fixtures");
  for (const { before, command, ...decision } of submissions) {
    check(canonical(orderRuntime.preview(before, command)) === canonical(decision), "submit preview");
    check(canonical(await service.read(location.origin, id)) === canonical({id, status: before.status}), "order read");
    const expected = decision.applied ? {id, status: decision.after.status} : {code: decision.outcome};
    check(canonical(await service.invoke(location.origin, id)) === canonical(expected), "projected submit");
  }
  const eventRuntime = await events.load(wasm, await bytes("events.cohesive"), {binary:true});
  const eventTrace = await (await fetch("events.json")).json();
  check(eventTrace.map(d => d.emissions.length).join() === "1,0,2", "event fixtures");
  for (const {before, command, ...expected} of eventTrace) {
    compareResident(eventRuntime, before, command, expected);
    const preview = eventRuntime.preview(before, command);
    const key = {partition: before.partition, id: before.sku};
    const committed = await events.invoke(location.origin, key, command);
    check(canonical(preview) === canonical(expected), "event preview " + canonical(preview));
    check(canonical(committed) === canonical(expected), "event HTTP " + canonical(committed));
  }
  const stockRuntime = await inventory.load(wasm, await bytes("inventory.cohesive"), {binary:true});
  const jsonStock = await inventory.load(wasm, await bytes("inventory.cohesive"), { binary: false });
  const trace = await (await fetch("inventory.json")).json();
  check(trace.length === 28, "inventory fixtures");
  for (const {before, command, read, ...expected} of trace) {
    compareResident(stockRuntime, before, command, expected);
    compareResident(jsonStock, before, command, expected);
    const preview = stockRuntime.preview(before, command);
    const key = {partition: before.partition, id: before.sku};
    const committed = await inventory.invoke(location.origin, key, command);
    check(canonical(preview) === canonical(expected), "inventory preview " + canonical(preview));
    check(canonical(committed) === canonical(expected), "inventory HTTP " + canonical(committed));
    check(canonical(await inventory.read(location.origin, before.sku)) === canonical(read), "stock read");
  }
  for (const quantity of [2 ** 31, -(2 ** 31) - 1]) {
    const handle = stockRuntime.pin(trace[0].before);
    try {
      const command = {change: "Reserve", quantity};
      for (const evaluate of [handle.preview, handle.previewDelta]) {
        try { evaluate(command); throw new Error("invalid quantity accepted"); }
        catch (e) {
          const {valid, ...issues} = stockRuntime.validate(command);
          check(!valid && e instanceof ValidationError && canonical(e.issues) === canonical(issues),
                "resident issue mismatch");
        }
      }
      await rejects(() => handle.previewDelta({change: "Reserve", quantity: 2 ** 53}), /safe JavaScript integer/);
    } finally {
      handle.dispose();
    }
    const invalid = stockRuntime.validate({change: "Reserve", quantity});
    check(!invalid.valid && invalid.errors[0].path === "/quantity", "inventory input bounds");
  }
  const limits = await stock.load(wasm, await bytes("stock.cohesive"), {binary:true});
  const fixtures = await (await fetch("stock.json")).json();
  check(fixtures.length === 60, "missing validation fixtures");
  for (const {command, codes} of fixtures) {
    const result = limits.validate(command);
    check(result.valid === !codes.length, JSON.stringify({command, result}));
    check(JSON.stringify(result.errors?.map(e => e.code) ?? []) === JSON.stringify(codes), "rule mismatch");
  }
  const draft = {low: 1, high: 2, notify: [{name: "Jo", extra: true}]};
  const normalized = limits.validate(draft).value;
  check(normalized.note === "" && !("extra" in normalized.notify[0]), "missing default or extra key");
  check(limits.validate({...draft, note: null}).value.note === "none", "null default");
  check(limits.validate({...draft, low: 1.5}).errors[0].code === "type", "fraction");
  const invalid = {...draft, low: 5, notify: [{}]};
  const errors = limits.validate(invalid);
  check(errors.errors.map(e => e.path).join() === "/notify/0/name,/high", "paths");
  const snapshot = {low: 1, high: 10, note: "", locked: false};
  await rejects(() => limits.preview({...snapshot, low: 0}, draft), /invariant/);
  await rejects(() => limits.preview({...snapshot, note: "too long!"}, draft), /invariant/);
  compareResident(limits, snapshot, draft, limits.preview(snapshot, draft));
  const nested = limits.pin(snapshot);
  for (const {command, codes} of fixtures) {
    if (!codes.length) continue;
    const {valid, ...issues} = limits.validate(command);
    try { nested.previewDelta(command); throw new Error("invalid nested input accepted"); }
    catch (e) {
      check(!valid && e instanceof ValidationError && canonical(e.issues) === canonical(issues),
            "fallback issue mismatch");
    }
  }
  nested.dispose();
  check(limits.preview(snapshot, draft).emissions[0] === "", "normalize before preview");
  for (const call of [() => limits.preview(snapshot,invalid), () => stock.invoke(location.origin,"ready",invalid)]) {
    try { await call(); throw new Error("invalid decision accepted"); }
    catch (e) {
      check(e instanceof ValidationError && canonical(e.issues.errors) === canonical(errors.errors),
            "native and browser diagnostics diverged: " + e);
    }
  }
  const bad = new TextEncoder().encode(new TextDecoder().decode(artifact).replace("Driver", "DrivEr"));
  await rejects(() => app.load(wasm, bad.buffer), /SHA-256/);
  const stale = bind({ ...app, revision: "0".repeat(64) });
  await rejects(() => stale.load(wasm, artifact), /revision changed/);
  const { before, command } = cases.find(c => c.outcome === "ok");
  await rejects(() => runtime.preview(before, {}), /missing field/);
  await rejects(() => runtime.preview(before, { ExpectedBlockers: 2 ** 53 }), /safe JavaScript integer/);
  await rejects(() => runtime.preview({ ...before, Active: true, RemainingBlockers: 1 }, command), /invariant/);
  const label = "台北".repeat(100000);
  compareResident(runtime, {...before, Label: label}, command, runtime.preview({...before, Label: label}, command));
  check(runtime.preview({ ...before, Label: label }, command).emissions[0] === label, "memory growth");
  check(runtime.preview(before, command).outcome === "ok", "preview mutated state");

  const changed = await stale.invoke(location.origin, "ready", command).then(() => null, e => e);
  check(changed instanceof RuntimeProblem && changed.code === "revisionMismatch" &&
    changed.status === 412, "revision problem lost before classification");
  const unknown = bind({ ...app, revision: "1".repeat(64) });
  await rejects(() => unknown.invoke(location.origin, "ready", command), /HTTP 502/);
  const network = globalThis.fetch;
  try {
    for (const body of [{code: "unknownEntity", error: "missing"}, {applied:false, outcome:"old"}]) {
      globalThis.fetch = async () => new Response(JSON.stringify(body), {
        status: 412, headers: {"x-cohesive-revision": "different"},
      });
      await rejects(() => service.invoke(location.origin, "missing"), /revision mismatch/);
    }
    // Same status, different classifications. Text is deliberately misleading.
    for (const [client, call] of [[inventory, () => inventory.read(location.origin, "unknown")],
                                  [service, () => service.invoke(location.origin, "missing")]]) {
      const respond = (status, body) => async () => new Response(JSON.stringify(body), {
        status, headers: {"x-cohesive-revision": client.revision},
      });
      globalThis.fetch = respond(404, {code: "unknownEntity", error: "introuvable"});
      check(await call() === undefined, "translated entity diagnostic");
      globalThis.fetch = respond(404, {code: "unknownRoute", error: "unknown entity"});
      const issue = await call().then(() => null, error => error);
      check(issue instanceof RuntimeProblem && issue.code === "unknownRoute" && issue.status === 404,
        "route problem mistaken for a missing entity or business rejection");
      globalThis.fetch = respond(200, {code: "external", error: "a row"});
      check((await call()).code === "external", "projection mistaken for a problem");
    }
    globalThis.fetch = async () => new Response(JSON.stringify({code: "unknownEntity"}), {
      status: 404, headers: {"x-cohesive-revision": service.revision},
    });
    check((await service.invoke(location.origin, "missing")).code === "unknownEntity",
      "authored rejection must not be treated as an invocation problem");
    globalThis.fetch = async () => new Response(JSON.stringify({error: {empty: "min"}}), {
      status: 422, headers: {"x-cohesive-revision": storeRevision},
    });
    const failure = await store.ready(location.origin, args).then(() => null, error => error);
    check(failure?.cause?.empty === "min", "lost the named query failure");
    globalThis.fetch = async () => new Response(JSON.stringify({error: {overflow: "units"}}), {
      status: 422, headers: {"x-cohesive-revision": service.revision},
    });
    const submitFailure = await service.invoke(location.origin, "missing").then(() => null, error => error);
    check(submitFailure?.cause?.overflow === "units", "submit dropped query failure");
    for (const [status, headers, pattern] of [
      [503, {}, /HTTP 503/], [404, {}, /HTTP 404/],
      [200, {"x-cohesive-revision": app.revision}, /invalid Cohesive JSON/],
    ]) {
      globalThis.fetch = async () => new Response("<html>", {status, headers});
      await rejects(() => app.invoke(location.origin, "ready", command), pattern);
    }
  } finally {
    globalThis.fetch = network;
  }
  const first = await app.invoke(location.origin, "ready", command);
  check(first.outcome === "ok", "stale invocation committed");
  check((await app.invoke(location.origin, "ready", command)).outcome === "already-active", "missing commit");
  const blocked = await app.invoke(location.origin, "blocked", { ExpectedBlockers: 1 });
  check(!blocked.applied && blocked.outcome === "blocked", "typed rejection lost");

  // Test the shipped page itself in an isolated frame.
  const frame = document.createElement("iframe");
  frame.src = "./stock/index.html";
  document.body.appendChild(frame);
  for (let i = 0; i < 100 && !frame.contentDocument?.querySelector("[name=low]"); i++) {
    await new Promise(resolve => setTimeout(resolve, 50));
  }
  const doc = frame.contentDocument;
  const low = doc.querySelector("[name=low]");
  const high = doc.querySelector("[name=high]");
  check(low?.min === "1" && high?.max === "10000" && doc.querySelector("[name=note]").maxLength === 8,
        "generated control bounds");
  low.value = "2";
  low.dispatchEvent(new Event("input"));
  check(high.getAttribute("aria-invalid") === "true" && doc.querySelector("#result").textContent.includes("limits.order"),
        "cross-field validation in generated form");
  high.value = "3";
  high.dispatchEvent(new Event("input"));
  doc.querySelector("form").requestSubmit();
  check(JSON.parse(doc.querySelector("#result").textContent).after.high === 3, "preview edited draft");
  frame.src = "./index.html";
  for (let i = 0; i < 100; i++) {
    const text = frame.contentDocument?.querySelector("#result")?.textContent;
    if (text?.includes('"activated"')) return;
    await new Promise(resolve => setTimeout(resolve, 50));
  }
  throw new Error("sample page failed to render the local decision");
}

try {
  await run();
  await fetch("/report", { method: "POST", body: "passed" });
} catch (e) {
  await fetch("/report", { method: "POST", body: String(e.stack ?? e) });
}
