import Examples.Receivers

/-!
A trace for one scoped, admitted occurrence. A step is a serialized attempt at
one destination. A commit records a command decision (possibly refused) or
one durable workflow admission. No claims about later workflow effects.
-/
namespace Cohesive.Channel

/-- Conditional safety for one identity. A receipt appears in
the same transaction as the destination commit and survives every later step.
Exact replay forbids a fresh decision when the receipt is already present. -/
theorem commit_unique (receipt commit : Nat → Prop)
    (atomic : ∀ t, receipt (t+1) ↔ receipt t ∨ commit t)
    (guarded : ∀ t, receipt t → ¬commit t)
    {i j : Nat} (a : commit i) (b : commit j) : i = j := by
  have retained : ∀ {k l : Nat}, commit k → k < l → receipt l := by
    intro k l done lt
    induction l with
    | zero => omega
    | succ n ih =>
      apply (atomic n).mpr
      by_cases h : k = n
      · exact .inr (h ▸ done)
      · exact .inl (ih (by omega))
  have x : ¬i < j := fun h => guarded j (retained a h) b
  have y : ¬j < i := fun h => guarded i (retained b h) a
  omega

/-- With durable pending work, reliable retry and eventual successful service,
some step observes a receipt. This progress premise is external. The atomic
cut and replay guard then establish exactly one commit in the entire trace. -/
theorem destination_once (receipt commit : Nat → Prop)
    (fresh : ¬receipt 0)
    (atomic : ∀ t, receipt (t+1) ↔ receipt t ∨ commit t)
    (guarded : ∀ t, receipt t → ¬commit t)
    (progress : ∃ t, receipt t) : ∃ i, commit i ∧ ∀ j, commit j → j = i := by
  obtain ⟨t, settled⟩ := progress
  have existsCommit : ∃ i, commit i := by
    induction t with
    | zero => exact (fresh settled).elim
    | succ n ih =>
      rcases (atomic n).mp settled with old | done
      · exact ih old
      · exact ⟨n, done⟩
  obtain ⟨i, done⟩ := existsCommit
  exact ⟨i, done, fun _ other => commit_unique receipt commit atomic guarded other done⟩

end Cohesive.Channel

namespace SettlementChecks
open Cohesive Cohesive.Portable Cohesive.Infra Restock Benchmark

private def accepts (variants : List Channel.Variant) : Bool :=
  plan.toOption.any fun p =>
    let profile := { retainedChannel deployment.infrastructure.processes with variants }
    (profile.assess p.flows).toOption.any (·.selected?.isSome)

-- Each missing premise prevents settlement. Suppressing duplicates at the
-- protocol boundary does not repair a missing atomic receipt.
private def without (f : Channel.Facility) := { retainedVariant with
  facilities := .duplicateSuppression :: retainedVariant.facilities.erase f }

#guard accepts [retainedVariant]
#guard retainedVariant.facilities.all fun f => !accepts [without f]
#guard !accepts [retainedCommands, without .atomicCommandReceipt]
#guard plan.toOption.any fun p =>
  ((retainedChannel .hostLocal).assess p.flows).toOption.any fun report =>
    report.alternatives.any fun a => a.rejections.toList.map (·.reason) ==
      [.missing .atomicAdmissionReceipt]

private def wrong := flow "test/wrong" 1 from depletionRequests to replenish
  requires { delivery := .atLeastOnce, settlement := .commandOnce }
#guard (app.linkReceivers [wrong]).toOption.isNone

private def tuned (p : FlowExecution) (resource : Resource := .postgres database) :=
  { deployment with flows := [bindFlow samples resource p] }

#guard (tuned {}).assurance.isOk
#guard (tuned planningWorker).flowPlans.toOption.any fun plans =>
  plans.any fun binding => binding.execution == planningWorker &&
    binding.realization.variant == retainedVariant
#guard (realize app { localInfra with imports := deployment.infrastructure.imports }
  (flows := [bindFlow samples (.postgres database)])).flowPlans.toOption.any
  fun plans => plans.any (·.realization.variant == retainedCommands)
#guard (tuned { batchSize := 0 }).assurance.toOption.isNone
#guard (tuned { idleMs := flowDelayLimit + 1 }).assurance.toOption.isNone
#guard (tuned { retryMs := 101 }).assurance.toOption.isNone
#guard (tuned {} (.projection database)).assurance.toOption.isNone
#guard (tuned {} (.postgres { database with version := 16 })).assurance.toOption.isNone
#guard (tuned {}).interactions.toOption.map Lean.toJson ==
  (tuned planningWorker).interactions.toOption.map Lean.toJson

end SettlementChecks
