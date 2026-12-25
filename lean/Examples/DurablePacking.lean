import Examples.Shared.DurablePacking

open Cohesive Cohesive.Portable

namespace Fulfillment

def packing : Application where
  id := "fulfillment/packing"
  revision := 1
  partition := "west"
  repository := .durableAtomicEntity
  entities := [picks]
  queries := [reservations]
  workflows := [durablePack, durableChildren, packReservation, confirmPacking, confirmReservation]
  apis := [{ endpoints := [.jsonLines "packOrder" durablePack, .jsonLines "pick" pickSummary,
    .jsonLines "packByChild" durableChildren, .jsonLines "confirmPacking" confirmPacking] }]

#guard packing.checkLinks.isOk
private def withReservation (children : List Workflow.Packed) : Application :=
  { packing with workflows := ([durablePack, durableChildren, confirmPacking, confirmReservation] : List Workflow.Packed) ++ children }

#guard !(withReservation []).checkLinks.isOk
#guard !(withReservation [Workflow.Packed.pack {packReservation with revision := 2}]).checkLinks.isOk
#guard !(withReservation [Workflow.Packed.pack {packReservation with body := match packReservation.body with
    | .perform task yes no => .perform task no yes
    | body => body}]).checkLinks.isOk

-- Keeping the entry and revision while replacing a continuation breaks the link.
#guard !({ packing with workflows := [durablePack, durableChildren, packReservation, confirmPacking,
  Workflow.Packed.pack {confirmReservation with continuations := (confirmReservation.continuations.map
    fun (label, body) => (label, match body with | .fail value => .done value | _ => body))}] } :
    Application).checkLinks.isOk

end Fulfillment

def main : IO Unit := Fulfillment.packing.exportVerified
