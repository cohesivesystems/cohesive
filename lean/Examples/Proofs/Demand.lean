import Examples.Demand

open Cohesive
open scoped Cohesive.RelationSyntax

namespace Fulfillment

private def fixture : sources.Snapshot := ⟨([
  ("r1", "west", "A", "X", 2, false, ()),
  ("r2", "west", "B", "X", 4, false, ()),
  ("r1", "east", "A", "X", 9, false, ()),
  ("r5", "west", "A", "Y", 1, false, ()),
  ("r3", "west", "A", "X", 3, false, ()),
  ("r4", "west", "A", "X", 7, true, ())], [], [
  ("A", "west", OrderStatus.member "draft", ()),
  ("B", "west", OrderStatus.member "draft", ()),
  ("C", "west", OrderStatus.member "draft", ()),
  ("A", "east", OrderStatus.member "draft", ())], ())⟩

-- X remains first, even though its occurrences straddle Y. Releasing seven
-- units leaves five across two lines. Neither B nor east contributes.
example : (runQuery activeDemand fixture "west" { orderId := "A", minimum := 0 }) =
    .ok [("A", "X", 5, 2, ()), ("A", "Y", 1, 1, ())] := rfl
example : (runQuery activeDemand fixture "west" { minimum := 5, orderId := "A" }) =
    .ok [("A", "X", 5, 2, ())] := rfl
example : (runQuery correlatedDemand fixture "east" { orderId := "A", minimum := 0 }) =
    .ok [("A", "X", 9, 1, ())] := rfl

-- Compare the entire ordered result, rejecting errors on either side.
private def agree (partition orderId : String) (minimum : Int) : Bool :=
  match activeDemand.eval fixture partition (orderId, minimum, ()),
        correlatedDemand.eval fixture partition (orderId, minimum, ()) with
  | .ok xs, .ok ys => (xs : List (String × String × Int × Int × Unit)) == ys
  | _, _ => false

#guard ["east", "west"].all fun part => ["A", "B", "C", "D"].all fun id =>
  (List.range 11).all fun n => agree part id n

example : (runQuery orderDemand fixture "west" { orderId := "C", minimum := 0 }) =
    .ok [("C", [], ())] := rfl
example : (runQuery orderDemand fixture "west" { orderId := "D", minimum := 0 }) =
    .ok [] := rfl
example : (runQuery orderDemand fixture "west" { orderId := "A", minimum := 5 }) =
    .ok [("A", [("A", "X", 5, 2, ())], ())] := rfl
example : (runQuery skuTotals fixture "west" { sku := "X", orderId := "A" }) =
    .ok [(5, 2, ())] := rfl
example : (runQuery skuTotals fixture "west" { orderId := "C", sku := "X" }) =
    .ok [(0, 0, ())] := rfl

-- Correlate across several parents and compare to an uncorrelated invocation.
private def hasDemand := relation sources fun p : DemandFilter => {
  from o in Order
  with own := exists activeDemand { minimum := p.minimum, orderId := o.id }
  with fixed := exists activeDemand { orderId := p.orderId, minimum := p.minimum }
  select { id := o.id, own := o.own, fixed := o.fixed }
}

example : (runQuery hasDemand fixture "west" { orderId := "A", minimum := 5 }) =
    .ok [("A", true, true, ()), ("B", false, true, ()), ("C", false, true, ())] := rfl

private def singleSku := relation sources fun p : DemandFilter => {
  from o in Order where o.id == p.orderId
  with line := scalar activeDemand { orderId := o.id, minimum := p.minimum }
  select { sku := o.line.sku }
}

example : singleSku.eval fixture "west" ("C", 0, ()) = .error (.cardinality "line" 0) := rfl
example : singleSku.eval fixture "west" ("A", 0, ()) = .error (.cardinality "line" 2) := rfl
example : singleSku.eval fixture "west" ("B", 0, ()) = .ok [("X", ())] := rfl

