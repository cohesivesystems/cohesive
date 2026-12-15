/** Shared ESM entry for browsers, workers and TypeScript clients. */
export interface Decision<State, Outcome extends string, Event = string> {
  readonly applied: boolean;
  readonly after: State;
  readonly emissions: readonly Event[];
  readonly outcome: Outcome;
}

/** Paths use JSON Pointer. Codes remain stable when messages are localized. */
export interface InputIssue {
  readonly path: string;
  readonly code: string;
  readonly message: string;
}

interface Issues {
  readonly errors: readonly InputIssue[];
  readonly truncated: boolean;
}

export type ValidationResult<Command> =
  | { readonly valid: true; readonly value: { readonly [K in keyof Command]-?: NonNullable<Command[K]> } }
  | ({ readonly valid: false } & Issues);

/** A pinned invocation problem. Codes are stable across message translations.
 * Business rejections and ordered input issues have their own contracts. */
export class RuntimeProblem extends Error {
  constructor(readonly status: number, readonly code: string, message: string) {
    super(message);
    this.name = "RuntimeProblem";
  }
}

export class ValidationError extends Error {
  constructor(readonly issues: Issues) {
    super(issues.errors.map(e => `${e.path} ${e.message}`).join("\n"));
    this.name = "ValidationError";
  }
}

/** Same local IDs can address different rows in different partitions. */
export interface PartitionKey<Entity extends string = string> {
  readonly entity?: Entity;
  readonly partition: string;
  readonly id: string;
}

export type ReferenceKeys<Links extends readonly {
  field: string; target: string; revision: number;
}[]> = {
  readonly [L in Links[number] as L["field"]]: Required<PartitionKey<L["target"]>> & {
    readonly revision: L["revision"];
  };
};

export interface Binding {
  readonly partitioned: boolean;
  readonly idChars: string;
  /** Generated missing-row code, distinct from a missing route. */
  readonly unknownEntity: string;
  readonly entity: string;
  readonly operation: string;
  readonly revision: string;
  readonly post: string;
}

interface Interpreter extends WebAssembly.Exports {
  memory: WebAssembly.Memory;
  input(length: number): number;
  output(): number;
  load_v1(): number;
  preview_v1(): number;
  validate_v1(): number;
}

const utf8 = new TextEncoder();
const decoder = new TextDecoder("utf-8", { fatal: true });

// The native target supports i64. Never let a rounded number drive a decision.
function exact(_key: string, value: unknown): unknown {
  if (typeof value === "number" && (!Number.isFinite(value) || Math.abs(value) > Number.MAX_SAFE_INTEGER)) {
    throw new RangeError("Cohesive integers must be safe JavaScript integers");
  }
  return value;
}

/** Read a current projection in the server-bound partition without loading Wasm. */
function bindRead<Result>(binding: Binding, path: string) {
  return async (origin: string, id: string, signal?: AbortSignal): Promise<Result | undefined> => {
    if (!valid(id, binding.idChars)) throw new Error("Invalid entity ID");
    const response = await fetch(new URL(origin).origin + path.replace("{id}", id), {
      signal, redirect: "error", cache: "no-store", headers: { "x-cohesive-revision": binding.revision },
    });
    const result = await pinned(response, binding.revision, binding.unknownEntity);
    if (result === undefined) return undefined;
    if (!response.ok) throw new Error(result.error ?? "Point read failed");
    return result;
  };
}

function valid(s: string, chars: string) {
  return typeof s === "string" && s.length > 0 && [...s].every(c => chars.includes(c));
}

async function pinned(response: Response, revision: string, missing?: string) {
  const actual = response.headers.get("x-cohesive-revision");
  if (!actual) throw new Error(`HTTP ${response.status}: missing Cohesive revision`);
  if (actual !== revision) {
    if (response.status >= 500) throw new Error(`HTTP ${response.status}: server unavailable`);
    throw new Error("Server revision mismatch. Refresh the application before retrying.");
  }
  let result;
  try {
    result = JSON.parse(await response.text(), exact);
  } catch (cause) {
    if (cause instanceof RangeError) throw cause;
    throw new Error(`HTTP ${response.status}: invalid Cohesive JSON response`, { cause });
  }
  // Successful projections may themselves contain fields named code or error.
  if (!response.ok && typeof result?.error === "string" && typeof result.code === "string") {
    if (response.status === 404 && result.code === missing) return undefined;
    throw new RuntimeProblem(response.status, result.code, result.error);
  }
  return result;
}

