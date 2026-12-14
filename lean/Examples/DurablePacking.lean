import Examples.Shared.Packing

open Cohesive Cohesive.Portable

namespace Fulfillment

/-- Retain the original request and ordered observation across activations.
The local journal commits the slot decisions and batch progress together. -/
def durablePack : Workflow PickingRequest PackingResult :=
  { packOrder with id := "fulfillment/durable-pack", recovery := .continueAttempt }

def packing : Application where
  id := "fulfillment/packing"
  revision := 1
  partition := "west"
  repository := .durableAtomicEntity
  entities := [picks]
  queries := [reservations]
  workflows := [durablePack]
  endpoints := [.jsonLines "packOrder" durablePack, .jsonLines "pick" pickSummary]

#guard packing.checkLinks.isOk

end Fulfillment

def main : IO Unit := Fulfillment.packing.exportVerified
