import Examples.Benchmark

/-! Inspect real fulfillment declarations before encoding, and reject mutations
that would lose their meaning in a flat entity catalog or a creation template. -/
open Cohesive Cohesive.Portable Benchmark
open scoped Cohesive.ExpressionSyntax
namespace PortableEntityTests

private def fails (reason : String) : Except String α → Bool
  | .error err => err.contains reason
  | .ok _ => false

open scoped Cohesive.Schema in
private def unitsPair := schema { min : Units, note : text, max : Units }

-- A template or seed must inhabit its owner's exact row, even before linking.
example : True := by
  let owner : IR.EntityContract :=
    ⟨.declared ⟨Order.id, Order.revision⟩ "id" "partition", ⟨Order.schema.shape, []⟩⟩
  fail_if_success
    let _ : IR.Initializer := ⟨⟨draft.id, draft.revision⟩, owner, ("", false, ())⟩
  fail_if_success
    let _ : IR.EntityDefinition := {
      root := owner, references := [], invariant := .lit true, seeds := [("x", ())] }
  trivial

private def inspect : Except String Bool := do
  let schema ← unitsPair.lower
  let entities ← service.entityDefinitions
  let [_, _, d] := entities.toList | return false
  let [q] := d.queries | return false
  let [c] := d.creates | return false
  let (expected, _) ← initial.definition.run {}
  let command ← recordLine.lower
  return schema.fields.map (·.name) == ["min", "max"] &&
    (← schema.register {}).size == 1 &&
    command.definition.owner == d.root &&
    d.root.subject == .declared ⟨Reservation.id, 4⟩ "id" "partition" &&
    d.references.map (fun r => (r.field, r.target.id)) ==
      [("orderId", Order.id), ("sku", InventoryItem.id)] &&
    q.owner == d.root && (← Wire.readDefinition q).columns == [("id", "id")] &&
    c.owner == d.root && c == expected

#guard inspect.toOption == some true

private def hugeEnum : EnumSchema := {
  OrderStatus with revision := 2^64, valid := by decide }
#guard fails "enum revision" ((IR.registerEnum hugeEnum).run {})

private def reversed : Schema := ⟨unitsPair.shape, unitsPair.fields.reverse⟩
private def duplicated : Schema := ⟨Adjust.shape, Adjust.fields ++ Adjust.fields⟩
private def repeated : Schema := ⟨.field "x" text (.field "x" integer .nil), []⟩
private def oversized : Refinement := { Units with bounds := .range 1 (2^63) }
private def longText : Refinement := { Units with bounds := .length 0 (2^32) }
private def changed : Refinement := { Units with message := "Other diagnostic", valid := by decide }

#guard fails "unordered" reversed.lower
#guard fails "duplicate refinement" duplicated.lower
#guard fails "duplicate field" repeated.lower
section
open scoped Cohesive.Schema
#guard fails "64-bit" (schema { x : oversized }).lower
#guard fails "u32" (schema { x : longText }).lower
#guard fails "conflicting definitions for refinement" (schema { x : Units, y : changed }).lower
end

private def moduleWith (refs : List (Reference Reservation))
    (rows : List (Record Reservation.schema.shape) := [])
    (templates : List (IR.Create Reservation) := [initial]) : EntityModule where
  schema := Reservation.schema
  root := .declared Reservation refs
  invariant := reservations.invariant
  seeds := rows
  transitions := [recordLine]
  queries := [byId]
  creates := templates

private def reverseLinks := moduleWith [reservationItem, reservationOrder]
private def sorted : Except String Bool := do
  let a ← reverseLinks.lower "local"
  let b ← reservations.lower "local"
  return a.references == b.references && a.queries == b.queries && a.creates == b.creates

#guard sorted.toOption == some true
#guard fails "duplicate reference" ((moduleWith [reservationItem, reservationItem]).lower "local")

open scoped Cohesive.Entity in
private def bin := entitySchema "example/bin" 1 {
  id : text, partition : text, available : Units
} identifiedBy id partitionedBy partition

private def binModule (available : Int) : EntityModule where
  schema := bin.schema
  root := bin
  invariant := .lit true
  transitions := []
  creates := [⟨"bin/new", 1, ("", "local", available, ()), rfl, by decide⟩]

