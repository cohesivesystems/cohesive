import Cohesive.Portable

open Cohesive Cohesive.Portable
open scoped Cohesive.Schema Cohesive.TransitionSyntax Cohesive.ExpressionSyntax

abbrev Quantity : Refinement where
  id := "stock/quantity"
  revision := 1
  code := "quantity.range"
  message := "Use a quantity from 1 to 10000."
  bounds := .range 1 10000

abbrev ShortNote : Refinement where
  id := "stock/short-note"
  revision := 1
  code := "note.length"
  message := "Use at most 8 UTF-16 units."
  bounds := .length 0 8

def Stock := schema { low : Quantity, high : Quantity, note : ShortNote, locked : flag }
def Recipient := shape { name : text }
def SetLimits := schema { low : Quantity, high : Quantity, note : ShortNote, notify : collection Recipient }

def limits : InputContract SetLimits where
  defaults := [.missing (path% note) "", .nullValue (path% note) "none"]
  rules := [
    ⟨"limits.order", "High must be at least low.",
      .predicate (path% high) (transitionExpr% cmd.low <= cmd.high)⟩,
    ⟨"notify.count", "Supply 1 to 3 recipients.", .count (path% notify) 1 3⟩]

abbrev stockRoot : Binding Stock := .external "Stock"

def stock : Command stockRoot SetLimits where
  id := "SetLimits"
  revision := 1
  source := location%
  input := limits
  action := transition {
    require entity.locked == false else "locked";
    set low := cmd.low;
    set high := cmd.high;
    set note := cmd.note;
    emit cmd.note;
    return "ok"
  }

def limitsModule := entityModule stockRoot {
  invariant := transitionExpr% entity.low <= entity.high
  seeds := [
    ("ready", row{ low := 1, high := 10, note := "", locked := false }),
    ("locked", row{ low := 1, high := 10, note := "", locked := true })]
  transitions := [stock]
}

def stockApp : Application where
  id := "examples/stock"
  revision := 1
  partition := "local"
  repository := .atomicEntity
  entities := [limitsModule]
  apis := [{ endpoints := [
    .decision "stock" "/stock/{id}/limits" stock
      [("locked", 409), ("ok", 200)]] }]

/-- Every admitted command supplies an ordered, positive interval. -/
theorem admitted_limits (cmd : Record SetLimits.shape) (h : limits.Valid cmd) :
    1 ≤ cmd.1 ∧ cmd.1 ≤ cmd.2.1 ∧ cmd.2.1 ≤ 10000 := by
  have domain := limits.valid_in_domain cmd h
  have checks := Bool.and_eq_true_iff.mp domain
  have low := Bool.and_eq_true_iff.mp checks.1
  have rest := Bool.and_eq_true_iff.mp checks.2
  have high := Bool.and_eq_true_iff.mp rest.1
  have order := Bool.and_eq_true_iff.mp rest.2
  exact ⟨of_decide_eq_true low.1, of_decide_eq_true order.1, of_decide_eq_true high.2⟩

def main (args : List String) : IO Unit := do
  if args == ["fixtures"] then
    let raw ← IO.ofExcept (Lean.Json.parse r#"{"low":1,"high":2,"notify":[{"name":"Jo"}]}"#)
    for (wire, expected) in [(raw, ""), (raw.setObjVal! "note" .null, "none")] do
      let cmd ← IO.ofExcept (decodeCommand limits wire)
      unless cmd.2.2.1 == expected && (limits.validate cmd).isOk do
        throw (IO.userError "normalization mismatch")
    for (low, high) in [(1, 10000), (2, 2), (10, 3), (0, 10001), (0, -1)] do
      for note in ["", "🍎🍎🍎🍎", "🍎🍎🍎🍎x"] do
        for count in [0, 1, 3, 4] do
          let cmd : Record SetLimits.shape := (low, high, note, List.replicate count ("Sam", ()), ())
          let codes := (limits.violations cmd).map (·.code)
          IO.println (Lean.Json.mkObj [("command", encode SetLimits.shape cmd),
            ("codes", Lean.toJson codes)]).compress
  else
    stockApp.exportVerified
