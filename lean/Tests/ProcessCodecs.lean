import Examples.Proofs.Workflow
import Examples.Shared.Packing

/-! Shared process fixtures. Export linked workflows without an adapter,
then independently compile the bounded Shipping schedule. -/
open Cohesive Cohesive.Portable Lean
open Fulfillment

private def batches : Application where
  id := "test/packing"
  revision := 1
  partition := "west"
  repository := .durableAtomicEntity
  entities := [picks]
  queries := [reservations]
  workflows := [packByChild, packReservation]
  apis := [{ endpoints := [.jsonLines "pack" packByChild] }]

private def vectors : Except String Json := do
  let doc ← Shipping.durable.lowerStandalone
  let d := doc.definition
  let effects := (d.entry :: d.continuations.map Prod.snd).filterMap fun
    | .effect e => some e
    | _ => none
  return Json.mkObj [
    ("store", ← store.processModels), ("batches", ← batches.processModels),
    ("effects", toJson (effects ++ Shipping.instructions.map Prod.fst)),
    ("shipping", ← doc.toJsonPair), ("schedule", ← Schedule.compile Shipping.durable)]

#eval do
  let data ← IO.ofExcept vectors
  IO.println data.compress
