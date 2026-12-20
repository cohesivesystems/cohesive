import Examples.OrderSplit

/-! Rebuild every prefix independently, including the intermediate state
where two roots still support the old customer and one supports the new. -/
open Cohesive OrderSplit

#guard subscription.isOk
#guard (Synchronization.subscribe "" "sales" "events" "warehouse" .cursor).toOption.isNone
#guard (Synchronization.subscribe "orders" "sales" "db/url" "warehouse" .explicit).toOption.isNone
#guard (Synchronization.subscribe "orders" (String.ofList (List.replicate 129 's'))
  "events" "warehouse" .explicit).toOption.isNone

#guard maintenance.toOption.any fun (nodes, flows) =>
  nodes.size == 16 && flows.size == 17 &&
  (nodes.filter fun c => c.node matches .changes _).size == 3

#eval show IO Unit from do
  let [a, b, _] := fixture.1 | throw (IO.userError "expected three orders")
  let newOrder : Record customers.row := ("19", "C", "Ada", ())
  let renameA : Record customers.row := ("17", "17", "Hopper", ())
  let renameB : Record customers.row := ("18", "17", "Hopper", ())
  let initial ← IO.ofExcept replay
  -- Both contributors change within one page. No transient conflict escapes.
  let page₃ ← IO.ofExcept (Synchronization.page orders 2 [.update a renameA, .update b renameB])
  let page₄ ← IO.ofExcept (Synchronization.page orders 3 [.delete newOrder])
  let pages := initial.pages ++ [page₃, page₄]
  let step₁ := orders.write [a, b, newOrder] fixture
  let step₂ := products.write [("A", "Map", ()), ("B", "Bolt", ())] step₁
  let step₃ := orders.write [renameA, renameB, newOrder] step₂
  let step₄ := orders.write [renameA, renameB] step₃
  IO.println (Lean.toJson (← IO.ofExcept plan)).compress
  IO.println (Lean.toJson (← IO.ofExcept (Synchronization.replay (db := Sales) fixture pages))).compress
  for snapshot in [fixture, step₁, step₂, step₃, step₄] do
    IO.println (← IO.ofExcept (Migration.evalAll destinations snapshot)).compress
