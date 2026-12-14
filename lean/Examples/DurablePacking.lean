import Examples.Shared.Packing

open Cohesive Cohesive.Portable

namespace Fulfillment

/-- Retain the original request and ordered observation across activations.
The local journal commits the slot decisions and batch progress together. -/
def durablePack : Workflow PickingRequest PackingResult :=
  { packOrder with id := "fulfillment/durable-pack", recovery := .continueAttempt }

/-- The captured pass can dispatch child workflows instead of local row actions. -/
def durableChildren : Workflow PickingRequest PackingResult :=
  { packByChild with recovery := .continueAttempt }

def packing : Application where
  id := "fulfillment/packing"
  revision := 1
  partition := "west"
  repository := .durableAtomicEntity
  entities := [picks]
  queries := [reservations]
  workflows := [durablePack, durableChildren, packReservation]
  endpoints := [.jsonLines "packOrder" durablePack, .jsonLines "pick" pickSummary,
    .jsonLines "packByChild" durableChildren]

#guard packing.checkLinks.isOk
#guard !({ packing with workflows := [durablePack, durableChildren] } : Application).checkLinks.isOk
#guard !({ packing with workflows := [durablePack, durableChildren,
  Workflow.Packed.pack {packReservation with revision := 2}] } : Application).checkLinks.isOk

#guard !({ packing with workflows := [durablePack, durableChildren,
  Workflow.Packed.pack {packReservation with body := match packReservation.body with
    | .perform task yes no => .perform task no yes
    | body => body}] } :
  Application).checkLinks.isOk

end Fulfillment

def main : IO Unit := Fulfillment.packing.exportVerified
