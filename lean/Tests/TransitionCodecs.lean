import Examples.Inventory

/-! Regenerate with `lake env lean Tests/TransitionCodecs.lean` after building Examples.
Use the real inventory command for closed outcomes and arithmetic, and a
small text command for the two normalization triggers and snapshot reads. -/
open Cohesive Cohesive.Portable
open scoped Cohesive.TransitionSyntax Cohesive.Schema Cohesive.ExpressionSyntax
open Lean (Json toJson)

private def LabelState := schema { label : text }
private def LabelInput := schema { label : text, recipients : collection (shape { name : text }) }

private def labelModel : TransitionModel LabelState LabelInput text text where
  entity := .external "label"
  operation := "rename"
  source := "Tests/TransitionCodecs.lean"
  repository := .atomicEntity
  invariant := .lit true
  seeds := []
  input := {
    defaults := [.missing (path% label) "new", .nullValue (path% label) "reset"]
    rules := [
      ⟨"label.size", "Supply a label.", .length (path% label) 1 8⟩,
      ⟨"recipient.count", "At most two.", .count (path% recipients) 0 2⟩,
      ⟨"label.reserved", "Reserved label.", .predicate (path% label)
        (transitionExpr% (cmd.label == "reserved") == false)⟩] }
  action := transition {
    set label := cmd.label;
    emit entity.label;
    emit cmd.label;
    return "ok"
  }

-- Give the test command a catalog revision without merging its fields
-- into shared state. Production applications supply the linked revision.
private def command (app : TransitionModel s c e o) (revision : Nat) : IO Json := do
  let (state, verified) ← app.verifiedParts
  return toJson (state, Wire.OperationSpec.mk verified revision none)

private def vectors : IO Unit := do
  let model := { items.model inventory inventoryApp.repository with source := "Examples/Inventory.lean" }
  let stock := [(reserve, 2), (release, 2), (reserve, 6), (reserve, 0)].map fun (change, qty) =>
    model.fixture ("sku1", "west", 5, ()) (change, qty, ())
  let raw := Json.mkObj [("recipients", .arr #[])]
  let labels ← [raw, raw.setObjVal! "label" .null].mapM fun input => do
    let cmd ← IO.ofExcept (decodeCommand labelModel.input input)
    return (labelModel.fixture ("old", ()) cmd).setObjVal! "command" input
  IO.println (Json.mkObj [
    ("inventory", ← command model inventory.revision), ("stock", toJson stock),
    ("label", ← command labelModel 1), ("labels", toJson labels)]).compress

#eval vectors
