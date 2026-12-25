import Examples.Shared.LocalInfra

/-! A synchronous command on the partial-release checkpoint. Orders own
the shipping decision. Reservations retain the original quantity and SKU. -/
namespace Remainder
open Cohesive Cohesive.Portable Cohesive.Infra
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax
open scoped Cohesive.WorkflowSyntax
open Cohesive.Storage

def Status := enum "orders/status" 3 {
  draft => "Draft", submitted => "Submitted", packed => "Packed",
  shipped => "Shipped", cancelled => "Cancelled"
}

def Purchase := entitySchema "example/order" 7 {
  id : text, partition : text, status : enumeration Status, held : flag,
  remaining : integer, released : integer, cancelledQuantity : integer
} identifiedBy id partitionedBy partition

def Result := enum "orders/update" 1 { applied => "Applied", conflict => "Conflict" }
def Amount := shape { quantity : integer }

def ship : Transition Purchase Amount Result :=
  transition "orders/ship" 3 fun order input => do
    require order.status == .packed && 1 <= input.quantity &&
      input.quantity <= order.remaining else .conflict
    require order.held == false || input.quantity <= order.released else .conflict
    set remaining := order.remaining - input.quantity
    if order.remaining == input.quantity then {
      set released := 0
      set status := .shipped
      return .applied
    } else {
      if order.held == true then {
        set released := order.released - input.quantity
        return .applied
      } else {
        return .applied
      }
    }

def cancel : Transition Purchase Amount Result :=
  transition "orders/cancel-remainder" 1 fun order input => do
    require order.status == .packed && 1 <= order.remaining &&
      order.remaining <= input.quantity && order.cancelledQuantity == 0 else .conflict
    set cancelledQuantity := order.remaining
    set remaining := 0
    set held := false
    set released := 0
    set status := .cancelled
    return .applied

def summary := query Purchase "orders/shipping" 2 {
  select { id := entity.id, status := entity.status, held := entity.held,
           remaining := entity.remaining, released := entity.released }
}

def orders := entityModule Purchase {
  invariant := transitionExpr% 0 <= entity.remaining && entity.remaining <= maxUnits &&
    0 <= entity.released && entity.released <= entity.remaining &&
    (entity.held == true || entity.released == 0) &&
    0 <= entity.cancelledQuantity && entity.cancelledQuantity <= maxUnits &&
    (entity.cancelledQuantity == 0 || (entity.status == .cancelled && entity.remaining == 0))
  transitions := [ship, cancel]
  queries := [summary]
}

def lines := entityModule Reservation {
  references {
    orderId → Purchase
    sku → InventoryItem
  }
  invariant := 1 <= entity.quantity && entity.quantity <= maxUnits
  transitions := [Benchmark.recordLine]
  queries := [Benchmark.byId]
  creates := [Benchmark.initial]
}

open scoped Cohesive.RelationSyntax

def sources := catalog [Reservation, Purchase]

-- The existence guard establishes the unique order before this lookup.
def quantities := relation sources fun p : Benchmark.Key => {
  from o in Purchase where o.id == p.orderId
  select { remaining := o.remaining, cancelled := o.cancelledQuantity }
}

def candidates := relation sources fun p : Benchmark.Key => {
  from r in Reservation where r.orderId == p.orderId
  with units := scalar quantities { orderId := r.orderId }
  select { sku := r.sku, quantity := r.quantity, remaining := r.units.remaining,
           cancelled := r.units.cancelled }
}

def totals := relation sources fun p : Benchmark.Key => {
  from r in Reservation where r.orderId == p.orderId
  aggregate { quantity := sum(r.quantity), lines := count() }
}

def counts := relation sources fun p : Benchmark.Key => {
  from o in Purchase where o.id == p.orderId
  with original := scalar totals { orderId := o.id }
  select { id := o.id, status := o.status, lines := o.original.lines,
    shipped := o.original.quantity - o.remaining - o.cancelledQuantity,
    cancelled := o.cancelledQuantity, outstanding := o.remaining }
}

def balances := relation sources fun p : Benchmark.Key => {
  from b of counts where b.lines == 1 && 0 <= b.shipped
  select { id := b.id, status := b.status, shipped := b.shipped,
           cancelled := b.cancelled, outstanding := b.outstanding }
}

def reservations := CatalogQuery.mk "orders/candidates" 1 location% candidates
def balance := CatalogQuery.mk "orders/balance" 1 location% balances

def Outcome := enum "orders/remainder" 1 {
  ok => "OK", missing => "OrderMissing", conflict => "OrderRemainderNotCancellable"
}

/-- The first point read enlists the serialized order for the entire
attempt. Replaying a committed cancellation skips both transitions. -/
def cancelRemainder : Workflow Benchmark.Key Outcome :=
  Workflow.atomic .readCommitted <|
    workflow "orders/cancel" 1 fun input => do
      require exists summary(input.orderId) else .missing
      let rows ← fetch reservations { orderId := input.orderId }
      let line ← require one rows else .conflict
      require line.cancelled == 0 else .ok
      require call cancel(input.orderId) { quantity := line.quantity } else abort .conflict
      require call Benchmark.putBack(line.sku) { quantity := line.remaining } else abort .conflict
      return .ok

def Lookup := enum "orders/lookup" 1 { found => "Found", missing => "OrderMissing" }

def lookupBalance : Workflow Benchmark.Key Lookup :=
  Workflow.atomic .readCommitted <|
    workflow "orders/lookup" 1 fun input => do
      require exists summary(input.orderId) else .missing
      return .found

def service : Application where
  id := "orders/remainder"
  revision := 1
  partition := "local"
  repository := .durableReceipts
  entities := [{ orders with concurrency := .serialized }, Benchmark.inventory, lines]
  queries := [reservations, balance]
  workflows := [cancelRemainder, lookupBalance]
  apis := [{ endpoints := [
    .get "order" "/orders/{id}" summary,
    .get "stock" "/inventory/{id}" stockSummary,
    .post "ship" "/orders/{id}/ship" (.action ship .json summary)
      (respond { applied => 200, conflict => 409 }),
    .post "cancel" "/orders/{id}/cancel-remainder" (.transaction cancelRemainder balance)
      (respond { ok => 200, missing => 404, conflict => 409 }),
    .get "balance" "/orders/{id}/reservation-balance" (.transaction lookupBalance balance)
      (respond { found => 200, missing => 404 }) ] }]

def deployment := realize service { Benchmark.localInfra with
  entities := .keyedTransactions
  placements := [store Reservation (.postgres Benchmark.database) (indexes := [fun r => r.orderId])]
  imports := dataImport {
    sources {
      orders : collection (importShape Purchase)
      inventory : collection (importShape InventoryItem)
      reservations : collection (importShape Reservation)
    }
    seed Purchase from orders
    seed InventoryItem from inventory
    seed Reservation from reservations
  } }

end Remainder

def main : IO Unit := Remainder.deployment.exportVerified
