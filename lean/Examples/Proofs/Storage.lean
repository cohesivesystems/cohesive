import Examples.Mixed

/-! Exercise storage routing independently of the host, then verify that the
executable profile accepts exactly the supported subset. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax
namespace StorageTests

private def failure : Except E α → Option E
  | .error reason => some reason
  | .ok _ => none

private def reservationKey : EntityKey Reservation := ⟨"local", "r1"⟩
private def bySku : Storage.Partition Reservation.schema.shape := .field (path% sku)
private def byKey : Storage.Partition Reservation.schema.shape :=
  .pair (.field (path% partition)) (.field (path% id))

example : ((fun r => r.sku) : Storage.Partition Reservation.schema.shape) = bySku := rfl
example : ((fun r => { scope := r.partition, id := r.id }) :
    Storage.Partition Reservation.schema.shape) = byKey := rfl
example : ((fun r => { kind := "line", scope := r.partition, id := r.id }) :
    Storage.Partition Reservation.schema.shape) = .pair (.fixed "line") byKey := rfl
example : reservationItem = Reservation.references (path% sku) InventoryItem := rfl

-- A known SKU suffices on writes. The reservation ID alone cannot recover it.
#guard (bySku.write "local" Reservation (sample "local")).toOption == some ["sku1"]
#guard failure (bySku.point "local" reservationKey) == some (.pointNeedsField ["sku"])
#guard (byKey.point "local" reservationKey).toOption == some ["local", "r1"]
#guard (byKey.write "local" Reservation (sample "local")).toOption == some ["local", "r1"]
#guard failure (byKey.point "local" (EntityKey.mk (entity := Reservation) "local" "")) ==
  some .invalidKey

-- Reusing a physical key across two scopes never changes the logical address.
private def literal : Storage.Partition Reservation.schema.shape := .fixed "local"
#guard failure (literal.write "local" Reservation (sample "east")) == some .outsideScope
#guard failure (literal.point "east" reservationKey) == some .outsideScope
#guard failure (Storage.Partition.resolve Reservation none (.fixed "")) == some .emptyComponent

example : True := by
  fail_if_success
    let _ := store Reservation stockAccount (partitionBy := fun r => r.quantity)
  fail_if_success
    let _ := store Reservation stockAccount (partitionBy := fun r => { x := r.id, x := r.sku })
  fail_if_success
    let _ := store Reservation stockAccount (partitionBy := fun r => { x := other.sku })
  fail_if_success
    let _ := store Reservation stockAccount (partitionBy := .field (path% quantity))
  fail_if_success
    let _ := store InventoryItem stockAccount (partitionBy := .field (path% orderId))
  fail_if_success
    let _ := store Reservation stockAccount (indexes := [path% quantity])
  trivial

private def pg := Resource.postgres database
private def localWith (bindings : List Storage.Binding) :=
  realize service { localInfra with placements := bindings }
private def localLine := store Reservation pg
private def item := store InventoryItem stockAccount (independent := independentReads)

-- Reordering declarations cannot change application order or the inherited owner.
#guard mixed.storagePlan.toOption == some [
  ⟨⟨Order.id, Order.revision⟩, "primary", "local", [.scope], .declared, [], []⟩,
  ⟨item.subject, "inventory", "local", [.scope], .declared, independentReads, []⟩,
  ⟨localLine.subject, "primary", "local", [.scope], .declared, [], []⟩]
#guard (realize service { mixed.infrastructure with placements := [localLine, item] }).storagePlan.toOption ==
  some [⟨⟨Order.id, Order.revision⟩, "primary", "local", [.scope], .inherited, [], []⟩,
    ⟨item.subject, "inventory", "local", [.scope], .declared, independentReads, []⟩,
    ⟨localLine.subject, "primary", "local", [.scope], .declared, [], []⟩]
private def blocked (b : Storage.Binding) := failure (localWith [b]).storagePlan
#guard blocked (store Reservation pg (partitionBy := bySku)) ==
  some (.routing localLine.subject "primary" (.pointNeedsField ["sku"]))
#guard (localWith [store Reservation pg (partitionBy := byKey)]).assurance.isOk
#guard (byKey.point "local" (EntityKey.mk (entity := Reservation) "local" "Café 1")).toOption ==
  some ["local", "Café 1"]
private def tagged := store Reservation pg (partitionBy := .pair (.fixed "zone") (.field (path% id)))
#guard (localWith [tagged]).assurance.isOk
#guard (localWith [store Reservation pg (partitionBy := .pair (.fixed " ") byKey)]).assurance.toOption.isNone
private def four := Storage.Partition.pair byKey byKey
#guard (localWith [store Reservation pg
  (partitionBy := .pair four (.pair four byKey))]).assurance.toOption.isNone
#guard blocked (store Reservation pg (partitionBy := .fixed "east")) ==
  some (.unsupportedPartition ⟨localLine.subject, "primary", "local", [.fixed "east"], .declared, [], []⟩)

-- Independent indexes canonicalize without changing the primary route.
#guard (localWith [store Reservation pg (indexes := [path% sku, path% orderId])]).storagePlan.toOption.any
  (·.any fun d => d.subject == localLine.subject && d.indexes == ["orderId", "sku"])
#guard blocked (store Reservation pg (indexes := [path% id])) ==
  some (.invalidIndex localLine.subject ["id"])
#guard blocked (store Reservation pg (indexes := [path% sku, path% sku])) ==
  some (.invalidIndex localLine.subject ["sku"])
#guard failure (realize service { mixed.infrastructure with placements := [
  store Reservation stockAccount (indexes := [path% orderId])] }).storagePlan ==
  some (.unsupportedIndexes localLine.subject "inventory" ["orderId"])