private def stats := relation sources fun p : DemandFilter => {
  from r in Reservation where r.orderId == p.orderId
  aggregate {
    skus := countDistinct(r.sku), active := count() where r.released == false,
    units := sum(r.quantity) where r.released == false,
    released := any(r.released), covered := all(p.minimum <= r.quantity)
  }
}

example : stats.eval fixture "west" ("A", 1, ()) = .ok [(2, 3, 6, true, true, ())] := rfl
example : stats.eval fixture "west" ("C", 1, ()) = .ok [(0, 0, 0, false, true, ())] := rfl

private def spread := relation sources fun p : DemandFilter => {
  from r of activeLines
  aggregate { low := min(r.quantity), high := max(r.quantity), mean := avgFloor(r.quantity) }
}

example : spread.eval fixture "west" ("C", 0, ()) = .error (.empty "low") := rfl

-- Synthetic signed integers exercise the aggregate contract independently
-- of reservation validation. The intermediate prefix is allowed to overflow.
private def quantities (xs : List Int) : sources.Snapshot :=
  ⟨(xs.map (fun n => ("r", "west", "A", "X", n, false, ())), [], [], ())⟩

example : spread.eval (quantities [-2, 1]) "west" ("A", 0, ()) =
    .ok [(-2, 1, -1, ())] := rfl
example : activeDemand.eval (quantities [Int64.maxValue.toInt, 1, -1]) "west" ("A", 0, ()) =
    .ok [("A", "X", Int64.maxValue.toInt, 3, ())] := rfl
example : activeDemand.eval (quantities [Int64.minValue.toInt, -1]) "west" ("A", 0, ()) =
    .error (.overflow "units") := rfl
example : correlatedDemand.eval (quantities [Int64.maxValue.toInt, 1]) "west" ("A", 0, ()) =
    .error (.overflow "units") := rfl

/-- error: select a group key or reduce the row with an aggregate -/
#guard_msgs in
example := relation sources fun p : DemandFilter => {
  from r in Reservation groupBy { sku := r.sku } into g
  aggregate { invalid := r.quantity }
}

/-- error: missing query argument 'minimum' -/
#guard_msgs in
example := runQuery activeDemand fixture "west" { orderId := "A" }

/-- error: duplicate query argument 'minimum' -/
#guard_msgs in
example := runQuery activeDemand fixture "west" { orderId := "A", minimum := 1, minimum := 2 }

/-- error: unexpected query argument 'scope' -/
#guard_msgs in
example := runQuery activeDemand fixture "west" { orderId := "A", minimum := 0, scope := "east" }

example : True := by
  fail_if_success
    let _ := relation sources fun p : DemandFilter => {
      from r in Reservation groupBy {} into g aggregate { n := count() } }
  fail_if_success
    let _ := runQuery activeDemand fixture "west" { id := "A", minimum := 0 }
  fail_if_success
    let _ := runQuery activeDemand fixture "west" { orderId := "A", minimum := "0" }
  fail_if_success
    let _ := relation sources fun p : DemandFilter => {
      from r in Reservation where r.orderId == outer.id select { sku := r.sku } }
  fail_if_success
    let _ := relation sources fun p : DemandFilter => {
      from r in Reservation aggregate { bad := sum(r.sku) } }
  fail_if_success
    let _ := relation sources fun p : DemandFilter => {
      from r in Reservation groupBy { sku := r.sku } into g
      aggregate { bad := g.orderId } }
  fail_if_success
    let _ := relation sources fun p : DemandFilter => {
      from o in Order with totals := scalar skuTotals { orderId := o.id }
      select { units := o.totals.units } }
  fail_if_success
    let _ := relation sources fun p : DemandFilter => {
      from o in Order with id := collect activeLines { orderId := o.id, minimum := 0 }
      select { id := o.id } }
  trivial

end Fulfillment
