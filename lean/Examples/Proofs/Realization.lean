import Examples.Mixed

/-! The assumptions belong to the operator and provider. The proof checks that
the actual mixed deployment assigns every demand to a sufficient construction.
It does not prove that either database honors its advertised guarantees. -/
namespace Benchmark
open Cohesive Cohesive.Infra Cohesive.Portable

private def owner (entity : Entity s) : IR.Ref := ⟨entity.id, entity.revision⟩

private def expected : List Witness := [
  ⟨⟨owner Order, .«durable-receipts»⟩, "primary", .transaction⟩,
  ⟨⟨owner Order, .«create-if-absent»⟩, "primary", .transaction⟩,
  ⟨⟨owner InventoryItem, .«durable-receipts»⟩, "inventory", .conditionalItem⟩,
  ⟨⟨owner Reservation, .«durable-receipts»⟩, "primary", .transaction⟩,
  ⟨⟨owner Reservation, .«create-if-absent»⟩, "primary", .transaction⟩]

-- Avoid normalizing every transition payload when deployment checks only
-- the workflow's transaction requirements.
attribute [local cbv_opaque] fulfill
@[local cbv_eval] private theorem noScopes : fulfill.isolationSites = [] := by rfl
@[local cbv_eval] private theorem noContinuations : fulfill.continuations = [] := by rfl
@[local cbv_eval] private theorem lifetime : fulfill.durability = .optional := by rfl
@[local cbv_eval] private theorem attempts : fulfill.recovery = .ephemeral := by rfl

set_option maxRecDepth 4096 in
set_option maxHeartbeats 1200000 in
theorem fulfillment_realizable (e : Evidence)
    (checks : ∀ rule ∈ [postgres[1], postgres[2]], ∀ c ∈ rule.checks, e.observed "primary" c)
    (pg : ∀ rule ∈ [postgres[1], postgres[2]], ∀ a ∈ rule.assumptions, e.assumes "primary" a)
    (account : ∀ f ∈ [Realization.Feature.conditionalReceipt, .boundedRead, .retainedReceipts],
      e.provides "inventory" f)
    (item : ∀ rule ∈ itemRules, ∀ a ∈ rule.assumptions, e.assumes "inventory" a) :
    Satisfies mixed e := by
  refine ⟨expected, ?_, ?_, ?_⟩
  -- Finish the indexed record projection with full definitional unfolding.
  · cbv <;> with_unfolding_all rfl
  · rfl
  · intro w hw
    simp only [expected, List.mem_cons, List.not_mem_nil, or_false] at hw
    rcases hw with rfl | rfl | rfl | rfl | rfl
    all_goals first
      | exact ⟨postgres[1], by simp [postgres], rfl, checks _ (by simp), pg _ (by simp)⟩
      | exact ⟨postgres[2], by simp [postgres], rfl, checks _ (by simp), pg _ (by simp)⟩
      | exact ⟨itemRules[1], by simp [itemRules], rfl, account, item _ (by simp [itemRules])⟩

-- Changing the authority cannot borrow features from a neighboring account.
#guard (realize service { mixed.infrastructure with resources := [.postgres database] }).assurance.toOption.isNone
#guard (realize service { mixed.infrastructure with placements := [] }).assurance.toOption.isNone
#guard (realize service { mixed.infrastructure with entities := .exclusiveTurns }).assurance.toOption.isNone

-- PostgreSQL cannot serialize a command whose state lives in a Cosmos item.
#guard (stockAccount.discharge ⟨owner InventoryItem, .«serialized-commands»⟩).toOption.isNone

end Benchmark
