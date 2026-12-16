import Examples.Shared.Freight
import Cohesive.Realization

open Cohesive Cohesive.Portable Cohesive.Realization Freight
open scoped Cohesive.Entity Cohesive.TransitionSyntax Cohesive.ExpressionSyntax

-- The adapter publishes its own contract. The demand comes from insertStop.
def routing : HttpOperation where
  contract := request "routing/calculate-distance" 1 {
    input := shape { origin : text, middle : text, destination : text },
    output := shape { meters : integer },
    errors := shape { reason : text }
  }
  offer := {
    provider := ⟨"routing/local", 1⟩
    connection := "routing"
    provides := [.sideEffectFree, .pinnedDataset] }
  dataset := "routes-v1"
  path := "/v1/distance"
  timeoutMs := 2000
  bytes := 4096

private def demand : IR.Ref := ⟨routing.contract.id, routing.contract.revision⟩
private def owner : Binding := ⟨demand, routing.offer⟩

#guard (qualify demand repeatable [owner]).isOk
#guard qualify demand repeatable [] matches .error .missing
#guard qualify demand repeatable [owner, owner] matches .error .ambiguous
#guard qualify { demand with revision := 2 } repeatable [owner] matches .error .incompatible
#guard qualify demand [.conditionalReceipt] [owner] matches .error .unsupported

def main : IO Unit := routing.exportVerified insertStop "west" Freight.invariant seed
