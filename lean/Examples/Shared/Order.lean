import Cohesive.Syntax.Entity
import Examples.Shared.OrderStatus

open Cohesive
open scoped Cohesive.Entity

/-- Both direct submission and reservation references use this exact revision. -/
def Order := entitySchema "example/order" 4 {
  id : text, partition : text, status : enumeration OrderStatus
} identifiedBy id partitionedBy partition
