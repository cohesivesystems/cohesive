# Cohesive Lean SDK

Start with the [runnable examples](Examples/README.md) and
[Rust host guide](../rust/README.md). The [architecture](../docs/architecture/lean-rust.md)
explains the decisions behind the SDK. The [roadmap](ROADMAP.md) sets out
the next checks. The [C# parity matrix](PARITY.md)
links each capability to its implementation, evidence and remaining gaps.
The [interaction graph](design/Interactions.md)
shows which computations a linked application uses and the typed inputs and
outputs of each. Run `lake env lean --run Examples/Interactions.lean reserve`
after building the examples to inspect the inventory command.
The [relational programming study](design/relational-programming.md) records
the original acceptance criteria for queries, Datalog and placement.

From this directory with Lean 4.36.0, use `lake build Cohesive` for the SDK,
`lake build Examples` for the examples and proofs, or `lake build` for both
and the C# bridge executable. The SDK uses the bundled standard library.
Export and solver tests also need Z3 on PATH.

For a quick check in a test module, import the deployment and use its
qualified name. For example, after building `Examples.BenchmarkDeployment`, run

```lean
import Examples.BenchmarkDeployment
#eval IO.ofExcept Benchmark.deployment.checkLinks
```

This checks workflow guards, source bindings and seed coverage without Z3,
a database or a running host. Keep verified export as the final check. Try
`lake build Examples.Proofs.Picking` for a [small executable example](Examples/Proofs/Picking.lean)
and [how to register read-only sources and rank grouped results](design/Storage.md#read-a-ranked-page-from-live-tables).

| Import | What it includes |
| --- | --- |
| `Cohesive` | Complete reusable Lean library, including relations and processes |
| `Cohesive.Portable` | Smaller authoring surface for applications supported by Rust |
| `Examples` | Worked proofs and fixtures for interactive exploration |
| `Cohesive.Bridge.Import` | Separate importer for the C# activation pilot |

The SDK does not import examples or the bridge. Direct imports now follow
the source folders, for example `Cohesive.Model.Core` and
`Cohesive.Transitions.Transition`. Existing declaration namespaces are unchanged.

Try the [dispatch proofs](Examples/Proofs/Dispatch.lean) interactively.

```lean
import Cohesive
import Examples
open Cohesive.Examples
#eval (launch.run (0, ()) snapshot (scheduled 0)).emissions
#check Cohesive.Query.compatible
#print axioms incompatible_winners
```

## Compose an application

[Store](Examples/Store.lean) declares a single `Application` over two
[entity modules](Cohesive/Portable/Application.lean). The application owns
the fixed partition, repository requirement, workflows and endpoint list.
Each module owns one entity declaration, optional initializers, point reads,
seeds, references and the invariant common to all its transitions. Each
`Transition` ties a root to its command schema, input rules, action and result enum.
Only an explicit `Endpoint` makes a definition public.

### Declare a transition

Put the entity, command schema and outcome enum on the definition. These
are the [Store](Examples/Store.lean) declarations with the relevant scopes.

```lean
open Cohesive Cohesive.Portable
open scoped Cohesive.TransitionSyntax

def reserve : Transition InventoryItem Adjust ReserveResult :=
  transition "inventory/reserve" 1 fun entity cmd => do
    require cmd.quantity <= entity.available else .insufficient
    set available := entity.available - cmd.quantity
    return .reserved

def submit : Transition Order Shape.nil SubmissionResult :=
  transition "orders/submit" 1 fun order _ => do
    require order.status == .draft else .notDraft
    set status := .submitted
    return .submitted
```

The first binder selects the original entity and the second selects the
normalized command. Rename them freely. `Shape.nil` gives `submit` an empty
command, so it uses `_` for the unused binder. The order ID comes from the
caller's key. The optional fourth argument declares the [events a successful
transition may publish](#typed-events-and-closed-outcomes). For a required reply,
see [request continuations](#request-continuations).

A transition's `do` block uses a restricted grammar. Guards precede writes
and emissions. Every branch ends in a return. A write updates the candidate,
while expressions continue to read the original row. Lean checks both
rejections and returns against the declared enum. For example, the input
refinement rejects zero units before the guard runs. A positive quantity
above the stock on hand reaches the guard and returns `insufficient`.

`Cohesive.Portable.Transition` replaces the old `Operation root` record.
The inline `transition Root "id" 1 { command … returns … }` spelling still
works. The catalog packs declarations automatically in `transitions := [reserve,
release]`. Workflows and endpoints reference the typed declarations directly.
For proofs, `reserve.action` is the underlying `Cohesive.Transition` used by
the [transition syntax](#author-a-transition-in-lean). Its `decide` function
assumes a validated command.

Register `submit` in the order module. Each HTTP command binding must
supply one status per case in declaration order.

```lean
.post "submit" "/orders/{id}/submit" submit
  (respond { submitted => 200, notDraft => 409 })
```

A second route can choose its own codes. Neither `.jsonLines "submit" submit`
nor `.call submit (path% order) () …` needs a response table. The private
`release` command has no public binding. Rebuild linked applications with
the matching Rust host when moving from operation-level status tables.

### Choose the HTTP verb first

Use `.get` and `.post` for single-route declarations. In
[the remainder example](Examples/Remainder.lean) each route keeps its
name, path, typed handler and response mapping together.

```lean
endpoints := [
  .get "order" "/orders/{id}" summary,
  .post "ship" "/orders/{id}/ship" (.action ship .json summary)
    (respond { applied => 200, conflict => 409 }),
  .post "cancel" "/orders/{id}/cancel-remainder" (.transaction cancelRemainder balance)
    (respond { ok => 200, missing => 404, conflict => 409 }),
  .get "balance" "/orders/{id}/reservation-balance" (.transaction lookupBalance balance)
    (respond { found => 200, missing => 404 }) ]
```

The handler determines the response type. Supply a point read directly
for GET, a named projection with `(.view orderDetails)`, or a catalog
query directly for POST. An action is POST-only. Its last optional
argument selects the error body, defaulting to `.code`.
A transaction uses one path key for both the workflow and its final
query. The linker checks every branch of a GET for writes.
[Asynchronous workflows](Examples/Benchmark.lean) still use one
`.asyncWorkflow` declaration for the paired admission and polling routes.

### Declare the service before choosing routes

A service names the operations that an application offers. Each API can bind
a subset, choose its own aliases and map outcomes to its own status codes.
Declaring a member creates no listener. See the [fulfillment and shipping
examples](Examples/Shared/Services.lean).

```lean
def submitOrder := Service.action "submit" submit orderSummary

def orders : Service where
  id := "fulfillment/orders"
  revision := 1
  operations := [
    .invoke "getOrder" orderSummary,
    .invoke "createOrder" draft,
    submitOrder,
    .view "details" Benchmark.details,
    .admit "fulfill" Benchmark.fulfill
  ]

def application : Application :=
  { Benchmark.service with
    service? := some orders
    apis := [
      { name := "public", endpoints := [
        .get "order" "/orders/{id}" orderSummary,
        .post "submit" "/orders/{id}/submit" (.invoke submitOrder (.fixed ()))
          (respond { submitted => 200, notDraft => 409 }) ] },
      { name := "local", endpoints := [.jsonLines "find" orderSummary] }
    ] }
```

Both `order` and `find` select `getOrder` through its exact definition.
The HTTP submit route supplies an empty command and chooses the response
codes. The service specifies which projection observes the committed order.
Exposing the full decision would require a separate `.decision` member.

| Operation | Meaning |
| --- | --- |
| `.invoke` | Use the target's native input and result. |
| `.decision` | Expose a transition decision. |
| `Service.action` | Return a point projection on the transition's own entity after success. |
| `Service.transaction` | Run an atomic workflow and require a singleton result on the same key before commit. Bind with `.atomic`. GET additionally requires a read-only workflow. |
| `.view` | Permit views of a keyed query. Each binding chooses its projection. This does not grant direct query execution or enforce field-level access control. |
| `.admit` | Start and poll a workflow via `.asyncWorkflow`. Direct workflow execution is a separate operation. |

Lean checks every member against the application catalog, including members
without routes. Existing helpers match by invocation kind and exact targets,
including the result query. Two member names for that same contract would be
ambiguous and are rejected. Named action and transaction bindings also check
the supplied member ID. Use multiple route names for aliases.

The `service-operations` capability marks this contract in the artifact.
Rust checks the ordered membership and bindings again at admission.
`Application::inspect` shows the service independent of its routes. Its revision
is explicit and the application artifact fingerprint covers its contents.
See [Lean admission cases](Tests/Services.lean) and [Rust tampering
tests](../rust/src/plan/codec_tests/application.rs).

This follows the C# separation of [service definitions](../src/Cohesive.Api/Services/ServiceDefinition.cs)
and [API projections](../src/Cohesive.Api.Execution/Services/ServiceApiProjection.cs).
The initial profile supports one optional service per application. Existing
applications can keep direct bindings by omitting `service?`. Grouped reads,
corrections, materialized reads and stream reads depend on deployment resources
and are rejected with an explicit service until those resources have service
contracts. Per-caller authorization, lifecycle operations and a gRPC adapter
remain separate work.

### Inspect a command before serialization

Import `Examples.Store` and evaluate the following expression. This runs
the portable lowering checks without a route, a database or a solver.

```lean
#eval reserve.lower.map fun doc =>
  (doc.target.id, doc.target.revision, doc.definition.input.shape.names,
   doc.definition.guards.map (·.2.id), doc.definition.outcomeIds)
-- Except.ok ("inventory/reserve", 1, ["quantity"], ["insufficient"],
--            ["reserved", "insufficient"])
```

[`Command.lower`](Cohesive/Portable/TransitionLower.lean) returns an
`Except String IR.Transition.Document`. Workflows and transitions share
[one document type](Cohesive/Portable/IR.lean). It keeps the source
location and exact target outside the [definition](Cohesive/Portable/TransitionIR.lean).
The linker compares the definition, including the owner, field refinements,
ordered defaults and rules, guards, writes, events and outcomes. The owner
module supplies the invariant, seeds, references and repository. Export
checks seeds and proves the transition obligations with the existing SMT
path before publishing the operation.

For example, the write in `reserve` subtracts `.field (.right "quantity")`
from `.field (.left "available")`. On every step, left means the original
observation and right means the normalized input. Earlier writes affect
only the candidate. Both operands are integer terms. Each emitted record
has one typed expression per declared field. An enum outcome carries a
case of its exact schema. See the [inventory checks](Examples/Proofs/PortableTransition.lean)
for examples of inspecting and comparing these values.

[Scalar expressions](Cohesive/Portable/Expression.lean) are shared by
transitions, query expressions and workflow choices. Their field types
reflect the available bindings. Input checks can select only command fields,
and an invariant can select only observation fields. Ordinary workflow
guards reject arithmetic without overflow evidence. For example, prefer
`require 2 <= input.quantity else .conflict` over subtracting one in the
guard. For derived quantities, [compute a checked column in the relation](Examples/Remainder.lean)
and compare the fetched field directly. For a state change, pass the
operands to a [verified transition](Examples/Benchmark.lean) so the solver
can use its guards and invariant to check intermediate results.
A point `query` (under `open scoped Cohesive.Entity`) infers its output
shape from named scalar expressions over `entity`. For example,
`select { id := entity.id, units := if entity.held then entity.released else entity.remaining }`
selects a single quantity. Both branches must have the same scalar type.
Only the selected branch runs. Point reads currently reject arithmetic
without range evidence. [Materialize the same query](../rust/PUBLICATION.md)
to maintain a stored read in each source transaction.

The [JSON projection](Cohesive/Portable/TransitionJson.lean) preserves the
Rust contract. The [encoding plan](design/Encoding.md) describes the
proposed binary format, fingerprint rules and migration tests.

### Register workflows and endpoints

Workflow declarations own their identity, request schema and result enum.
For example, Store registers `workflows := [check, fulfill, ready]` and binds
`.post "fulfill" "/fulfill" fulfill` and `.jsonLines "fulfill" fulfill`.
The first string in each HTTP binding names the generated client method.
Use `.get` for point queries and `.post` for creates, commands and workflows.
Lean checks the kind of definition at the call site. Changing the revision
on the definition updates all references during lowering.

Build with `cohesive build --framed Examples/Store.lean store.cohesive`
and run `cohesive inspect store.cohesive` to see [the exact references](design/Encoding.md#definition-index-1)
in `manifest.definitions`. Each dependency records the kind, target ID,
revision and semantic fingerprint. For example, the private release step is
a direct dependency of `store/fulfill`, even though only the failure path
calls it. These pins are derived during publication. Keep authoring calls
with the typed Lean values.

The same inspection shows `manifest.requires`. The [Lean capability type](Cohesive/Portable/Requirements.lean)
covers the entire linked application. For example, a private command with
a refined quantity still requires refinement support. The [frame definitions](Cohesive/Portable/FrameWire.lean)
drive Rust codec generation. The runtime checks the exact list against
the payload before executing any operation.

After `lake build Examples.Store`, try this alternate binding.
It exposes just the summary through two adapters. The other definitions
remain internal and still undergo verification.

```lean
import Examples.Store
open Cohesive.Portable

def reporting : Application := {
  store with
  id := "example/reporting"
  apis := [{ endpoints := [
    .get "summary" "/summary/{id}" orderSummary,
    .jsonLines "lookup" orderSummary
  ] }]
}

#eval reporting.checkLinks
#eval (fulfill.run (m := Except String) reporting.partition ("1", "sku1", 2, ())
  fun _ => pure true).map (·.outcome.wire)
```

The last line supplies a test interpreter that always takes the success
edge. The [Store fixture](Examples/Store.lean) executes the actual Lean
decisions, including release after a rejected submit. The query and command
declarations supply their own keys, argument types and revisions.

### Inspect the linked application

`Application.lower` resolves the full [application IR](Cohesive/Portable/ApplicationIR.lean)
without invoking a solver, starting a host or encoding JSON. For example,
both public bindings of the store's fulfillment workflow resolve to revision 2.

```lean
import Examples.Store

#eval store.lower.map fun app =>
  app.endpoints.toList.filterMap fun endpoint =>
    if endpoint.target.id != fulfill.id then none
    else match endpoint with
      | .http route => some (route.path, endpoint.target.revision)
      | .admission _ path _ _ | .view _ path _ _ => some (path, endpoint.target.revision)
      | .transaction _ _ path .. => some (path, endpoint.target.revision)
      | .jsonLines method _ => some (method, endpoint.target.revision)
-- Except.ok [("/fulfill", 2), ("fulfill", 2)]
```

The [linker](Cohesive/Portable/Link.lean) keeps all commands on their
owning module. A private command such as `release` appears in
`app.entities` and has no entry in `app.endpoints`. Each command retains
its declaration, its enum dependencies (including the shared state) and
whether it requires arithmetic checks. Shared enum IDs must agree across
commands and catalog queries. A catalog-only application may omit entity
modules. Each hosted module currently requires at least one transition.

The [application layout](Cohesive/Portable/ApplicationWire.lean) and
[operation layout](Cohesive/Portable/OperationWire.lean) supply both Lean
export and [Rust codec generation](design/Encoding.md#application-and-operation-projection).
For low-level inspection, `TransitionModel.lowerParts` returns a typed
shared state and command. `verifiedParts` runs the solver and returns the
state and a verified operation. The linked application supplies the
revision. The JSON inspection methods retain their existing shape.

HTTP routes keep literal, ID and partition segments distinct. Only a full
decision on a declared entity takes the partition from the URL. The route
method follows the operation kind. Point reads and workflow polling use GET.
Other HTTP operations use POST. The same path may serve both methods under
distinct names. Ambiguous routes within a method fail during linking.

### Choose a transaction boundary

Use [one transaction](Examples/Atomic.lean) for the entire workflow or
[separate atomic blocks](Examples/Scoped.lean) for independently committed
steps. A [durable saga](Examples/Shared/Saga.lean) pairs each reversible block with
a corrective transaction and unwinds committed steps on a typed abort.
The same workflow can run [entirely on PostgreSQL](Examples/Saga.lean)
or [with inventory on Cosmos DB](Examples/MixedSaga.lean).
[Transaction scopes](design/Transactions.md) explains typed aborts,
post-rollback handlers and [batched imports](Examples/Batched.lean).

### Admit a workflow and poll its result

Use `.asyncWorkflow` to declare the start and poll routes together. The
[fulfillment example](Examples/Benchmark.lean) registers the same workflow
in `workflows`, `workflowApi` and `localApi`. Both APIs take the exact workflow
so changing its revision updates admission, polling and local dispatch together.

```lean
def workflowApi (process : Workflow Request Outcome) : Api where
  name := "workflow"
  endpoints := [
    .asyncWorkflow "fulfill" "/fulfillment" process {
      identity := "requestId"
      pollName := "poll"
      pollPath := "/fulfillment/results/{id}"
      status := fun outcome =>
        if outcome == Outcome.member "failed" then none
        else if outcome == Outcome.member "reserved" then some "Submitted"
        else some "Rejected"
    } ]

/-- JSON Lines methods for local calls and direct adapter tests.
HTTP dispatch resolves typed targets independently of these names. -/
def localApi (process : Workflow Request Outcome) : Api where
  name := "local"
  endpoints := [
    .jsonLines "draft" draft,
    .jsonLines "order" orderSummary,
    .jsonLines "submit" submit,
    .jsonLines "stock" stockSummary,
    .jsonLines "fulfill" process,
    .jsonLines "reservation" byId ]

/-- Both transports bind the exact workflow registered by this application. -/
def serviceFor (revision : Nat) (process : Workflow Request Outcome) : Application where
  id := "fulfillment/service"
  revision := revision
  partition := "local"
  repository := .durableReceipts
  entities := [orders, inventory, reservations]
  queries := [matching, submitted, details]
  workflows := [process]
  apis := [entityApi, viewApi, workflowApi process, localApi process]
```

The linker lowers `.asyncWorkflow` to the portable `admission` contract.
The POST body contains the workflow fields and one extra key, `requestId`.
It identifies the caller's intent across retries. The host returns a separate
`operationId` and a `resultUrl` printed from the polling template. The
linker evaluates `status` for every case of the exact workflow enum. A
`some` publishes the label and wire outcome. A `none` exposes only an
execution failure. No Lean callback runs in the host.

This profile requires a receipt repository and a deployed finite serial
workflow. Workflow durability and infrastructure determine the lifetime of
the admission, including the right to replay after a restart. No JSON Lines
alias is required for HTTP. The journal reserves
`http:<admission name>` for each pair.

[`dataImport`](design/Storage.md#import-projections) declares document arrays
and how to seed a fresh store. An installed PostgreSQL store supports
[insert and upsert](design/Storage.md#write-policies) and
[transition invocations](design/Storage.md#transition-imports). This works
even when the application exposes no JSON Lines endpoints. See the
[fulfillment example](../rust/examples/fulfillment/README.md#declare-the-import)
for a nested stock record and a product lookup.
See the [HTTP contract and generated client](../rust/examples/fulfillment/README.md#workflow-admission-and-polling)
and the [design review](design/WorkflowHttp.md).

The fixed `partition` scopes ordinary reads, writes and workflows. The
`repository` field requires a commit guarantee. Storage providers and
scheduling are selected by [infrastructure](Examples/Shared/LocalInfra.lean).
See [storage routing](design/Storage.md) for typed per-entity placement,
point lookup diagnostics and the mixed PostgreSQL/Cosmos example. The
[scope design](design/WorkflowHttp.md#application-scope-and-storage-realization)
explains what remains fixed at application level.

### Project a catalog query over HTTP

In [Benchmark](Examples/Benchmark.lean), the `details` query filters the
order, collects reservations and left joins inventory. Both GETs use that
one query. The URL supplies its only text parameter. The projection chooses
which fields to disclose from the rows the query already returned.

```lean
/-- Shared public fields. Missing inventory fails the projection. -/
def reservationLine (idLabel : String) :=
  projection lines fun line => {
    [idLabel] := line.id
    sku := line.sku
    quantity := line.quantity
    availableStock := line.stock!.available
  }

def orderDetails :=
  view details fun order => {
    id := order.id
    status := order.status
    reservations := for line in order.reservations orderBy line.id =>
      reservationLine "id" line
  }

def availability :=
  view details fun order =>
    for line in order.reservations orderBy line.id =>
      reservationLine "reservationId" line

def viewApi : Api where
  name := "orders"
  defaults := { viewLimits := { maxRows := 1000, maxBytes := 1_000_000 } }
  endpoints := [
    .get "details" "/orders/{id}/details" (.view orderDetails),
    .get "availability" "/orders/{id}/availability" (.view availability) ]
```

The type of `orderDetails` is `OrderedView details`. Both named views
capture the exact query. Inspect it with `orderDetails.query`. A second
query returning the same columns cannot replace it at the endpoint.
Register `details` in `Application.queries` as usual. Linking checks its
identity, revision and definition before emitting the target.

`projection lines` infers the input shape from the relation plan. It also
accepts a named query. For a standalone shape, give the definition a
`RecordProjection Item` type and write `projection fun item => { ... }`.
The result is a Lean value. Use `p.read row` to evaluate its selectors in
declaration order. The typed tuple preserves optional values and lists.
`p.checkLabels` checks the final public names. The linker runs this check
automatically, including names passed as Lean arguments like `[idLabel]`.

The final `line` in `reservationLine "id" line` identifies the current row.
Lean checks the scope and input shape, then inserts the selected fields.
Use `++` to concatenate projections on the same input or `..(p row)` to
include one among other fields in a record. A collision is an error.
For example, this view has exactly the fields of `orderDetails`.

```lean
def header := projection details fun o => { id := o.id, status := o.status }

def composed := view details fun o => {
  ..(header o)
  reservations := for r in o.reservations orderBy r.id => reservationLine "id" r
}
```

Use `.getView` to write either shape directly at the endpoint. The
[Lean examples](Examples/Proofs/Navigation.lean) prove that the following
list equals `viewApi.endpoints` by reflexivity. Bind it in the same API to
inherit the same response limits.

```lean
def inlineApi : List Endpoint := [
  .getView "details" "/orders/{id}/details" details fun order => {
    id := order.id
    status := order.status
    reservations := for line in order.reservations orderBy line.id =>
      reservationLine "id" line
  },
  .getView "availability" "/orders/{id}/availability" details fun order =>
    for line in order.reservations orderBy line.id =>
      reservationLine "reservationId" line ]
```

To return the array alone, start the body with `for`.
The current profile supports one ordered collection, optionally inside a
record. The public views require stock with `line.stock!.available`.
Selecting `line.stock?.available` instead would return null on absence.
A missing order returns an empty 404. An existing order without reservations
returns an object with `reservations: []` for details and `[]` for availability.
Both endpoints require the receipt deployment profile.
See [view limits and TypeScript](../rust/examples/fulfillment/README.md#order-details-and-availability).

### API defaults and overrides

An `Api` groups endpoints in declaration order. Application defaults apply
across APIs. Each API can set its own defaults, and each view can override
either limit. For example, use a 500-row cap on availability while retaining
the API's 1,000,000-byte budget. The details endpoint inherits both values.

```lean
def ordersApi : Api where
  name := "orders"
  defaults := { viewLimits := { maxRows := 1000, maxBytes := 1_000_000 } }
  endpoints := [
    .get "details" "/orders/{id}/details" (.view orderDetails),
    .get "availability" "/orders/{id}/availability"
      (.view availability (limits := { maxRows := 500 })) ]

def exampleApp : Application :=
  { Benchmark.service with
    defaults := { viewLimits := { maxRows := 200 } }
    apis := [Benchmark.entityApi, ordersApi] }

#eval exampleApp.explainViewLimits "availability"
```

The result identifies `500` from endpoint `availability` and `1_000_000`
from API `orders`. The same `(limits := { ... })` goes before `fun` for
inline GETs. Each field uses the first supplied value in this order.

1. Endpoint override
2. API default
3. Application default
4. Framework HTTP profile of 1,000 emitted items and 1,000,000 encoded bytes

A default can be raised or lowered. It is not a hard ceiling. Lean rejects
explicit zero and values above 2⁶⁴ − 1 even when shadowed. Limits apply
only to view responses. They do not change query acquisition, operation
revisions or the authority to invoke a query. Use `checkLinks` for full
validation. The explanation checks policy scopes and view names only.

**Migration** — replace `endpoints := routes` on an application with
`apis := [{ endpoints := routes }]`. Give each API a unique, nonblank name
when composing several. An omitted name defaults to `"default"`. Order is
preserved across groups. API names do not prefix paths or client methods.
Existing duplicate route, method and workflow checks span all APIs.
Only the effective budgets enter the portable endpoint, so moving an
unchanged setting between scopes preserves artifact identity.

### How paths work

Use a named row and dot selection wherever the surrounding declaration supplies
a row shape. Open `Cohesive.ExpressionSyntax` with `open scoped` for standalone
selectors. Queries, views and projections already bind their rows, so use
`row.field` directly inside them.

```lean
open scoped Cohesive.ExpressionSyntax

def reservationOrder := Reservation.references (fun r => r.orderId) Order
def orderIdPath : Path Reservation.schema.shape text := path% orderId
example : orderIdPath = ((fun r => r.orderId) : Path Reservation.schema.shape text) := rfl
```

The selector looks like a function so the reader can see which row owns a
field. Lean checks that receiver and resolves the segments against the schema.
Only the typed selection survives. A selector cannot run arbitrary Lean code.
Ordinary Lean functions still work in function positions. Keep `path%` for
reusable paths or proofs where the type already makes the root clear.

A
[Path](Cohesive/Model/Core.lean) always selects one value. It can be
read or written. A [Navigation](Cohesive/Model/Navigation.lean) composes
these paths for reads that may fail, propagate absence or return a list.
The HTTP syntax infers the root from the query and the item from the
collection. Writing the selector directly is also useful in proofs.

```lean
open scoped Cohesive.ExpressionSyntax

def available : Navigation details.output (.many (.nullable (.scalar .integer))) :=
  fun order => order.reservations[*].stock?.available
```

| Read expression | Meaning |
|---|---|
| `order.header.status` | Traverse required objects to a scalar |
| `r.stock?.available` | Skip the suffix when stock is absent and return `none` |
| `r.stock!.available` | Fail the entire selection on missing stock |
| `order.reservations[*].stock?.available` | Return one optional value per reservation in encounter order |

For example, `available.read row` can return `.ok [some 2, none, some 2]`.
The TypeScript field type is `ReadonlyArray<number | null>`.
A missing ancestor at `?.` skips later checks, even `!.`. In JSON, an
absent record at any consecutive optional step becomes null. Each `[*]`
retains its own array boundary. An independent sorted comprehension leaves
the input order of a map intact.

Use `«unit.cost»` for one field whose name contains a dot. Quotation
marks are excluded from the wire name. A regular `unit.cost` selects two
fields. Markers apply to intermediate names in read selectors only.
A total path cannot implicitly cross an optional record or collection.
The [executable examples](Examples/Proofs/Navigation.lean) cover both
successful reads and declarations rejected by the elaborator.

### Publish the linked application

The [publication step](Cohesive/Portable/ApplicationJson.lean) verifies every
source transition, including private steps, before encoding the linked IR.
`Application.verifiedModel` returns the JSON value and `exportVerified`
prints its compact representation. The evidence covers individual
transitions. The Rust host checks the artifact and adapter capabilities
before execution. See the [application checks](Examples/Proofs/PortableApplication.lean)
for examples of inspecting and testing the linked contract.

### Author a workflow

Open `Cohesive.WorkflowSyntax` alongside `Cohesive.ExpressionSyntax`. The
[syntax](Cohesive/Syntax/Workflow.lean) uses the Lean type
[`Workflow input result`](Cohesive/Portable/Application.lean) to check
the input schema and terminal enum. Declare them once on the definition.
Here is [Store's fulfillment workflow](Examples/Store.lean).

```lean
open scoped Cohesive.Schema in
def FulfillmentRequest := schema { order : text, sku : text, quantity : Units }

def fulfill : Workflow FulfillmentRequest FulfillmentResult :=
  workflow "store/fulfill" 2 fun request => do
    require exists orderSummary(request.order) else .unknownOrder
    require call reserve(request.sku) { quantity := request.quantity } else .unavailable
    require call submit(request.order) {} else do
      require call release(request.sku) { quantity := request.quantity } else .releaseFailed
      return .released
    return .submitted
```

Pass a full `Schema` to keep its field constraints. A plain `Shape` also works
for unconstrained requests such as `StoreKeys`. [Units](Examples/Shared/Store.lean)
limits quantities to 1 through 2,147,483,647. Input checks run in schema order
before the first task, even on branches that never invoke a command.
The stock guard still decides whether a valid request can be satisfied.
The standalone shipping schedule exporter rejects refined request schemas
until its separate scheduler can enforce them.

`request` is a symbolic handle of type `Workflow.Input FulfillmentRequest.shape`.
Lean resolves it lexically. You can rename it, alias it with `let`, or
pass it to a [script helper](Tests/References.lean). In workflow operands,
`request.sku` selects a typed path. The runtime supplies the actual field
value. A stale name, wrong field type or undeclared result fails in Lean.

A successful `require` continues with the next statement. On a missing
row or rejected command, `else .case` returns immediately and `else do`
runs a separate block whose result ends the workflow. When submission
is rejected, release can return `released` or `releaseFailed`. Neither
path reaches `submitted`. Each command commits independently.

The same signature works with the explicit graph syntax. Store's readiness
check observes two rows without reserving either one.

```lean
def StoreKeys := shape { order : text, sku : text }

def ready : Workflow StoreKeys CheckResult :=
  workflow "store/ready" 1 fun keys => {
    parallel all limit 2 {
      order := { exists orderSummary(keys.order) }
      stock := { exists stockSummary(keys.sku) }
    } else return .unknown
    return .present
  }
```

Here `parallel all` means both the order and stock checks must succeed
before the workflow returns `.present`. Either missing row selects
`.unknown`. The checks do not share a transaction or a snapshot.

Each branch runs its tasks in order until a missing row or a rejected
command. `all`, `any` and `required N` count successful branches. Even
`any` waits for the remaining work. `limit 2` permits up to two branches
to run concurrently. A single worker is also a valid schedule.
Lean evaluates in branch ID order.
The native host can overlap independent branches. A read shared by two
branches is legal. A write to the same root and key as another branch's
read or write rejects the request before any effect.

In a graph with binder `item`, use
`call reserve(item.sku) { quantity := item.units } else return .unavailable`
for a command, or put a recovery sequence inside `else { ... }`.
The command fields are direct request fields or literals in schema order.
`if` selects on a typed predicate and `match` compares a text field with
a literal. See the [executable probes](Tests/References.lean). A `fail`
exit preserves a declared outcome and marks it as failed. An adapter fault
stops execution independently of domain outcomes. Each command commits
one row. Prior commits remain visible, including after a failed join.

### Compose scheduled effects with Lean `do`

The [shipping example](Examples/Shared/Shipping.lean) uses ordinary monadic
sequencing inside `workflow`. Open `Cohesive.WorkflowSyntax` for the notation.

```lean
def ShippingRequest := shape { order : text, dueAt : integer }

def ship : Workflow ShippingRequest Result :=
  workflow "shipping/ship" 1 fun request => do
    let tracking ← request shipment else fail .refused
    parallel all {
      notify := emit started tracking,
      confirm := await delivered until request.dueAt retainMs 86400000 else fail .expired
    }
    return .confirmed
```

`shipment` declares the request contract, receipt schema, scope and two
settlement cases. Acceptance binds a symbolic receipt in Lean. Refusal
exits before either branch starts. The notification forwards the receipt.
The other branch waits for delivery or the deadline in `request.dueAt`.
`retainMs` specifies how long to retain delivery identities. The workflow
returns `.confirmed` once both publication and delivery succeed, in either
order. If the deadline wins, the [shipping scheduler](Cohesive/Portable/Schedule.lean)
waits for any outstanding publication acknowledgement before reporting
`.expired`. It does not retract a notification.

The [authoring monad](Cohesive/Portable/Script.lean) is
`Workflow.Script input result α`. A helper can accept a
`Workflow.Receipt shipment.receipt` and return a script. Each named
branch returns `Unit` and can itself use `do`. The workflow returns a
`Case` of the declared result enum. Lean checks the deadline path and
result cases while elaborating the declaration. No external request runs
during elaboration. Only the resulting graph crosses the runtime boundary.

The builder derives continuation labels from control flow and named branch
IDs. Renaming a Lean variable or reordering siblings preserves those labels.
Changing the graph can change them. Source locations still contribute to
the packaged revision. Use `effect` and explicit `resume` blocks when you
need direct control of the graph. The earlier `{ input ShapeName returns
ResultName ... }` form still expands to a typed workflow with the binder
`input`. Both forms produce the same portable control flow.

### Check a workflow while editing

Declare the workflow type before writing the body. Lean uses the input
schema to resolve selectors like `order.orderId` and the result enum to
check exits. When a binder is mistyped, the error keeps its original name,
for example `[workflow.field] In 'line.quantity', field 'quantity' has type integer, expected text`.

Check the transaction rules directly, then check links against the
application or its deployment. These checks need neither Z3 nor a database.

```lean
import Examples.Remainder

#eval IO.ofExcept Remainder.cancelRemainder.checkScopes
#eval IO.ofExcept Remainder.deployment.checkLinks
```

For tools, `workflow.validateScopes` returns `Except Workflow.ScopeDiagnostic Unit`.
Use `span?` to highlight the failing statement and `source` to navigate to
the workflow declaration. The range uses one-based lines and columns with
an exclusive end. Declaration-wide rules leave `span?` empty.
The [transaction guide](design/Transactions.md#diagnosing-a-workflow) explains
branch paths, validation order and the difference between a scope error
and an infrastructure mismatch.

### Inspect process capabilities

Use `#eval store.checkLinks` for fast feedback without Z3. To inspect a
workflow in Lean, import `Examples.Store` and select the parts you need.

```lean
#eval store.processDefinitions.map fun docs =>
  docs.map fun doc =>
    (doc.target.id, doc.target.revision, doc.definition.input.shape.names,
     doc.definition.result.id, doc.definition.continuations.map Prod.fst)
```

The [linker](Cohesive/Portable/Link.lean) turns the authored `Workflow.Body`
into an [`IR.Process.Definition`](Cohesive/Portable/WorkflowIR.lean).
Each `Document` pairs that payload with its exact target and source location.
For example, the reservation in `store/fulfill` becomes an `invokeTransition`
task targeting `inventory/reserve@1`. Its key is the request's `sku` and its
`quantity` argument selects the request's `quantity`. A row selector is a
distinct case. The terminal `unavailable` still belongs to the fulfillment
result enum. Only the [JSON projection](Cohesive/Portable/WorkflowJson.lean)
turns it into the token `"Unavailable"`. Use `#eval store.processModels`
to inspect that wire representation.

The [workflow layout](Cohesive/Portable/WorkflowWire.lean) and process
policies also drive [Rust codec generation](design/Encoding.md#workflow-and-process-projection).
The native host checks which instructions each adapter can execute. For
example, Shipping's scheduled effects round-trip through the codec, but a
local child can suspend only at a checkpoint, timer or supported signal wait.

As in the [C# process IR](../src/Cohesive.Processes/IR/ProcessDefinition.cs),
linking compares semantic payloads independently of declaration locations.
Lean keeps lexical control flow as a tree and names resumption blocks. A child
call carries its exact reference, arguments and result mapping. The linker
checks the referenced body against the declaration before discarding the
authoring closure. It checks input usage, terminal cases, continuation
reachability, join ownership, thresholds and work limits. Branches and labeled
blocks lower in stable identity order. Source locations still affect the
packaged bytes. Commands, point reads, initializers and catalog queries also use typed
comparisons. The registered declaration supplies the source location.

| Scope | Available behavior |
| --- | --- |
| Lean reference and native host | Point existence, typed catalog results, applied/rejected commands, choices, text matches, bounded fork/join, return and fail |
| Lean authoring and inspection | Receipt and result bindings, request outcomes and compensation scopes, events, signals, scheduled forks and joins, interaction waits, timers, replies and durable cuts |
| Unix journal for partitioned loops | Local child workflows, durable cuts, timers, payload-free signals with deadlines and exact registration retries |
| Lean authoring and inspection | General child processes, partition work, cross-activation recurrence, recovery and cancellation finalizers |
| Durable PostgreSQL workflows | Typed requests, signals, replies, bounded children and recurrence, receipt groups and cancellation within the [recovery profiles](../rust/RECOVERY.md) |
| Protocol participants | [Repeated exchanges](Examples/TenderRounds.lean) through addressed workflow waits, local atomic publication and retry across independently deployed roles |

To inspect generated continuations, run `lake build Examples.Proofs.Workflow`,
import that module
and evaluate `Shipping.scheduled.processModels`. The
[adapter instructions](Cohesive/Portable/Process.lean) carry explicit
contract references and binding paths. The in-memory HTTP and JSON Lines host
rejects an application that requires a scheduler. See the [process comparison](design/ProcessParity.md)
for the supported combinations of effects, child workflows and recovery.

The [schedule compiler](Cohesive/Portable/Schedule.lean) consumes the same
typed definition via `Workflow.lowerStandalone` and admits one bounded
profile. A request settles, then publication and a timed
interaction proceed in parallel with an all-join and a cancellation
finalizer. It checks receipt use, deadlines, control transfers, scope and
the supported policy choices. Lean reduces the graph to a finite table
that Rust can resume using a local journal. The [restart example](Examples/README.md#resume-a-shipment-across-restarts)
shows how to drive the adapter. External schema resolution, arbitrary
activation graphs and distributed recovery remain open. The format covers the node families in
`Cohesive.Processes` with a narrower expression language and a separate
JSON encoding.

Export verifies each transition. Workflow liveness, compensation correctness
and isolation across commits require separate evidence.

### Migrating a one-command application

Every example now exports an `Application`. To migrate a `SingleOperation`,
move its action, input contract and source into a named, versioned command.
Put its invariant, seeds and references on an `EntityModule`. Register the
module on the application, bind the route and call `app.exportVerified`.
Rebuild the artifact and regenerate clients. The old flat format is retired.

[OrderService](Examples/OrderService.lean) uses a declared entity.
[Fleet](Examples/Fleet.lean) keeps the ID outside the state record with
`driverRoot : Binding Driver := .external "Driver"`. Its module pairs
each seed with a key. Use `drivers.model fleet fleetApp.repository` to
check invariants or produce fixtures against the same definitions.

Choose what an HTTP caller can see.

* `.post` returns the applied flag and outcome for a command.
* `.decision` returns the candidate or unchanged state, emissions, outcome
  and any reference keys. Declared entities require a `{partition}` before
  `{id}` in the URL. This exposes caller-selected scope and full state.
  Use it only where that access is intended.
* `.projected` binds an empty command to a point read on the same root.
  The server returns the committed projection or a rejection code.

The [protocol walkthrough](Examples/README.md#run-one-catalog-through-two-protocols)
shows how to combine endpoints. See the [runtime limits](../rust/README.md#linked-applications)
before enabling browser preview.

## Entity schemas and references

[Fulfillment](Examples/Fulfillment.lean) declares the three entities used
by the [Aspire-first model](../eng/examples/aspire-first/Orders.Model/FulfillmentDomain.cs).
Each declaration has a stable ID, an exact revision and two typed selectors.

```lean
import Cohesive.Portable
open Cohesive Cohesive.Portable
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

def InventoryItem := entitySchema "example/inventory" 4 {
  sku : text, partition : text, available : integer
} identifiedBy sku partitionedBy partition

def Reservation := entitySchema "example/reservation" 4 {
  id : text, partition : text, orderId : text, sku : text, quantity : integer, released : flag
} identifiedBy id partitionedBy partition

def reservationItem := Reservation.references (fun r => r.sku) InventoryItem

def inventoryKey (row : Record Reservation.schema.shape) : EntityKey InventoryItem :=
  reservationItem.key row
```

The [syntax](Cohesive/Syntax/Entity.lean) uses the existing schema and path
elaborators. [Entity](Cohesive/Model/Entity.lean) requires distinct, direct
text fields. The target declaration supplies the identity selector. The
source row supplies the partition. `Reference.same_partition` proves that a
matching target has that partition. A reference denotes a typed key and
makes no claim about whether the row exists.

Inside an entity module, declare references by field and target.

```lean
def lines := entityModule Reservation {
  references {
    orderId → Order
    sku → InventoryItem
  }
  invariant := 1 <= entity.quantity && entity.quantity <= maxUnits
  transitions := [Benchmark.recordLine]
  queries := [Benchmark.byId]
  creates := [Benchmark.initial]
}
```

The block resolves direct text fields on `Reservation`. The partition field
cannot serve as the referenced ID. Keep a named `Reservation.references`
handle for use in other expressions or for the existing list form.
Inline invariants use the transition expression language with only the
`entity` binding. The module's seeds are rows. The exporter derives each ID and collects the root and
its direct targets in canonical ID order. Both export and runtime admission
reject key writes, including writes in branches. The portable target currently
supports one root per module and no refinements on reference targets.
See the [partitioned HTTP example](../rust/README.md#partitioned-entities).
Run `lake build Examples.Fulfillment` followed by
`lake env lean Tests/Entities.lean` for the positive and negative type checks.

### Entity modules and named rows

With `open Cohesive Cohesive.Portable`, use `entityModule` to infer the
schema from a declared entity or an external binding. The module still
checks the owner of each transition, query and creation template. For
example, after importing [Inventory](Examples/Inventory.lean) and opening
`Cohesive.TransitionSyntax`, a small module can reuse its command.

```lean
def demo := entityModule InventoryItem {
  invariant := transitionExpr% 0 <= entity.available && entity.available <= maxStock
  seeds := [
    row{ sku := "sku1", partition := "west", available := 5 },
    row{ partition := "east", available := maxStock, sku := "sku1" }]
  transitions := [inventory]
  queries := [inventoryRead.query]
}
```

Write `row{` without a space before the opening brace. The surrounding
`Record` type supplies the shape. Fields can appear in any order and each
must occur exactly once. A seed on an external binding keeps its separate
key, as in `("ready", row{ Active := false, RemainingBlockers := 0, Label := "pending" })`.
Use the same syntax for an initializer or a standalone value with an
explicit type. Refinement and invariant checks still run during export.

```lean
def west : Record InventoryItem.schema.shape :=
  row{ available := 5, sku := "sku1", partition := "west" }

example : west = ("sku1", "west", 5, ()) := rfl
```

[Authoring proofs](Examples/Proofs/Authoring.lean) check that these forms
reduce to the ordinary records, modules and typed expressions.

### Inspect the entity before encoding

Use `Schema.lower` for a flat row, `EntityModule.lower` for one module in a
known partition, or `Application.entityDefinitions` to check the full set of
links and inspect the modules in application order. All three return
`Except String` and run without a solver or a host.

```lean
import Examples.Benchmark

#eval Benchmark.reservations.lower "local" |>.map fun d =>
  (d.root.id, d.references.map (fun r => (r.field, r.target.id)),
   d.creates.map (·.target.id))
-- Except.ok ("example/reservation", [("orderId", "example/order"),
--   ("sku", "example/inventory")], ["fulfillment/initial"])
```

The [schema definition](Cohesive/Portable/SchemaIR.lean) retains field order,
enum cases and the full refinement at each constrained field. A refinement
ID has one revision, diagnostic and inclusive bound throughout the application.
[Lowering](Cohesive/Portable/EntityLower.lean) checks unique field names,
ordered bindings, signed 64-bit integers and unsigned 32-bit UTF-16 lengths.
A [single contract](Cohesive/Portable/EntityIR.lean) pairs the row schema with
its key policy. Commands, reads and initializers share this contract. The
linker rejects conflicting contracts under one ID even when a second use
comes from a reference or a catalog query.

The [wire projection](Cohesive/Portable/SchemaWire.lean) supplies the same
field order, case identities and reference revisions to JSON export and
[Rust codec generation](design/Encoding.md#generated-rust-codecs). Edit
the Lean declarations to change the contract. The Rust reader rechecks
the structural and semantic constraints before a host can use it.

[Transition wire types](Cohesive/Portable/TransitionWire.lean) use the same
generator for expressions, ordered writes, emissions, outcomes and command
validation. The [Inventory vectors](Tests/TransitionCodecs.lean) illustrate
the difference between the case ID in a guard and the token in an input.
Query paths and workflow predicates use the same expression codec.

A seed has a complete key. Local IDs may repeat across partitions. A creation
template leaves its identity vacant and fixes the application partition.
Lean checks both kinds of rows against the invariant, field refinements and
reference key syntax. A reference through the identity itself receives its
value when the host fills the vacant slot. The repository still has to check
absence and validate the completed candidate before committing it.

This follows C# [shape graph binding](../src/Cohesive.Transitions/Model/EntityShapeGraphBinding.cs)
for exact declarations and [creation](../src/Cohesive.Transitions/Execution/TransitionReferenceInterpreter.cs)
on an absent subject. The portable profile covers direct, same-partition
references and literal initial rows. The [current encoding](Cohesive/Portable/EntityJson.lean)
carries root refinements with commands. It cannot preserve refinements on a
reference target or catalog query source, so those uses fail during lowering.
[Executable examples](Examples/Proofs/PortableEntity.lean) cover these contracts
and conflicting declarations.

## Declare the subject of a transition

In [fulfillment](Examples/Benchmark.lean), submitting an order requires an
existing row. Recording a reservation needs an unused key. The workflow
supplies that key and calls the transition in the usual way.

```lean
def recordLine : Transition Reservation Request Created :=
  createIfAbsent initial <| transition "fulfillment/record" 2 fun _ input => do
    require 1 <= input.quantity && input.quantity <= maxUnits else .invalid
    set orderId := input.orderId
    set sku := input.sku
    set quantity := input.quantity
    return .created
```

Declare `creates := [initial]` on the reservation module. The initializer
can stay private. Lean checks its owner, revision, entire template, partition,
references and invariant. Even a workflow reference that changes just the
creation condition under an existing command ID fails linking.

Choose `repository := .atomicReceipts` for host-lifetime atomic state and
decision receipts or `.durableReceipts` for recovery across restarts. The
linker emits an explicit subject for every command in either profile.

| Condition | Decision input | Publication requirement |
| --- | --- | --- |
| `present` (default) | Stored observation | The version read for the decision still matches |
| `absent` with initializer reference | Checked template with the requested key | Atomically reject a concurrent insert |

An applied transition writes its candidate and receipt together. A domain
refusal records the decision without writing a row. The creation rule never
replaces an existing entity. These guarantees cover one transition at a time.
Workflow recovery has separate requirements. See the [Rust qualification
and retry contract](../rust/examples/fulfillment/README.md#storage-and-retries).

## Require workflow recovery

After a successful admission, should a restart find the pending request without
a second submission? Put that requirement on the workflow. The
[fulfillment example](Examples/Benchmark.lean) reuses its business steps and
gives the stronger contract a new revision.

```lean
def durableFulfill : Workflow Request Outcome :=
  { fulfill with revision := 3, durability := .required }

def durableService := serviceFor 18 durableFulfill
```

The default `.optional` permits a host-local queue. With `.required`, the
executor must retain admission identity, rediscover pending work and retain
the terminal status for polling. The linker selects `.continueAttempt` when
the author leaves the attempt policy unspecified. An explicit `.restartAttempt`
stays in the IR and blocks this deployment. The separate Unix journal can
continue an attempt on redelivery without owning a public admission queue.

Choose the executor separately in [DurableFulfillment.lean](Examples/DurableFulfillment.lean).

```lean
open scoped Cohesive.ExpressionSyntax
open Cohesive.Infra Benchmark

def journalInfra : Infrastructure := { localInfra with
  id := "fulfillment/durable"
  revision := 2
  placements := [
    store InventoryItem (.postgres database) (partitionBy := fun item => item.sku),
    store Reservation (.postgres database)
      (partitionBy := fun r => { kind := "line", scope := r.partition, id := r.id })]
  processes := .postgres database
  admission := { capacity := 1000 } }

def durableFulfillment := realize durableService journalInfra
```

Evaluating `(realize durableService localInfra).diagnostics` identifies
`fulfillment/submit@3` with `workflowDurabilityUnavailable`, even though
the environment accepts queue loss and the entity receipts are durable.
The PostgreSQL declaration refers to the named coordinator. It selects
one journal and dispatcher for all workflows in this deployment, including
those with weaker requirements. See the [recovery contract](../rust/RECOVERY.md)
for the operating assumptions and restart tests.

## Read a projected row

[Store](Examples/Store.lean) and [OrderService](Examples/OrderService.lean)
use the same [order summary](Examples/Shared/Order.lean). Declare the
visible fields once with `query` and `select`.

```lean
def orderSummary := query Order "orders/summary" 1 {
  select {
    id := entity.id
    status := entity.status
  }
}
```

The [query syntax](Cohesive/Syntax/Query.lean) builds an
[`IR.PointRead Order`](Cohesive/Portable/IR.lean). Lean infers the result
`shape { id : text, status : enumeration OrderStatus }` from the selected
paths. The left side names the output, so `state := entity.status` renames
the field while retaining its enum. Use one selection per line or separate
selections with commas. Output order follows declaration order. A point
read accepts direct entity fields only. Use a relation for computed columns.

[Inventory](Examples/Inventory.lean) selects `sku` and `available` and
keeps the partition out of its response.

Run `lake build Examples.Inventory` from `lean/`, then try this in a Lean file.

```lean
import Examples.Inventory

#eval inventoryRead.eval items.seeds "sku1"
#eval inventoryRead.eval items.seeds "missing"
```

The first evaluation returns `some ("sku1", 5, ())` and the second returns
`none`. Both use the `west` partition from the [GET binding](Cohesive/Portable/Application.lean).
The east row has the same local ID. To change the read scope, edit the binding.
To change what a caller can see, edit the query’s `select` block.

The [Rust endpoint](../rust/README.md#checked-stock-adjustments) evaluates the
projection on current state. A read of five units followed by a request for two
can still fail if another caller reserves stock in between. Keep the stock check
in the transition. The reference trace recomputes the projection after each
decision, including rejected commands and changes to the other partition.

## Create a row and submit it directly

[OrderService](Examples/OrderService.lean) shares the [order declaration](Examples/Shared/Order.lean)
with the reservation example. Its `IR.Create` holds a typed draft with a vacant
identity. Give the Lean reference evaluator an explicit ID to replay the adapter's
choice. Run `lake build Examples.OrderService` before trying this in a Lean file.

```lean
import Examples.OrderService

#eval (draftOrder.eval [] "o1").map fun row =>
  (Order.key row, (draftOrder.eval [row] "o1").isNone)
```

The first create yields the key in the local partition. Reusing the key returns
no candidate. The `.projected` endpoint requires a point read over that same
root and partition. Lean checks that every return maps to a 2xx response
and every guard rejection maps to a 4xx response. The command uses its
projection on success and the declared outcome token on rejection. The [host](../rust/README.md#collection-bindings)
checks both the template and each generated row. The example also proves row
safety for every supplied ID. The SMT check covers transition preservation.
See the [HTTP walkthrough](Examples/README.md#create-and-submit-an-order).

## Typed events and closed outcomes

Use `publish` for a fact with zero or more interested receivers. The producer
has no reply channel and never waits for subscribers. Publication stages the
fact with a successful decision. A preview simply shows what would be published.
The older spelling `emit` still elaborates to the same transition body.

The [fulfillment reservation](Examples/Shared/StockEvents.lean) declares two
independently versioned facts. Their names, revisions and payload shapes are
part of the transition signature. Both branches read the original stock.

```lean
def StockReserved := event "fulfillment/stock-reserved" 1 { sku : text, quantity : integer }
def StockDepleted := event "fulfillment/stock-depleted" 1 { sku : text }

/-- Every successful reservation stages a fact. Draining the last unit
also stages a depletion fact, using the same pre-transition observation. -/
def takeStock : Transition InventoryItem Adjustment ReserveResult [StockReserved, StockDepleted] :=
  transition "fulfillment/reserve" 2 fun item cmd => do
    require 1 <= cmd.quantity && cmd.quantity <= item.available else .insufficient
    set available := item.available - cmd.quantity
    publish StockReserved { sku := item.sku, quantity := cmd.quantity }
    if cmd.quantity == item.available then {
      publish StockDepleted { sku := item.sku }
      return .reserved
    } else {
      return .reserved
    }
```

With only `StockReserved` as the fourth argument, both forms below elaborate
to the [same action](Examples/Proofs/Events.lean).

```lean
publish StockReserved { sku := item.sku, quantity := cmd.quantity }
publish { sku := item.sku, quantity := cmd.quantity }
```

With several contracts, always name the event. Lean never guesses from
fields, even if only one payload fits. A transition may emit the same event
more than once. Omit the fourth argument when there are no events. Linking
rejects duplicate IDs in one signature and inconsistent revisions or shapes
across commands. The portable profile accepts flat scalar fields in declaration
order, including enum values.

Run `lake env lean --run Examples/Events.lean fixtures` from `lean/`. Starting
with five units, reserving two emits one fact. Reserving four then fails
without emitting anything. Reserving three emits both facts in source order.
The [proof](Examples/Proofs/Benchmark.lean) covers every admissible positive
quantity. Emissions describe a single decision. A later compensation can
restore stock while the first decision and its events remain in the receipt.
Broker delivery is outside the transition.

### Request continuations

Use `request` when correctness depends on a reply. One logical receiver owns
the response obligation. The author declares success and domain failure
records, then chooses the commit boundary in the transition body.

```lean
def CalculateDistance := request "routing/calculate-distance" 1 {
  input := shape { origin : text, middle : text, destination : text },
  output := shape { meters : integer },
  errors := shape { reason : text }
}
```

[Freight](Examples/Shared/Freight.lean) uses this signature for both policies.

```lean
def insertStop : Transition Load Insert Outcome
    (publishes := [StopInserted]) (requests := [CalculateDistance]) := ...
```

In the **deferred** version, the first turn records the stop, clears stale
pricing, marks calculation pending and publishes a fact. Both reply handlers
receive the original route revision from the normalized command.

```lean
    publish StopInserted { loadId := load.id, stop := cmd.stop }
    request CalculateDistance {
      origin := load.origin, middle := cmd.stop, destination := load.destination
    } reply to applyDistance {
      routeRevision := cmd.routeRevision, meters := reply.meters
    } on failure distanceFailed {
      routeRevision := cmd.routeRevision, reason := error.reason
    }
    return .inserted
```

The request payload observes the original row, including after a `set`.
The handlers see the current row. Each checks that the same route revision
is still pending. A late reply for an older stop cannot alter the new price.
See the [Lean checks](Examples/Proofs/Interactions.lean).

In the **inline** version the entry guards run before dispatch. The two
branches commit nothing until the response arrives. This is the beginning of
the continuation in `insertMeasured`.

```lean
    let distance ← request CalculateDistance {
      origin := load.origin, middle := cmd.stop, destination := load.destination
    } else .failed
    require 0 <= distance.meters && distance.meters <= maxMeters else .failed
    set middle := cmd.stop
    set routeRevision := cmd.routeRevision
    set meters := distance.meters
    set rateMills := baseMills + distance.meters
```

A failure or an invalid distance leaves the load unchanged. An intervening
commit supersedes the inline wait. The elapsed time never changes the chosen
policy. The adapter releases the entity between turns in both cases.

The [local Rust example](../rust/README.md#request-and-reply-example) uses
`Interaction.verified`. This first profile supports one unconditional request
following guards, flat scalar fields and same-entity continuations. Put
arithmetic in verified command bodies. Deferred requests follow the initiating
writes and publications and precede the final return. Inline requests precede
all writes and publications. The type system keeps request-bearing declarations
out of ordinary command endpoints until those hosts can service the reply channel.

### Anonymous records and closed outcomes

[Fulfillment](Examples/Fulfillment.lean) uses a command shape, one record
shape for ordered emissions and a closed result enum. Each occurrence of
`.marked` or `.alreadyMarked` resolves against the declared result. The same
`ReleaseReason` enum types the input and the emitted reason.

```lean
def markReleased : Transition Reservation MarkReleased ReleaseResult ReservationReleased where
  id := "MarkReleased"
  revision := 1
  source := location%
  action := transition {
    require entity.released == false else .alreadyMarked;
    set released := true;
    emit { partition := entity.partition, reservationId := entity.id,
           orderId := entity.orderId, sku := entity.sku, quantity := entity.quantity,
           reason := cmd.reason };
    return .marked
  }

def reservations := entityModule Reservation {
  references { orderId → Order, sku → InventoryItem }
  invariant := 1 <= entity.quantity && entity.quantity <= lit(Int32.maxValue.toInt)
  seeds := [sample "west", sample "east"]
  transitions := [markReleased]
}

def markReleasedApp : Application where
  id := "examples/fulfillment"
  revision := 1
  partition := "west"
  repository := .atomicEntity
  entities := [reservations]
  apis := [{ endpoints := [
    .decision "markReleased" "/partitions/{partition}/reservations/{id}/mark-released" markReleased
      (respond { marked => 200, alreadyMarked => 409 })] }]
```

The invariant bounds the quantity copied into the release event. The browser
generator checks the range before exposing the integer as a JavaScript number.

Write event fields and response cases in declaration order. Lean checks names,
types and completeness, even for enum members the current body never returns.
The portable target accepts flat scalar event fields and literal enum returns
and rejections. For text commands such as Fleet, Lean derives the distinct
outcomes from guards followed by returns in branch order. Supply one HTTP
status per outcome in that order.
[HTTP and browser examples](../rust/README.md#partitioned-entities) show
how the same decisions use enum wire tokens. Run
`lake env lean --run Examples/Fulfillment.lean fixtures` to inspect them.

## Checked inventory arithmetic

[Inventory](Examples/Inventory.lean) and Fulfillment share the
[InventoryItem declaration](Examples/Shared/InventoryItem.lean). Quantities
use the Aspire-first signed 32-bit input domain. The invariant bounds stock
between zero and `Int32.maxValue`. Nonpositive quantities take the first
rejection. A reserve needs enough stock, and a release needs enough remaining
capacity. Both commands use the same snapshot and emit one change on success.

Run `lake build Examples.Proofs.Inventory` to check the
[proofs](Examples/Proofs/Inventory.lean). They establish the exact successful
decisions and preservation of both bounds. Compensation restores the entire
original row when one valid reserve is immediately followed by a single
release of the same quantity on the same row. This theorem makes no claim
about delivery, retries or intervening operations.

Lean and Z3 evaluate expressions over mathematical integers. For portable
transitions the [arithmetic checks](Cohesive/Portable/Arithmetic.lean) constrain
the input variables to signed 64-bit values and require each evaluated sum
and difference to fit. Guards, Boolean short-circuiting and branch selection
determine which computations run. Even an overwritten write or an emission
must fit. Export requires both arithmetic safety and preservation of the
declared invariant. Arithmetic in input predicates and state invariants is
currently unsupported by the portable target.

To see a failure, remove the guard ending in `.insufficientStock;` in a copy
of the example after building its imports. Run `cohesive verify` on that
copy. A request to reserve one from zero produces a negative candidate.
The exporter replays the solver assignment through Lean and refuses to publish.
[Runtime tests](Tests/Runtime.py) exercise this edit and a calculation whose
intermediate overflows even though its final mathematical result would fit.

## Named schemas and command validation

[Stock.lean](Examples/Stock.lean) declares a quantity once, then uses it on entity
and command fields. The numeric wire representation remains unchanged.

```lean
import Cohesive.Portable
open Cohesive Cohesive.Portable
open scoped Cohesive.Schema

abbrev Quantity : Refinement where
  id := "stock/quantity"
  revision := 1
  code := "quantity.range"
  message := "Use a quantity from 1 to 10000."
  bounds := .range 1 10000

def Stock := schema { low : Quantity, high : Quantity, locked : flag }
def SetLimits := schema { low : Quantity, high : Quantity }
```

Use `abbrev` so Lean can resolve the underlying scalar type for literals.
Use `.length lo hi` for text. Both intervals include their endpoints.
The revision is a positive integer. Change it when changing a definition.
The exporter rejects conflicting definitions for an ID within one artifact.

A `Schema` pairs an ordered shape with typed paths to its refinements.
Use `Record SetLimits.shape` for a raw record. A raw record can represent
an invalid input for diagnosis or testing. Pass the full schema to
`Command` and `InputContract` to retain its rules. A plain `shape`
is accepted as a schema with no refinements. The current authoring surface
supports named constraints on top-level scalar fields.

`InputContract.effectiveRules` combines the schema checks with explicit
rules such as the ordering predicate in the sample. Entity bounds also
apply to seeds, bounded exploration and candidate states. Integer ranges
enter the SMT invariant. For text, export checks each assignment separately.
A literal must fit and a copied field must have a declared length interval
contained in the destination interval. A write without that evidence blocks
publication, even when an application-specific guard could justify it.

A predicate has type `Expr .nil c flag`. Its diagnostic target is a path
in the command. It can compare several inputs and cannot read stored state.
Use transition guards for state-dependent decisions. `decodeCommand` applies
explicit scalar defaults to wire input. `InputContract.validate` checks a
typed record and returns either failed rules or a value carrying a proof of
validity. The sample theorem `admitted_limits` uses this contract.

[Validation.lean](Cohesive/Model/Validation.lean) proves that the predicate domain
used for invariant checking includes every valid command. Ranges lower to
ordinary comparisons. Export rejects unsatisfiable predicates. Bounds on
UTF-16 length and collection count run in Lean and Rust and are omitted
from the SMT query. Consequently the solver can consider more commands
than the runtime accepts. A counterexample outside the bounds blocks
export as unresolved. Predicate satisfiability alone cannot establish that
the full contract has an inhabitant.

Run `lake build Cohesive.Portable` and `lake env lean --run Examples/Stock.lean fixtures`
for the 60 reference cases. See the [HTTP and WebAssembly example](../rust/README.md#validate-a-stock-command)
for the deployed behavior.

## Closed enums

[Orders.lean](Examples/Orders.lean) uses a versioned schema value in both state and
command fields. The identifier on the left is the stable case ID, also used
in Lean expressions. The string on the right is its exact JSON code. Omitting
the string defaults it to the ID. Changing a case ID changes the model.

```lean
def OrderStatus := enum "orders/status" 1 {
  draft => "Draft", submitted => "Submitted",
  cancelling => "Cancelling", cancelled => "Cancelled"
}

def Order := shape { status : enumeration OrderStatus }
def draft : Case OrderStatus := OrderStatus.member "draft"
```

Within an expression, `entity.status == .draft` uses the field's contract to
resolve the literal. The elaborator rejects an unknown member or a comparison
with another enum even when their JSON spellings coincide. Identity, positive
revision, nonempty cases, unique IDs and unique codes are checked at declaration.
The [schema](Cohesive/Model/Enum.lean) carries the corresponding proofs.

`EnumSchema.member_id` and `EnumSchema.decode_wire` recover the original case
through either name. The generic `decode_encode` proof includes enum fields
inside nested objects and collections. Only Lean and SMT use a bounded position.
Z3 gets one constraint per enum variable. The checker decodes a satisfying
assignment back to typed cases and replays the decision. Run
`lake build Cohesive.Portable` then `lake env lean --run Tests/Enums.lean`
with Z3 on PATH to exercise bounded search, invalid declarations and replay.
The order example also proves the complete submission decision by case analysis.

## Author a transition in Lean

[Transition syntax](Cohesive/Syntax/Transition.lean) uses the expected
`Transition entityShape commandShape eventContract resultContract` type to
resolve field names. The syntax is scoped so importing Cohesive leaves ordinary
Lean identifiers available.

```lean
import Cohesive
open Cohesive
open scoped Cohesive.TransitionSyntax

def Driver := shape { Active : flag, RemainingBlockers : integer }
def Activate := shape { ExpectedBlockers : integer }

def reactivate : Transition Driver Activate text text := transition {
  require entity.RemainingBlockers == cmd.ExpectedBlockers else "stale";
  require entity.RemainingBlockers == 0 else "blocked";
  if entity.Active then {
    return "already-active"
  } else {
    set Active := true;
    emit "activated";
    return "ok"
  }
}

example : reactivate.decide (false, 0, ()) (0, ()) =
    .ok ⟨(true, 0, ()), ["activated"], "ok"⟩ := rfl
```

Guards run in source order. A failing guard returns its rejection before any
writes. Every branch ends in a return. Separate guards, writes and emissions
with semicolons. Reads always use the original bindings, even after a write.
Write paths are relative to the entity, as in
`set address.city := cmd.destination.city;`.

Expressions support Booleans, integers, strings, parentheses, `+`, `-`, `==`,
`<=`, `&&` and `||`. A bare name such as `maxStock` embeds a Lean scalar
value (`Int`, `Nat` converted to `Int`, `Bool`, `String` or `Case`).
Dotted names select fields. Use `lit(Int32.maxValue.toInt)` for a qualified
value or `lit(...)` for a computed scalar. The portable model contains the
resulting literal. Use `expr(predicate)` to splice an existing typed `Expr`.
Named paths require concrete shapes with unambiguous field names at elaboration
time. For abstract shapes, pass typed paths to the constructors directly.

The macro builds ordinary `Transition`, `Body`, `Expr` and `Path` terms.
[StartRun](Examples/Proofs/Dispatch.lean) and [moveCity](Examples/Proofs/Nested.lean)
exercise the same interpreter and proofs as the constructor form.
[TestSMT](Tests/SMT.lean) checks symbolic execution of a branching example.

## Author relations and processes

The [relation](Cohesive/Syntax/Relation.lean) and [process](Cohesive/Syntax/Process.lean)
macros share the [expression grammar](Cohesive/Syntax/Expression.lean) with
transitions. This example uses the existing Run and Start shapes and joins
two queries over the same immutable snapshot.

```lean
import Cohesive
import Examples
open Cohesive
open Cohesive.Examples (Run Start startRun scheduled running)
open scoped Cohesive.RelationSyntax Cohesive.ProcessSyntax

def allRuns : Query Run Run := relation { scan }

def eligible : Query Run (shape { id : text, attempt : integer }) := relation {
  from allRuns
  where row.Enabled && row.Status == "scheduled"
  select { id := row.Id, attempt := row.Attempt }
}

def matchingRuns : Query Run (shape { id : text, attempt : integer }) := relation {
  from eligible join allRuns on left.id == right.Id
  select { id := left.id, attempt := right.Attempt }
}

def launch : Process Run Start Run text integer := process {
  if exists eligible where row.attempt == cmd.ExpectedAttempt then {
    invoke startRun then { return entity.Attempt } else { return -1 }
  } else {
    return -2
  }
}

example : launch.run (0, ()) [scheduled 0] (scheduled 0) =
  ⟨running 1, ["run/1"], 1⟩ := rfl
```

A scan returns every row. Use `from .scan` to query the snapshot directly,
or name another query as the source. Omitting `where` keeps every row.
Projection names, order and contracts must match the declared result shape.
Joins preserve duplicates and iterate left rows first, then matching right rows.

| Expression site | Available bindings |
| --- | --- |
| Filter and single-source projection | `row` |
| Join condition and projection | `left`, `right` |
| Process existence test | `row`, `cmd` |
| Process return | `entity`, `cmd` |

In this example any eligible row with the expected attempt allows invocation.
The existence test cannot read the current entity. Each invocation receives
the original command. Success passes the updated entity to the next step and
retains emissions. Rejection takes the else branch with the prior entity.
Every path must return. These macros cover the existing finite `Process` and
positive `Query` constructors, with no change to their execution semantics.

## Query a typed entity catalog

[Availability](Examples/Availability.lean) uses two references already declared on
[Reservation](Examples/Fulfillment.lean). The catalog supplies the exact entity
definitions. Lean resolves their positions at elaboration time and rejects
a missing definition, a stale revision or two entries with the same entity ID.

```lean
import Examples.Fulfillment
import Cohesive.Syntax.Relation
open Cohesive
open scoped Cohesive.RelationSyntax

def sources := catalog [Reservation, InventoryItem, Order]

def availability := relation sources {
  from r in Reservation whereKey reservationOrder
  leftJoin item via reservationItem
  select { reservationId := r.id, sku := r.sku, quantity := r.quantity, released := r.released }
  optional stock { available := item.available }
}
```

`whereKey` takes the target of `reservationOrder` as the parameter type, so
the caller must supply an `EntityKey Order`. Both comparisons include the
partition. The filter reads the reference on each reservation. It makes no
existence check against the order collection. This example covers the inventory
join within fulfillment. The full service view also needs the initial order
lookup and traversal for orders with no reservations.

The shorthand lowers to scans, a filter and `Catalog.Plan.leftJoin`. Access
the [logical plan](Cohesive/Relations/Plan.lean) as `availability.plan` for
composition. `select` sees only the reservation. `optional stock` can use both
aliases and names the optional record in each result. Omitting the name
defaults to `matched`. The name must be distinct from all required fields.
This operation stays outside the monotone algebra for Datalog because a new
match can replace an absent result.

**Migration from the standalone join.** `availability.eval snapshot key`
now returns `Except Catalog.QueryError (List ...)`. Match `.ok rows` for
success. Each row starts with the optional record followed by the required
fields in selection order. Previously the evaluator returned a bare list
of pairs with the optional value last.

Run this separate snippet after `lake build Examples.Availability`. Each collection
in the snapshot follows catalog order. The point read uses the same `orderSummary`
as the service.

```lean
import Examples.Availability
open Cohesive Fulfillment

def snapshot : sources.Snapshot :=
  ⟨([sample "west"], [("sku1", "west", 0, ())],
    [("o1", "west", OrderStatus.member "draft", ())], ())⟩

def key : EntityKey Order := ⟨"west", "o1"⟩
#eval sources.read orderSummary snapshot key
#eval availability.eval snapshot key
```

The second result contains `some (0, ())`. Replace the inventory list with
`[]` to see `none` while keeping the reservation. The [checks](Examples/Proofs/Availability.lean)
also exercise releases, repeated keys and partition isolation.
Export `availability.plan` to run this nested-loop join on a supplied Rust snapshot.

## Group rows and correlate subqueries

The [demand example](Examples/Demand.lean) excludes released reservations
before grouping by order and SKU. Its `activeLines` query takes a
`DemandFilter` with two fields, `orderId : text` and `minimum : integer`.
Run `lake build Examples.Demand` and try this in a fresh Lean file.

```lean
import Examples.Demand
open Cohesive Fulfillment
open scoped Cohesive.RelationSyntax

def demand := relation sources fun p : DemandFilter => {
  from r of activeLines
  groupBy { orderId := r.orderId, sku := r.sku } into g
  aggregate {
    orderId := g.orderId, sku := g.sku,
    units := sum(r.quantity), reservations := count()
  }
  having d => p.minimum <= d.units
}

def rows : sources.Snapshot := ⟨([
  ("r1", "west", "A", "X", 2, false, ()),
  ("r2", "west", "A", "X", 3, false, ()),
  ("r3", "west", "A", "X", 7, true, ())], [], [], ())⟩

#eval runQuery demand rows "west" { minimum := 5, orderId := "A" }
#eval runQuery correlatedDemand rows "west" { orderId := "A", minimum := 5 }
```

Both return five units across two reservations. A minimum of six removes
the group. The [logical plan](Cohesive/Relations/Plan.lean) has type
`Catalog.Plan sources DemandFilter result`, with the result shape inferred
from the projection. Use `from r in Reservation` for an exact catalog source
and `from r of activeLines` for a derived table with the same parameters.
Every scan inherits the invocation partition. A request field cannot override it.

### Correlation and cardinality

The correlated formulation uses one outer row per active key. It passes that
row's fields to a reusable global aggregate. In the same file, try the following.

```lean
def totalsForKeys := relation sources fun p : DemandFilter => {
  from k of demandKeys
  with totals := scalar skuTotals { sku := k.sku, orderId := k.orderId }
  select { orderId := k.orderId, sku := k.sku, units := k.totals.units }
}

#eval runQuery totalsForKeys rows "west" { orderId := "A", minimum := 0 }
```

Both `runQuery` and `with` resolve arguments by name and type. Lean normalizes
them into the parameter shape's order. Missing, extra or duplicate names fail
during elaboration. The child receives only those arguments and the same
snapshot and partition. A child whose arguments use only parameters or
literals is uncorrelated. Each `with` adds a fresh field to the outer row.

| Binding | Observation |
| --- | --- |
| `scalar` | One record. Zero or multiple rows fail with the binding name and actual count. |
| `collect` | An ordered collection including duplicates. An empty collection keeps its parent. |
| `exists` | A Boolean indicating whether the child returned at least one row. |

See `orderDemand` for an order with nested groups. The reference evaluator
runs the child for each outer row and propagates child errors even for
`exists`. A future rewrite must preserve those errors.

### Join grouped demand to stock

The [fulfillment queries](Examples/Demand.lean) use the same left join for a
derived input. Grouping first keeps a SKU's demand independent of the number
of matching inventory rows. Run this example after `lake build Examples.Demand`.

```lean
import Examples.Demand
open Cohesive Fulfillment
open scoped Cohesive.RelationSyntax

def coverage := relation sources fun p : DemandFilter => {
  from d of activeDemand
  leftJoin i in InventoryItem on d.sku == i.sku
  select { sku := d.sku, units := d.units }
  optional stock { available := i.available, covered := d.units <= i.available }
}

def sampleRows : sources.Snapshot := ⟨([
  ("r1", "west", "A", "X", 2, false, ()),
  ("r2", "west", "A", "X", 3, false, ()),
  ("r3", "west", "A", "Y", 1, false, ())],
  [("X", "west", 0, ()), ("Y", "east", 12, ())], [], ())⟩

#eval (runQuery coverage sampleRows "west" { orderId := "A", minimum := 0 }).map
  (fun lines => lines.map fun line => (encode coverage.resultShape line).compress)
```

X has five units of demand and a present stock record with zero available.
Y has one unit of demand and `"stock": null` because its inventory is in
another partition. The field name is required in JSON even when the value is
absent. A later projection can carry `line.stock` as a whole. Compute fields
such as `covered` inside the optional projection, where both rows exist.
Lean rejects an unconditional read of `line.stock.available`.

Both sides accept an entity with `in` or a plan with `of`. They share the
catalog, snapshot, parameter shape and partition. Use `where` or an input
plan for parameter-dependent filters. The `on` predicate sees both row
aliases. The evaluator runs the left input once, then the right once, even
when the left returns no rows. An error from either input fails the query.
The nested loop visits left rows in order and emits one result per matching
right occurrence, or one result with `none` if there are no matches.

`orderCoverage` collects the joined rows for each order. The
[tests](Examples/Proofs/Demand.lean) also consume a joined plan in another
group, distinguish empty orders from missing orders and verify JSON round trips.
The portable query interpreter preserves the optional projection. Transition
and workflow input schemas still exclude optional records.

### Aggregate semantics

The reference evaluator preserves duplicates and emits groups in first-key
order. Keys use scalar equality. A grouped empty input yields no rows. Omit
`groupBy` for one global group even on empty input. Only keys and measures
are visible in `aggregate`. A measure-local filter such as
`sum(r.quantity) where r.released == false` keeps the other measures intact.

| Measure | Empty input |
| --- | --- |
| `count()`, `countDistinct(r.sku)`, `sum(r.quantity)` | Zero |
| `any(r.released)`, `all(r.released)` | False and true respectively |
| `min(r.quantity)`, `max(r.quantity)`, `avgFloor(r.quantity)` | An error naming the field |

Integer measures use exact intermediate arithmetic. `avgFloor` divides the
exact sum by the count and rounds toward negative infinity. Results are
checked against signed 64-bit bounds before `having`, including for groups
that would be discarded. Any failure rejects the entire result.

The Lean reference evaluator materializes rows and can take quadratic time
for grouping and distinct counts. Run `lake build Examples.Proofs.Demand`
for the [conformance cases](Examples/Proofs/Demand.lean).

### Inspect a query before encoding

`CatalogQuery.lower` returns an `Except String IR.Query.Document`. Use
`Application.queryDefinitions` to inspect linked declarations in application
order, including their exact sources and the arguments crossing into each child.

```lean
import Examples.Shared.Queries

#eval Fulfillment.coverage.lower.map fun doc =>
  (doc.target.id, doc.definition.params.names, doc.definition.result.names,
   doc.definition.sources.map (·.id))
-- Except.ok ("fulfillment/order-coverage", ["orderId", "minimum"],
--   ["id", "lines"], ["example/reservation", "example/inventory", "example/order"])
```

The [reference plan](Cohesive/Relations/Plan.lean) proves each scan belongs
to the catalog and each path is visible in its scope. [Lowering](Cohesive/Portable/QueryLower.lean)
replaces snapshot slots with exact entity references and turns paths into
segments. It checks intermediate layouts even when the final projection hides
them. A field named `a.b` remains one segment. The [portable tree](Cohesive/Portable/QueryIR.lean)
retains the parameter and result shapes at every operator. The reference and
portable plans use the same reductions and child cardinality rules.

The [query wire layout](Cohesive/Portable/QueryWire.lean) drives both
Lean export and [Rust codec generation](design/Encoding.md#relational-query-projection).
Edit the Lean constructors to change operand order or tags. The
[query fixtures](Tests/QueryCodecs.lean) pair each exported model with
rows evaluated in Lean so Rust can check the result after a round trip.

For example, the `lines` child of `orderCoverage` receives the order ID from
the outer row and the minimum from the request. It groups reservations before
joining stock. The optional stock projection can use both rows. The required
fields can use only the left row. See the [executable checks](Examples/Proofs/PortableQuery.lean)
for how to match this tree, including the arguments and scan revisions.

The linker checks target revision and structural equality. Moving a reference
to another file preserves the link. Changing a child argument, a measure
filter or a cardinality rule under the same ID and revision breaks it, even
if the outer result shape is unchanged. The declared source location still
contributes to the artifact digest.

### Export a catalog query

[Queries](Examples/Queries.lean) is a standalone entry point. It imports the
same plan used by the Lean tests. Export the logical definition once and
provide arguments, partition and rows separately when executing it.

```lean
import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Demand

def main : IO Unit :=
  Fulfillment.orderCoverage.exportQuery "fulfillment/order-coverage" 1 location%
```

The [JSON projection](Cohesive/Portable/Query.lean) encodes the same typed
definition for standalone and embedded queries, including enums used only
in predicates. The supplied ID and positive revision identify the query.
The compiler driver hashes
the exact compact model and checks it with the Rust loader before publishing.
See [run a catalog query](../rust/README.md#run-a-catalog-query) for the
complete request, response and supported numeric limits.

Run `python3 Tests/Queries.py` from this directory with both binaries on
PATH. The [Lean oracle](Tests/Queries.lean) evaluates each typed plan over
its fixtures and emits the artifact model separately from requests and
expected observations. The [comparison](Tests/Queries.py) feeds only
requests to the standalone Rust binary with an empty PATH. It compares
ordered JSON results and structured errors, including cancellation of a
temporary out-of-range sum, negative floor division, filtered measures,
cardinality failures and missing join partners.

### Inspect physical placement

[ActiveDemand](Examples/ActiveDemand.lean) exports the grouped example above.
Compare [PostgreSQL and SQLite plans](../rust/AGGREGATES.md) for the same
artifact, including how each engine preserves exact sums and floor averages.
[Queries](Examples/Queries.lean) exports the complete order coverage query.
Both SQL profiles can group demand, join inventory and collect each order’s
lines in one statement. The [live query walkthrough](../rust/DATABASES.md)
runs that artifact from the SDK against a temporary SQLite file and
describes how to bind the PostgreSQL deployment.
[OrderQueries](Examples/OrderQueries.lean) registers two of these plans on
an application. Use `.query` to expose a read-only HTTP POST and
`require exists demand { orderId := request.orderId, minimum := request.minimum }`
to test the same query in a workflow. To use its fields, bind the result
with `fetch`. Lean infers the row shape from the declaration.

```lean
def review : Workflow DemandFilter Review :=
  workflow "fulfillment/review" 1 fun request => do
    let lines ← fetch demand { orderId := request.orderId, minimum := request.minimum }
    let line ← require one lines else
      | .empty => return .absent
      | .many => return .multiple
    require line.units <= 4 else .bulk
    return .standard
```

When both outcomes coincide, use `let line ← require one lines else .conflict`.
Use `else abort .conflict` to roll back either mismatch in an atomic attempt.
An explicit match must handle both cases exactly once. Only the success path
can refer to `line`. A handler can run a local terminal program using the
original request, for example

```lean
let line ← require one rows else
  | .empty => abort .missing
  | .many => do
    require exists summary(input.orderId) else abort .missing
    abort .conflict
```

Cardinality checks inspect the captured rows once. Adapter faults still
propagate independently. The two-return form keeps the existing `one`
encoding. Executable arms require the `cardinality-handlers` capability
and use `matchOne`. See the [rollback test](Examples/Proofs/Remainder.lean).

| Workflow statement | Effect |
| --- | --- |
| `require nonempty lines else .empty` | Return `.empty` for zero rows. Continue for any positive count. |
| `for line in lines do` | Run the body sequentially in result order, including duplicates. Skip it for zero rows. |
| `parallel for line in lines limit 4 do` | Admit up to four independent rows together. Continue after all batches succeed. |
| `parallel for line in lines partition by line.sku limit 4 do` | Run up to four distinct SKUs together. Process every occurrence of each SKU in result order. |
| `let line ← require one lines else .conflict` | Bind exactly one row for the rest of the block. Otherwise return `.conflict`. |
| `require line.units <= request.capacity else .oversized` | Return `.oversized` from the workflow if the predicate is false, even inside a loop. |

The [picking walkthrough](../rust/DATABASES.md#use-query-rows-in-a-workflow)
checks nonemptiness once and traverses the same result twice. The first
pass checks capacity for all groups. The second assigns independent SKUs.

```lean
parallel for line in lines limit 4 do
  require call assign(line.sku) {
    orderId := request.orderId, units := line.units
  } else .unavailable
```

`parallel all` joins named branches. `parallel for` takes its work from a
fetched result. The positive literal after `limit` bounds the number of
iterations admitted together. The query budget bounds the total result.
Both loops skip empty results. Use `require nonempty` to reject them.

Use [keyed iteration](../rust/DATABASES.md#pack-repeated-skus-in-order)
when repeated rows need to update the same entity. The selector must
be a direct text field on the loop row. With keys X, X, Y and limit two,
the first X runs alongside Y. The second X waits for the next batch.
Keys compare exactly, including case. Empty and ASCII-whitespace-only
keys fail before dispatch. A key applies only within this pass and leaves
the application's storage partition unchanged.

- Before starting the pass, check all potential keys and command payloads.
  Unkeyed parallel rows must be independent across positions. Keyed rows
  must be independent across distinct keys. Shared reads are allowed.
  A write that violates independence rejects the whole pass before its
  first command, even at limit one.
- Each row runs its statements in order. Unkeyed batches use consecutive
  positions. Keyed batches scan pending rows in order, skipping keys
  already admitted to that batch. After any rejection, finish the batch
  and skip all later batches. Successful writes stay committed.
- Within the batch, adapter faults take precedence over business outcomes.
  The earliest position wins within each category. Lean runs each batch in
  position order. Rust can overlap independent rows.

To recover the pass after a restart, the
[durable packing example](Examples/DurablePacking.lean) reuses the same
workflow body with `recovery := .continueAttempt` and declares
`repository := .durableAtomicEntity` on the application. The
[local journal](../rust/DURABLE.md) freezes the ordered bag once and
supports inline batches or one child workflow per row. For a child, use
`require child packReservation { ... } returns .packed else .unavailable`
as the sole statement of a partitioned loop. Register both workflows with
`.continueAttempt`. Lean checks the input projection, return case and exact
registered child definition. The [child walkthrough](../rust/DURABLE.md#execute-a-child-per-reservation)
shows how a sibling can finish and survive a restart before the batch joins.

Inside the child, use `checkpoint` to commit an activation, `sleepUntil`
with an integer input field, or `await scanned until item.dueAt retainMs
86400000 else fail .expired`. The script derives the continuation labels.
See [confirmReservation](Examples/Shared/DurablePacking.lean) and the
[restart driver](../rust/DURABLE.md#suspend-a-child-until-a-scan).
`IR.Process.Effect.resumeWait` selects a continuation from an explicit
observation in Lean. The same observation type drives the
[generated journal codecs](design/Encoding.md#durable-journals-and-replay).
For example, `.activate` is encoded as `"continue"`. Rust checks retries
against accepted observations in the replay tail or their sealed receipts.
In low-level Lean code, `.activate` is a pattern alias for the `continue`
constructor. Use positional time arguments such as `.clock 10` or
`.delivered scanned 20` when constructing observations.
[Journal compaction](../rust/DURABLE.md#compact-the-application-journal)
is a host operation. It preserves active waits and requires no workflow change.

`Workflow.run` remains a finite
reference interpreter. Its optional `onKeyedBatch` callback reports each
drained batch's binding and original positions for differential testing.

Each iteration has its own typed row. Use its direct scalar fields
alongside the original request for predicates, keys and arguments.
A loop variable is scoped to its body. A singleton variable is scoped
to the rest of the workflow block. Neither scope supports another
`fetch`, nested traversal or suspension. Lean still handles loops over
ordinary authoring-time collections.

For reference execution, supply `Workflow.run` with a `Workflow.Reader`
after the point-read and transition callback. Both `require exists` and
`fetch` use this reader. It receives the typed query, trusted partition
and parameters and returns a list of typed records. Omitting it raises an
error on a catalog read. See the [in-memory oracle](Tests/OrderQueries.lean).

[ReservationAvailability](Examples/ReservationAvailability.lean) exports
the existing reference-based join. Run `cohesive-runtime explain` with the
[same artifact and different deployments](../rust/PLACEMENT.md) to see
which operations run in the database, where rows move, and which guarantees
rule out a split. The [placement tests](Tests/Placement.py) check policy,
scope, budgets and the full ordered result against Lean.

## DTO mappings and enrichments

A [mapping](Cohesive/Relations/Mapping.lean) is a typed projection with only a source
binding. An [enrichment](Cohesive/Relations/Enrichment.lean) adds a second typed snapshot
and checks how many rows match each source occurrence. This example looks up
a carrier, constructs a nested DTO, then flattens it into a label.

```lean
import Cohesive
open Cohesive
open scoped Cohesive.RelationSyntax

abbrev Driver := shape { Id : integer, CarrierId : integer }
abbrev Carrier := shape { Id : integer, Name : text }
abbrev Details := shape { Id : integer, Company : object Carrier }
abbrev Label := shape { DriverId : integer, CarrierName : text }

def withCarrier : Enrichment Driver Carrier Details := enrichment {
  on source.CarrierId == lookup.Id
  expect exactlyOne
  select {
    Id := source.Id,
    Company := { Id := lookup.Id, Name := lookup.Name }
  }
}

def label : Mapping Details Label := mapping {
  DriverId := source.Id,
  CarrierName := source.Company.Name
}

def optionalLabel : Enrichment Driver Carrier Label := enrichment {
  on source.CarrierId == lookup.Id
  expect atMostOne
  select { DriverId := source.Id, CarrierName := lookup.Name }
  otherwise { DriverId := source.Id, CarrierName := "unassigned" }
}

example : (withCarrier.compose label).applyAll [(10, "Acme", ())] [(7, 10, ())] =
    .ok [(7, "Acme", ())] := rfl
example : optionalLabel.applyAll [] [(7, 10, ())] =
    .ok [(7, "unassigned", ())] := rfl
```

Use `m.apply x` for one record and `m.over q` to project a query.
`f.compose g` applies `f` first. It substitutes projected expressions into
`g`, so the resulting IR can run without a separate intermediate query.
This transformation can duplicate an expression used by multiple fields.
The proofs establish equal results, with no performance claim.

`e.applyAll lookupRows sourceRows` checks each source in order. Missing
required matches and ambiguous matches produce an error with the first
failing source index (zero-based). Duplicate lookup occurrences count
separately even when identical. An optional fallback can read only the source.
The reference evaluator scans the lookup list per source row. Callers supply
the snapshots. No remote fetches are implicit.

| Theorem | Guarantee |
| --- | --- |
| `Mapping.identity_apply`, `left_identity`, `right_identity`, `associative` | Identity and associativity hold on evaluated rows. |
| `Project.fuse_eval`, `Mapping.compose_apply` | Substitution agrees with sequential evaluation. |
| `Mapping.fusion`, `Mapping.cardinality` | Fused query results agree in order and multiplicity. Each input occurrence yields one output. |
| `Enrichment.total_iff`, `Enrichment.cardinality` | A batch succeeds exactly when every lookup meets its contract. A successful batch preserves length. |
| `Enrichment.fusion` | Fusing the output mapping preserves results and indexed failures, including the fallback path. |

These guarantees concern lists. Distinct inputs may produce equal DTOs.
Datalog deduplication can therefore reduce set cardinality. Enrichment stays
outside positive recursive queries because adding a lookup row can replace
a fallback or make an existing match ambiguous.
See [examples and negative tests](Examples/Proofs/Mapping.lean).

## Collection-valued enrichments

Use `collection ItemShape` for an ordered list of records and `expect many`
for zero or more matching lookup occurrences. The outer projection reads the
source. The collected projection can also read each matching lookup row.

```lean
import Cohesive
open Cohesive
open scoped Cohesive.RelationSyntax

abbrev Driver := shape { Id : integer }
abbrev Run := shape { DriverId : integer, Code : text }
abbrev RunDto := shape { Code : text }
abbrev Schedule := shape { DriverId : integer, Runs : collection RunDto }

def schedules : CollectionEnrichment Driver Run Schedule := enrichment {
  on source.Id == lookup.DriverId
  expect many
  select {
    DriverId := source.Id,
    Runs := collect { Code := lookup.Code }
  }
}

def runs : List (Record Run) :=
  [(7, "Z", ()), (3, "X", ()), (7, "A", ()), (7, "Z", ())]

example : schedules.applyAll runs [(7, ()), (9, ())] =
  [(7, [("Z", ()), ("A", ()), ("Z", ())], ()), (9, [], ())] := rfl
```

The single-relation [enrichment IR](Cohesive/Relations/Enrichment.lean) requires a proof that the
destination field exposes the projected list unchanged. The macro supplies
that proof for one top-level `collect` field per enrichment. Other output
fields can include nested objects and existing collections.

* `cardinality` and `source_order` preserve the number and positions of
  source occurrences, including repeated sources and sources without matches.
* `match_cardinality` and `match_order` prove the length and indexed contents
  of the actual DTO field. Matches retain lookup order and duplicates.
* `append` permits concatenating results from ordered lookup chunks.
  `sublist` shows that inserting lookup rows preserves the relative order
  of previously collected elements.

The reference evaluator scans the supplied lookup list once per source.
Ordering is relative to that input. A storage adapter must supply deterministic
order when callers need reproducible results. JSON uses arrays and reports
zero-based indices on element errors. Scalar SMT predicates cannot inspect
collection contents, so the solver uses an empty list as a representative
during replay. The activation/v1 importer remains limited to flat scalars.

## Mixed lookups from multiple relations

A [MultiEnrichment](Cohesive/Relations/MultiEnrichment.lean) binds a source row and a
catalog of ordered snapshots. Each top-level lookup names one relation.
This example requires a company, supplies a fallback zone for a missing
permit, and collects every matching trip.

```lean
import Cohesive
open Cohesive
open scoped Cohesive.RelationSyntax

abbrev Driver := shape { Id : integer, CarrierId : integer }
abbrev Carrier := shape { Id : integer, Name : text }
abbrev Trip := shape { DriverId : integer, Code : text }
abbrev Permit := shape { Owner : integer, Zone : integer }
abbrev Catalog := shape {
  Companies : collection Carrier, Permits : collection Permit, Trips : collection Trip
}
abbrev TripDto := shape { Code : text }
abbrev Profile := shape {
  Id : integer, Company : object Carrier, Zone : integer, Runs : collection TripDto
}

def profiles : MultiEnrichment Driver Catalog Profile := enrichment {
  select {
    Id := source.Id,
    Company := lookup from Companies on source.CarrierId == lookup.Id
      expect exactlyOne select { Id := lookup.Id, Name := lookup.Name },
    Zone := lookup from Permits on source.Id == lookup.Owner
      expect atMostOne select lookup.Zone otherwise -1,
    Runs := lookup from Trips on source.Id == lookup.DriverId
      expect many select { Code := lookup.Code }
  }
}

def snapshots : Record Catalog :=
  ([(10, "Acme", ())], [], [(7, "Z", ()), (7, "A", ()), (7, "Z", ())], ())

example : profiles.apply snapshots (7, 10, ()) =
  .ok (7, (10, "Acme", ()), -1, [("Z", ()), ("A", ()), ("Z", ())], ()) := rfl

example : profiles.applyAll snapshots [(7, 10, ()), (9, 20, ())] =
  .error (1, "Company", .missing) := rfl
```

| Mode | No matches | One match | Multiple matches |
| --- | --- | --- | --- |
| `exactlyOne` | Missing error | Selected value | Ambiguous error |
| `atMostOne` | Explicit source-only fallback | Selected value | Ambiguous error |
| `many` | Empty list | Singleton | All occurrences in lookup order |

Both single-valued modes accept scalar and object projections. The example
chooses `-1` as its fallback. The caller supplies that policy. Identical
duplicates count separately. The earlier `collect from Trips on … select …`
syntax is equivalent to `lookup from Trips on … expect many select …`.

**API change.** Catalog `apply` and `applyAll` now return `Except` even for
collection-only definitions. Match `.ok` for a complete result. An error
identifies the first failing DTO field in declaration order and its reason.
For a batch it also includes the first failing source index, starting at zero.
No partial batch is returned. Single-relation APIs are unchanged.

* `success_iff`, `total_iff` and `single_cardinality` connect success to
  the lookup cardinality constraints for every source occurrence.
* `cardinality` and `source_order` preserve every source position on success.
  `match_cardinality`, `match_order` and `sublist` preserve collection lengths
  relative to matching rows, duplicate occurrences and their relative order.
* `field_independent` preserves the selected field's value or error when its
  own input stays fixed. Another field may still fail. `independent` and
  `batch_independent` compare the actual fields of two successful results,
  including nested paths.

The [fleet examples](Examples/Proofs/Mapping.lean) include a proof of totality
for collection-only profiles, negative binding tests and failure precedence.
The reference interpreter scans each lookup snapshot per source. Snapshot acquisition, ordering
and cross-relation consistency remain the caller's responsibility.

## Indexed and batched enrichment execution

Prepare a plan once per immutable snapshot and reuse it for individual rows
or multiple batches. The [fleet example](Examples/Proofs/Mapping.lean) has
a required carrier, an optional permit and a collection of trips.

```lean
import Cohesive
import Examples
open Cohesive Cohesive.Examples.Fleet

def catalog : Record Directory :=
  ([acme], [(7, 6, ())], [(7, "Z", ()), (7, "A", ()), (7, "Z", ())], ())
def plan := badges.prepare catalog

#eval plan.access
#eval plan.run ada
#eval plan.runBatched [ada, ada, maxDriver] 2

example (xs : List (Record Driver)) (n : Nat) (positive : 0 < n) :
    plan.runBatched xs n positive = badges.applyAll catalog xs :=
  badges.indexed_exact catalog xs n positive
```

The second batch reports a missing company at source index 2. The index
counts from the start of the whole input. A failure discards partial output.
Use `runBatched` for checked single and multi-relation enrichments and
`mapBatched` for total collection enrichments. A batch size must be positive.

[Preparation](Cohesive/Relations/Indexed.lean) recognizes equality between a source
path and a lookup path in either order, including nested paths. Each eligible
lookup builds a hash index over Boolean, integer or text keys. Buckets retain
all occurrences in snapshot order. The executor projects each match against
the current source even when several sources share a key. Other predicates
use the reference scan. The `access` list reports these choices in lookup
declaration order, omitting source-only fields.

[Batch execution](Cohesive/Relations/Batched.lean) splits the source into consecutive
chunks. It keeps the indexes and accumulated output in memory. The batch size
bounds the number of source rows processed together.
Each indexed lookup owns its buckets, including when two fields use the same
key. Prepare a new plan when the snapshot changes. All reads are local.

* `Prepared.correct` proves per-row equality with the reference interpreter.
* `Enrichment.batch_append` proves that a boundary preserves output order,
  global offsets and the first error.
* `indexed_exact` for each enrichment type proves equality of the entire
  result at every positive chunk size, including nested lists and defaults.
* `MultiEnrichment.indexed_order` and `indexed_failure` specialize that
  result to batch length, source positions and exact failure diagnostics.

## Parallel enrichments and batches

The same declaration supports two independent choices. Using the catalog above,

```lean
def concurrent := badges.prepareParallel catalog 3
#eval concurrent.run ada
#eval concurrent.runParallel [ada, ada, maxDriver] 2 4

example (xs : List (Record Driver)) :
    concurrent.runParallel xs 2 4 = badges.applyAll catalog xs :=
  badges.parallel_applyAll catalog xs 3 2 4 (by decide) (by decide) (by decide)
```

Here up to three lookup branches per row share the immutable indexes.
Source-only fields stay inline. The executor splits consecutive two-row
batches across up to four branches, with a shorter final batch if needed.
These limits multiply when nested. They bound logical parallelism, while
Lean's task scheduler chooses the physical threads. Use ordinary `prepare`
for batch parallelism alone, or `runBatched` on a parallel plan for field
parallelism alone. For total collection plans use `mapParallel`.

[Parallel execution](Cohesive/Relations/Parallel.lean) joins by input position.
Success keeps every source and nested match in order, including duplicates.
Failure returns only the earliest zero-based row, then the first failing
field in declaration order and its reason. Later branches may finish
speculatively even on failure. Forking and joining lists costs time and
memory, so small lookups may be cheaper sequentially.

`parallel_applyAll` for each enrichment kind proves exact equality for all
positive limits. `MultiEnrichment.parallel_order` and `parallel_failure`
expose the position and diagnostic guarantees. The proofs use Lean's pure
`Task.spawn` and `Task.get` semantics. They cover returned values on a fixed
snapshot and make no guarantees about scheduling, runtime faults or external I/O.

## Recursive Datalog

A [Datalog program](Cohesive/Relations/Datalog.lean) derives one typed relation from an
immutable snapshot. A seed contributes a closed query. Each rule uses the
same projection and join syntax as a relation. In a rule, `.scan` reads input
rows and `.facts` reads the previous round's derived rows. This program
finds all nonempty paths, including paths around cycles.

```lean
import Cohesive
open Cohesive
open scoped Cohesive.RelationSyntax

abbrev Edge := shape { src : integer, dst : integer }
def edges : Query Edge Edge := relation { scan }

def reachable : Datalog Edge Edge := datalog {
  seed edges;
  rule {
    from .facts join .scan on left.dst == right.src
    select { src := left.src, dst := right.dst }
  }
}

def graph : List (Record Edge) := [(1, 2, ()), (2, 3, ()), (3, 4, ())]
#eval reachable.stage graph 2
#eval match reachable.saturate graph 4 with
  | .complete xs _ => some xs
  | .limited _ _ => none
```

The first round derives the edges, the second adds two-hop paths, and the
third adds 1 → 4. The fourth confirms closure. The reference evaluator
recomputes the rules each round and removes duplicates across all rule
outputs. Only membership matters. Ordinary nonrecursive queries still
preserve order and duplicates. Multiple rules and multiple recursive
occurrences per rule are supported. Use `(.closed q)` inside a rule to
reuse a named nonrecursive query. The recursive binding is unavailable
in a closed query.

**Completion matters for absence.** A `.complete` result carries a proof
that membership is equivalent to the least fixed point. A `.limited` result
certifies each returned fact, but a missing fact may appear later. Even a
finite input can yield infinitely many facts through integer addition.
Process absence tests still take closed queries. The language currently
excludes mutual recursion across distinct predicates and relational negation.

| Lean theorem | Guarantee |
| --- | --- |
| `Query.monotoneWith`, `Datalog.step_monotone` | More input or recursive facts preserve prior consequences. |
| `Datalog.fixed`, `Datalog.least` | Applying the rules to the least model gives the same facts. Every model contains them. |
| `Datalog.advance_exact`, `Datalog.finite_derivation` | The executable step implements the logical operator. The union of finite rounds equals the least model. |
| `Datalog.terminates` | A finite model containing all rule consequences guarantees a sufficient round budget exists. |
| `Datalog.monotone`, `Datalog.compatible` | Input extensions preserve derived membership and give compatible set observations. |

[Reachability proofs and tests](Examples/Proofs/Datalog.lean) establish
equivalence with graph walks and termination for arbitrary finite edge lists.
They also exercise recursive self-joins, cycles, duplicates and budget exhaustion.

## Run the C# → Lean → C# pilot

This separate pilot starts with C# builders and their derived canonical IR.
It does not participate in the Lean-to-Rust application build.

From this directory with .NET 10 and the pinned Lean toolchain, run

```sh
lake build
dotnet build Bridge -m:1
dotnet Bridge/bin/Debug/net10.0/Bridge.dll
```

[Bridge/Program.cs](Bridge/Program.cs) builds a Driver reactivation transition
using the repository projects. The C# host compiles and validates the document,
then sends the definition payload, exact reference, policy field names and sample
states to the local Lean executable through standard input. The response echoes
the reference and policy for correlation. Lean trusts the host for their affinity
and does not recompute the fingerprint or validate an untrusted wire envelope.

[Import.lean](Cohesive/Bridge/Import.lean) resolves the type table into a shape and
typed direct paths. The activation/v1 profile accepts required single Bool and
Int32 fields, an unused Boolean command, Boolean results, ordered guards on a
flag or integer equality with zero, constant Boolean rejections, and one Boolean
constant Set followed by a constant Applied return. Embedded invariants,
nested paths, arithmetic, command reads and other effects are outside this
profile. The host supplies typed samples. Lean interprets Int32 as Int for
equality with zero only. No bounded arithmetic is performed.

[Wp.lean](Cohesive/Transitions/Wp.lean) proves an exact predicate transformer for all
current Body constructors. The [activation policy](Cohesive/Bridge/Activation.lean) requires the count
to be zero whenever the designated flag is true after execution. Setting the
flag to true derives `countEqualsZero`. Clearing it derives `true`.
`Imported.applied_iff` proves necessity and sufficiency on admitted states
of the elaborated transition, independently of the sample catalog.

The C# fixture translates the returned condition into a typed builder predicate
and compiles a separate revision. Replacing the original guard is intentional
in this experiment. It can admit previously rejected requests, so an application
that must retain additional business restrictions should conjoin its policy.
The fixture compares decisions, outcomes, candidate states and safety values
on 24 inputs per revision, including Int32 extrema. It distinguishes NoChange
from Applied, checks a known violation and rejects five unsupported inputs.
The original admits five unsafe samples from valid states. The repaired and
deactivation revisions admit none in the catalog.

The proof concerns typed Lean semantics. The parser, protocol, mapping back
to C# and runtime comparisons are tested boundaries. This tool neither proves
the C# interpreter correct nor establishes what a storage provider committed.

## Symbolic weakest preconditions and SMT

[Symbolic.lean](Cohesive/Transitions/Symbolic.lean) generates an ordinary typed expression
for any Lean transition body and Boolean postcondition over entity and command.
Ordered writes build a candidate record. Branches and assignment expressions
read the original bindings. Only the postcondition reads the final candidate.
Emit and Return leave the candidate unchanged. Use the propositional
`Body.wp` for conditions on the event list or return value.

`Body.symbolicWp_exact` proves equivalence to that propositional WP for
state predicates. `Transition.violation_exact` proves that the generated
query holds exactly when the input satisfies the domain and invariant, the
guards admit the command, and the result violates the invariant with that
same command. This is a one-step inductiveness check. A witness may be
unreachable from a particular initial state.

With an optional `z3` executable on PATH (tested with 4.13.4), run

```sh
lake env lean --run Tests/SMT.lean
bash Tests/Bridge.sh
dotnet Bridge/bin/Debug/net10.0/Bridge.dll --smt
```

For example, increasing a nonpositive attempt can cross a chosen cap.

```lean
import Cohesive
import Examples
open Cohesive Cohesive.Examples

def capped : Expr Run Start flag := .le (.left attempt) (.lit (-1))
#eval SMT.script (startRun.violation capped)
#eval show IO Unit from do
  match ← SMT.check startRun capped with
  | .counterexample x cmd y =>
    IO.println s!"{attempt.read x} with expected attempt {cmd.1} becomes {attempt.read y}"
  | .unsat => IO.println "Z3 reported unsat"
  | .unknown => IO.println "inconclusive"
```

[SMT.lean](Cohesive/Verification/SMT.lean) flattens nested records into positional
variables and emits quantifier-free linear integer arithmetic and Booleans.
Integers are mathematical. Text has equality only, so distinct literals get
distinct integer IDs and other model IDs decode to fresh strings. Each solver
query has a five-second timeout. A satisfiable result triggers a model request
in the same Z3 session and independent replay through `Transition.decide`. Solver errors, malformed
models and failed replay raise errors. Unknown remains inconclusive. The Lean
proofs cover predicate generation. SMT translation and Z3 are trusted for
unsatisfiability.

The bridge bounds **input** integers to Int32. This suffices for activation/v1
because integer fields are read only and the importer rejects arithmetic.
Lean `.add` uses unbounded integers. An unsat result for a Lean body with
addition gives no guarantee about C# wraparound or checked exceptions.
Importing such bodies would require explicit overflow semantics.

The C# offline runner projects the full candidate for sample comparisons and
witness replay. The unused command is fixed to true. The build copies the Lean
executable beside the bridge, so rebuild the bridge after changing Lean.
`Tests/Bridge.sh` checks both modes outside the repository, solver launch counts,
missing or failed Z3, malformed replies and inconclusive results.
`Imported.specialization` proves the compact host condition agrees with the
general symbolic WP. The activation/v1 import restrictions still apply.

## Hierarchical records

[Shape syntax](Cohesive/Syntax/Shape.lean) expands to ordinary schema values.
[The nested examples](Examples/Proofs/Nested.lean) exercise path composition,
relation projection, nested command reads, leaf writes and object emissions.

```lean
import Cohesive
open Cohesive

def Location := shape { city : text, zip : text }
def Person := shape { id : integer, home : object Location }
def home : Path Person (object Location) := .next .here
def city : Path Location text := .here
def person : Record Person := (7, ("Seattle", "98101", ()), ())

#eval (home.down city).read person
#eval (encode Person person).compress
#check decode_encode
```

[JSON codecs](Cohesive/Model/Json.lean) encode and decode records given a schema.
All fields are required. Unknown properties are ignored, and a missing field,
wrong scalar type or non-object at an object boundary returns an error.
Errors include the nested field names. The macro checks local duplicates.
For programmatically constructed shapes, establish `Shape.WellFormed` before
relying on lossless encoding. Duplicate sibling names can overwrite each other.

The theorem `decode_encode s r wf` proves that decoding the encoded JSON
value returns the original record for every recursively well-formed shape.
The proof shows that lookup in the entire object agrees with lookup in each
remaining tail on its own keys. Unique sibling names ensure earlier insertions
preserve this agreement. The theorem covers neither text printing and parsing
nor canonical C# serialization, schema exchange or fingerprint compatibility.
Text round trips are exercised by executable examples.

## Reading the model

* [Core](Cohesive/Model/Core.lean) represents a row by a nested product. A field
  is a positional path into one exact schema. Contract and membership errors
  are type errors. A future importer must resolve unique names and revisions
  before constructing paths. Arithmetic uses mathematical integers. The
  [portable checks](Cohesive/Portable/Arithmetic.lean) establish the required
  range for signed 64-bit transition execution.
* [Transition](Cohesive/Transitions/Transition.lean) evaluates ordered guards, returning
  the first rejection. The admission theorem characterizes success. Each
  branch contains a complete body, so finite evaluation always produces a
  return. Set writes update a candidate while expressions read the original
  snapshot. Emit accumulates ordered payloads from the declared contracts.
  A successful decision describes candidate state and intents, without I/O.
* [Relation](Cohesive/Relations/Relation.lean) evaluates scan, filter/project and inner
  join over a single table, including self-joins. Execution retains duplicates
  and traversal order. The monotonicity theorem observes only membership under
  insertions. It does not cover replacement, anti-join or exact counts.
* [Process](Cohesive/Processes/Process.lean) interprets a finite tree of existence tests,
  transition invocations and returns. A nested invocation passes the process
  input through, dispatches on success or rejection, and carries state and
  ordered emissions forward. The result payload of the nested invocation is
  discarded. The model excludes suspension, parallel branches, recovery,
  external effects and storage failures.
* [Projection](Cohesive/Processes/Projection.lean) gives an input-enabled automaton
  and a service interpretation. It buffers arrivals, chooses any occurrence
  and executes one whole process per reply. The immutable relation snapshot
  and initial entity are fixed for the service. Only correlated outcomes are
  observable. Operation IDs label occurrences and do not implement retry
  deduplication. This particular scheduling and serialization policy is an
  assumption of the example.
* [Analysis](Cohesive/Verification/Analysis.lean) separates pairwise compatibility of
  observed rows from confluence of finite families of concrete endpoints.
  See [Complete CALM §6.5](https://arxiv.org/pdf/2602.09435v6).
  The model proves the ordered prefix criterion and that confluence implies
  pairwise consistency. It does not formalize the full distributed theorem,
  liveness, or synthesis of a coordination protocol.

## What the example establishes

The transition follows [RunControlFixture](../src/Cohesive.ExecutionKernel.TestFixtures/Storage/RunControlFixture.cs)
on four fields. The example process adds a policy query for run/1 and
explicit denial and rejection outcomes. It has no rescheduling operation.

With the fixed policy snapshot, both requests for attempt zero are eligible.
For the same two arrivals, either can receive the first successful reply.
The induction in `single_winner` covers arbitrary finite executions, including
wrong attempts and further arrivals. Once a request succeeds the entity stays
running and every subsequent invocation rejects. Thus even observing just the
set of successful IDs gives incompatible rows. The deployment must preserve
exclusive acceptance if these outcomes are exposed. The proof does not select
a storage primitive or establish a minimum communication cost.

In contrast, `Query.compatible` uses evaluation at the common input extension
as the witness for all positive queries. A process branching on absence can
lose this property even when its underlying query satisfies it.
