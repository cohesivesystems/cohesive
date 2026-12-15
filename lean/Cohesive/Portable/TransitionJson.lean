import Cohesive.Portable.TransitionLower

/-!
# Transition and expression JSON projection

Only this projection knows the positional tuples and tag spellings used by
the Rust reader. Enum literals select semantic IDs. Defaults are ordinary
input values and therefore use the enum's external token.
-/
namespace Cohesive.Portable
open Lean (Json toJson)

namespace Wire
/-- Shared catalog used while projecting an entity, command or query. -/
abbrev Lower := IR.Lower

private def node (tag : String) (arg : Json) := Json.mkObj [(tag, arg)]

/-- Encode a scalar contract, registering its exact enum when needed. -/
def scalarKind : Scalar → Lower Json
  | .flag => pure (Json.str "flag")
  | .integer => pure (Json.str "integer")
  | .text => pure (Json.str "text")
  | .enumeration e => do pure (node "enum" (.str (← IR.registerEnum e)))

/-- Ordered field layout for entity, argument and command boundaries. -/
def fields (allowLists : Bool) (s : Shape) : Lower (List (String × Json)) :=
  IR.layout scalarKind (fun items => node "collection" (toJson items)) allowLists s

/-- Both query and transition readers use the same historical tags for
their lexical roots. Keep the selector itself intact until this point. -/
def selection (path : α → Json) : IR.Selection α → Json
  | .left p => node "entity" (path p)
  | .right p => node "command" (path p)

/-- Project one admitted scalar expression. Callers supply the field codec
for their binding context. Literal enum dependencies were resolved at lowering. -/
def expression (field : F → Json) : {k : Scalar} → IR.Expression F k → Json
  | .enumeration e, .lit value => node "case" (.arr #[.str e.id, .str value.id])
  | k, .lit value => node "lit" (encodeScalar k value)
  | _, .field p => field p
  | _, .eq a b => node "eq" (.arr #[expression field a, expression field b])
  | _, .le a b => node "le" (.arr #[expression field a, expression field b])
  | _, .both a b => node "both" (.arr #[expression field a, expression field b])
  | _, .choose p a b => node "choose" (.arr #[expression field p, expression field a, expression field b])
  | _, .add a b => node "add" (.arr #[expression field a, expression field b])
  | _, .sub a b => node "sub" (.arr #[expression field a, expression field b])

private def term (e : IR.Transition.Term k) : Json :=
  expression (selection Json.str) e

private def columns : {s : Shape} → Projection IR.Transition.Column s → List (String × Json)
  | .nil, .nil => []
  | .field name _ _, .cons (.scalar v) rest => (name, term v) :: columns rest

private def emission : IR.Transition.Emission out → Json
  | .text v => term v
  | .record fields => toJson (columns fields)

private def body : IR.Transition.Body out → Json
  | .set w rest => node "set" (.arr #[.str w.name, term w.value, body rest])
  | .emit v rest => node "emit" (.arr #[emission v, body rest])
  | .branch p a b => node "branch" (.arr #[term p, body a, body b])
  | .ret v => node "ret" (.str v.id)

private def rule (r : IR.Transition.Rule) : Json :=
  let test := match r.check with
    | .predicate p => node "predicate" (expression (fun name => node "command" (.str name)) p)
    | .length lo hi => node "length" (toJson (lo, hi))
    | .count lo hi => node "count" (toJson (lo, hi))
  Json.mkObj [("field", .str r.field), ("test", test), ("code", .str r.code), ("message", .str r.message)]

private def defaultValue (d : IR.Transition.Default) : Json :=
  let trigger := match d.trigger with | .missing => "missing" | .nullValue => "null"
  .arr #[.str d.name, .str trigger, encodeScalar d.kind d.value]

/-- Encode the observation-only constraint shared by every operation on a root. -/
def invariant (p : IR.Expression String .flag) : Json :=
  expression (fun name => node "entity" (.str name)) p

/-- Project the operation-owned fields for the selected legacy version.
Versions 3 and later always include validation, even without explicit rules.
The application adds identity, verification and shared entity metadata. -/
def transition (d : IR.Transition.Definition) (version : Nat) : Lower (List (String × Json)) := do
  let outputs ← (match d.outputs with
    | .text => pure ("textOutcomes", toJson d.outcomeIds)
    | .closed event result => do
      let spec := Json.mkObj [("event", toJson (← fields false event)), ("outcome", .str result.id)]
      pure ("outputs", spec) : Lower (String × Json))
  let guards := d.guards.map fun (p, r) => (term p, r.id)
  let members := [("version", toJson version), outputs, ("command", toJson (← fields true d.input.shape)),
    ("guards", toJson guards), ("body", body d.body)]
  if version < 3 then return members
  let checks := Json.mkObj [("defaults", toJson (d.defaults.map defaultValue)), ("rules", toJson (d.rules.map rule))]
  return ("validation", checks) :: members

end Wire
end Cohesive.Portable
