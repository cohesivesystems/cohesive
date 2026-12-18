import Examples.Scoped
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

open scoped Cohesive.WorkflowSyntax

-- Use the same request, decisions, outcomes and committed command sequence
-- as the PostgreSQL conformance test. The provisional creation must disappear
-- before the handler observes the previously committed stock reservation.
private def traceScope (decline : String) :=
  (scopedFulfill.runAtomic "local" ("closed", "A", 3, ()) ([] : List String) fun
    | .existsRow .. => pure true
    | .call op _ _ => do
      modify (· ++ [op.id])
      return op.id != decline).toOption.map fun (exit, calls) => (exit.outcome.wire, exit.failed, calls)

#guard traceScope submit.id == some ("OrderRejected", false, [takeStock.id, putBack.id])
#guard traceScope recordLine.id == some ("ReservationConflict", false, [takeStock.id, putBack.id])
#guard traceScope takeStock.id == some ("InsufficientStock", true, [])
#guard (scopedFulfill.runAtomic "local" ("draft", "A", 0, ()) (0 : Nat) (fun _ => do
  modify (· + 1)
  return true)).toOption.any fun (exit, n) => exit.failed && exit.outcome.id == "invalid" && n == 1
#guard scopedFulfill.isolations == [.snapshot, .serializable]
#guard (serviceFor 18 scopedFulfill).lower.toOption.any fun a => a.requirements.contains .«atomic-workflows»
#guard (serviceFor 18 (Workflow.atomic .snapshot scopedFulfill)).lower.toOption.isNone
#guard (serviceFor 18 {scopedFulfill with durability := .required}).lower.isOk
#guard (serviceFor 18 {scopedFulfill with durability := .required, recovery := .restartAttempt}).lower.toOption.isNone
#guard (scopedFulfill.run (m := Except String) "local" ("closed", "A", 3, ())
  (fun _ => pure true)).toOption.isNone

private def scopedRead : Workflow (shape { sku : text }) single :=
  workflow "test/scoped" 1 fun input => do
    atomic .readCommitted do
      require exists stockSummary(input.sku) else abort .done
    require exists stockSummary(input.sku) else .done
    atomic .serializable do
      require exists stockSummary(input.sku) else abort .done
    else reason => do
      atomic .snapshot do
        require exists stockSummary(input.sku) else abort .done
      return reason
    return .done

private def observeScopes (decline : Nat) :=
  (scopedRead.runAtomic "local" ("A", ()) (0 : Nat) (fun _ => do
    let n ← get
    set (n + 1)
    return n != decline)).toOption.map fun (exit, n) => (exit.failed, n)

#guard observeScopes 10 == some (false, 3)
#guard observeScopes 0 == some (true, 0)
-- The third read aborts and the handler's new transaction also aborts.
-- The first transaction and the unscoped step remain visible.
#guard observeScopes 2 == some (true, 2)

private def invalidScope : Workflow (shape { sku : text }) single :=
  workflow "test/nested" 1 fun input => do
    atomic .snapshot do
      atomic .snapshot do
        require exists stockSummary(input.sku) else abort .done
    return .done

#guard invalidScope.checkScopes.toOption.isNone
#guard ({scopedRead with body := .rollback (single.member "done") scopedRead.body} :
  Workflow (shape { sku : text }) single).checkScopes.toOption.isNone

end AtomicTests
