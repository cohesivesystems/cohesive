# Encoding-independent portable IR

Decision for [#700](https://github.com/cohesivesystems/cohesive/issues/700). JSON
remains the deployed format. Deterministic CBOR is the first proposed compact
encoding. The envelope, new fingerprints, binary codec and CLI flags below
are planned work. Existing applications keep their current byte digest and
revision pins until both producer and host support migration.

## One definition, several representations

1. Lower Lean source into typed, validated definitions. Preserve exact
   references, binding origins, enum identities, ordered actions and explicit
   policies. Derive the required features from reachable definitions.
2. Project the same definitions into inspectable JSON or compact binary.
   Generate Rust data types and codecs from the Lean contract. Keep the
   interpreter, planner, physical layouts and adapters handwritten.
3. Decode, validate and link before preparing a plan. A host may replace names
   with dense slots, compile bytecode or cache a plan. Those choices are local.
   Cache keys must also cover target capabilities, adapter configuration and
   compiler version.

The [platform review](platform-review.md) defines identity and linkage.
Follow the C# [execution document pattern](../../src/Cohesive.Transitions/IR/TransitionDefinitionDocuments.cs)
by separating the payload from identity, source metadata and evidence.
Lean workflows and transitions share a typed document and scalar expression
language. [Entity contracts](../Cohesive/Portable/EntityIR.lean) resolve
selectors and [schema refinements](../Cohesive/Portable/SchemaIR.lean) before
encoding. Point reads and initializers compare typed owners and payloads.
[JSON projection](../Cohesive/Portable/EntityJson.lean) chooses where to
place catalogs, field bindings and creation rows.

[Query documents](../Cohesive/Portable/QueryIR.lean) retain typed operators,
exact sources and shape-indexed projections. Like C# [logical nodes](../../src/Cohesive.Relations/IR/LogicalQueryNodes.cs)
and [binding flow](../../src/Cohesive.Relations/IR/RelationQueryBindingFlowAnalyzer.cs),
they separate expression scope and result contracts from execution placement.
Lean's current profile is an ordered tree with explicit child arguments. It has
no shared node IDs or general DAG, temporal joins, paging or Datalog transport.
Preserve snapshot order, argument order, projection order and duplicates across
codecs. [Query JSON](../Cohesive/Portable/Query.lean) alone selects transport
tags and positional operands.

[Application IR](../Cohesive/Portable/ApplicationIR.lean) completes the
typed model for the current executable profile. Like C# [offline composition](../../src/Cohesive.Application/ApplicationModelBuilder.cs)
and [API contracts](../../src/Cohesive.Api/ApiDefinition.cs), the model
separates named operations from their public exposure and host lifecycle.
HTTP and JSON Lines can target the same revision. Preserve the operation
kind, path segments, command response mapping, projected read reference
and endpoint order. The current profile does not include gRPC, GraphQL,
pagination or authorization policy.

[Linking](../Cohesive/Portable/Link.lean) returns data without a proof
marker. [Publication](../Cohesive/Portable/ApplicationJson.lean) uses the
original typed transitions for solver checks and the linked model for the
artifact. A future encoder must reuse this gate. The current JSON projection
puts repository requirements on each entity and repeats shared enum
dependencies in each command. These are wire layout choices. The application
owns the repository requirement and every command retains its own enum
closure for independent admission.

## Identity and framing

| Value | Inputs | Example change |
| --- | --- | --- |
| Semantic fingerprint | Versioned canonical semantic representation and exact dependency identities | Changing a guard or the meaning of a referenced enum |
| Artifact digest | Exact transferred bytes, including provenance | Changing JSON to CBOR or moving a declaration |
| Plan cache key | Verified semantics and chosen realization | Changing a backend capability or runtime compiler |

Specify one domain-separated, versioned canonical hashing input for all
encoders. Use stable field and variant IDs from the contract, exact integers,
UTF-8 strings and explicit presence tags. Preserve declaration order for
fields, guards, branch priority, writes, events and cases. Sort set-like
catalogs by stable identity. Group recursive dependencies before hashing.
Exclude source positions, display metadata, encoding choice and proof records
from semantic fingerprints. Include executable defaults and required semantics.
A fingerprint identifies a definition under these rules. It does not establish
behavioral equivalence between different programs.

Introduce a bounded frame with a magic value, envelope version, codec ID,
payload size, language revisions, required features, root identity and semantic
fingerprint. Keep the digest of the complete frame external to the bytes it
covers. Verify the digest against a trusted pin where one is required. Decode
only the declared format. Reject unknown required features, duplicate fields,
invalid tags, overlong lengths, trailing bytes, excessive nesting or allocation,
and mismatched fingerprints. Recompute requirements and resolve exact
references before admitting code. A failed reload must leave the last
admitted plan serving. Retain old readers for persisted revisions and journals.

## Codec rollout and acceptance

- Freeze stable tag assignments independently of Lean constructor order.
  Reserve retired IDs. Define the treatment of optional fields, absent values
  and explicit nulls. Enforce the target integer bounds without conversion
  through floating point. Never hash a lossy legacy projection. For example,
  current workflow JSON carries outcome tokens while the typed definition
  retains the complete result enum. A new lossless profile must carry that
  contract or an exact reference to it.
- Keep JSON for inspection. Start the compact profile with deterministic CBOR
  using integer keys, definite lengths, shortest exact integers and a single
  prescribed map ordering. Benchmark before adopting it as a default. For
  inference, reference large immutable tensors separately by digest, dtype,
  layout and dimensions.
- Add explicit build format selection and automatic frame recognition for
  serving and inspection. Feed raw bytes to Rust and Wasm. Generated TypeScript
  HTTP clients remain independent of the artifact codec. Keep deployment pins
  and in-flight retries tied to their original artifact during migration.
- Gate release on cross-language golden vectors and malformed-input tests.
  Require both encodings to recover the same typed model, semantic fingerprint,
  capabilities, diagnostics, transition decisions and workflow replay traces.
  Include changed source locations, conflicting revisions, Unicode, enum ID vs
  token, signed integer extrema and omitted vs null defaults. Compare compressed
  and uncompressed bytes, encode/decode cost, peak memory and cold plan startup
  for fulfillment, durable packing, large relation plans and browser previews.