-- SKU is the identity on InventoryItem, so point routing succeeds on Cosmos.
private def perSku := realize service { mixed.infrastructure with placements := [
  store InventoryItem stockAccount (partitionBy := .field (path% sku)) (independent := independentReads)] }
#guard perSku.storagePlan.toOption.any (·.any fun d =>
  d.subject == item.subject && d.components == [.identity])
#guard perSku.assurance.isOk

private def stale : Entity Reservation.schema := { Reservation with revision := 5, valid := by decide }
private def changed : Entity Reservation.schema :=
  { Reservation with identity := path% orderId, valid := by decide }
private def wrongSchema : Entity Order.schema :=
  { Order with id := Reservation.id, revision := Reservation.revision, valid := by decide }

#guard blocked (store stale pg) == some (.unknownSubject ⟨stale.id, stale.revision⟩)
#guard blocked (store changed pg) == some (.conflictingContract localLine.subject)
#guard blocked (store wrongSchema pg) == some (.conflictingContract localLine.subject)
#guard blocked item == some (.missingResource item.subject "inventory")
#guard blocked (store Reservation pg (independent := independentReads)) ==
  some (.unexpectedConsent localLine.subject)
#guard failure (localWith [localLine, localLine]).storagePlan == some (.duplicateBinding localLine.subject)

#guard failure (realize service { mixed.infrastructure with placements := [] }).storagePlan ==
  some (.itemOwners "inventory" [])
#guard failure (realize service { mixed.infrastructure with placements := [
  item, store Reservation stockAccount] }).storagePlan ==
  some (.itemOwners "inventory" [item.subject, localLine.subject])
#guard failure (realize { service with entities := [inventory, inventory] } localInfra).storagePlan ==
  some (.duplicateRoot InventoryItem.id)
#guard failure (realize service { localInfra with resources := [pg, pg] }).storagePlan ==
  some .invalidResources

-- An import is a total relational mapping to the non-scope fields.
open Cohesive.Storage
open scoped Cohesive.RelationSyntax

-- Compare the document declaration to the original typed projections.
private def initialLine : Mapping ReservationInput (importShape Reservation) := mapping {
  id := source.id, orderId := source.orderId, sku := source.sku,
  quantity := source.quantity, released := false
}

example : fulfillmentImport = [
    seedFrom "orders" Order, seedFrom "inventory" InventoryItem,
    seedFrom "reservations" Reservation initialLine] := rfl

private def checkImports (xs : List Import) : Bool :=
  (planImports service xs).toOption.isSome

#guard checkImports []
#guard checkImports localInfra.imports

private def refreshStock := dataImport {
  sources { stock : collection (importShape InventoryItem) }
  upsert InventoryItem from stock
}
#guard (realize service { localInfra with imports := refreshStock }).assurance.toOption.isSome
#guard failure (realize service { mixedInfra with imports := refreshStock }).assurance ==
  some "insert, upsert and invoke require a single PostgreSQL authority"
#guard !checkImports (localInfra.imports.drop 1)
#guard !checkImports (seedFrom "inventory" Order :: localInfra.imports.drop 1)

private abbrev Sale := shape { number : text }
#guard checkImports (seedFrom "sales" Order (input := Sale) (mapping {
  id := source.number, status := .draft }) :: localInfra.imports.drop 1)
#guard !checkImports (seedFrom "sales" Order (input := Sale) (mapping {
  id := "fixed", status := .draft }) :: localInfra.imports.drop 1)

#guard !checkImports (seedFrom "sales" Order (input := shape { number : text, partition : text })
  (mapping { id := source.number, status := .draft }) :: localInfra.imports.drop 1)
#guard !checkImports (seedFrom "stock" InventoryItem (input := shape { code : text })
  (mapping { sku := source.code, available := 9223372036854775808 }) ::
  [seedFrom "sales" Order, seedFrom "items" Reservation initialLine])

-- Catalog labels refer to raw document arrays, including other roots.
private abbrev Labels := shape { inventory : collection Sale }
private def byLabel : MultiEnrichment Sale Labels (importShape Order) := enrichment {
  select { id := source.number, status := lookup from inventory on source.number == lookup.number
    expect exactlyOne select .draft }
}
#guard !checkImports (seedWith "sales" Order byLabel :: localInfra.imports.drop 1)
#guard checkImports (seedWith "sales" Order byLabel ::
  [seedFrom "stock" InventoryItem, seedFrom "items" Reservation initialLine])

-- A matched row cannot decide a root identity, even if there is exactly one.
private def byLookup : MultiEnrichment Sale Labels (importShape Order) := enrichment {
  select { id := lookup from inventory on source.number == lookup.number
    expect exactlyOne select lookup.number, status := .draft }
}
#guard !checkImports (seedWith "sales" Order byLookup ::
  [seedFrom "stock" InventoryItem, seedFrom "items" Reservation initialLine])
#guard !checkImports (seedFrom "sales" Order
  (input := shape { number : text, ignored : collection Sale })
  (mapping { id := source.number, status := .draft }) :: localInfra.imports.drop 1)

-- The target includes all fields except scope, in entity order.
example : True := by
  fail_if_success
    let _ := seedFrom "sales" Order (input := Sale) (mapping {
      id := source.number, partition := "local", status := .draft })
  fail_if_success
    let _ := seedFrom "sales" Order (input := Sale) (mapping {
      id := source.number, status := "Draft" })
  fail_if_success
    let _ := seedFrom "sales" Order (input := Sale) (mapping {
      id := source.missing, status := .draft })
  trivial

end StorageTests
