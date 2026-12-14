import Examples.Proofs.Demand
import Cohesive.Syntax.Workflow

open Cohesive Fulfillment
open Lean (Json toJson)
open scoped Cohesive.RelationSyntax

-- Each suite emits the unmodified model once. Only the separate oracle stream
-- contains inputs and expected values. Neither crosses the artifact boundary.
private def failure : Catalog.QueryError → Json
  | .overflow name => Json.mkObj [("overflow", .str name)]
  | .empty name => Json.mkObj [("empty", .str name)]
  | .cardinality name n => Json.mkObj [("cardinality", toJson (name, n))]

private def suite (id : String) (q : Catalog.Plan sources a r)
    (inputs : List (String × sources.Snapshot × Record a)) : IO Unit := do
  let model ← IO.ofExcept (q.lowerQuery id 1 location%)
  let cases := inputs.map fun (partition, snapshot, args) =>
    let request := Json.mkObj [("args", encode a args), ("rows", encode sources.snapshotShape snapshot.rows)]
    let expected := match q.eval snapshot partition args with
      | .ok rows => Json.mkObj [("rows", toJson (rows.map (encode r)))]
      | .error e => Json.mkObj [("error", failure e)]
    Json.mkObj [("partition", .str partition), ("request", request), ("expected", expected)]
  IO.println (Json.mkObj [("model", .str model.compress), ("cases", toJson cases)]).compress

private def matrix : List (String × sources.Snapshot × Record DemandFilter) :=
  ["west", "east"].flatMap fun part =>
    ["A", "B", "C", "D"].flatMap fun id =>
      (List.range 11).map fun minimum => (part, withItems, id, Int.ofNat minimum, ())

private def orders := relation sources fun p : DemandFilter => {
  from o in Order where o.status == .draft && o.id == p.orderId
  select { id := o.id, status := o.status, next := p.minimum + 1 }
}

-- A narrower request has no dependency on quantity, released or inventory.
private def reservationIds := relation sources fun p : (shape { id : text }) => {
  from r in Reservation where r.orderId == p.id
  select { reservationId := r.id }
}

def main : IO Unit := do
  let edge : List (String × sources.Snapshot × Record DemandFilter) :=
    [[Int64.maxValue.toInt, 1, -1], [Int64.maxValue.toInt, 1],
     [Int64.minValue.toInt, -1], [-2, 1], [], [3, 3, 3]].map fun ns =>
       ("west", quantities ns, "A", 0, ())
  suite "active" activeDemand (matrix ++ edge)
  suite "correlated" correlatedDemand (matrix ++ edge)
  suite "fulfillment/order-coverage" orderCoverage matrix
  suite "joined" demandWithStock matrix
  suite "global" skuTotals [("west", fixture, "A", "X", ()), ("east", fixture, "C", "X", ())]
  let byOrder := ["west", "east"].flatMap fun part =>
    ["A", "B", "C"].map fun id => (part, withItems, id, ())
  suite "historical" availability.plan byOrder
  suite "reservationIds" reservationIds byOrder
  suite "stats" stats (matrix ++ edge)
  suite "spread" spread edge
  suite "exists" hasDemand matrix
  suite "scalar" singleSku matrix
  suite "joinSingle" joinSingle matrix
  suite "lineCount" lineCount matrix
  suite "report" report matrix
  suite "orders" orders matrix
