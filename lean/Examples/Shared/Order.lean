import Cohesive.Syntax.Entity
import Cohesive.Syntax.Query
import Examples.Shared.OrderStatus

open Cohesive
open scoped Cohesive.Entity

/-- Both direct submission and reservation references use this exact revision. -/
def Order := entitySchema "example/order" 4 {
  id : text, partition : text, status : enumeration OrderStatus
} identifiedBy id partitionedBy partition

/-- Public order view shared by OrderService and Store. The partition is
part of the lookup key and stays out of the response. -/
def orderSummary := query Order "orders/summary" 1 {
  select {
    id := entity.id
    status := entity.status
  }
}

/-- The same outcome vocabulary is used by direct and workflow submissions. -/
def SubmissionResult := enum "orders/submission" 1 {
  submitted => "Submitted",
  notDraft => "OrderNotDraft"
}
