import Cohesive.Portable.Lower

/-!
# Workflow JSON projection

The Rust reader expects one target/body pair per definition. Translate
semantic case IDs to tokens, flatten lexical row selectors and preserve the
existing positional tuples here, after linking has checked the entire graph.
-/
namespace Cohesive.Portable.IR.Process
open Lean (Json toJson)

private def node (tag : String) (value : Json) := Json.mkObj [(tag, value)]

private def field : Field → Json
  | .request name => .str name
  | .row name => .str ("$row." ++ name)

private def test : {k : Scalar} → Test k → Json
  | k, .lit v => node "lit" (encodeScalar k v)
  | _, .field p => node "entity" (field p)
  | _, .eq a b => node "eq" (.arr #[test a, test b])
  | _, .le a b => node "le" (.arr #[test a, test b])
  | _, .both a b => node "both" (.arr #[test a, test b])
  | _, .choose p a b => node "choose" (.arr #[test p, test a, test b])

private def arguments (args : Arguments) : Json :=
  Json.mkObj <| args.map fun (name, arg) => (name, match arg with
    | .input p => node "input" (field p)
    | .lit k v => node "lit" (encodeValue k v))

private def task : Task → Json
  | .someRows q args => node "someRows" (.arr #[toJson q, arguments args])
  | .evaluateRelation q key policy =>
    node "evaluateRelation" (.arr #[toJson q, field key, toJson policy])
  | .invokeTransition op key args =>
    node "invokeTransition" (.arr #[toJson op, field key, arguments args])

private def branch (b : Branch) : Json :=
  Json.mkObj [("id", .str b.id), ("capacity", toJson b.capacity), ("tasks", toJson (b.tasks.map task))]

private def flow : Flow result → Json
  | .fetch name q args next => node "fetch" (.arr #[.str name, toJson q, arguments args, flow next])
  | .nonempty name empty next => node "nonempty" (.arr #[.str name, .str empty.wire, flow next])
  | .one name empty multiple next =>
    node "one" (.arr #[.str name, .str empty.wire, .str multiple.wire, flow next])
  | .forEach name policy body next =>
    node "forEach" (.arr #[.str name, toJson policy, flow body, flow next])
  | .invokeProcess child args accepted rejected =>
    node "invokeProcess" (.arr #[toJson child, arguments args, .str accepted.value.wire, .str rejected.wire])
  | .advance => .str "advance"
  | .done outcome => node "return" (.str outcome.wire)
  | .fail outcome => node "fail" (.str outcome.wire)
  | .perform action yes no => node "perform" (.arr #[task action, flow yes, flow no])
  | .choice p yes no => node "choice" (.arr #[test p, flow yes, flow no])
  | .matchText key pattern yes no => node "match" (.arr #[field key, .str pattern, flow yes, flow no])
  | .fork branches limits policy yes no =>
    let join := Json.mkObj [("policy", toJson policy), ("yes", flow yes), ("no", flow no)]
    node "fork" (Json.mkObj [("branches", toJson (branches.map branch)), ("limits", toJson limits), ("join", join)])
  | .effect spec => toJson spec

/-- Project a linked process for the Rust application reader. Field and case
order are semantic. Plain inputs omit the optional refinement extension. -/
def Document.toJsonPair (doc : Document) : Except String Json := do
  let d := doc.definition
  let blocks := d.continuations.map fun (label, body) => (label, flow body)
  let body := Json.mkObj <| [("source", .str doc.source), ("input", ← lowerWorkflowInput d.input.shape),
    ("outcomes", toJson (d.result.cases.map Prod.snd)), ("entry", flow d.entry),
    ("continuations", toJson blocks), ("recovery", toJson d.recovery),
    ("finalizer", toJson (d.finalizer.map Effect.cancellationFinalizer))] ++
    (← lowerWorkflowRefinements d.input)
  return toJson (doc.target, body)

end Cohesive.Portable.IR.Process
