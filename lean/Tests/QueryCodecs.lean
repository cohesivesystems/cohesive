import Cohesive.Syntax.Workflow
import Examples.Proofs.Demand

/-!
# Shared logical query vectors

Use one snapshot and request for all queries. Together they exercise
every node, measure and observation mode. Expected rows come from the Lean
interpreter and stay outside the definition.
-/
open Cohesive Fulfillment
open Lean (Json toJson)

private def args : Record DemandFilter := ("A", 0, ())

private def vector (id : String) (q : Catalog.Plan sources DemandFilter r) :
    Except String (String × Json) := do
  let model ← q.lowerQuery id 1 location%
  let observations ← (q.eval withItems "west" args).mapError fun _ => s!"{id}: expected successful query"
  return (id, Json.mkObj [("model", model), ("rows", toJson (observations.map (encode r)))])

open scoped Cohesive.ExpressionSyntax

private def vectors : Except String Json := do
  let queries := [← vector "coverage" orderCoverage, ← vector "correlated" correlatedDemand,
    ← vector "stats" stats, ← vector "spread" spread, ← vector "exists" hasDemand,
    ← vector "paged" (activeDemand.page {
      orderBy := [.number (path% units) .desc (some (path% minimum)),
                  .string (path% sku) .asc (some (path% orderId))]
      limit := 2 })]
  let request := Json.mkObj [("args", encode DemandFilter args),
    ("rows", encode sources.snapshotShape withItems.rows)]
  return Json.mkObj [("queries", Json.mkObj queries), ("partition", .str "west"), ("request", request)]

#eval do
  IO.println (← IO.ofExcept vectors).compress
