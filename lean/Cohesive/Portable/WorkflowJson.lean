import Cohesive.Portable.Lower
import Cohesive.Portable.WorkflowWire

/-!
# Workflow JSON projection

The Rust reader expects one target/body pair per definition. Translate
semantic case IDs to tokens, flatten lexical row selectors and preserve the
existing positional tuples here, after linking has checked the entire graph.
-/
namespace Cohesive.Portable.IR.Process
open Lean (Json toJson)

private def fieldName : Field → String
  | .request name => name
  | .row name => "$row." ++ name

private def arguments (args : Arguments) : Wire.Program.Arguments :=
  ⟨args.map fun (name, arg) => (name, match arg with
    | .computed e => .computed (Wire.expression boundField e)
    | .bound p => .bound p
    | .input p => .input (fieldName p)
    | .lit k v => .lit (encodeValue k v))⟩

private def task : Task → Wire.Program.Task
  | .someRows q args => .someRows q (arguments args)
  | .evaluateRelation q key policy => .evaluateRelation q (fieldName key) policy
  | .invokeTransition op key args => .invokeTransition op (fieldName key) (arguments args)

private def branch (b : Branch) : Wire.Program.Branch :=
  ⟨b.id, b.capacity, b.tasks.map task⟩

private def node (f : Wire.Program.Flow Json) := toJson f

private def flow : Flow result → Json
  | .saga level body undoLevel undo next =>
    node (.saga level (flow body) undoLevel (flow undo) (flow next))
  | .atomic isolation body next => node (.atomic isolation (flow body) (flow next))
  | .rollback reason handler => node (.rollback reason.wire (flow handler))
  | .fetch name q args next => node (.fetch name q (arguments args) (flow next))
  | .nonempty name empty next => node (.nonempty name empty.wire (flow next))
  | .one name empty multiple next =>
    -- Keep the original bytes for two plain returns, regardless of syntax.
    match empty, multiple with
    | .done a, .done b => node (.one name a.wire b.wire (flow next))
    | _, _ => node (.matchOne name (flow empty) (flow multiple) (flow next))
  | .forEach name policy body next => node (.forEach name policy (flow body) (flow next))
  | .invokeProcess child args accepted rejected =>
    node (.invokeProcess child (arguments args) accepted.value.wire rejected.wire)
  | .advance => node .advance
  | .done outcome => node (.«return» outcome.wire)
  | .fail outcome => node (.fail outcome.wire)
  | .sendExchange port args next none => node (.sendExchange port (arguments args) next)
  | .sendExchange port args next (some (reply, missed)) =>
    node (.protocolTurn port (arguments args) next reply missed.wire)
  | .performInto action field next missing => node (.performInto (task action) field next missing.wire)
  | .perform action yes no => node (.perform (task action) (flow yes) (flow no))
  | .boundChoice p yes no =>
    node (.boundChoice (Wire.expression boundField p) (flow yes) (flow no))
  | .choice p yes no =>
    node (.choice (Wire.expression (fun f => .entity (fieldName f)) p) (flow yes) (flow no))
  | .matchText key pattern yes no => node (.«match» (fieldName key) pattern (flow yes) (flow no))
  | .fork branches limits policy yes no =>
    node (.fork (branches.map branch) limits ⟨policy, flow yes, flow no⟩)
  | .effect spec => toJson spec

/-- Project a linked process for the Rust application reader. Field and case
order are semantic. Plain inputs omit the optional refinement extension. -/
def Document.toWire (doc : Document) : Except String (Ref × Wire.Program.Process Json) := do
  let d := doc.definition
  let project := fun (block : Flow d.result) => match block with
    | .effect (.fork branches limits join) =>
      match d.continuations.lookup join with
      | some (.effect (.join {mode := .eventScope _, ..} _)) => node (.scheduledFork branches limits join)
      | _ => flow block
    | _ => flow block
  let body : Wire.Program.Process Json := {
    source := doc.source
    input := ← lowerWorkflowInput d.input.shape
    refinements? := ← lowerWorkflowRefinements d.input
    outcomes := d.result.cases.map Prod.snd
    entry := project d.entry
    continuations := d.continuations.map fun (label, block) => (label, project block)
    atomicIsolation? := d.atomicIsolation
    durability? := if d.durability == .required then some .required else none
    recovery := d.recovery
    finalizer := d.finalizer.map Effect.cancellationFinalizer
    finalizerTimeoutMs? := d.finalizerTimeoutMs }
  return (doc.target, body)

/-- Inspect the same target and body as the published application. -/
def Document.toJsonPair (doc : Document) : Except String Json := do
  return toJson (← doc.toWire)

end Cohesive.Portable.IR.Process
