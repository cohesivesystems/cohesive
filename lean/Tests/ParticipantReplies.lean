import Examples.DurableInbound
import Examples.Shared.Carrier

open Cohesive Cohesive.Portable Cohesive.Protocol
open scoped Cohesive.WorkflowSyntax Cohesive.ExpressionSyntax

-- A protocol exchange cannot discharge a workflow request ticket. The same
-- send becomes legal once the workflow has replied to its original caller.
open Inbound

private def forward (settle : Bool) : Except String Unit := do
  let w : Workflow Input Result := workflow "approval/forward" 1 fun input => do
    awaitMatch retainMs 60000 {
      onRequest "check" confirmed as notice : Notice reply ticket [accepted]
          priority 5 when input.eligible => do
        if settle then ticket.reply accepted notice
        send Freight.counter { cents := 100 }
        return .approved
      onTimer "close" input.dueAt priority 6 => do
        return .expired
    }
  let candidate : Workflow Input Result := {w with durability := .required}
  let api := { Inbound.api with endpoints := [.jsonLines "approve" candidate] }
  discard <| ({Inbound.app with workflows := [candidate], apis := [api]} : Application).checkLinks

#guard (forward false matches .error "protocol send with outstanding reply obligation")
#guard (forward true).isOk
