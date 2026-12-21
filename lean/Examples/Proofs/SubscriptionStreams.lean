import Examples.OrderSplit
import Examples.LoadSearch

/-! The maintenance graph and temporal observations share the same change inputs. -/
namespace SubscriptionStreamChecks
open Cohesive Cohesive.Portable Cohesive.Portable.InteractionGraph OrderSplit
open scoped Cohesive.ExpressionSyntax Cohesive.RelationSyntax

private def scope := sales.schema
private def window : Temporal.Window := ⟨0, 10, 5, by decide⟩
private def old : Record customers.row := ("19", "17", "Grace", ())
private def newRow : Record customers.row := ("19", "C", "Ada", ())

-- Two destinations and a second consumer all see the same source. Only
-- the publication and settlement nodes belong to a particular consumer.
#guard (show Except String Bool from do
  let inputScan := orderChanges
  let (_, flows) ← syncOrders.graph
  let other ← localOrders.changes customers.root
  let renamed ← { syncOrders with source := "other" }.changes customers.root
  let edges := flows.filter (fun (f : Flow) => f.declaration.origin == .stream inputScan.source)
  return inputScan.source == other.source && renamed.source.target != inputScan.source.target &&
    (← syncOrders.streams).map Prod.fst == ["lines", "orders", "products"] &&
    edges.size == 2 && edges.all fun (f : Flow) =>
      f.source.payload == some (.object inputScan.source.fields) && f.sink.payload == f.source.payload
  ) matches .ok true

-- Both copies of an exact retry agree. Equal mutations with separate
-- identities survive. The recording cut and the exclusive upper bound apply.
#guard (show Except String Bool from do
  let inputScan := orderChanges
  let observe := orders.observe scope "sales"
  let a := observe "insert" ⟨1, 1⟩ (.insert old)
  let b := observe "update" ⟨2, 3⟩ (.update old newRow)
  let c := observe "delete" ⟨3, 5⟩ (.delete newRow)
  let late := observe "late" ⟨1, 6⟩ (.insert old)
  let future := observe "future" ⟨10, 5⟩ (.insert old)
  let product := (sales.input products).observe scope "sales"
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
  let projected := replacements
  let observe := orders.observe scope "sales"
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

private def visitsOnly := subscription "visits" {
  maintain := .view LoadSearch.visits ⟨"visits", 1⟩ "test"
  source := LoadSearch.dispatch
  settlement := .cursor
}
-- A standalone visit would interpret a locally scoped stop key as global.
#guard visitsOnly.lower matches .error "stops: source owner loadId differs from maintenance owner <none>"
-- A declared source can have more roles than the consumer needs.
#guard LoadSearch.numbers.changes LoadSearch.visits.root matches .error "unused subscription input stops"
#guard (do
  let a ← LoadSearch.numbers.changes LoadSearch.loadNumbers.root
  let b ← LoadSearch.keys.changes LoadSearch.loadKeys.root
  let input := LoadSearch.dispatch.input (path% loads)
  return a.source == b.source && a.source == input.changes.source &&
    (← LoadSearch.numbers.lower).sourceSchema? == some LoadSearch.dispatch.schema
  ) matches .ok true

private def wrongKey : ChangeCatalog := {
  db := LoadSearch.Inputs
  schema := LoadSearch.dispatch.schema
  name := LoadSearch.dispatch.name
  roles := [{ path := path% loads, key := path% reference }]
}
#guard { LoadSearch.numbers with source := wrongKey }.lower matches
  .error "loads: source key reference differs from maintenance key id"
#guard { LoadSearch.numbers with source := sales }.lower matches
  .error "change catalog layout differs from maintenance input"
private def missing : ChangeCatalog := { wrongKey with roles := [], distinct := by decide }
#guard { LoadSearch.numbers with source := missing }.lower matches .error "missing change role loads"
private def staleSales : ChangeCatalog := { sales with schema := ⟨"sales", 5⟩ }
#guard { syncOrders with source := staleSales }.lower matches
  .error "change catalog revision differs from migration source"
#guard (do
  let inferred ← { syncOrders with source := sales.name }.lower
  return Lean.toJson inferred == Lean.toJson (← syncOrders.lower)) matches .ok true

#guard (show Except String Bool from do
  let inputScan := LoadSearch.stopInput.changes
  let .changes c := inputScan.source | return false
  let scope := LoadSearch.dispatch.schema
  let observe := LoadSearch.stopInput.observe scope "ops"
  let noKey := observe "bad" ⟨1, 1⟩ (.insert ("", "A", 1, "F", ()))
  let noOwner := observe "bad" ⟨1, 1⟩ (.delete ("v", "", 1, "F", ()))
  let fact := observe "move" ⟨1, 1⟩
    (.update ("v", "A", 1, "F", ()) ("v", "B", 1, "F", ()))
  let invalid := fun (contract : Storage.ChangeInput) =>
    inputScan.input scope "ops" ⟨scope, "ops", "move", ⟨1, 1⟩, .changes contract, (none, none, ())⟩
  let stale := StreamRelation.scan (.changes { c with target.revision := 3 })
  let unscoped := StreamRelation.scan (.changes { c with owner? := none })
  return c.key == "id" && c.owner? == some "loadId" &&
    (inputScan.input scope "ops" fact matches .ok (some _)) &&
    (inputScan.input scope "ops" noKey matches .error .contract) &&
    (inputScan.input scope "ops" noOwner matches .error .contract) &&
    (invalid c matches .error .contract) &&
    (stale.input scope "ops" fact matches .error .contract) &&
    (unscoped.input scope "ops" fact matches .error .contract)
  ) matches .ok true

-- Same-shape roles remain distinct even when keys, times and mutation IDs agree.
private def facilities : ChangeCatalog := {
  db := shape {
    pickup : .collection LoadSearch.Facility, dropoff : .collection LoadSearch.Facility
  }
  schema := ⟨"transfers", 1⟩
  name := "transfers"
  roles := [{path := path% pickup, key := path% id}, {path := path% dropoff, key := path% id}]
}
private def pickup := facilities.input (path% pickup)
private def dropoff := facilities.input (path% dropoff)
private def previous := relation {
  from c in pickup.changes
  select { previous := c.before }
}
private def renamed := relation { from p in previous select { original := p.previous } }
#guard renamed.source == pickup.changes.source
#guard renamed.result == shape { original : .optional LoadSearch.Facility }
#guard replacements.result == shape { current : .optional customers.row }
#guard (let scope := facilities.schema
        let p := pickup.observe scope "region" "edit" ⟨2, 3⟩ (.delete ("1", "Depot", ()))
        let d := dropoff.observe scope "region" "edit" ⟨2, 3⟩ (.delete ("1", "Depot", ()))
        (renamed.during scope "region" window [p, d]).toOption.any fun rows =>
          rows.map (·.origin.identity) == #[p.identity] && p.identity != d.identity)

-- Invalid fields fail in the ordinary binder. A previously valid path
-- through a different source cannot supply an undeclared role or wrong image.
example : True := by
  fail_if_success
    let _ := missing.input (path% loads)
  fail_if_success
    let _ := relation { from c in orders.changes select { current := c.missing } }
  fail_if_success
    let _ := orders.observe scope "sales" "bad" ⟨1, 1⟩ (.insert ("A", "Atlas", ()))
  fail_if_success
    let _ : ChangeCatalog := {
      db := Sales, name := "sales", schema := sales.schema
      roles := [{ path := path% orders, key := path% id },
                { path := path% orders, key := path% customerId }]
    }
  trivial

end SubscriptionStreamChecks
