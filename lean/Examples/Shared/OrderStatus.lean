import Cohesive.Syntax.Shape

def OrderStatus := enum "orders/status" 1 {
  draft => "Draft",
  submitted => "Submitted",
  cancelling => "Cancelling",
  cancelled => "Cancelled"
}
