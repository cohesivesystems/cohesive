import Cohesive.Portable.TransitionLower
import Cohesive.Portable.TransitionWire

/-!
# Transition and expression JSON projection

Translate the indexed semantic IR to positional wire types after linking.
Query paths and workflow predicates use the same expression projection.
-/
namespace Cohesive.Portable
open Lean (Json toJson)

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
  | _, .add a b => .add (expression field a) (expression field b)
  | _, .sub a b => .sub (expression field a) (expression field b)

private def term (e : IR.Transition.Term k) : Expr String := expression selection e

private def columns : {s : Shape} → Projection IR.Transition.Column s → List (String × Expr String)
  | .nil, .nil => []
  | .field name _ _, .cons (.scalar v) rest => (name, term v) :: columns rest

private def emission : IR.Transition.Emission out → Emission String
  | .text v => .text (term v)
  | .record fields => .record (columns fields)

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

/-- Encode the observation-only constraint shared by every operation on a root. -/
def invariant (p : IR.Expression String .flag) : Json :=
  toJson (expression Expr.entity p)

/-- Project the operation-owned fields for the selected legacy version.
Versions 3 and later always include validation, even without explicit rules.
The application adds identity, verification and shared entity metadata. -/
def transition (d : IR.Transition.Definition) (version : Nat) : Lower (List (String × Json)) := do
  let outputs ← (match d.outputs with
    | .text => pure ("textOutcomes", toJson d.outcomeIds)
    | .closed event result => do
      let spec : Outputs := ⟨← fields false event, result.id⟩
      pure ("outputs", toJson spec) : Lower (String × Json))
  let guards := d.guards.map fun (p, r) => (term p, r.id)
  let members := [("version", toJson version), outputs, ("command", toJson (← fields true d.input.shape)),
    ("guards", toJson guards), ("body", toJson (body d.body))]
  if version < 3 then return members
  let checks : Validation := ⟨d.defaults.map defaultValue, d.rules.map rule⟩
  return ("validation", toJson checks) :: members

end Wire
end Cohesive.Portable
