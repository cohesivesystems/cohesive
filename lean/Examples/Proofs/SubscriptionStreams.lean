import Examples.OrderSplit
import Examples.LoadSearch

/-! The maintenance graph and temporal observations share the same change inputs. -/
namespace SubscriptionStreamChecks
open Cohesive Cohesive.Portable Cohesive.Portable.InteractionGraph OrderSplit
open scoped Cohesive.ExpressionSyntax Cohesive.RelationSyntax

private def scope : IR.Ref := ⟨"sales", 4⟩
private def window : Temporal.Window := ⟨0, 10, 5, by decide⟩
private def old : Record customers.row := ("19", "17", "Grace", ())
private def newRow : Record customers.row := ("19", "C", "Ada", ())

-- Two destinations and a second consumer all see the same source. Only
-- the publication and settlement nodes belong to a particular consumer.
#guard (show Except String Bool from do
  let inputScan ← orderChanges
  let (_, flows) ← syncOrders.graph
  let other ← localOrders.changes orders
  let renamed ← { syncOrders with source := "other" }.changes orders
  let edges := flows.filter (fun (f : Flow) => f.declaration.origin == .stream inputScan.source)
  return inputScan.source == other.source && renamed.source.target != inputScan.source.target &&
    (← syncOrders.streams).map Prod.fst == ["lines", "orders", "products"] &&
    edges.size == 2 && edges.all fun (f : Flow) =>
      f.source.payload == some (.object inputScan.source.fields) && f.sink.payload == f.source.payload
  ) matches .ok true

-- Both copies of an exact retry agree. Equal mutations with separate
-- identities survive. The recording cut and the exclusive upper bound apply.
#guard (show Except String Bool from do
  let inputScan ← orderChanges
  let observe ← syncOrders.observeChanges orders scope "sales"
  let a := observe "insert" ⟨1, 1⟩ (.insert old)
  let b := observe "update" ⟨2, 3⟩ (.update old newRow)
  let c := observe "delete" ⟨3, 5⟩ (.delete newRow)
  let late := observe "late" ⟨1, 6⟩ (.insert old)
  let future := observe "future" ⟨10, 5⟩ (.insert old)
  let product ← syncOrders.observeChanges products scope "sales"
  let other := product "insert" ⟨1, 1⟩ (.insert ("A", "Atlas", ()))
  let facts := [a, b, b, { b with occurrence := "again" }, c, late, future, other]
  return (inputScan.during scope "sales" window facts).toOption.any (fun (rows : Array (Temporal.Row inputScan.result)) =>
    rows.map (·.origin.occurrence) == #["insert", "update", "again", "delete"]) &&
    (inputScan.input scope "other" a matches .error .foreignScope) &&
    (inputScan.input scope "sales" { b with occurrence := "" } matches .error .missingOccurrence)
  ) matches .ok true

-- The visible after image agrees. The missing or altered before image
-- still conflicts with the original evidence, even outside the visible cut.
#guard (show Except String Bool from do
  let projected ← replacements
  let observe ← syncOrders.observeChanges orders scope "sales"
  let a := observe "m" ⟨1, 1⟩ (.update old newRow)
  let b := observe "m" ⟨1, 1⟩ (.insert newRow)
  let c := observe "delete" ⟨2, 2⟩ (.delete newRow)
  let visible := projected.during scope "sales" window [a, c]
  return visible.toOption.any (fun (rows : Array (Temporal.Row projected.result)) => rows.toList.map (fun row =>
      encodeValue (.object projected.result) row.value) ==
        [Lean.Json.mkObj [("current", encodeValue (.object customers.row) newRow)],
         Lean.Json.mkObj [("current", Lean.Json.null)]]) &&
    (projected.during scope "sales" window [a, b] matches .error (.conflict _)) &&
    (projected.during scope "sales" window [a, { a with time := ⟨1, 6⟩ }] matches .error (.conflict _))
  ) matches .ok true

-- A catalog may contain extra collections. Only roles used by the
-- maintained relation are sources, even when given a valid catalog path.
private def visitsOnly := subscription "visits" {
  maintain := .view LoadSearch.visits ⟨"visits", 1⟩ "test"
  source := "dispatch"
  settlement := .cursor
}
private def loads : Path LoadSearch.Inputs (.collection LoadSearch.Load) := path% loads
#guard visitsOnly.changes loads matches .error "unused subscription input loads"

private def stops : Path LoadSearch.Inputs (.collection LoadSearch.Stop) := path% stops
#guard (show Except String Bool from do
  let inputScan ← LoadSearch.changes.changes stops
  let .changes c := inputScan.source | return false
  let observe ← LoadSearch.changes.observeChanges stops scope "sales"
  let noKey := observe "bad" ⟨1, 1⟩ (.insert ("", "A", 1, "F", ()))
  let noOwner := observe "bad" ⟨1, 1⟩ (.delete ("v", "", 1, "F", ()))
  let fact := observe "move" ⟨1, 1⟩
    (.update ("v", "A", 1, "F", ()) ("v", "B", 1, "F", ()))
  let invalid := fun (contract : Storage.ChangeInput) =>
    inputScan.input scope "sales" ⟨scope, "sales", "move", ⟨1, 1⟩, .changes contract, (none, none, ())⟩
  let stale := StreamRelation.scan (.changes { c with target.revision := 3 })
  let unscoped := StreamRelation.scan (.changes { c with owner? := none })
  return c.key == "id" && c.owner? == some "loadId" &&
    (inputScan.input scope "sales" fact matches .ok (some _)) &&
    (inputScan.input scope "sales" noKey matches .error .contract) &&
    (inputScan.input scope "sales" noOwner matches .error .contract) &&
    (invalid c matches .error .contract) &&
    (stale.input scope "sales" fact matches .error .contract) &&
    (unscoped.input scope "sales" fact matches .error .contract)
  ) matches .ok true

end SubscriptionStreamChecks
