import Cohesive.Portable.TransitionLower
import Cohesive.Portable.OperationWire

/-!
# Transition and expression wire projection

Translate the indexed semantic IR to positional wire types after linking.
Query paths and workflow predicates use the same expression projection.
-/
namespace Cohesive.Portable

namespace Wire
/-- Shared catalog used while projecting an entity, command or query. -/
abbrev Lower := IR.Lower

/-- Preserve the selector's lexical root, including nested query paths. -/
def selection : IR.Selection F → Expr F
  | .left p => .entity p
  | .right p => .command p

/-- Erase result indices after checking the expression. The caller supplies
the lexical binding projection for its evaluation context. -/
def expression (field : F → Expr G) : {k : Scalar} → IR.Expression F k → Expr G
  | .enumeration e, .lit v => .«case» e.id v.id
  | k, .lit v => .lit ⟨k, v⟩
  | _, .field p => field p
  | _, .eq a b => .eq (expression field a) (expression field b)
  | _, .le a b => .le (expression field a) (expression field b)
  | _, .both a b => .both (expression field a) (expression field b)
  | _, .choose p a b => .choose (expression field p) (expression field a) (expression field b)
  | _, .scaleBy a n => .scaleBy (expression field a) n
  | _, .add a b => .add (expression field a) (expression field b)
  | _, .sub a b => .sub (expression field a) (expression field b)

private def term (e : IR.Transition.Term k) : Expr String := expression selection e

/-- Erase checked row indices with the caller's lexical binding projection. -/
def scalarColumns (field : F → Expr String) :
    {s : Shape} → Projection (IR.ScalarColumn F) s → List (String × Expr String)
  | .nil, .nil => []
  | .field name _ _, .cons (.scalar v) rest =>
    (name, expression field v) :: scalarColumns field rest

/-- A transition can reference both state and command fields. -/
def columns {s : Shape} (xs : Projection IR.Transition.Column s) := scalarColumns selection xs

private def emission : IR.Transition.Emission out → Emission String
  | .text v => .text (term v)
  | .record fields => .record (columns fields)
  | .named v => .named ⟨v.contract.id, v.contract.revision⟩ (columns v.payload)

-- Erase membership proofs while retaining the semantic outcome IDs.
private def body : IR.Transition.Body out → Body String
  | .set w rest => .set w.name (term w.value) (body rest)
  | .emit v rest => .emit (emission v) (body rest)
  | .branch p a b => .branch (term p) (body a) (body b)
  | .ret v => .ret v.id

private def rule (r : IR.Transition.Rule) : Rule String :=
  let test : Test String := match r.check with
    | .predicate p => .predicate (expression Expr.command p)
    | .length lo hi => .length lo hi
    | .count lo hi => .count lo hi
  ⟨r.field, test, r.code, r.message⟩

private def defaultValue (d : IR.Transition.Default) : Substitution :=
  ⟨d.name, d.trigger, ⟨d.kind, d.value⟩⟩

/-- Project a command after choosing its cumulative profile. Finish collecting
enum dependencies before emitting the catalog, including literal-only uses. -/
def transition (source id : String) (d : IR.Transition.Definition) (version : Nat)
    (constraints : Option Refinements) : Lower CommandFields := do
  let outputs ← match d.outputs with
    | .text => pure none
    | .closed (.plain (.object event)) result => do
      pure (some (Outputs.mk (some (← fields false event)) none result.id))
    | .closed (.named []) result => pure (some (Outputs.mk (some []) none result.id))
    | .closed (.named es) result => do
      let layouts ← es.mapM fun spec => do
        return (IR.Ref.mk spec.id spec.revision, ← fields false spec.fields)
      pure (some (Outputs.mk none (some layouts) result.id))
    | .closed _ _ => throw "expected record events"
  let command ← fields true d.input.shape
  let enums := (← get).toList.map Prod.snd
  return {
    operation := id, source, version, command
    enums? := if enums.isEmpty then none else some enums
    validation? := if version < 3 then none else some ⟨d.defaults.map defaultValue, d.rules.map rule⟩
    refinements? := constraints
    outputs? := outputs
    textOutcomes? := if outputs.isSome then none else some d.outcomeIds
    guards := d.guards.map fun (p, r) => (term p, r.id)
    body := body d.body }

end Wire
end Cohesive.Portable
