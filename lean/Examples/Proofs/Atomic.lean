import Examples.Shared.LocalInfra
open Cohesive Cohesive.Portable Cohesive.Storage Benchmark
open scoped Cohesive.RelationSyntax

namespace AtomicTests
private def rows := dataImport {
  atomic .row
  sources { items : collection (importShape InventoryItem) }
  insert InventoryItem from items
}

private def grouped := dataImport {
  atomic .partition isolation .serializable
  sources { items : collection (importShape InventoryItem) }
  upsert InventoryItem from items
}

#guard (planImports service rows).toOption.any fun p =>
  p.map ImportPlan.scope? == [some ⟨.row, .readCommitted⟩]
#guard (planImports service grouped).toOption.any fun p =>
  p.map ImportPlan.scope? == [some ⟨.partition, .serializable⟩]
#guard (planImports service (rows ++ grouped)).toOption.isNone
#guard (planImports service (rows.map fun i => {i with scope? := some ⟨.batch 0, .snapshot⟩})).toOption.isNone

private def scopedFlow := Workflow.atomic .snapshot fulfill
#guard (serviceFor 18 scopedFlow).lower.toOption.any fun a => a.requirements.contains .«atomic-workflows»
#guard (serviceFor 18 {scopedFlow with durability := .required}).lower.toOption.isNone
#guard (serviceFor 18 {scopedFlow with recovery := .continueAttempt}).lower.toOption.isNone
-- The same typed outcome may be returned normally or used to abort.
-- The interpreter must use the authored exit, never a token convention.
private def single := enum "test/result" 1 { done => "Done" }

private def attempt (rollback : Bool) : Workflow (shape { sku : text }) single :=
  Workflow.atomic .readCommitted {
    id := "test/attempt", revision := 1
    body := .perform (.read stockSummary .here none)
      (if rollback then .fail (single.member "done") else .done (single.member "done"))
      (.fail (single.member "done")) }

private def observe (rollback : Bool) :=
  ((attempt rollback).runAtomic "local" ("A", ()) (0 : Nat) (fun _ => do
    modify (· + 1)
    return true)).toOption.map fun (exit, state) => (exit.failed, state)

#guard observe false == some (false, 1)
#guard observe true == some (true, 0)
end AtomicTests
