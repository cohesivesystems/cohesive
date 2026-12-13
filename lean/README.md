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

This is a reference semantics for a resolved fragment of Cohesive. The C#
authoring pipeline and its derived canonical IR remain authoritative for the
application. The fixture here is a manually transcribed compiler test. There
is no C# IR wire decoder, source mapping or proof of equivalence to C# yet.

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
