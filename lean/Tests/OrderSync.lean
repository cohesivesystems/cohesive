import Cohesive.Adapters.ChangeFeed
import Examples.OrderSplit

/-! Rebuild every prefix independently, including the intermediate state
where two roots still support the old customer and one supports the new. -/
open Cohesive OrderSplit

#guard deployment.isOk
#guard { syncOrders with name := "" }.lower.toOption.isNone
#guard { syncOrders with revision := 0 }.lower.toOption.isNone
#guard { syncOrders with source := String.ofList (List.replicate 129 's') }.lower.toOption.isNone
#guard { syncOrders with maintain := .migration [extract.extent, extract.extent] }.lower.toOption.isNone
#guard (syncOrders.realize {
  source := .postgres "db/url", publication := .postgres "warehouse" }).toOption.isNone

-- Placement cannot alter the authored subscription. Compare its complete lowered IR.
#guard (do
  let localSpec ← deployment
  let remote ← syncOrders.realize {
    source := .postgres "upstream", publication := .postgres "reports" }
  return Lean.toJson localSpec.subscription == Lean.toJson remote.subscription &&
    Lean.toJson localSpec.placement != Lean.toJson remote.placement) matches .ok true

#guard syncOrders.graph.toOption.any fun (nodes, flows) =>
  nodes.size == 16 && flows.size == 17 &&
  (nodes.filter fun c => c.node matches .changes _).size == 3

-- Each physical input is bound once even though two destinations consume
-- orders. Changing from a shared log to three feeds preserves the consumer.
#guard (do
  let catalog ← deployment
  let feeds := (← plan).postgres.map fun t =>
    changeFeed (Postgres.logicalReplication t { publication := t.table ++ "_pub", slot := t.table ++ "_slot" })
  let independent ← syncOrders.realize {
    source := .feeds feeds, publication := .postgres "warehouse" }
  return feeds.length == 3 &&
    Lean.toJson catalog.subscription == Lean.toJson independent.subscription) matches .ok true

-- A second reader shares the feeds, but has its own publication and owes no receipts.
#guard (do
  let (nodes, _) ← syncOrders.graph
  let (other, links) ← {syncOrders with name := "audit", settlement := .cursor}.graph
  let feeds := fun (xs : Array Portable.InteractionGraph.Computation) =>
    (xs.map Portable.InteractionGraph.Computation.node).filter fun (n : Portable.InteractionGraph.Node) => n matches .changes _
  return feeds nodes == feeds other && links.size == 14 &&
    !(other.any fun c => c.node matches .subscription _) &&
    nodes.back?.map Portable.InteractionGraph.Computation.node != other.back?.map Portable.InteractionGraph.Computation.node) matches .ok true

#eval show IO Unit from do
  let [a, b, _] := fixture.1 | throw (IO.userError "expected three orders")
  let newOrder : Record customers.row := ("19", "C", "Ada", ())
  let renameA : Record customers.row := ("17", "17", "Hopper", ())
  let renameB : Record customers.row := ("18", "17", "Hopper", ())
  let initial ← IO.ofExcept replay
  -- Both contributors change within one page. No transient conflict escapes.
  let page₃ ← IO.ofExcept (Synchronization.page customers.root 2 [.update a renameA, .update b renameB])
  let page₄ ← IO.ofExcept (Synchronization.page customers.root 3 [.delete newOrder])
  let pages := initial.pages ++ [page₃, page₄]
  let step₁ := customers.root.write [a, b, newOrder] fixture
  let step₂ := products.write [("A", "Map", ()), ("B", "Bolt", ())] step₁
  let step₃ := customers.root.write [renameA, renameB, newOrder] step₂
  let step₄ := customers.root.write [renameA, renameB] step₃
  IO.println (Lean.toJson (← IO.ofExcept plan)).compress
  IO.println (Lean.toJson (← IO.ofExcept (Synchronization.replay (db := Sales) fixture pages))).compress
  for snapshot in [fixture, step₁, step₂, step₃, step₄] do
    IO.println (← IO.ofExcept (Migration.evalAll destinations snapshot)).compress
