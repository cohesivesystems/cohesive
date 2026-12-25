import Examples.Benchmark
import Cohesive.Deployment

/-! Compensation for the actual transitions interpreted by the worker. -/
open Cohesive
namespace Benchmark

/-- The expected trace names each contract and fixes the order independently
of the transition program. -/
def reservationEvents (sku : String) (n q : Int) :
    List (Events.Value (.named [StockReserved, StockDepleted])) :=
  ⟨StockReserved, (sku, q, ()), by decide⟩ ::
    if q = n then [⟨StockDepleted, (sku, ()), by decide⟩] else []

/-- Given sufficient stock, reserving a positive quantity succeeds exactly once. -/
theorem take_exact (sku part : String) (n q : Int) (pos : 1 ≤ q) (enough : q ≤ n) :
    takeStock.action.decide (sku, part, n, ()) (q, ()) =
      .ok ⟨(sku, part, n - q, ()), reservationEvents sku n q, ReserveResult.member "reserved"⟩ := by
  have remaining : 1 ≤ n := Int.le_trans pos enough
  by_cases h : q = n <;>
    simp [takeStock, Portable.Transition.define, Transition.decide, Expr.eval, Path.read, pos, enough,
      List.find?, Body.run, Path.write, reservationEvents, Scalar.equal, h, remaining]

/-- A release with room for the specified amount restores that amount. -/
theorem release_exact (sku part : String) (n q : Int) (pos : 1 ≤ q) (room : n ≤ maxUnits - q) :
    putBack.action.decide (sku, part, n, ()) (q, ()) =
      .ok ⟨(sku, part, n + q, ()), [], ReleaseResult.member "released"⟩ := by
  simp [putBack, Portable.Transition.define, Transition.decide, Expr.eval, Path.read, pos, room,
    List.find?, Body.run, Path.write]

/-- Preservation ranges over all successful candidates, independently of storage. -/
def Preserves (t : Transition s c e o) (inv : Expr s .nil flag) : Prop :=
  ∀ row cmd result, inv.eval row () = true →
    t.decide row cmd = .ok result →
    inv.eval result.after () = true

theorem stock_bounds (row : Record InventoryItem.schema.shape) :
    inventory.invariant.eval row () = true ↔
      0 ≤ row.2.2.1 ∧ row.2.2.1 ≤ maxUnits := by
  change (decide (0 ≤ row.2.2.1) && decide (row.2.2.1 ≤ maxUnits)) = true ↔ _
  simp

/-- Every accepted take preserves the invariant registered on the inventory module. -/
theorem take_preserves : Preserves takeStock.action inventory.invariant := by
  rintro ⟨sku, part, n, ⟨⟩⟩ ⟨q, ⟨⟩⟩ result h step
  change Int at n q
  have bounds : 0 ≤ n ∧ n ≤ maxUnits := (stock_bounds _).mp h
  have guards := (Transition.admitted _ _ _).mp ⟨result, step⟩
  have allowed : 1 ≤ q ∧ q ≤ n := by
    simp [takeStock, Portable.Transition.define, Expr.eval, Path.read] at guards
    exact ⟨of_decide_eq_true guards.1, of_decide_eq_true guards.2⟩
  rw [take_exact sku part n q allowed.1 allowed.2] at step
  cases step
  apply (stock_bounds _).mpr
  change 0 ≤ n - q ∧ n - q ≤ maxUnits
  omega

/-- Every accepted release preserves the invariant registered on the inventory module. -/
theorem release_preserves : Preserves putBack.action inventory.invariant := by
  rintro ⟨sku, part, n, ⟨⟩⟩ ⟨q, ⟨⟩⟩ result h step
  change Int at n q
  have bounds : 0 ≤ n ∧ n ≤ maxUnits := (stock_bounds _).mp h
  have guards := (Transition.admitted _ _ _).mp ⟨result, step⟩
  have allowed : 1 ≤ q ∧ n ≤ maxUnits - q := by
    simp [putBack, Portable.Transition.define, Expr.eval, Path.read] at guards
    exact ⟨of_decide_eq_true guards.1, of_decide_eq_true guards.2⟩
  rw [release_exact sku part n q allowed.1 allowed.2] at step
  cases step
  apply (stock_bounds _).mpr
  change 0 ≤ n + q ∧ n + q ≤ maxUnits
  omega

/-- With no intervening update, the compensation branch restores the exact row.
This says nothing about database failures or delivery of a compensation. -/
theorem compensation (sku part : String) (n q : Int) (capacity : n ≤ maxUnits)
    (pos : 1 ≤ q) (enough : q ≤ n) :
    (takeStock.action.decide (sku, part, n, ()) (q, ())).toOption.bind
      (fun reserved => (putBack.action.decide reserved.after (q, ())).toOption.map Applied.after)
      = some (sku, part, n, ()) := by
  rw [take_exact sku part n q pos enough]
  simp [Except.toOption, release_exact sku part (n - q) q pos (by omega)]
  rfl

-- Exercise the actual linked catalog. Loss of receipt logging blocks durability
-- while leaving conditional creation and host-lifetime receipts available.
open Infra in
#guard (do
  let model ← service.lower.toOption
  let needs := model.requirements.filter fun need => (assess (fun _ => true) need).isSome
  let observed := fun check => check != Check.loggedReceipts
  let decisions ← needs.mapM (assess observed)
  return (decisions.map (·.rule.requirement), decisions.map (·.missing))) ==
    some ([.«create-if-absent», .«durable-receipts»], [[], [.loggedReceipts]])

open Infra in
#guard (assess (· != .loggedReceipts) .«atomic-receipts»).map (·.missing) == some []

open Infra in
#guard (assess (fun _ => true) .«durable-atomic-entity»).isNone

/-- No acceptance of queue loss can make an asynchronous commit satisfy
a durable application. This theorem concerns compiler diagnostics only. -/
theorem admission_cannot_waive_durability (d : Infra.Deployment)
    (requiresFlush : d.application.repository = .durableReceipts)
    {pg : Infra.Postgres} (selected : d.infrastructure.coordinator? = some pg)
    (unsafeMode : pg.durability = .asynchronous) :
    .durabilityConflict ∈ d.diagnostics := by
  apply List.mem_append_left
  apply List.mem_map.mpr
  exact ⟨(.durabilityConflict, true), List.mem_filter.mpr
    ⟨by simp [requiresFlush, selected, unsafeMode]; rfl, rfl⟩, rfl⟩

/-- A waiver for a host-local queue cannot clear any workflow's durability demand. -/
theorem admission_cannot_waive_workflow (d : Infra.Deployment)
    {i r} (w : Portable.Workflow i r) (declared : .pack w ∈ d.application.workflows)
    (required : w.durability = .required) (localQueue : d.infrastructure.processes = .hostLocal) :
    .workflowDurabilityUnavailable ⟨w.id, w.revision⟩ ∈ d.diagnostics := by
  apply List.mem_append_right
  apply List.mem_append_left
  apply List.mem_filterMap.mpr
  exact ⟨.pack w, declared, by simp [required, localQueue]; rfl⟩

end Benchmark