/** Bind generated application types to one exact model revision. */
export function bind<State, Command, Outcome extends string,
  Key extends string | PartitionKey = string, References = never, Event = string, ReadResult = never,
  Rejection extends { readonly code: string } | undefined = undefined>(
  binding: Binding & ([ReadResult] extends [never] ? { get?: never } : { get: string }) &
    ([Rejection] extends [undefined] ? { createPath?: never } : { createPath: string; get: string }),
) {
  const { revision, post } = binding;
  type Result = Decision<State, Outcome, Event> &
    ([References] extends [never] ? unknown : { readonly references: References });

  /** Load the raw artifact once. No network or storage operations occur during preview. */
  async function load(wasm: ArrayBuffer, artifact: ArrayBuffer) {
    const { instance } = await WebAssembly.instantiate(wasm);
    const api = instance.exports as Interpreter;
    let trapped = false;
    function exchange(bytes: Uint8Array, call: () => number) {
      if (trapped) throw new Error("Wasm instance unusable after trap. Reload the application.");
      try {
        return transfer(bytes, call);
      } catch (cause) {
        if (cause instanceof WebAssembly.RuntimeError) {
          trapped = true;
          throw new Error("Wasm trapped. Reload the application.", { cause });
        }
        throw cause;
      }
    }
    function transfer(bytes: Uint8Array, call: () => number) {
      const ptr = api.input(bytes.length);
      // Either call may grow linear memory and detach the previous view.
      new Uint8Array(api.memory.buffer, ptr, bytes.length).set(bytes);
      const size = call();
      const reply = decoder.decode(new Uint8Array(api.memory.buffer, api.output(), Math.abs(size)));
      if (size < 0) throw new Error(reply);
      return JSON.parse(reply, exact);
    }
    if (exchange(new Uint8Array(artifact), api.load_v1) !== revision) {
      throw new Error("Application revision changed. Regenerate the TypeScript bindings.");
    }
    return {
      revision,
      /** Check untrusted JSON before a snapshot or server is available. */
      validate(input: unknown): ValidationResult<Command> {
        const json = JSON.stringify(input, exact);
        if (json === undefined) throw new TypeError("Expected a JSON value");
        const result = exchange(utf8.encode(json), api.validate_v1);
        return { valid: !("errors" in result), ...result };
      },
      preview(snapshot: State, command: Command): Result {
        const result = exchange(utf8.encode(JSON.stringify([snapshot, command], exact)), api.preview_v1);
        if ("errors" in result) throw new ValidationError(result);
        return result;
      },
    };
  }

  async function send(origin: string, path: string, signal?: AbortSignal, body?: string, missing?: string) {
    const response = await fetch(new URL(origin).origin + path, {
      method: "POST", signal, redirect: "error", body,
      headers: {
        ...(body === undefined ? {} : { "content-type": "application/json" }),
        "x-cohesive-revision": revision,
      },
    });
    return { response, result: await pinned(response, revision, missing) };
  }

  /** The server re-evaluates the command against its own row under the pinned revision. */
  async function invoke(origin: string, key: Key, command: Command, signal?: AbortSignal): Promise<Result> {
    const id = typeof key === "string" ? key : key?.id;
    if (!valid(id, binding.idChars)) throw new Error("Invalid entity ID");
    let path = post.replace("{id}", id);
    if (binding.partitioned) {
      if (typeof key === "string" || !valid(key.partition, binding.idChars)) throw new Error("Invalid entity partition");
      if (key.entity !== undefined && key.entity !== binding.entity) throw new Error("Wrong entity type");
      path = path.replace("{partition}", key.partition);
    } else if (typeof key !== "string") {
      throw new Error("Unexpected partitioned key");
    }
    const { result } = await send(origin, path, signal, JSON.stringify(command, exact));
    // Domain rejections (including 409 and 422) are ordinary typed decisions.
    if ("errors" in result) throw new ValidationError(result);
    if ("error" in result) throw new Error(result.error);
    return result;
  }

  const access = binding.get === undefined ? {} : { read: bindRead<ReadResult>(binding, binding.get) };
  // The binding above requires a GET route exactly when a result type was supplied.
  type Access = [ReadResult] extends [never] ? {} : { read: ReturnType<typeof bindRead<ReadResult>> };
  const base = { ...binding, load, ...access as Access };

  // A collection has a fixed scope and bodyless commands. The served projection
  // can omit private state and events still present in the local preview.
  async function create(origin: string, signal?: AbortSignal): Promise<{ readonly id: string }> {
    if (binding.createPath === undefined) throw new Error("Missing create route");
    const { response, result } = await send(origin, binding.createPath, signal);
    if (response.status !== 201 || !valid(result.id, binding.idChars)) throw new Error(result.error ?? "Create failed");
    return result;
  }

  async function submit(origin: string, id: string, signal?: AbortSignal): Promise<ReadResult | Rejection | undefined> {
    if (!valid(id, binding.idChars)) throw new Error("Invalid entity ID");
    const { response, result } = await send(origin, post.replace("{id}", id), signal, undefined, binding.unknownEntity);
    if (result === undefined) return undefined;
    if (!response.ok && (typeof result?.code !== "string" || "error" in result)) {
      throw new Error(result?.error ?? "Command failed");
    }
    return result;
  }

  type Actions = [Rejection] extends [undefined] ? { invoke: typeof invoke }
    : { create: typeof create; invoke: typeof submit };
  const actions = binding.createPath === undefined ? { invoke } : { create, invoke: submit };
  return Object.freeze({ ...base, ...actions as Actions });
}

/** Execute one generated HTTP projection. A workflow outcome or a rejected
 * decision is data. Missing rows and transport failures throw. */
export async function callEndpoint<Result>(
  origin: string, revision: string, method: "GET" | "POST", route: string, chars: string,
  id: string | undefined, input: unknown, signal?: AbortSignal,
): Promise<Result> {
  if (id !== undefined && !valid(id, chars)) throw new Error("Invalid entity ID");
  const path = id === undefined ? route : route.replace("{id}", id);
  const response = await fetch(new URL(origin).origin + path, {
    method, signal, redirect: "error", cache: "no-store",
    headers: {
      "x-cohesive-revision": revision,
      ...(input === undefined ? {} : { "content-type": "application/json" }),
    },
    body: JSON.stringify(input, exact),
  });
  const result = await pinned(response, revision);
  if (!response.ok) {
    if (result.errors) throw new ValidationError(result);
    if (result.applied !== false) {
      if (result.error && typeof result.error === "object") {
        throw new Error(`HTTP ${response.status}: query failed`, { cause: result.error });
      }
      throw new Error(result.error ?? `HTTP ${response.status}`);
    }
  }
  return result;
}
