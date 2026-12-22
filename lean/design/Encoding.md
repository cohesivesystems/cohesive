# Encoding-independent portable IR

Decision for [#700](https://github.com/cohesivesystems/cohesive/issues/700). JSON
remains the default. [Application frames](#application-frame-1) are available
with `cohesive build --framed`. Deterministic CBOR is the first proposed
compact encoding. Standalone schedules, queries and journal records keep
their existing envelopes.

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
Lean's current profile is an ordered tree with explicit child arguments.
[Ordered windows](Storage.md#relational-pagination) bind continuations
to parameter paths and add the pagination capability. The profile has
no shared node IDs or general DAG, temporal joins or Datalog transport.
Preserve snapshot order, argument order, projection order and duplicates across
codecs. [Query projection](../Cohesive/Portable/Query.lean) maps these
operators to a [wire layout](../Cohesive/Portable/QueryWire.lean) shared
by JSON export and Rust code generation.

[Application IR](../Cohesive/Portable/ApplicationIR.lean) completes the
typed model for the current executable profile. Like C# [offline composition](../../src/Cohesive.Application/ApplicationModelBuilder.cs)
and [API contracts](../../src/Cohesive.Api/ApiDefinition.cs), the model
separates named operations from their public exposure and host lifecycle.
HTTP and JSON Lines can target the same revision. Preserve the operation
kind, path segments, command response mapping, projected read reference
and endpoint order. The current profile does not include gRPC, GraphQL,
cursor bindings on Application routes or authorization policy.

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

## Application frame 1

The first profile covers a whole linked application. The root includes its
public routes, exact operation targets, referenced schemas and private
dependencies. New framed builds also carry an independently verifiable
[definition index](#definition-index-1).
The C# [execution fingerprinter](../../src/Cohesive/Execution/ExecutionDefinitionFingerprinter.cs)
and [normalization tests](../../src/Cohesive.Tests/ExecutionKernel/ExecutionDefinitionNormalizationTests.cs)
informed the separation of normalized semantic content from evidence and source.
This profile restricts numbers to exact integers and uses its own hash domain.
Its hashes cannot be substituted for C# execution references.

From `lean/` with the SDK on PATH, run

```sh
cohesive build --framed Examples/Store.lean store.cohesive
cohesive inspect store.cohesive
cohesive types store.cohesive > application.ts
```

[Lean](../Cohesive/Portable/Requirements.lean) derives the ordered, unique
requirements from the linked IR. The driver selects the projection only for
this invocation. Both projections verify the same source obligations. The
frame payload has three required members.

- `model` retains the original application document, including embedded query
  bytes for placement pins. Inner transition versions still describe the
  historical layout for admission. They are frozen in this profile.
- `results` pairs every workflow target in declaration order with its full
  outcome enum. Its ordered tokens must match the executable body. Equal IDs
  must have equal definitions across workflows, queries and commands.
- `requires` lists interpreter capabilities in ascending UTF-8 order. The
  `transitions` feature includes the current shape, validation and expression
  language. Optional features identify enum contracts, checked arithmetic,
  refinements, point reads, initializers, workflows, query semantics, repository
  guarantees and endpoint protocols. Workflow support includes the current
  structured iteration semantics. Placement, driver limits and authentication
  remain deployment concerns. A durable requirement without an entity has
  no representation in this profile and fails publication.

[Rust](../../rust/src/plan/frame.rs) emits the following three parts. The
complete frame is limited to 8 MiB. LF is one byte. There is no final LF.

```text
COHESIVE/1 json <decimal payload byte count> definitions/1 LF
<compact manifest> LF
<UTF-8 JSON payload>
```

The count uses shortest unsigned decimal. The manifest is the compact JSON
serialization in fixed key order `language`, `root` (id then revision),
`requires`, `semanticSha256`, `payloadSha256`, then `definitions`. Original frames omit
both the ` definitions/1` suffix and the last member. The language is `application/1`.
The reader reconstructs the expected header and compares every byte. It
rejects unsupported profiles, extra or missing requirements, duplicate JSON
keys, floating point, oversized integers, invalid result contracts and digest
mismatches. The ordinary application linker still checks evidence markers,
exact references, target support, every operation and seed. A successful
inspection performs that same admission without opening a repository.

For the semantic digest, concatenate the ASCII domain
`cohesive/application/1/c14n/1`, one zero byte and the canonical payload.
Remove only transition `source` and `verification`, query `source` and workflow
body `source`. Keep diagnostic codes and messages returned by validation.
Encode compact UTF-8 JSON using serde_json string escaping, recursively
sorted keys, exact decimal integers and original array order. Enum, refinement
and domain catalogs must already be in unique ID order. Case, declaration,
argument and action order remain significant. Hash with SHA-256 and use
lowercase hex. [The independent fixture](../Tests/Frame.py) reproduces this
from the Lean output and exercises an actual HTTP commit.

The payload digest covers its exact bytes. The external deployment revision
is SHA-256 of the entire frame. A source move changes the deployment pin but
preserves semantic identity. The legacy revision remains SHA-256 of the
original model bytes. Rebuild clients and provision distinct pins when
switching profiles. Neither a digest nor a producer assertion authenticates
the artifact. Keep trusted deployment pins outside the frame.

## Definition index 1

Use `cohesive inspect store.cohesive` to retrieve the checked
`manifest.definitions`. Each entry has a `reference` and a set of direct
`dependencies`. Each reference includes a namespace (`kind`), an exact
`target` (`id`, `revision`) and a `fingerprint`. The same string can name
a result enum and a workflow, as in `fulfillment/review`. Operation IDs
still share one dispatch namespace. Sort the index and each dependency set
by ascending UTF-8 kind tag and ID. The linked profile admits one revision
per identity. Repeated identical contracts coalesce.

A fingerprint is SHA-256 of the ASCII domain `cohesive/definition/1/c14n/1`,
one zero byte and the canonical object `{kind, target, body, dependencies}`.
Use the same canonicalization and metadata exclusions as the application.
The body retains call order and multiplicity even when two sites share an
edge. Every dependency commits to its own dependencies, so a leaf edit
changes the fingerprints of all callers. The application retains its
existing semantic hash over the complete payload. Adding the derived index
changes only the exact frame pin.

| Definition | Body and direct dependencies |
| --- | --- |
| Enum or refinement | Exact schema, including ordered cases or validation diagnostics |
| Entity | Row layout, selectors and state refinement bindings, with enum and refinement pins |
| Transition | Command and subject, with the invariant, row reference mappings, entity contracts and local enum and refinement closure |
| Read or initializer | Projection and owner, or initial row and subject with its referenced entities |
| Query | Normalized logical document with its ordered snapshots, entity contracts and enums |
| Workflow | Input, outcomes, activation bodies, continuations and policies, with result enum, refinements and every local call |

An entity pin identifies a row contract. A reference to that row never
imports the target module's operations. Self references and mutually linked
rows therefore introduce no recursive hashing. Unversioned external subjects
remain embedded in their commands. The subject excludes seeds, repository
selection and protocol bindings. Those belong to the application. Labels,
timers and external wait contracts remain local workflow content. The current
runtime permits one level of durable child calls. Recursive local calls
require a future grouped fingerprint profile.

The native and Wasm readers rederive the index before admission. A missing
pin, incorrect identity or revision, changed digest, reordered list or
noncanonical header fails the load. The generated decoder supplies detailed
edge diagnostics on a mismatch. Keep deployment pins external. An older
reader cannot execute an indexed frame. The new reader accepts original
frames and legacy JSON without assigning them an index.

The C# [exact catalog](../../src/Cohesive/Execution/ExecutionDefinitionDocumentCatalog.cs)
distinguishes identity, revision and fingerprint failures. The portable
profile adds a kind tag and uses positive numeric revisions. It records
direct dependencies for the executable local profile, without importing
the full [C# workspace](../../src/Cohesive.Semantics/README.md) or claiming
API compatibility from digest equality.

### Generated Rust codecs

[Codecs.lean](../Codegen/Codecs.lean) reads the elaborated Lean declarations.
The generated [Rust module](../../rust/src/plan/codec.rs) uses Serde to read
and write the shared contracts on the host and in Wasm. The `host` feature
adds workflows and schedules. Cargo uses the checked-in module without
running Lean.

| Lean authority | Rust projection | Checks after decoding |
| --- | --- | --- |
| [Definition references](../Cohesive/Portable/Definitions.lean) and `IR.Ref` | Definition kind, pin, reference and `Target` | Exact identity, revision and fingerprint |
| [Wire layout](../Cohesive/Portable/SchemaWire.lean) | Transparent `Shape` of ordered field pairs, boxed nested shapes | Unique fields, resolved enums, permitted collection placement |
| [EnumSchema](../Cohesive/Model/Enum.lean) | Ordered ID/token pairs and a `u64` revision | Positive revision, nonempty unique IDs and tokens |
| [Refinement and Bounds](../Cohesive/Model/Validation.lean) plus wire bindings | Inclusive `i64` ranges and `u32` UTF-16 lengths | Ordered bounds, field type, catalog membership and binding order |
| Wire entity, reference, domain and read | Declared rows and exact selectors, reference edges and projected columns | Key types, distinct identity and partition, target revisions and projection slots |
| [Wire expressions](../Cohesive/Portable/TransitionWire.lean) | `Expr<F>` with boxed recursive operands | Lexical scope, scalar type, exact case ID and arithmetic permission |
| Wire outputs, emission and body | Ordered event columns or text, branches and continuations | Key immutability, event layout and declared outcomes on every path |
| Wire validation and [semantic triggers](../Cohesive/Portable/TransitionIR.lean) | Positional defaults, predicates, length and count | Trigger uniqueness, field type, enum token, bounds and rule identity |
| [Relational layout](../Cohesive/Portable/QueryWire.lean) | `QuerySpec`, `Node<F, S>`, `Measure<F>` and `Mode` | Exact scans, binding scope, ordered arguments, inferred output and capability profile |
| [Operation envelopes](../Cohesive/Portable/OperationWire.lean) | `SharedState`, `Repository` and `OperationSpec` | One layout per root, repository agreement, command version, verification and seeds |
| [Artifact frames](../Cohesive/Portable/FrameWire.lean) and [requirements](../Cohesive/Portable/Requirements.lean) | Digest envelope, manifest, profile constants and capability tokens | Header boundaries, canonical bytes, derived requirements, hashes and pin diagnostics |
| [Application envelopes](../Cohesive/Portable/ApplicationWire.lean) | Modules, endpoints, status pairs, application catalog and framed payload | Target resolution, ordered response coverage, route collisions, capability and fingerprint checks |
| [Workflow layout](../Cohesive/Portable/WorkflowWire.lean) | `Process<Flow>`, tasks, operands, branches and joins | Lexical bindings, exact dependencies, outcomes, continuation reachability and limits |
| [Runtime envelopes](../Cohesive/Portable/RuntimeWire.lean) | Invocations, replies, validation, previews, decisions, query inputs and results | Method, revision, operation-specific shape, scope and outcome |
| [Diagnostics](../Cohesive/Portable/DiagnosticWire.lean) | Invocation problems, status mapping, structural codes and validation issues | Linked operation, issue order, path, truncation and public detail |
| [Runtime status](../Cohesive/Portable/RuntimeStatus.lean) | Schedule, parent, child and compaction replies | Journal admission, replay, current wait and next delivery |
| [Query placement](../Cohesive/Portable/PlacementWire.lean) | Deployment, versioned adapters, physical plan manifest and approved query pins | Binding normalization, capability checks, stage coverage, SQL compilation and pin verification |
| [Durable journals](../Cohesive/Portable/JournalWire.lean) | Schedule records, keyed deliveries and events, bound waits, checkpoint cursors and journal profiles | Storage locks, canonical byte comparison, receipt digests, replay and compaction |
| Process policies, effects and [schedule](../Cohesive/Portable/Schedule.lean) | Typed clauses, effects, observations and schedule specification | Adapter support, wait arbitration, replay and cleanup |

The [schema projection](../Cohesive/Portable/SchemaWire.lean) flattens the
recursive field list and changes a full enum to a catalog ID. The linked
Lean model retains the proofs and typed paths. The generator omits fields
and constructor arguments of type `Prop`. It rejects unsupported data
types. Rust [checks the catalog](../../rust/src/plan/model.rs) again at
admission. Generated records deny unknown properties. The `object` and
`optional` variants serialize inferred query results, but a declared input
cannot deserialize either variant. The query reader infers the result shape
and compares it with the submitted result. Rust owns definition index
construction, runtime rows, admission checks and evaluators.

#### Artifact frames and capabilities

[FrameWire](../Cohesive/Portable/FrameWire.lean) defines the digest envelope,
manifest fields, profile identifiers, index suffix and complete frame limit.
The Rust reader instantiates `ArtifactEnvelope` with `&RawValue`. Both the
writer and reader hash the original UTF-8 model. For example, replacing
an escaped character with the equivalent literal changes the digest.
Journal writers pass their serialized record directly to the same encoder.

[Requirements](../Cohesive/Portable/Requirements.lean) declares each
`Capability` once. Its constructor name is the exact token. Generation
checks declaration order and emits a Rust enum that accepts only strings.
The application profile is a sorted set represented by a list. The reader
compares that list directly with the demands it derives from the complete
catalog, including private commands. Sorting or deduplicating a supplied
list would hide errors. A standalone or embedded query instead requires
`catalog-query`, `ordered-bags`, `checked-i64` in that order. Rust opts into
that ordered profile independently. Adding a token to the grammar alone
cannot enable execution.

The [frame reader](../../rust/src/plan/frame.rs) checks the byte limit,
splits the first two LF delimiters, and verifies the profile and payload
length. It builds the expected manifest from the payload and compares
the entire encoded header. The successful path avoids decoding a second
copy of the definition index. On a mismatch, the generated decoder lets
the reader identify a changed dependency or revision. A structurally
valid manifest with different whitespace still fails the byte comparison.
Lean's JSON projection is for structural inspection because its object
keys are sorted. The Rust encoder preserves the required declaration order.

#### Application and operation projection

[Publication](../Cohesive/Portable/ApplicationJson.lean) builds one
`SharedState` per module. It owns the repository requirement, row layout
or domain, invariant and ordered seeds. An operation cannot supply those
members. Rust checks the command and state together without combining
JSON objects. Each prepared plan owns its copy of the state contract.

In Lean, `CommandFields` supports inspection before verification.
`VerifiedOperation` adds the producer assertion after solver checks.
`OperationSpec` adds the exact revision. Lean's derived encoder and the
Rust generator flatten the same inherited fields. Rust requires both
members and checks the marker independently. The current generator
supports inheritance only between records without type parameters.

The [protocol example](../Examples/Proofs/PortableApplication.lean) exposes
`orders/submit@1` through JSON Lines and three HTTP bindings. Each HTTP
binding owns an ordered table of outcome IDs and status codes. A
`decision` tuple always includes its fifth slot. JSON null requests the
full decision and an exact point read requests a projection.
Named fields ending in `?` in Lean use omission. For example, unrefined
commands omit `refinements`. An explicit null there fails decoding.

The `http-view` and `navigation` capabilities describe a `view` tuple with
a name, keyed GET path, exact query reference and `ViewPolicy`. A required
`parent` member is null for a bare array or a pair of collection output name
and root projections. The collection and order key are total paths. Both
contribute to the application fingerprint independently of the query.

The shared [selector](../Cohesive/Portable/Navigation.lean) contains a list
of traversal and path pairs followed by a scalar leaf path.
For example, `reservations[*].stock?.available` lowers to

```json
{"steps":[["each",["reservations"]],["optional",["stock"]]],"leaf":["available"]}
```

All paths use the same segments as required query operands. A literal dot
inside a field stays in one segment. The [reader](../../rust/src/plan/navigation.rs)
resolves each path once, checks its container kind, then changes scope.
`require` fails on absence, `optional` returns null and `each` preserves
order and multiplicity. Required query operands continue to reject implicit
optional traversal and mapping. The HTTP interpreter enforces its own
integer and response limits. Regenerate deployments authored with the
earlier single-field view codec. Quoted Lean labels now export without
Lean's quotation delimiters, which can change existing pins.

The `http-admission` capability adds a single `admission` tuple with a
name, POST path, exact workflow target and `AdmissionPolicy`. The policy
contains the separate identity field, polling name and template, and one
pair per declared workflow wire token in order. The second member is
a status label or an explicit null that masks an execution failure.
Both routes share one target by construction. The reader also checks
the complete table against the linked result and registers both routes
in the same collision check as ordinary endpoints. A route edit changes
the application pin independently of the workflow body.

`ApplicationSpec` is parameterized by the embedded query and workflow
representations. Lean supplies typed documents. Rust borrows their original
JSON slices during admission. This preserves the query byte digest and
allows workflow errors to include the target. Wasm rejects nonempty native
catalogs before interpreting the bodies. Similarly, the frame reader
instantiates `ApplicationPayload` with a borrowed model. The exact bytes
are available for hashing without serializing the decoded data again.

#### Expression and transition projection

[Lowering](../Cohesive/Portable/TransitionLower.lean) checks the indexed IR.
[Projection](../Cohesive/Portable/TransitionJson.lean) erases result indices
and maps each field to a lexical root. Transition names, query paths and
workflow names share one expression tree. Rust resolves them to slots in the
corresponding row. For example, the Inventory test `cmd.change == .reserve`
travels as

```json
{"eq":[{"command":"change"},{"case":["inventory/change","reserve"]}]}
```

The case ID is `reserve`. A supplied command or default uses the external
token `Reserve`. The generated decoder accepts only scalar literals and
defaults. A malformed non-scalar default now fails during decoding. Rust
still checks the field's kind and enum membership at admission.

Constructor names in the wire declarations are persisted tags. Anonymous
constructor arguments give Lean's derived JSON writer positional payloads,
which the generator reflects into Serde variants. A direct recursive edge
uses `Box<Self>`. The event payload is untagged for compatibility, so a text
expression is an object and a record event is an ordered array of pairs.
A prepared rule can carry a range from the catalog. Serde skips this
runtime variant in both directions.

#### Relational query projection

The [wire layout](../Cohesive/Portable/QueryWire.lean) uses positional
operands for scans, filters, projections, left joins, grouping and correlated
bindings. Both standalone and embedded queries use `QuerySpec`. The
[generator](../Codegen/Codecs.lean) preserves two independent parameters.
Rust decodes `Node<Vec<String>, Target>` and [binds](../../rust/src/plan/query/wire.rs)
it to `Node<Vec<usize>, usize>` once. A field path becomes a sequence of
column slots. A scan target becomes a table index. The planner, SQL emitters
and in-memory evaluator all consume this bound tree.

For example, [order coverage](../Examples/Demand.lean) groups reservations
and joins inventory inside a correlated `collect`. Its child receives
`orderId` from the order row followed by `minimum` from the request.
Swapping just these argument pairs invalidates the child contract. The
join predicate and matched columns see both rows. Required columns see
only the left row. A missing match still produces a line with absent stock.

Lean emits the result as an ordered layout. Rust retains the submitted
`result` as JSON until it compares it with the inferred layout, including
nested records. Only the inferred layout reaches execution. The runtime
also checks the capability list independently of the generated grammar.

#### Query deployment and physical manifests

[PlacementWire](../Cohesive/Portable/PlacementWire.lean) describes three
boundaries. A `Deployment` carries an operator's assertions about storage.
The [planner](../../rust/src/plan/query/placement.rs) checks them against
the admitted query and produces a `Manifest` even when no strategy succeeds.
`QueryPins` maps query IDs to independently approved physical digests.
The CLI and durable journal use the same map. Neither the application
artifact nor the report grants access to a database.

The v4 profile inlines the adapter `profile`, stage `operation` and demand
`op` tags alongside their fields. For example, a partition reader provides
key limits, while a SQL adapter provides columns and an ordering witness.
An unavailable occurrence omits `stage`. A statement omits `aggregate` for
a plain lookup. A global aggregate includes `correlation: null`. These
differences affect the digest.

The [generated Rust types](../../rust/src/plan/codec.rs) preserve v4 set
semantics. Source IDs key the binding and method maps. Rust sorts columns
by logical field and keeps duplicates for mapping diagnostics. It orders
guarantees by Lean declaration order, expression features by token and
index prefixes by their field sequences. The order *within* an index
prefix, the order of SQL parameters and the evaluation order of stages
are significant. Missing transfer grants become an empty set. A false
partition driver grant is omitted. Rust hashes the compact, key-sorted
UTF-8 report excluding `physical` itself.

A new adapter case needs a planner implementation and independent
qualification. The host replans from the query and deployment, checks the
approved pin and verifies the domain and dialect of the live driver.
The dialect stays on the internal strategy. Deserializing a report cannot
create a [live statement](../../rust/src/plan/query/live/mod.rs).

#### Runtime request and response envelopes

The [runtime contract](../Cohesive/Portable/RuntimeWire.lean) describes the
parts shared across applications. A linked operation supplies the actual
command, row and event schemas. For example, a bodyless JSON Lines method
can receive `{"method":"create"}` and reply with
`{"body":{"id":"1"},"revision":"…","status":201}`.
Sending `{"method":"create","body":null}` supplies a value and fails before
allocation. Optional `id` and `revision` must be strings if present.

The [host](../../rust/src/host/runtime.rs) requires an object for each
invocation. Its [JSON reader](../../rust/src/plan/strict.rs) rejects duplicate
members, including escaped aliases in nested objects, before building a map.
A fractional input can still reach field validation and receive a path-specific
issue. Artifact and replay decoding retain their integer constraint.
HTTP uses the same bodies with a separate status and revision header.
Repeated revision headers return 400. A stale pin returns 412.

A JSON Lines command can complete with status 200 and `applied: false`.
A workflow reports its terminal `outcome` and adds `failed: true` for a failed
terminal. Browser validation returns a normalized command or the shared
ordered issue list. Preview keeps the v1 pair `[before, command]`.
The generic decision contract allows Rust to borrow rows, references and
events when serializing. The Wasm mailbox and application-specific HTTP
facades retain their own framing.

Snapshot queries take `args` and `rows`. Live queries take only `args`.
A result carries a complete ordered bag or a named failure, so a workflow
can distinguish zero rows from a failed query before recording its input.
`Catalog.QueryError` supplies the semantic cases. Its constructor arguments
are now positional in Lean to derive the existing JSON layout, for example
`{"error":{"cardinality":["price",2]}}`. Callers using named arguments must
switch to positional arguments. The driver can also report
`{"error":{"workLimit":9}}`. Provider diagnostics stay in the host.

[Schedule and child status](../Cohesive/Portable/RuntimeStatus.lean)
reuse journal contracts. A returned `next` is a delivery the caller can
submit. Reading it does not advance the process. The host still checks
the current ticket, wait and replay history on submission.

#### Diagnostics and error contracts

The [diagnostic definitions](../Cohesive/Portable/DiagnosticWire.lean)
separate transport problems from model-defined outcomes. The same HTTP
status can carry different meanings. For example, an absent entity and a
missing route both return 404. Only the first means that a valid point
read found no row.

| Result | Example body | How to interpret it |
| --- | --- | --- |
| Invocation problem | `{"code":"unknownEntity","error":"unknown entity"}` | Match the stable code. Text can change. |
| Field validation | `{"errors":[{"path":"/units","code":"quantity.positive","message":"Supply positive units."}],"truncated":false}` | Present the ordered issues against the submitted input. |
| Projected business rejection | `{"code":"OrderNotDraft"}` | Interpret the declared outcome on the operation. |
| Query failure | `{"error":{"empty":"min"}}` | The linked query failed to produce a complete bag. |

The [generator](../Codegen/Codecs.lean) reduces `ProblemCode.status` for
each constructor. It rejects a status outside 400–599. The host classifies
the failure where it occurs and emits that status on both HTTP and JSON
Lines. Database failures expose a generic `queryUnavailable` problem.
Application validation messages and public execution explanations reach
callers. Keep sensitive information out of those messages.

The same Lean constructors generate the browser's `ProblemCode` union and
`problemStatus` map. A single response classifier checks status, revision
and projection. A 412 can explain the revision change, but only a matching
revision can return a decision. Rust uses generated default messages unless
the operation supplies a more specific public explanation.

`IssueCode` retains structural `InputCode` values and authored rule tokens
until serialization. Both encode as strings. Readers classify a spelling
shared by both as structural, so use qualified tokens for authored codes. Validation retains declaration and
occurrence order, the JSON Pointer to the offending value, and a shared
budget of 32 issues. A placement rejection has different evidence.
[RejectionCode](../Cohesive/Portable/PlacementWire.lean) classifies why
a particular strategy failed at a logical node. A successful plan can
still explain a rejected alternative.

**Compatibility.** Generic invocation problems now require `code` in
addition to the existing `error` string. Regenerate browser bindings and
ship the matching runtime together with the host. The artifact revision
does not identify the client protocol. The generated decoders reject
unknown problem and placement tokens. Existing v4 planner tokens and
fingerprints are unchanged. Lean code constructing a placement rejection
uses a constructor such as `.crossSourceJoin` in place of a string.
Process-level CLI errors, Wasm v1 negative-length diagnostics and internal
compiler messages remain text.

#### Resident browser preview

**Scope of [#875](https://github.com/cohesivesystems/cohesive/issues/875),
[#876](https://github.com/cohesivesystems/cohesive/issues/876) and
[#877](https://github.com/cohesivesystems/cohesive/issues/877).** Keep
stateless JSON preview available. Specialize the internal TypeScript ↔ Wasm
exchange for repeated previews of an immutable snapshot. The public
[decision](../Cohesive/Portable/RuntimeWire.lean) and
[diagnostic](../Cohesive/Portable/DiagnosticWire.lean) contracts determine
the observable result. Local slot numbers have no meaning in application
frames, definition fingerprints, HTTP requests, journals or replay records.
The choice of a compact artifact encoding stays independent.

**Evidence.** The prototype on `6f832b92` predates [#882](https://github.com/cohesivesystems/cohesive/pull/882)
and [#884](https://github.com/cohesivesystems/cohesive/pull/884). These
are local medians in µs per preview from the same #877 comparison, across
18 timed batches in two run orders. Prepared sparse evaluation excludes
transport and projection. The last three columns all deliver a full result
to the caller, including JavaScript reconstruction for resident previews.

| Case | Native prepared | Wasm prepared | Stateless JSON | Resident sparse JSON | Resident binary |
| --- | ---: | ---: | ---: | ---: | ---: |
| Control | 0.482 | 0.520 | 5.08 | 3.83 | 1.32 |
| 64 fields | 0.470 | 0.514 | 34.36 | 3.61 | 1.31 |
| 32 extra writes | 1.421 | 1.317 | 35.00 | 10.40 | 7.86 |

With 32 extra writes the binary delta alone took 4.05 µs. Report it
separately from the 7.86 µs reconstructed result. After layout setup,
binary won against stateless at one preview per handle in all ten models,
including pin and disposal. Against sparse JSON, layout setup took an
estimated 4–19 previews **per loaded model** to amortize across handles.
The estimate divides warm setup cost by savings per reconstructed preview.
RSS showed no consistent improvement. These runs repeated a successful
reservation. Native PostgreSQL G0 exercises no Wasm path.

See [cohesive-evals#272](https://github.com/cohesivesystems/cohesive-evals/issues/272)
and the `snapshots`, `sparse-876` and `binary-877` reports under
`benchmarks/order-fulfillment/runtime-performance/wasm-preview/` in that
repository. Use `binary-877/batches.json` for the table above.

**Integrated measurements.** The #882 and #884 contracts are present in
both arms. On Apple M5 Max, Node 26.3.1, Rust 1.98.1 and Lean 4.36.0,
the ten artifact hashes matched the earlier #877 matrix. These local
medians in µs pool nine warmed batch averages per run order. Each
successful reservation emits a record. JSON and binary use one release
Wasm build. Both rebuilt columns include applying changes in JavaScript.
Prepared measurements use separate instrumented builds without transport.

| Model | Native sparse | Wasm sparse | Stateless | Resident full JSON | JSON rebuilt | Binary delta | Binary rebuilt |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Control | 0.49 | 0.46 | 4.37 | 3.37 | 3.17 | 1.08 | 1.15 |
| 16 fields | 0.49 | 0.47 | 10.41 | 5.17 | 3.22 | 1.06 | 1.14 |
| 64 fields | 0.48 | 0.47 | 36.26 | 13.27 | 3.30 | 1.09 | 1.22 |
| 1 KiB text | 0.48 | 0.46 | 5.91 | 4.15 | 3.20 | 1.05 | 1.12 |
| 16 KiB text | 0.48 | 0.48 | 21.48 | 12.66 | 3.22 | 1.07 | 1.14 |
| 27 guards | 1.26 | 1.26 | 5.26 | 4.27 | 4.18 | 1.89 | 1.99 |
| 99 guards | 3.60 | 3.64 | 7.84 | 6.80 | 6.64 | 4.39 | 4.48 |
| 64 fields and 99 guards | 3.59 | 3.65 | 39.71 | 16.93 | 6.73 | 4.37 | 4.49 |
| 8 extra writes | 0.75 | 0.68 | 10.56 | 5.29 | 4.58 | 1.59 | 1.73 |
| 32 extra writes | 1.37 | 1.30 | 36.56 | 13.95 | 9.60 | 3.73 | 6.94 |

Use the `cohesive-evals` scaling fixtures and `snapshots/compare.mjs`
in a disposable build. Substitute the integrated guest for both guests
in the #877 harness, enable `{ binary: true }` on the measured binding
and disable it on the sparse JSON control. Compare each SDK result to the
independent stock calculation. The `binary-877/wire.mjs` specialization
also checks bytes directly. The control command and delta shrank from
33 and 159 bytes to 10 and 45 bytes. Generated encode/decode cost
0.17/0.21 µs versus 0.14/0.17 µs for handwritten inventory code.
Business rejection took 0.50 µs versus 1.83 µs with sparse JSON.
A quantity outside the refinement took 4.89 versus 4.97 µs including
throwing a typed error. Binary retains JSON for the issue list.

Cold load in a fresh Node process took 6.8–8.4 ms across models.
The median first delta cost 31–80 µs more than the second across
30 fresh instances per model after warmup. Dividing that difference by
the savings per rebuilt preview estimates 15–36 calls per loaded model
to recover setup versus sparse JSON. After setup, one binary call per
handle including pin, rebuild and disposal beat stateless in all ten cases.
The control took 2.91 µs. A counting allocator observed 95–16,495 live
bytes per handle across models with 1,023 held. Live guest bytes returned
to baseline after disposal. Linear memory and process RSS can stay high.
Wasm and runtime JS together grew by 27,640 bytes after separate gzip
compression versus #884. With 32 extra writes the prepared native sparse
path took 1.37 µs versus 1.26 µs for a full row. Keep native commits
on the full path and require explicit opt-in for binary deltas.

Release SHA-256 digests for this run were
`8eed04057015a1e8a0af216f33469261fd3a5c127ae4b0789ae6060255840e70`
(Wasm) and
`2e9276e480bcdcffe523ce9f076ae0bc1ce9108da409fb95e73bf7d0df8d220c`
(runtime.js). Timing in Node leaves browser device and workload selection
open. Chrome checks semantics. PostgreSQL G0 checks native execution only.

**Acceptance criteria before enabling binary preview by default**

1. **Bind once.** After model admission derive one checked, versioned layout
   for commands, state slots, enum and outcome ordinals, events and references.
   Use it for the Rust reader and writer and the matching TypeScript writer
   and reader. Load one generic Wasm module across all models. Try lazy
   setup on first resident use and cache within the loaded instance. Check
   ABI version and artifact revision before use. Invalidate on reload.
2. **Keep handles isolated.** Bound resident storage. Pin a validated private
   snapshot. Compute net changes relative to that original row on every call.
   Test repeated writes, reversions and independent handles. Restore the row
   on success, rejection and recoverable error. Make disposal idempotent,
   reject stale handles, refresh views after memory growth and retire a
   trapped instance.
3. **Preserve compatibility.** Use JSON for older guests or unrepresentable
   inputs, including nested commands and defaults requiring normalization.
   Keep omission distinct from null. Reject mismatched layouts, malformed
   lengths, invalid ordinals, unsafe integers, duplicate or unordered slots
   and trailing bytes. Never reinterpret a corrupt binary reply as JSON.
4. **Compare independently.** For the same snapshot and command, apply
   the delta to a fresh copy and compare with Lean fixtures and the
   stateless JSON evaluator in Chrome. Check both sparse transports.
   Compare applied status, outcome, every field, event order and payload,
   and absent versus empty references. Exercise rejection, overflow,
   invariant failures, escaped pointers, issue order, codes, messages and
   truncation. Preserve the distinction between typed validation issues,
   business rejections and ABI failures. Test malformed bytes separately.
5. **Rebaseline the integrated build.** Repeat both run orders over all
   ten models with pinned toolchain, model and binary digests. Measure
   cold load, layout setup, handle lifetime, delta-only and reconstructed
   previews, dense writes, retained guest bytes, RSS and compressed bundle
   size. Include eventful and failing commands alongside the success cases.
   Choose the default from end-to-end costs at realistic reuse counts.

**Implementation.** The [SDK](../../rust/README.md#generated-preview-codec)
defaults to JSON. The opt-in codec projects Lean's `SlotKind` and
`PreviewLayout` into Rust and TypeScript. The first delta on a loaded
instance requests the layout. Wasm memoizes even the unsupported case.
The [evaluator](../../rust/src/plan/transitions.rs) shares guard and body
evaluation between candidate rows and staged writes. The full result
retains the generated `Decision` and `Address`. The generated `Delta`
has a required `changes` map in place of `after`. Input failures use the
same `Issues` contract, including the ordered prefix and truncation bit.
A malformed frame fails independently of validation and domain rejection.

The C# [reference interpreter](../../src/Cohesive.Transitions/Execution/TransitionReferenceInterpreter.cs)
and [decision](../../src/Cohesive.Transitions/Execution/TransitionDecision.cs)
distinguish a candidate from a committable patch. This distinction matters
in preview. Only a valid candidate can supply changes. Even a successful
preview restores the original snapshot. Rejections have no writes or events.
The [Wasm ABI](../../rust/src/wasm.rs) adds instance-local ownership and
disposal. No resident preview can commit to the repository.

#### Workflow and process projection#### Workflow and process projection

[Workflow projection](../Cohesive/Portable/WorkflowJson.lean) writes a
`Flow Next` layer after projecting its children. Rust ties those recursive
edges with boxes. A workflow carries an exact target alongside its body.
The input refinement catalog can be absent or explicitly empty. A present
catalog must be an object. Required nullable members such as a continuation's
`output` must be present even when their value is `null`.

For example, [Packing](../Examples/Shared/Packing.lean) partitions lines by
SKU with a limit of two and calls `fulfillment/pack-reservation@1`. The
iteration codec requires a key and a positive 32-bit limit. The
[planner](../../rust/src/plan/application/process.rs) resolves the row field
and checks the child argument types. Dependency discovery walks the same
typed call sites. A literal object containing an `invokeProcess` key does
not create a dependency. This follows the C# approach to
[process linking](../../src/Cohesive.Processes/IR/ProcessDefinitionLinking.cs).

The generated `Effect` covers all 15 process effects. Only `durableCut`,
`timer` and `awaitMatch` can also appear as local wait instructions.
[Child admission](../../rust/src/plan/application/process/waits.rs) further
restricts these forms. For example, a guarded signal can be represented
but cannot run locally. The [Shipping scheduler](../../rust/src/plan/schedule.rs)
consumes a separate schedule specification. The [journal projection](#durable-journals-and-replay)
describes the records that survive a restart.

Priority conventions differ. [C# clauses](../../src/Cohesive.Processes/IR/ProcessAwaitClauses.cs)
favor larger values. Lean child waits require unsigned 64-bit priorities
with delivery strictly below the deadline. An eligible delivery at the
deadline wins. The codec preserves the numbers and does not translate
between scheduler conventions.

#### Durable journals and replay

[JournalWire](../Cohesive/Portable/JournalWire.lean) defines two local
contracts. A schedule journal records a pinned instance and the sequence of
accepted observations. The schedule table determines phases and outstanding
effects. A keyed application history spans multiple instances. It retains
the initial query rows, exact plan pins and ordered events. A checkpoint
can replace a verified prefix, preserving changed rows, child progress and
retry receipts. Both contracts use the existing digest envelope.

A delivery proposes an action. A recorded event includes the consequences
that replay must reproduce. For example, a child resume carries a ticket,
position, wait registration and [observation](../Cohesive/Portable/Process.lean).
It cannot provide a successor label. The runtime resolves the observation
against the bound wait, reruns the authored branch and compares the complete
resolution, including child failures and any parent exit. A changed scan
time can conflict even when both times lead to the same outcome.

The wire profiles retain the following distinctions.

- The `keyed-batches-v1` identity domain survives the physical upgrade to
  `keyed-batches-v2`. A v2 journal has a checkpoint and a replay tail.
- `position` and `result` must be present in a resolution. JSON null
  selects all unstarted children or denotes a pending parent respectively.
  `waits` and `resume` are omitted when absent. Each reply is a flat
  triple of original row position, outcome and failure flag.
- Query rows and child payloads are open until checked against the pinned
  definitions. Positions fit the native host's index width. Wait times
  are signed 64-bit milliseconds. A bound deadline replaces the planner's
  input slot before serialization.

The [Unix reader](../../rust/src/host/journal.rs) verifies the digest and
streams the typed encoding against the stored model bytes. This adds a
linear pass without a second journal-sized output buffer. A re-sealed
record with duplicate keys, changed field order or extra whitespace fails
before replay. External deliveries allow ordinary formatting and reject
duplicate keys. The writer preserves the original Rust field order used by
capture hashes, child registrations and checkpoint seals. Lean's JSON
projection checks structure and is unsuitable for computing these byte pins.

#### C# contracts and differences

- C# [document diagnostics](../../src/Cohesive/Model/Serialization/DocumentValidation.cs)
  carry location, severity and evidence. They normalize sets while preserving
  meaningful producer order. [Physical planning diagnostics](../../src/Cohesive.Relations/Physical/RelationQueryPhysicalPlan.cs)
  identify the affected input or stage. The portable contracts use the
  enclosing protocol to identify the phase and disposition. Validation
  issues are ordered errors. A rejected plan candidate can coexist with
  a successful alternative.

- The C# [interaction reader](../../src/Cohesive/Execution/InteractionEnvelopeJsonSerializer.cs)
  checks the envelope before the [validator](../../src/Cohesive/Execution/InteractionEnvelopeValidator.cs)
  checks the linked payload. [API problems](../../src/Cohesive.Api/ApiProblems.cs)
  and [service result classification](../../src/Cohesive.Api/Services/ServiceResultClassification.cs)
  separate diagnostics from domain outcomes. The portable runtime follows
  those boundaries while keeping its smaller protocol. It does not carry
  the full C# interaction metadata.

- C# separates [source placement](../../src/Cohesive.Relations/Physical/RelationQuerySourcePlacement.cs)
  from the [physical stage graph](../../src/Cohesive.Relations/Physical/RelationQueryPhysicalPlan.cs)
  and [fingerprints](../../src/Cohesive.Relations/Physical/RelationQueryPhysicalFingerprinters.cs)
  their respective evidence. Portable v4 retains a single physical pin
  covering the deployment and ordered recipe. Its three adapter profiles
  support a subset of those realizations. See the [adapter comparison](../../rust/RELATIONS-PARITY.md).

- The C# [checkpoint serializer](../../src/Cohesive.Storage/Processes/ProcessDurableCheckpointJsonSerializer.cs)
  checks canonical representation. Its [compatibility validator](../../src/Cohesive.Storage/Processes/ProcessCheckpointCompatibilityValidator.cs)
  and [operation replay host](../../src/Cohesive.Storage/Processes/ProcessOperationReplayHost.cs)
  separately check the pinned plan and occurrence evidence. Rust uses this
  separation for local journals. C# checkpoint v8, distributed worker leases
  and the PostgreSQL receipt table are separate storage contracts.

- C# [application endpoint documents](../../src/Cohesive.Application/ApplicationEndpointDocument.cs)
  support inspection. The [API contract](../../src/Cohesive.Api/ApiContractDocument.cs)
  separates operation identity from optional HTTP bindings. Lean preserves
  this separation for the supported protocols. Rust checks operation targets,
  projection ownership and response order independently of decoding.
- C# [canonical ordering](../../src/Cohesive.Relations/Serialization/RelationCanonicalJsonArrayOrderings.cs)
  sorts set-like collections such as nodes and groupings by ID. Lean's
  ordered columns determine row slots. Reordering them can change both
  meaning and fingerprints. The [C# query tests](../../src/Cohesive.Relations.Tests/RelationQueryIRTests.cs)
  inform the discriminator and scope checks, while each profile retains
  its own wire format.
- C# [transition nodes](../../src/Cohesive.Transitions/IR/TransitionNodes.cs)
  have stable [discriminators](../../src/Cohesive.Transitions/IR/TransitionWireNames.cs)
  and [separate validation](../../src/Cohesive.Transitions/IR/TransitionDefinitionDocuments.cs).
  Lean's portable profile uses a smaller tree of assignments, emission intents,
  branches and terminal outcomes. C# lexical lets, sparse collection patches,
  machine movement and per-node trace IDs remain outside this profile.
- The C# [capability tests](../../src/Cohesive.Tests/ExecutionKernel/TransitionExpressionLanguageClosureTests.cs)
  check the admitted operators against the reference executor. The Lean vectors
  exercise each current expression tag. Rust checks both branches even if one
  is unreachable. Evaluation reads the original snapshot and follows only the
  selected path. Arithmetic requires the verified transition profile.
- The C# [wire equivalence tests](../../src/Cohesive.Tests/Model/EnumWireSemanticsTests.cs)
  distinguish matching serialized tokens from definition identity. Lean and
  Rust preserve case IDs, tokens and their order. Admission requires exact
  enum definitions. It never substitutes another enum based on token equality.
- [Shape constraints](../../src/Cohesive/Model/ShapeConstraints.cs) use
  inclusive bounds and count text in UTF-16 units. The portable refinement
  profile supports two-sided integer ranges and text lengths. One-sided
  decimal ranges and general array constraints require separate support.
- C# [entity state construction](../../src/Cohesive.Tests/Model/EntityDefinitionCreateStateTests.cs)
  treats presence and nullability separately. The portable row profile
  requires complete fields. Defaults distinguish missing and explicit null
  at command admission. Optional joined rows do not imply nullable inputs.
  Entity links carry a target revision and reuse the owner's partition.
  The scope of this profile is narrower than a complete C# shape graph.

#### Regenerate and verify

From `lean/` with Z3 on `PATH`, run

```sh
lake build
lake env lean --run Codegen/Codecs.lean > ../rust/src/plan/codec.rs
rustfmt --edition 2024 ../rust/src/plan/codec.rs
# Replace the generated prefix, retaining the handwritten transport.
runtime=../rust/browser/runtime.ts
generated=$(mktemp)
lake env lean --run Codegen/Codecs.lean --typescript > "$generated"
sed '1,/^\/\/ End generated contracts$/d' "$runtime" >> "$generated"
cp "$generated" "$runtime"
lake env lean --run Tests/SchemaCodecs.lean > ../rust/src/plan/codec_vectors.json
lake env lean Tests/TransitionCodecs.lean > ../rust/src/plan/transition_vectors.json
lake env lean Tests/ProcessCodecs.lean > ../rust/src/plan/process_vectors.json
lake env lean Tests/QueryCodecs.lean > ../rust/src/plan/query_vectors.json
lake env lean Tests/ApplicationCodecs.lean > ../rust/src/plan/application_vectors.json
lake env lean --run Tests/JournalCodecs.lean > ../rust/src/plan/journal_vectors.json
lake env lean --run Tests/PlacementCodecs.lean > ../rust/src/plan/placement_vectors.json
lake env lean --run Tests/RuntimeCodecs.lean > ../rust/src/plan/runtime_vectors.json
cargo test --manifest-path ../rust/Cargo.toml --locked codec_tests
cargo test --manifest-path ../rust/Cargo.toml --locked plan::frame
```

CI regenerates the Rust source and all six fixtures and checks for drift.
The [schema fixture](../Tests/SchemaCodecs.lean) covers integer limits, a
Unicode token, nested query output, selectors and a renamed read column.
The [transition fixture](../Tests/TransitionCodecs.lean) verifies two models
and records Lean decisions for stock changes, rejections, missing fields and
explicit nulls. [Rust tests](../../rust/src/plan/codec_tests.rs) round-trip
the contracts, compare complete decisions and reject malformed inputs.
The [process fixture](../Tests/ProcessCodecs.lean) exercises Store, Packing,
Shipping and each effect. [Rust process tests](../../rust/src/plan/codec_tests/process.rs)
check round trips, local effect restrictions, dependencies and required members.
The [query fixture](../Tests/QueryCodecs.lean) covers the six operators,
ten measure forms and three observations. [Rust query tests](../../rust/src/plan/codec_tests/query.rs)
re-encode and execute the plans against Lean rows and distinguish malformed
payloads from well-formed trees that violate binding rules.
The [application fixture](../Tests/ApplicationCodecs.lean) verifies that
both publication profiles contain the same model. [Rust application tests](../../rust/src/plan/codec_tests/application.rs)
check dispatch, status order, state ownership, verification, exact nested
query bytes and framed loading.
[Placement vectors](../Tests/PlacementCodecs.lean) exercise the mixed
recipe in [Rust](../../rust/src/plan/codec_tests/placement.rs).
[Placement conformance](../Tests/Placement.py) verifies pre-generation pins,
independently recomputes the digests and sends real Rust reports through
Lean, including rejected and correlated plans.
[Runtime fixtures](../Tests/RuntimeCodecs.lean) exercise request presence,
rejection, preview and query failures in [Rust](../../rust/src/plan/codec_tests/runtime.rs).
The [runtime suite](../Tests/Runtime.py) and [durable packing suite](../Tests/DurablePacking.py)
send actual host replies back through the Lean codecs.
The [journal fixtures](../Tests/JournalCodecs.lean) exercise schedule actions,
both application profiles and all child waits. [Rust tests](../../rust/src/plan/codec_tests/journal.rs)
read the Lean examples. The [schedule](../Tests/Runtime.py) and
[durable packing](../Tests/DurablePacking.py) suites also read actual
Rust journal models back through the Lean declarations.
The packaged [frame suite](../Tests/Frame.py) checks unframed, original and
indexed artifacts with [Lean's reader](../Tests/FrameCodecs.lean), including
a non-ASCII payload. [Rust frame tests](../../rust/src/plan/frame/tests.rs)
reject malformed tokens, forged claims and noncanonical headers.
The [pin test](../Tests/DefinitionPins.lean) checks the reverse direction
with Rust-produced references.

## Codec rollout and acceptance

Qualify [resident browser preview](#resident-browser-preview) separately
from these portable artifact gates.

- Freeze stable tag assignments independently of Lean constructor order.
  Reserve retired IDs. Define the treatment of optional fields, absent values
  and explicit nulls. Enforce the target integer bounds without conversion
  through floating point. Never hash a lossy legacy projection. For example,
  legacy workflow JSON carries outcome tokens while the typed definition
  retains the complete result enum. Preserve the result contracts added in
  application frame 1 in every future codec.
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
