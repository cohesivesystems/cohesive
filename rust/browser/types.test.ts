import { app, type State, type Command, type Outcome } from "./application.js";

import type { Event as StockEvent } from "./events.js";

function describe(event: StockEvent): string {
  const revision: 1 = event.revision;
  if (event.type === "fulfillment/stock-reserved") return String(event.payload.quantity);
  // @ts-expect-error Depletion has a SKU only.
  event.payload.quantity;
  const depleted: "fulfillment/stock-depleted" = event.type;
  return event.payload.sku;
}

import { RuntimeProblem, type ProblemCode } from "./runtime.js";
const classify = (error: RuntimeProblem): ProblemCode => error.code;
// @ts-expect-error Problem codes are generated from Lean.
const unknownProblem: ProblemCode = "unclassified";
// @ts-expect-error The shared vocabulary is not binding metadata.
app.unknownEntity;

// Exercise the generated Fleet declarations without running an application.
const command: Command = { ExpectedBlockers: 0 };
const state: State = { Active: false, RemainingBlockers: 0, Label: "pending" };

export async function check(wasm: ArrayBuffer, artifact: ArrayBuffer): Promise<Outcome> {
  const local = await app.load(wasm, artifact);
  const handle = local.pin(state);
  const delta = handle.previewDelta(command);
  const active: boolean | undefined = delta.changes.Active;
  // @ts-expect-error A sparse projection has no complete row.
  delta.after;
  // @ts-expect-error Command fields retain their declared types.
  handle.previewDelta({ ExpectedBlockers: "0" });
  handle.dispose();
  const candidate = local.preview(state, command);
  const outcome: Outcome = candidate.outcome;
  // @ts-expect-error Fleet declares no read.
  await app.read("http://localhost", "ready");
  // @ts-expect-error Shape checking must reject incomplete commands.
  local.preview(state, {});
  // @ts-expect-error A flag is not an integer.
  await app.invoke("http://localhost", "ready", { ExpectedBlockers: false });
  // @ts-expect-error Only declared outcomes are admitted.
  const impossible: Outcome = "undeclared";
  return outcome;
}

import type { State as OrderState, Command as Submit } from "./orders.js";
const valid: Submit = { expected: "Draft" };
// @ts-expect-error Semantic IDs are not wire tokens.
const invalid: OrderState = { status: "draft" };
// @ts-expect-error Enum positions cannot cross the wire.
const ordinal: Submit = { expected: 0 };

import { app as stock, refinements, type RefinedValues, type Command as Limits } from "./stock.js";
const minimum: RefinedValues["stock/quantity"] = refinements.schemas[0].bounds.range[0];
// @ts-expect-error Refined wire values preserve their scalar kind.
const badNote: RefinedValues["stock/short-note"] = 42;
const limits: Limits = { low: 1, high: 2, notify: [{ name: "Jo" }] };
const nullable: Limits = { ...limits, note: null };
// @ts-expect-error Recipient schemas must be projected too.
const wrong: Limits = { ...limits, notify: [{ name: 42 }] };
// @ts-expect-error Only note has a null default.
const badLow: Limits = { ...limits, low: null };

export function normalize(runtime: Awaited<ReturnType<typeof stock.load>>, draft: unknown): string {
  const result = runtime.validate(draft);
  return result.valid ? result.value.note : result.errors[0].path;
}

import { app as reservations, type Key as ReservationKey } from "./fulfillment.js";
export async function addresses(key: ReservationKey) {
  const command = {reason: "ReservationExpired"} as const;
  const result = await reservations.invoke("http://localhost", key, command);
  const outcome: "Marked" | "AlreadyMarked" = result.outcome;
  const reason: "OrderCancelled" | "ReservationExpired" = result.emissions[0].reason;
  const quantity: number = result.emissions[0].quantity;
  // @ts-expect-error Command values use wire tokens.
  await reservations.invoke("http://localhost", key, {reason: "expired"});
  // @ts-expect-error The event reason and outcome are different enums.
  const badReason: typeof reason = result.outcome;
  // @ts-expect-error Event fields are read-only.
  result.emissions[0].quantity = 0;
  const order: "example/order" = result.references.orderId.entity;
  const item: "example/inventory" = result.references.sku.entity;
  // @ts-expect-error Same-partition references still identify different entities.
  const wrongKey: ReservationKey = result.references.sku;
  // @ts-expect-error A local ID cannot identify a reservation without a partition.
  await reservations.invoke("http://localhost", "r1", command);
  return {order, item, outcome, reason, quantity};
}

import { app as inventory, type Command as AdjustStock } from "./inventory.js";
export async function reserveTwo() {
  const command: AdjustStock = {change: "Reserve", quantity: 2};
  // @ts-expect-error A result token cannot specify an operation.
  const wrong: AdjustStock = {change: "Reserved", quantity: 2};
  const item = await inventory.read("http://localhost", "sku1");
  if (item) {
    const count: number = item.available;
    // @ts-expect-error the projection omits the partition
    item.partition;
  }
  const result = await inventory.invoke("http://localhost", {partition: "west", id: "sku1"}, command);
  const available: number = result.after.available;
  return available;
}

import { app as service } from "./orderservice.js";
export async function submitDraft(origin: string) {
  const { id } = await service.create(origin);
  const result = await service.invoke(origin, id);
  if (!result) return;
  if ("code" in result) {
    const code: "OrderNotDraft" = result.code;
    return code;
  }
  // @ts-expect-error A projected response does not disclose the stored partition.
  result.partition;
  // @ts-expect-error The service supplies the partition.
  await service.invoke(origin, { partition: "local", id });
  // @ts-expect-error Stock has no creation operation.
  await inventory.create(origin);
  return result.status;
}

import { app as store, workflowInputs } from "./store.js";
export async function checkout(origin: string) {
  const { id } = await store.createOrder(origin);
  const decision = await store.submit(origin, id);
  const token: "Submitted" | "OrderNotDraft" = decision.outcome;
  // @ts-expect-error HTTP uses the enum's wire spellings, not its Lean case IDs.
  const caseId: "submitted" | "notDraft" = decision.outcome;
  const readiness: "Present" | "Unknown" = (await store.ready(origin, { order: id, sku: "sku1" })).outcome;
  // @ts-expect-error Both branches require keys.
  await store.ready(origin, { sku: "sku1" });
  const bounds: readonly [1, 2147483647] = workflowInputs.fulfill.quantity.bounds.range;
  const result = await store.fulfill(origin, { order: id, sku: "sku1", quantity: bounds[0] });
  // @ts-expect-error The workflow requires the refined field.
  await store.fulfill(origin, { order: id, sku: "sku1" });
  // @ts-expect-error The wire representation of Units is numeric.
  await store.fulfill(origin, { order: id, sku: "sku1", quantity: "2" });
  const status: "Submitted" | "Unavailable" | "UnknownOrder" | "Released" | "ReleaseFailed" = result.outcome;
  // @ts-expect-error A workflow requires every key, including keys on failure branches.
  await store.fulfill(origin, { order: id, quantity: 2 });
  // @ts-expect-error Release is an internal transition.
  await store.release(origin, "sku1", { quantity: 2 });
  // @ts-expect-error The quantity contract is numeric.
  await store.reserve(origin, "sku1", { quantity: "2" });
  return status;
}