-- A true invariant alone cannot authorize a row outside its field contract.
#guard ((binModule 1).lower "local").isOk
#guard fails "unsafe" ((binModule 0).lower "local")
#guard fails "refinements on reference targets"
  ((moduleWith [Reservation.references (path% sku) bin]).lower "local")

-- Shared targets and self links need only their direct declarations.
private def shared := moduleWith [reservationOrder, Reservation.references (path% sku) Order,
  Reservation.references (path% id) Reservation]
#guard (do
  let d ← shared.lower "local"
  return (← d.register {}).size : Except String Nat).toOption == some 2

private def tooNew : Entity Order.schema := { Order with revision := 2^53, valid := by decide }
#guard fails "invalid entity revision" ((IR.entityContract tooNew).run {})

private def stale : Entity Order.schema := { Order with revision := 5, valid := by decide }
private def swapped : Entity Order.schema := {
  Order with identity := Order.partition, partition := Order.identity, valid := by decide }
private def conflict (other : Entity Order.schema) : Application :=
  { service with entities := [orders, inventory,
      moduleWith [Reservation.references (path% orderId) other]] }

#guard fails "conflicting definitions for entity" (conflict stale).checkLinks
#guard fails "conflicting definitions for entity" (conflict swapped).checkLinks
-- The catalog alone supplies the competing declaration when no order module is hosted.
#guard fails "conflicting definitions for entity"
  ({ service with entities := [moduleWith [Reservation.references (path% orderId) stale]] }).checkLinks

private def seeded (rows : List (Record Reservation.schema.shape)) :=
  (moduleWith [reservationOrder, reservationItem] rows).lower "local"

#guard (seeded [sample "east", sample "west"]).isOk
#guard fails "duplicate seed" (seeded [sample "east", sample "east"])
#guard fails "invalid entity key" (seeded [sample ""])
#guard fails "initial invariant" (seeded [("r1", "west", "o1", "sku1", 0, false, ())])
#guard fails "64-bit" (seeded [("r1", "west", "o1", "sku1", 2^63, false, ())])

private def template (partition order : String) (quantity : Int) : IR.Create Reservation where
  id := initial.id
  revision := initial.revision
  initial := ("", partition, order, "pending", quantity, false, ())
  vacant := rfl

private def creation (c : IR.Create Reservation) :=
  ({ service with entities := [orders, inventory,
    moduleWith [reservationOrder, reservationItem] [] [c]] }).checkLinks

#guard fails "out-of-scope" (creation (template "remote" "pending" 1))
#guard fails "unsafe" (creation (template "local" "pending" 0))
#guard fails "invalid initializer reference" (creation (template "local" "" 1))
#guard fails "conflicting definition for" (creation (template "local" "other" 1))

-- The same ID with a different revision cannot supply the candidate.
#guard fails "stale target" (creation { initial with revision := 2, validIdentity := by decide })
#guard fails "requires an entity" ({ service with entities := [] }).checkLinks
#guard fails "atomic state and receipt" ({ service with repository := .atomicEntity }).checkLinks
#guard fails "unresolved target" ({ service with entities := [orders, inventory,
  moduleWith [reservationOrder, reservationItem] [] []] }).checkLinks

-- Referencing a present-only variant under the same version from an endpoint
-- must not silently remove the workflow's absence requirement.
private def different : Portable.Transition Reservation Request Created := { recordLine with createIfAbsent := none }
#guard fails "conflicting definition" ({ service with apis := [{ endpoints := [.jsonLines "replace" different] }] }).checkLinks

example : True := by
  fail_if_success
    let _ : Portable.Transition Reservation Request Created := { recordLine with createIfAbsent := some draft }
  trivial

#guard (do
  let app ← service.lower
  let [_, stockRoot, lineRoot] := app.entities.toList | return false
  let [take, _] := stockRoot.transitions.toList | return false
  let [record] := lineRoot.transitions.toList | return false
  let some .present := take.subject | return false
  let some (.absent target) := record.subject | return false
  return target == ⟨initial.id, initial.revision⟩ &&
    app.requirements.contains .«durable-receipts» &&
    app.requirements.contains .«create-if-absent» : Except String Bool).toOption == some true

end PortableEntityTests
