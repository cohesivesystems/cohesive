import Examples.Inventory

/-!
# Check the linked transition without inspecting a wire encoding

These checks exercise the actual inventory command and an external-key
command whose input and observation intentionally share a field name.
-/
open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

namespace PortableTransition

private def subtracts : {k : Scalar} → IR.Transition.Term k → Bool
  | .integer, .sub (.field (.left "available")) (.field (.right "quantity")) => true
  | _, _ => false

private def linkedInventory : Bool := Id.run do
  let .ok doc := inventory.lower | return false
  let d := doc.definition
  let .declared owner "sku" "partition" := d.subject | return false
  let .emit _ (.branch _ (.set take (.ret reserved)) (.set put (.ret released))) := d.body
    | return false
  return doc.target == ⟨inventory.id, inventory.revision⟩ && doc.source == inventory.source &&
    owner == ⟨InventoryItem.id, InventoryItem.revision⟩ &&
    d.outputs == .closed StockChanged StockOutcome &&
    d.input.fields.map (·.spec) == [StockQuantity] &&
    d.guards.map (·.2.id) == ["invalidQuantity", "insufficientStock", "capacityExceeded"] &&
    d.outcomeIds == StockOutcome.cases.map Prod.fst &&
    take.name == "available" && subtracts take.value && put.name == take.name &&
    reserved.id == "reserved" && released.id == "released"

#guard linkedInventory

-- Exercise exact enum membership, predicate types and event projections.
example : True := by
  fail_if_success
    let _ : IR.Transition.Outcome (.closed StockChanged StockOutcome) := .closed reserve
  fail_if_success
    let _ : IR.Transition.Emission (.closed StockChanged StockOutcome) := .record .nil
  fail_if_success
    let _ : IR.Transition.Term .flag := .eq (.lit (k := .integer) 1) (.lit (k := .text) "1")
  trivial

private def Row := shape { n : integer }
private abbrev owner : Binding Row := .external "counter"
private def counter : Command owner Row where
  id := "counter/replace"
  revision := 1
  source := location%
  input := {
    defaults := [.missing (path% n) 1, .nullValue (path% n) 2]
    rules := [⟨"positive", "Expected a positive value.", .predicate (path% n) (.le (.lit 1) (.right .here))⟩] }
  action := transition {
    require entity.n <= cmd.n else "smaller";
    if cmd.n == entity.n then { return "same" } else {
      set n := cmd.n;
      emit "changed";
      return "changed"
    }
  }

private def checkCounter : Bool := Id.run do
  let .ok doc := counter.lower | return false
  let d := doc.definition
  let [(.le (.field (.left "n")) (.field (.right "n")), _)] := d.guards | return false
  let [r] := d.rules | return false
  return d.defaults.map (·.trigger) == [.missing, .nullValue] &&
    r.check == .predicate (.le (.lit 1) (.field "n")) &&
    d.outcomeIds == ["smaller", "same", "changed"]

#guard checkCounter

private def linked (op : Command owner Row) : Bool :=
  let group : EntityModule := {
    schema := Row, root := owner, invariant := .lit true, transitions := [counter] }
  let app : Application := {
    id := "test", revision := 1, partition := "local", repository := .atomicEntity
    entities := [group]
    apis := [{ endpoints := [.decision "replace" "/counter/{id}" op [("smaller", 409), ("same", 200), ("changed", 200)]] }] }
  app.checkLinks.isOk

#guard linked {counter with source := "moved.lean:1"}
#guard !(linked {counter with input := {counter.input with defaults := counter.input.defaults.reverse}})
#guard !(linked {counter with input := {counter.input with rules := []}})
#guard !(linked {counter with action := {counter.action with
  guards := [(.le (.right .here) (.left .here), .lit "smaller")]}})

-- Unsupported values and operations must fail before serialization.
private def invalid (v : Expr Row Row integer) : Bool :=
  let op : Command owner Row := {counter with action := {counter.action with body := .set .here v (.ret (.lit "ok"))}}
  !op.lower.isOk

#guard invalid (.lit (Int64.maxValue.toInt + 1))
#guard invalid (.get .here .snapshot)
#guard !invalid (.lit Int64.minValue.toInt)

end PortableTransition
