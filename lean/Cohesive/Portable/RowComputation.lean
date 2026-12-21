import Cohesive.Portable.Flow
import Cohesive.Relations.Mapping

/-!
# Portable computations over one row

Both profiles produce zero or one row. A scan advances private state
before selection. The existing typed transformation owns selection,
substitution and composition laws.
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

/-- A per-key scan, applied before the result selection. Expressions read
the previous checkpoint on the left and the current input on the right. -/
structure KeyedScan where
  /-- Direct text field of the input. -/
  key : String
  /-- Ordered checkpoint contract shared by the seed and every step. -/
  layout : Layout
  /-- One exact scalar per state slot. -/
  initial : List Literal
  /-- Simultaneous next-state projection with checked arithmetic. -/
  next : List (String × Expr String)
  deriving Lean.ToJson

/-- Interpreters must support stateful stepping explicitly. -/
def keyedProfile := "keyed-scan/1"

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
  /-- Absent for stateless selection. -/
  scan? : Option KeyedScan := none
  /-- Select from the updated state, or directly from a stateless input. -/
  body : Selection
  deriving Lean.ToJson

/-- Checkpoint supplied by the caller, bound to one computation and cell. -/
structure ScanCheckpoint where
  /-- Canonical digest of the admitted computation. -/
  fingerprint : String
  /-- Key derived from the original input. -/
  key : String
  /-- Exactly the declared state fields, including enum wire tokens. -/
  state : RowValue
  deriving Lean.ToJson

/-- Standalone stepping is explicit about the previous checkpoint. -/
structure ScanRequest where
  /-- Current input row. -/
  input : RowValue
  /-- Omit only on first use of a key. -/
  checkpoint? : Option ScanCheckpoint
  deriving Lean.ToJson

/-- A successful step advances even when no row passes the predicate. -/
structure ScanResult where
  /-- Candidate progress for the next delivery. -/
  checkpoint : ScanCheckpoint
  /-- Null when filtered. -/
  output : Option RowValue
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

private def rowPorts (target : IR.Ref) (i o : Shape) : InteractionGraph.Computation :=
  { node := .operator target
    inputs := #[{ boundary := .value, payload := some (.object i) }]
    outputs := #[{ boundary := .value, payload := some (.object o) }] }

private def lowerOperator (target : IR.Ref) (i : Shape) (body : Transform s o)
    (step : IR.Lower (Option Wire.KeyedScan)) : Except String Wire.ComputationSpec := do
  unless Flow.validRef target do throw "invalid computation identity"
  let build : IR.Lower Wire.ComputationSpec := do
    IR.checkNames i
    IR.checkNames o
    let input ← Wire.fields false i
    let output ← Wire.fields false o
    let scan? ← step
    let selection ← Wire.Selection.lower body
    return {
      profile := if scan?.isSome then Wire.keyedProfile else Wire.computationProfile
      target, input, output, scan?, body := selection
      enums := (← get).toList.map Prod.snd }
  return (← (build.run {}).mapError fun err => s!"{target.id}@{target.revision}: {err}").1

namespace InteractionGraph.Computation.Definition

/-- Derive the existing graph interface without redeclaring either port. -/
def ports (c : Definition i o) : InteractionGraph.Computation :=
  rowPorts c.target i o

/-- Reference evaluation before placement. A filtered row produces no value. -/
def eval (c : Definition i o) (row : Record i) : Option (Record o) :=
  c.body.apply row

/-- Admit both ports and the entire expression before publication. -/
def lower (c : Definition i o) : Except String Wire.ComputationSpec :=
  lowerOperator c.target i c.body (pure none)

/-- Export the same definition consumed by durable flow admission. -/
def exportComputation (c : Definition i o) : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept c.lower)).compress

end InteractionGraph.Computation.Definition

/-- A keyed scan is a pure step over explicitly supplied state. Each flow
owns a separate checkpoint per key, even when it shares this definition. -/
structure InteractionGraph.Computation.Stateful (input state output : Shape) where
  /-- Identity of the complete update and result selection. -/
  target : IR.Ref
  /-- Select a state cell from each input. -/
  key : Path input text
  /-- Used only for an unseen key. -/
  initial : Record state
  /-- All fields read the same previous state and input. -/
  next : Expr state input (object state)
  /-- Filtering output never discards a successful state update. -/
  result : Transform state output

/-- Declare an inclusive scan. The result relation runs on the new state. -/
def stateful (id : String) (revision : Nat) (input state : Shape) (key : Path input text)
    (initial : Record state) (next : Expr state input (object state)) (result : Transform state o) :
    Computation.Stateful input state o :=
  ⟨⟨id, revision⟩, key, initial, next, result⟩

namespace InteractionGraph.Computation.Stateful

/-- Checkpoints are private to the operator and never become channel ports. -/
def ports (c : Stateful i s o) : Computation :=
  rowPorts c.target i o

/-- One deterministic step. Guard intermediate arithmetic before exposing
any candidate, including when a later expression cancels the overflow. -/
def step (c : Stateful i s o) (prior : Record s) (input : Record i) :
    Except String (Record s × Option (Record o)) := do
  unless (Arithmetic.inputs s i).eval prior input &&
      (Arithmetic.expression c.next).all (fun guard => guard.eval prior input) do
    throw "stateful computation integer overflow"
  let state := c.next.eval prior input
  return (state, c.result.apply state)

/-- Reference state in caller-supplied delivery order. Commit this returned
map only when the enclosing occurrence settles. -/
def advance (c : Stateful i s o) (cells : Std.TreeMap String (Record s)) (input : Record i) :
    Except String (Std.TreeMap String (Record s) × Option (Record o)) := do
  let key := c.key.read input
  let (state, row) ← c.step (cells.getD key c.initial) input
  return (cells.insert key state, row)

private def seed : (s : Shape) → Record s → IR.Lower (List Wire.Literal)
  | .nil, _ => pure []
  | .field _ (.scalar k) rest, (v, vs) => do return ⟨k, v⟩ :: (← seed rest vs)
  | _, _ => throw "scan state requires flat scalar fields"

/-- Lower both state bindings under the same enum catalog as the ports. -/
def lower (c : Stateful i s o) : Except String Wire.ComputationSpec :=
  lowerOperator c.target i c.result do
    IR.checkNames s
    let layout ← Wire.fields false s
    if layout.isEmpty then throw "empty scan state"
    unless (Arithmetic.inputs s .nil).eval c.initial () do throw "scan seed outside i64"
    return some ⟨← IR.direct c.key, layout, ← seed s c.initial,
      Wire.columns (← IR.Transition.recordFields c.next)⟩

/-- Export a standalone keyed operator without installing a state store. -/
def exportComputation (c : Stateful i s o) : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept c.lower)).compress

end InteractionGraph.Computation.Stateful
end Cohesive.Portable
