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

open scoped Cohesive.WorkflowSyntax

def ConfirmationRequest := shape { orderId : text, capacity : integer, opensAt : integer, dueAt : integer }
def ConfirmationInput := shape {
  sku : text, orderId : text, units : integer, capacity : integer, opensAt : integer, dueAt : integer
}
def Confirmation := enum "fulfillment/confirmation" 1 {
  confirmed => "Confirmed", declined => "Declined", expired => "Expired"
}

/-- Warehouse acknowledgement correlated to a single waiting reservation. -/
def scanned : IR.Process.Ref := ⟨"fulfillment/scanned", 1⟩

/-- The slot update survives expiry. Releasing it would require an explicit
compensating transition. Both times are absolute milliseconds. -/
def confirmReservation : Workflow ConfirmationInput Confirmation :=
  let child : Workflow ConfirmationInput Confirmation :=
    workflow "fulfillment/confirm-reservation" 1 fun item => do
      require call packLine(item.sku) {
        orderId := item.orderId, units := item.units, capacity := item.capacity
      } else .declined
      checkpoint
      sleepUntil item.opensAt
      await scanned until item.dueAt retainMs 86400000 else fail .expired
      return .confirmed
  { child with recovery := .continueAttempt }

/-- A waiting SKU keeps its place until the warehouse confirms or the deadline fires. -/
def confirmPacking : Workflow ConfirmationRequest PackingResult :=
  let parent : Workflow ConfirmationRequest PackingResult :=
    workflow "fulfillment/confirm-packing" 1 fun request => do
      let lines ← fetch reservations { orderId := request.orderId, minimum := 0 }
      require nonempty lines else .empty
      parallel for line in lines partition by line.sku limit 2 do
        require child confirmReservation {
          sku := line.sku, orderId := request.orderId, units := line.quantity,
          capacity := request.capacity, opensAt := request.opensAt, dueAt := request.dueAt
        } returns .confirmed else .unavailable
      return .packed
  { parent with recovery := .continueAttempt }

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
