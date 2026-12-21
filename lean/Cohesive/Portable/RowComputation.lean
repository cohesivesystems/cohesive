import Cohesive.Portable.Flow
import Cohesive.Relations.Mapping

/-!
# Portable computations over one row

The first executable operator has one structural input, a predicate and
one output projection. Its cardinality is zero or one. The existing typed
transformation owns evaluation, substitution and composition laws.
-/
namespace Cohesive.Portable
open InteractionGraph

namespace Wire

/-- One portable implementation of the pure row operator. -/
structure Selection where
  /-- Test the original input before evaluating any output. -/
  predicate : Expr String
  /-- Ordered fields of the selected row. -/
  columns : List (String × Expr String)
  deriving Lean.ToJson

/-- Lower the same operator for standalone execution and protocol projections. -/
def Selection.lower (stage : Transform input output) : IR.Lower Selection := do
  let test ← IR.Transition.invariant stage.predicate
  return ⟨expression Expr.entity test, ← Interaction.projection stage.project.record⟩

/-- Versioned interpreter contract. Unknown profiles fail admission. -/
def computationProfile := "row-selection/1"

/-- Complete, independently executable definition. The ordered layouts
and enum catalog close over all types used by the body. -/
structure ComputationSpec where
  /-- Required interpreter semantics. -/
  profile : String
  /-- Identity in the operator namespace. -/
  target : IR.Ref
  /-- One flat input record. -/
  input : Layout
  /-- Shape of a surviving record. -/
  output : Layout
  /-- Exact enum declarations in canonical identity order. -/
  enums : List EnumSchema
  /-- Pure body with no delivery, storage or scheduling dependencies. -/
  body : Selection
  deriving Lean.ToJson

end Wire

/-- An executable, named computation. Input and output are inferred from
the body. A contract-only graph node cannot be executed by itself. -/
structure InteractionGraph.Computation.Definition (input output : Shape) where
  /-- Exact authoring identity, independent of the subscriber. -/
  target : IR.Ref
  /-- Source-independent relational behavior. -/
  body : Transform input output

/-- Name a typed row computation before choosing a source or consumer. -/
def computation (id : String) (revision : Nat) (body : Transform i o) :
    Computation.Definition i o := ⟨⟨id, revision⟩, body⟩

namespace InteractionGraph.Computation.Definition

/-- Derive the existing graph interface without redeclaring either port. -/
def ports (c : Definition i o) : InteractionGraph.Computation :=
  { node := .operator c.target
    inputs := #[{ boundary := .value, payload := some (.object i) }]
    outputs := #[{ boundary := .value, payload := some (.object o) }] }

/-- Reference evaluation before placement. A filtered row produces no value. -/
def eval (c : Definition i o) (row : Record i) : Option (Record o) :=
  c.body.apply row

/-- Admit both ports and the entire expression before publication. -/
def lower (c : Definition i o) : Except String Wire.ComputationSpec := do
  unless Flow.validRef c.target do throw "invalid computation identity"
  let build : IR.Lower Wire.ComputationSpec := do
    IR.checkNames i
    IR.checkNames o
    let input ← Wire.fields false i
    let output ← Wire.fields false o
    let body ← Wire.Selection.lower c.body
    return {
      profile := Wire.computationProfile, target := c.target, input, output,
      enums := (← get).toList.map Prod.snd, body }
  return (← (build.run {}).mapError fun err => s!"{c.target.id}@{c.target.revision}: {err}").1

/-- Export the same definition consumed by durable flow admission. -/
def exportComputation (c : Definition i o) : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept c.lower)).compress

end InteractionGraph.Computation.Definition
end Cohesive.Portable
