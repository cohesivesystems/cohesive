# Cohesive semantics in Lean

Run `lake build` here with Lean 4.36.0. The default target checks all proofs and
examples using only the bundled standard library. Open `Cohesive/Examples.lean`
for an end-to-end example. To inspect the result interactively, try

```lean
import Cohesive
open Cohesive.Examples
#eval (launch.run (0, ()) snapshot (scheduled 0)).emissions
#check Cohesive.Query.compatible
#print axioms incompatible_winners
```

See the [architecture and roadmap](ROADMAP.md) for the integration strategy.
The C# authoring pipeline and derived canonical IR remain authoritative. Most
examples are manually transcribed compiler tests. The Driver bridge below
imports a real, restricted canonical payload.

## Author a transition in Lean

[Transition syntax](Cohesive/TransitionSyntax.lean) uses the expected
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

Expressions support Booleans, integers, strings, parentheses, `+`, `==`,
`<=` and `&&`. Use `expr(predicate)` to splice an existing typed `Expr`.
Named paths require concrete shapes with unambiguous field names at elaboration
time. For abstract shapes, pass typed paths to the constructors directly.

The macro builds ordinary `Transition`, `Body`, `Expr` and `Path` terms.
[StartRun](Cohesive/Examples.lean) and [moveCity](Cohesive/NestedExamples.lean)
exercise the same interpreter and proofs as the constructor form.
[TestSMT](TestSMT.lean) checks symbolic execution of a branching example.

## Author relations and processes

The [relation](Cohesive/RelationSyntax.lean) and [process](Cohesive/ProcessSyntax.lean)
macros share the [expression grammar](Cohesive/ExpressionSyntax.lean) with
transitions. This example uses the existing Run and Start shapes and joins
two queries over the same immutable snapshot.

```lean
import Cohesive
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

## DTO mappings and enrichments

A [mapping](Cohesive/Mapping.lean) is a typed projection with only a source
binding. An [enrichment](Cohesive/Enrichment.lean) adds a second typed snapshot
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
See [examples and negative tests](Cohesive/MappingExamples.lean).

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

The single-relation [enrichment IR](Cohesive/Enrichment.lean) requires a proof that the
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

A [MultiEnrichment](Cohesive/MultiEnrichment.lean) binds a source row and a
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

The [fleet examples](Cohesive/MappingExamples.lean) include a proof of totality
for collection-only profiles, negative binding tests and failure precedence.
The reference interpreter scans each lookup snapshot per source. Snapshot acquisition, ordering
and cross-relation consistency remain the caller's responsibility.

## Indexed and batched enrichment execution

Prepare a plan once per immutable snapshot and reuse it for individual rows
or multiple batches. The [fleet example](Cohesive/MappingExamples.lean) has
a required carrier, an optional permit and a collection of trips.

```lean
import Cohesive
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

[Preparation](Cohesive/Indexed.lean) recognizes equality between a source
path and a lookup path in either order, including nested paths. Each eligible
lookup builds a hash index over Boolean, integer or text keys. Buckets retain
all occurrences in snapshot order. The executor projects each match against
the current source even when several sources share a key. Other predicates
use the reference scan. The `access` list reports these choices in lookup
declaration order, omitting source-only fields.

[Batch execution](Cohesive/Batched.lean) splits the source into consecutive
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

[Parallel execution](Cohesive/Parallel.lean) joins by input position.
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

A [Datalog program](Cohesive/Datalog.lean) derives one typed relation from an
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

[Reachability proofs and tests](Cohesive/DatalogExamples.lean) establish
equivalence with graph walks and termination for arbitrary finite edge lists.
They also exercise recursive self-joins, cycles, duplicates and budget exhaustion.

## Run the C# → Lean → C# pilot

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

[Import.lean](Cohesive/Import.lean) resolves the type table into a shape and
typed direct paths. The activation/v1 profile accepts required single Bool and
Int32 fields, an unused Boolean command, Boolean results, ordered guards on a
flag or integer equality with zero, constant Boolean rejections, and one Boolean
constant Set followed by a constant Applied return. Embedded invariants,
nested paths, arithmetic, command reads and other effects are outside this
profile. The host supplies typed samples. Lean interprets Int32 as Int for
equality with zero only. No bounded arithmetic is performed.

[Wp.lean](Cohesive/Wp.lean) proves an exact predicate transformer for all
current Body constructors. The narrower activation policy requires the count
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

[Symbolic.lean](Cohesive/Symbolic.lean) generates an ordinary typed expression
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
lake env lean --run TestSMT.lean
bash TestBridge.sh
dotnet Bridge/bin/Debug/net10.0/Bridge.dll --smt
```

For example, increasing a nonpositive attempt can cross a chosen cap.

```lean
import Cohesive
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

[SMT.lean](Cohesive/SMT.lean) flattens nested records into positional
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
`TestBridge.sh` checks both modes outside the repository, solver launch counts,
missing or failed Z3, malformed replies and inconclusive results.
`Imported.specialization` proves the compact host condition agrees with the
general symbolic WP. The activation/v1 import restrictions still apply.

## Hierarchical records

[Shape syntax](Cohesive/ShapeSyntax.lean) expands to ordinary schema values.
[The nested examples](Cohesive/NestedExamples.lean) exercise path composition,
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

[JSON codecs](Cohesive/Json.lean) encode and decode records given a schema.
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

* [Core](Cohesive/Core.lean) represents a row by a nested product. A field
  is a positional path into one exact schema. Contract and membership errors
  are type errors. A future importer must resolve unique names and revisions
  before constructing paths. Arithmetic uses mathematical integers. Relating
  this to Int64 requires range checks or an explicit overflow semantics.
* [Transition](Cohesive/Transition.lean) evaluates ordered guards, returning
  the first rejection. The admission theorem characterizes success. Each
  branch contains a complete body, so finite evaluation always produces a
  return. Set writes update a candidate while expressions read the original
  snapshot. Emit accumulates ordered payloads for one event contract.
  A successful decision describes candidate state and intents, without I/O.
* [Relation](Cohesive/Relation.lean) evaluates scan, filter/project and inner
  join over a single table, including self-joins. Execution retains duplicates
  and traversal order. The monotonicity theorem observes only membership under
  insertions. It does not cover replacement, anti-join or exact counts.
* [Process](Cohesive/Process.lean) interprets a finite tree of existence tests,
  transition invocations and returns. A nested invocation passes the process
  input through, dispatches on success or rejection, and carries state and
  ordered emissions forward. The result payload of the nested invocation is
  discarded. The model excludes suspension, parallel branches, recovery,
  external effects and storage failures.
* [Projection](Cohesive/Projection.lean) gives an input-enabled automaton
  and a service interpretation. It buffers arrivals, chooses any occurrence
  and executes one whole process per reply. The immutable relation snapshot
  and initial entity are fixed for the service. Only correlated outcomes are
  observable. Operation IDs label occurrences and do not implement retry
  deduplication. This particular scheduling and serialization policy is an
  assumption of the example.
* [Analysis](Cohesive/Analysis.lean) separates pairwise compatibility of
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
