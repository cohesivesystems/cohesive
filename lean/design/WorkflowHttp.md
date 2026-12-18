# Workflow admission, polling and assurance for fulfillment

**Workflow HTTP for [#700](https://github.com/cohesivesystems/cohesive/issues/700)** — declare
workflow admission and result lookup together in Lean. Give the result route
one typed identity. Derive the server matcher, receipt link and client poll
method from it. Keep the admission lifetime explicit.

The [independent Lean service](https://github.com/cohesivesystems/cohesive-evals/blob/c27d3b54f824f5a15e6bed140601078126bd8215/cross-layer/order-fulfillment/probes/lean-service/README.md)
runs its web handlers and transactions in Lean. Cohesive needs the same
declaration to support a Lean reference interpreter, Rust execution, generated
clients, placement and inspection. Keep [the linked application](../Cohesive/Portable/ApplicationIR.lean)
as the portable contract. A Lean function can elaborate to that contract.
An arbitrary closure cannot travel in the artifact.

## What the experiment establishes

At [the reviewed SDK revision](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/TRUST.md), the probe
matched **52 HTTP observations** from both saved C# baselines. Three seeded
sequences of 60 commands matched the independent model and persisted
inventory and reservations on PostgreSQL. The host admitted 1,000 distinct
identities, then rejected new work while retaining replay and conflict handling.
See the [runner](https://github.com/cohesivesystems/cohesive-evals/blob/c27d3b54f824f5a15e6bed140601078126bd8215/cross-layer/order-fulfillment/probes/lean-service/verify.py) and [recorded results](https://github.com/cohesivesystems/cohesive-evals/blob/c27d3b54f824f5a15e6bed140601078126bd8215/cross-layer/order-fulfillment/probes/lean-service/evidence/report.json).

Two failures explain why the distinction between application and realization matters.

- The default router returned text for an unmatched `POST /seed`. The
  shared client expects an empty 404. A handler's response type alone cannot
  specify what happens before dispatch.
- Rejecting the final reservation receipt rolled back the line insert. The
  earlier reserve and submit transactions survived. A replay after the constraint
  was removed returned the same failed operation. On a **domain rejection**,
  by contrast, the worker compensated the debit and recorded a release receipt.

This is a single-host G0 comparison. It gives no evidence of restart recovery,
equivalence on arbitrary wire inputs, relative speed or benchmark scores.
The recommendations below are design targets. The linked sources show what
already exists.

## 1. Derive routes, links and authority from the same operation

The SDK’s [typed routes](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/Lanes/Web/Http/Route.lean) print and match captures.
Its [read handlers](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/Lanes/Web/Http/Router/Endpoint.lean) exclude
database commands via `NoCmd`. They can still call a configured service. In the
[probe](https://github.com/cohesivesystems/cohesive-evals/blob/c27d3b54f824f5a15e6bed140601078126bd8215/cross-layer/order-fulfillment/probes/lean-service/Orders/Web.lean), both polling and admission inhabit the
same `QueueCall` family. The polling code uses only `poll`, but the type would
also allow `admit`. The HTTP method alone cannot establish authority. The SDK supports a
separate `writeGet` for cases such as sign-in callbacks.

Follow the [C# API](../../src/Cohesive.Api/README.md) and
[execution-control](../../src/Cohesive.Api.Execution/README.md) ownership split.
Derive each endpoint's permitted database operations, external requests and
disclosures from its reachable targets. Check principal and scope separately.
A POST query can have read authority. A polling binding must lack admission
authority even if both use one adapter.

**Check that** a renamed result route updates the receipt and generated TypeScript
client. Reject ambiguous routes, cross-workflow result bindings and a poll
that can enqueue work. Exercise empty misses, method errors, invalid captures
and authorization failures through the actual listener.

## 2. Give each database operation a reference meaning

The SDK’s [table operations](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/Lanes/Db/DbM.lean) connect typed row
semantics to a modeled SQL interpreter
([agreement theorem](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/Lanes/Db/DbMSound.lean)). The theorem's scope
ends before the physical driver. Cohesive already has a
[logical plan](../Cohesive/Portable/QueryIR.lean) and
[placement contracts](../Cohesive/Portable/PlacementWire.lean).
Preserve the relation as the source of truth for both views. Keep SQL, batch
sizes, isolation and provider capabilities in the plan and adapter.

**Check** the same snapshot through Lean, Rust memory, PostgreSQL and SQLite.
Compare ordered duplicates, missing rows and Unicode ordering. Verify whether
sorting ran in storage or locally. Require a declared snapshot strategy for
split reads. The 1,000-row limit and the 1,000,000-byte limit on each final
projection are distinct. A SQL row limit cannot discharge the latter.

### Composing projections for HTTP

C# [nested projections](../../src/Cohesive.Relations/Authoring/NestedProjection.cs)
lower constructor arguments and child bindings before execution. The
[PostgreSQL adapter](../../src/adapters/Cohesive.Adapters.Postgres/PostgresNestedProjection.cs)
binds the assembly once. The [API result](../../src/Cohesive.Api/ApiDefinition.cs)
can bind HTTP metadata separately. The
[conformance tests](../../src/Cohesive.Adapters.Aspire.Tests/NestedResultTests.cs)
compare fingerprints across authoring forms and check identity conflicts.

Lean [record projections](../Cohesive/Model/Navigation.lean) compose typed
selectors. They can return nullable scalars or lists, which the relational
`Projection` indexed by `Contract` cannot express directly. Lean checks
the row shape, removes the lexical binder and specializes label parameters.
The [linker](../Cohesive/Portable/Link.lean) checks final labels and combines
the selections with the endpoint's explicit limits. The portable view
policy, Rust slot resolution and TypeScript generator are unchanged.
The C# [collection read](../../src/Cohesive.Api.Execution/Services/ServiceCollectionRead.cs)
passes the same typed query to planning and execution. The [ASP.NET binding](../../src/adapters/Cohesive.Adapters.AspNet/Services/ServiceApiBindingsBuilder.cs)
also uses one query for the operation reference and reader. In Lean the
[ordered view](../Cohesive/Portable/Application.lean) takes the catalog query
itself as a type parameter. Row projections remain reusable across queries.
Only the HTTP binding requires a single text key. The application still
registers each query explicitly, so missing, stale and conflicting targets
fail during linking. [Lean tests](../Examples/Proofs/Navigation.lean) check
these cases with two same-shaped queries and prove equality of named and
inline endpoint declarations before serialization.

This profile projects one already collected bag. C# groups repeated flat
join rows by identity during assembly. Applying that step here would drop
legitimate duplicates. The [fulfillment example](../../rust/examples/fulfillment/README.md#order-details-and-availability)
preserves multiplicity, distinguishes a missing parent from an empty array
and charges each response independently. Projections introduce no further
reads, grouping, or arbitrary computations.

### Resolving API policies

C# [ApiDefinition.Combine](../../src/Cohesive.Api/ApiDefinition.cs)
retains endpoint order and checks the combined index.
[ServiceQueryLimits](../../src/Cohesive.Api.Execution/Services/ServiceQueryLimits.cs)
resolves row and byte settings independently. The
[service registration tests](../../src/Cohesive.Tests/Postgres/ServiceSubjectRegistrationTests.cs)
check that a local override does not leak to the next operation.
The [Lean cases](../Examples/Proofs/Api.lean) reuse those scenarios and
compare fully explicit bindings with grouped, inherited declarations.

In C# those query budgets cover acquired rows and decoded values. Lean's
HTTP view profile counts projected items and serialized web JSON bytes.
It adopts the fulfillment response defaults, including the inclusive
limits and all-or-nothing 422. Two views of the same query may therefore
have different response budgets. The query keeps its declared revision.

The [linker](../Cohesive/Portable/Link.lean) resolves application, API and
endpoint settings in order. The same pass supports
`Application.explainViewLimits`. API names and provenance remain available
in Lean. The shared Rust host sees ordered endpoints with concrete budgets,
including for inline views. The groups are authoring scopes, not independent
listeners, namespaces or access controls. No additional runtime policy
interpreter or wire revision is needed.

## 3. Distinguish a failed attempt from an unknown commit

The [retry policy](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/Lanes/Db/Retry.lean) separates success,
domain abort, known failure and unknown outcome. A dropped connection after
sending COMMIT can leave the client uncertain. The constraint fault above
tests a known rollback. It cannot establish behavior after a lost acknowledgement.

Use [storage obligations](../Cohesive/Assurance.lean) and the
[PostgreSQL recovery path](../../rust/src/host/postgres/recovery.rs) to state
which evidence permits another attempt. Require atomic mutation and receipt
publication per occurrence. Resolve uncertainty against the same occurrence
and input before advancing. Surface unresolved uncertainty if the adapter
cannot establish the outcome. Never mint a fresh identity to retry it.

**Check** interruption before publication, after commit before acknowledgement,
and after receipt before journal append. Confirm one debit and one receipt.
A deployment offering atomic receipts alone cannot satisfy durable admission.

## 4. Type external effects and their retry authority

The [payments example](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/examples/payments/Shop/Jobs.lean) makes
attempt time, lease, idempotency expiry and provider answers explicit. Keep
[Cohesive.Integrations](../../src/Cohesive.Integrations/README.md) responsible
for the external contract and [interactions](../Cohesive/Portable/Interaction.lean)
responsible for binding requests, captures and continuations. A published
event requires no reply. A request names a provider operation and a reply
contract. Inline and suspended execution must settle the same occurrence.

**Test** a timeout after the provider acted, a stale worker, a duplicate
reply and expiry of provider deduplication. Reject automatic retry when the
[offer](../Cohesive/Realization.lean) cannot cover the recovery horizon.
Report the missing guarantee, affected binding and any accepted risk.

## 5. Simulate the service boundary

The [service model](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/Lanes/Check/Service.lean) models
interleaving tasks, store failures, outside replies and crashes. Extend the
[simulation approach](../../src/Cohesive.Simulation/README.md) using the same
linked operations and [journal observations](../Cohesive/Portable/JournalWire.lean)
as execution. Supply clock, IDs, delivery order and provider responses as
inputs. Keep the independent sequential model as a separate oracle.

**Replay** a failing schedule with the same revision, inputs and seed.
Compare public responses, committed facts and receipts at each observation.
Report exploration bounds and unvisited branches. A passing sample cannot
establish all interleavings.

## 6. Bind each proof to the code that ran

The SDK’s [example axiom checks](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/examples/counter/Proofs/Axioms.lean)
inspired the probe's [two theorems](https://github.com/cohesivesystems/cohesive-evals/blob/c27d3b54f824f5a15e6bed140601078126bd8215/cross-layer/order-fulfillment/probes/lean-service/Checks.lean). Successful debit
preserves nonnegative stock and adding the amount back restores it. The
printed polling path recovers its slug given a decoded request with that
method and path. Neither result proves that the worker executes compensation
or that the HTTP parser delivers those inputs.

Use ordinary Lean theorems over executable definitions. Connect
[assurance claims](../../src/Cohesive.Assurance/README.md) to exact operation
revisions, semantic fingerprints, assumptions and proof dependencies.
Check the correspondence to lowering separately. Keep proof modules off
the normal authoring path.

**Change** the debit guard and demonstrate that the affected evidence
must be regenerated. Reject unexpected axioms. Show coverage separately for
source semantics, lowering, Rust interpretation and live adapter behavior.

## 7. Make the trust boundary visible during development

The [trust ledger](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/TRUST.md) separates proofs, bounded checks,
tests, measurements and assumptions. The [application checker](https://github.com/tacitresearch/lanes/blob/edee378fbfd910a2b35c8ecd9c1f1fbdea193d29/AGENTS.md)
also checks whether the application reaches the commands its evidence names.
Extend Cohesive inspection from the [definition index](Encoding.md#definition-index-1)
through each endpoint to its private targets, selected adapter, obligations
and evidence. Reuse the linked dependency graph. Keep secrets out of the report.

**Check that** a reviewer can start at `POST /fulfillment`, find the exact reserve
transition, inspect its receipt guarantee and see whether admission survives
restart. Show an accepted risk with its scope and owner. A provider claim
must remain distinguishable from a live probe and a kernel proof.

## Application scope and storage realization

**Decision for the fixed-scope profile.** Keep required commit guarantees
on the application. Keep the existing partition binding until creation,
reads and recovery can consume a common trusted scope. The infrastructure
selects storage providers, placement and execution mechanisms. The API
groups only select exposed operations.

| Concern | Application contract | Realization |
| --- | --- | --- |
| Scope | Which rows an invocation may address, same-scope references and creation | Supply a trusted scope and map logical keys to provider partitions |
| Entity commit | Atomicity, receipt retention and survival across restart | Conditional commits, storage layout, persistence and live qualification |
| Workflow | Whether accepted requests and progress must survive restart | Host queue or a recoverable journal and dispatcher |

### Why a partition cannot just move today

Consider order `A` in two tenants. A request for one tenant must never read
the other's inventory or recover its reservation. The [Lean plan](../Cohesive/Relations/Plan.lean)
filters scans by the invocation partition. Both the [order](../Examples/Shared/Store.lean)
and [reservation](../Examples/Benchmark.lean) creation templates contain
`"local"`. Changing only the application partition to `"east"` fails
[initializer validation](../Cohesive/Portable/EntityLower.lean). The
[PostgreSQL host](../../rust/src/host/postgres.rs) includes the partition
in its storage pin. The [offline importer](../../rust/src/plan/import.rs)
gets it from the admitted host. A physical relocation must preserve all
these logical addresses. A partition value alone grants no access.

C# separates [authority and tenant](../../src/Cohesive/Execution/InteractionEnvelopes.cs)
from [repository key placement](../../src/Cohesive.Storage/EntityPartitionKeyPolicy.cs).
[Subject reads](../../src/Cohesive.Api.Execution/Services/ServiceSubjectGroup.cs)
resolve an exact partition and validate the returned snapshot. The
[lookup tests](../../src/Cohesive.Tests/Api/ServiceLookupBindingTests.cs)
reject bindings with insufficient placement evidence. The Lean prototype
currently combines the logical scope and its fixed binding in one string.
[Storage routing](Storage.md) now checks physical partition expressions
separately for each entity before deployment.

**Proposed next step.** Have the application declare the scope it requires.
Bind the concrete fixed value once at deployment, including for standalone
exports. Resolve creation templates from the same typed scope as query
scans and workflow steps. Preserve explicitly partitioned decision routes
as a separate contract. Reject missing or conflicting bindings before
publication. A future authenticated scope must come from trusted context,
never an unchecked request field. Qualify the split with duplicate local
IDs across scopes, mismatched initializers, replay after restart, and
rejection of storage opened under a different scope.

### Why the receipt requirement stays

`repository := .durableReceipts` requires an entity decision and its state
change to commit together and retained evidence to survive restart. A retry
after a lost response must find the original decision. This matches the
[C# commit protocol](../../src/Cohesive.Storage/EntityTransitionCommitProtocol.cs)
and its [conformance tests](../../src/Cohesive.Tests/Storage/Conformance/EntityTransitionCommitProtocolTests.cs).
The [Lean linker](../Cohesive/Portable/Link.lean) uses this contract when
checking conditional creation and declaring subject preconditions.
A clearer future field name is `commitRequirements`.

[Deployment](../Cohesive/Deployment.lean) checks whether the selected
storage and scheduler can deliver the guarantees. Both fulfillment variants
require durable entity receipts. Only the durable workflow requires recovery
of accepted work. The [Lean proofs](../Examples/Proofs/Benchmark.lean)
show why accepting queue loss cannot waive required storage durability
or workflow recovery. The [mixed deployment](../Examples/Mixed.lean) changes
inventory placement without altering the application's commit demand.

## First implementation boundary

[Benchmark.workflowApi](../Examples/Benchmark.lean) declares the pair.
`Benchmark.localApi` exposes the same workflow revision through JSON Lines.
[Executable checks](../Examples/Proofs/Api.lean) compare both targets and
verify that the local methods can be omitted without changing HTTP.
The [generic dispatcher](../../rust/src/host/postgres/admission.rs) realizes
local and durable admission. [Benchmark.viewApi](../Examples/Benchmark.lean)
declares both composite reads. The [view planner](../../rust/src/plan/view.rs)
orders the collected items locally. The [generic host](../../rust/src/bin/shared/database.rs)
mounts the router. The [import declaration](../Examples/Shared/LocalInfra.lean)
addresses roots directly, independently of local query methods.

| Public operation | Required declaration | Runtime responsibility |
|---|---|---|
| `POST /fulfillment` | Workflow reference, identity selector, normalized input, result route and retention scope | Atomically reserve admission, replay duplicates, reject conflicts and enforce capacity |
| `GET /fulfillment/results/{operationId}` | Same workflow and scope, restricted observation, pending and terminal projections | Resolve visibility, load retained state and encode the declared reply |

[Public checks](../../rust/examples/fulfillment/check.py) cover host-local
execution. [Crash tests](../../rust/examples/fulfillment/recovery.py) exercise
the journal separately. The [client test](../../rust/examples/fulfillment/workflow_http.py)
changes the routes and request key in Lean, observes pending work, then
reopens the same PostgreSQL database and polls the retained result.
These tests assume one active dispatcher and a trusted local scope.
They do not qualify arbitrary network partitions or multi-tenant IAM.
