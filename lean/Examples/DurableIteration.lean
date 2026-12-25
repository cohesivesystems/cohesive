import Examples.Shared.LocalInfra

/-! Reserve a bounded number of units. Each success commits independently.
The second pass pauses between checking the item and reserving it. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace UnitReservation

def Input := shape { sku : text, quantity : integer, resumeAt : integer }
def Result := enum "units/result" 1 {
  reserved => "Reserved", unknown => "Unknown", invalid => "Invalid",
  short => "Insufficient", exhausted => "Exhausted" }

structure Progress where
  units : Nat := 0
  declined : Bool := false

/-- Only a successful command advances the count. A rejection stops the loop. -/
def more (item : Workflow.Input Input) (p : Progress) : Expr Input .nil flag :=
  if p.declined then .lit false
  else inputExpr% (lit(Int.ofNat (p.units + 1)) <= item.quantity)

def reserve : Workflow Input Result :=
  workflow "units/reserve" 1 fun item => do
    require 0 <= item.quantity else .invalid
    let finalState ← iterate p := ({} : Progress) while (more item p) atMost 3 else .exhausted do
      require exists stockSummary(item.sku) else .unknown
      if p.units == 1 then
        sleepUntil item.resumeAt
      let accepted ← taskPassed call takeStock(item.sku) { quantity := 1 }
      return if accepted then { p with units := p.units + 1 } else { p with declined := true }
    return if finalState.declined then Result.member "short" else Result.member "reserved"

/-- error: expected 1 to 16 iterations -/
#guard_msgs in
example : Workflow Input Result :=
  workflow "units/zero" 1 fun item => do
    let _ ← iterate p := ({} : Progress) while (more item p) atMost 0 else .exhausted do
      return p
    return .reserved

/-- error: expected 1 to 16 iterations -/
#guard_msgs in
example : Workflow Input Result :=
  workflow "units/large" 1 fun item => do
    let _ ← iterate p := ({} : Progress) while (more item p) atMost 17 else .exhausted do
      return p
    return .reserved

-- Both the state carried by the body and the runtime predicate are checked.
example : True := by
  fail_if_success
    let _ : Workflow Input Result := workflow "units/bad-state" 1 fun item => do
      let _ ← iterate p := ({} : Progress) while (more item p) atMost 2 else .exhausted do
        return p.units
      return .reserved
  fail_if_success
    let _ : Workflow Input Result := workflow "units/bad-test" 1 fun _ => do
      let _ ← iterate p := ({} : Progress) while (p.units) atMost 2 else .exhausted do
        return p
      return .reserved
  trivial

def durable := { reserve with durability := .required }
def api : Api where
  name := "units"
  endpoints := [.jsonLines "reserveUnits" durable]

def app : Application := { service with
  id := "units/service", revision := 1, workflows := [durable], apis := [api] }

def deployment := realize app { localInfra with
  id := "units/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
end UnitReservation

def main : IO Unit := UnitReservation.deployment.exportVerified
