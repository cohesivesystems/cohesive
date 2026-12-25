import Examples.Shared.DurablePacking

open Cohesive Cohesive.Portable
open scoped Cohesive.Entity Cohesive.TransitionSyntax Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Fulfillment

def ReleaseResult := enum "fulfillment/release-result" 1 {
  released => "Released", conflict => "Conflict"
}

/-- Correct only the accepted order's units, retaining other reservations. -/
def unpack : Transition PickSlot Assignment ReleaseResult :=
  transition "fulfillment/unpack" 1 fun slot cmd => do
    require slot.orderId == cmd.orderId && cmd.units <= slot.units else .conflict
    set units := slot.units - cmd.units
    if slot.units == cmd.units then {
      set orderId := ""
      return .released
    } else {
      return .released
    }

def Reversal := shape { sku : text, orderId : text, units : integer }

/-- A refused reversal requires reconciliation. -/
def releaseReservation : Workflow Reversal ReleaseResult :=
  let child : Workflow Reversal ReleaseResult :=
    workflow "fulfillment/release-reservation" 1 fun item => do
      require call unpack(item.sku) { orderId := item.orderId, units := item.units } else abort .conflict
      return .released
  { child with recovery := .continueAttempt }

/-- The keyed contract runs this child once per committed occurrence. -/
def correction : IR.Process.Child where
  process := ⟨releaseReservation.id, releaseReservation.revision⟩
  contract := ⟨"cohesive/keyed-compensation", 1⟩
  returned := "Released"
  failed := "Conflict"

def reversible := { confirmPacking with revision := 2, finalizer := some correction }
def reversibleChildren := { durableChildren with revision := 2, finalizer := some correction }

def reversiblePicks := entityModule PickSlot {
  invariant := transitionExpr% 0 <= entity.units && entity.units <= lit(Int32.maxValue.toInt)
  seeds := [
    row{ sku := "X", partition := "west", orderId := "", units := 0 },
    row{ sku := "Y", partition := "west", orderId := "", units := 0 }]
  transitions := [packLine, unpack]
  queries := [pickSummary]
}

def cancellablePacking : Application where
  id := "fulfillment/cancellable-packing"
  revision := 1
  partition := "west"
  repository := .durableAtomicEntity
  entities := [reversiblePicks]
  queries := [reservations]
  workflows := [reversibleChildren, packReservation, reversible, confirmReservation, releaseReservation]
  apis := [{ endpoints := [.jsonLines "packByChild" reversibleChildren, .jsonLines "pick" pickSummary,
    .jsonLines "confirmPacking" reversible] }]

#guard cancellablePacking.checkLinks.isOk
end Fulfillment

def main : IO Unit := Fulfillment.cancellablePacking.exportVerified
