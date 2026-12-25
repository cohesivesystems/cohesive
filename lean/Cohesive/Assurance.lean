import Cohesive.Infra
import Cohesive.Realization

/-!
# Storage assurance

One demand per root and semantic requirement. A witness is an index into the
compiled rule catalogue, never an assertion of live readiness. The deployment
pins the catalogue revision, application, connections and accepted queue risk.
-/
namespace Cohesive.Infra
open Portable

/-- One conditional-item construction. Claims are scoped to one account. -/
structure ItemRule where
  /-- Semantic application requirement. -/
  requirement : IR.Capability
  /-- Provider features needed together by the protocol. -/
  features : List Realization.Feature
  /-- Conditions the emulator probe cannot establish. -/
  assumptions : List String
  deriving Lean.ToJson

/-- Both constructions require an exclusive item and conditional replacement.
Only the durable profile relies on acknowledgment surviving restart. -/
def itemRules : List ItemRule :=
  let atomic : ItemRule := {
    requirement := .«atomic-receipts»
    features := [.conditionalReceipt, .boundedRead]
    assumptions := ["Each partition has one conditional item with its receipts retained throughout the retry horizon. Seed membership is immutable and point reads observe current versions."] }
  [atomic, { atomic with
    requirement := .«durable-receipts»
    features := atomic.features ++ [.retainedReceipts]
    assumptions := atomic.assumptions ++ ["The account preserves acknowledged state and receipts across restart."] }]

/-- Application-owned requirement, independent of resource and protocol. -/
structure Obligation where
  /-- Exact version of the state owner. -/
  subject : IR.Ref
  /-- Minimum semantic guarantee. -/
  requirement : IR.Capability
  deriving BEq, Lean.ToJson

/-- Each strategy selects one rule by the obligation's capability. -/
inductive Strategy where
  /-- Conditional write and receipt insertion in one PostgreSQL transaction. -/
  | transaction
  /-- Conditional replacement of one complete item, including receipts. -/
  | conditionalItem
  deriving BEq, Lean.ToJson

/-- A compact reference to the selected construction and its physical scope. -/
structure Witness where
  /-- The complete demand. -/
  obligation : Obligation
  /-- Named resource in the enclosing deployment. -/
  resource : String
  /-- Adapter mechanism whose rule lists assumptions and required evidence. -/
  strategy : Strategy
  deriving BEq, Lean.ToJson

/-- Derive demands in module order. Even a private initializer needs an absence fence. -/
def obligations (app : Application) : Except String (List Obligation) := do
  let mut needs := #[]
  for m in app.entities do
    let .declared e _ := m.root | throw "storage requires declared roots"
    let target : IR.Ref := ⟨e.id, e.revision⟩
    needs := needs.push ⟨target, IR.repositoryCapability app.repository⟩
    unless m.creates.isEmpty do needs := needs.push ⟨target, .«create-if-absent»⟩
    if m.concurrency == .serialized then needs := needs.push ⟨target, .«serialized-commands»⟩
  return needs.toList

/-- Check the actual logical operators, including correlated children.
A catalog dependency alone does not acquire a remote observation. -/
def scans (subject : IR.Ref) : {a r : Shape} → IR.Query.Node a r → Bool
  | _, _, .scan root => root == subject
  | _, _, .sumOver _ node .. | _, _, .page node _ | _, _, .filter node _ | _, _, .project node _ | _, _, .group node .. => scans subject node
  | _, _, .join l r .. | _, _, .leftJoin _ l r .. | _, _, .bind _ l r .. => scans subject l || scans subject r

/-- A satisfaction claim needs each physical premise at the selected connection.
Assumptions remain explicit even if every observable check succeeds. -/
structure Evidence where
  /-- Point-in-time PostgreSQL observations. -/
  observed : String → Check → Prop
  /-- Provider properties, scoped to the configured account. -/
  provides : String → Realization.Feature → Prop
  /-- Environmental premises beyond the adapter's probes. -/
  assumes : String → String → Prop

/-- Actual premises for the exact rule selected by one witness. -/
def Witness.Supported (w : Witness) (e : Evidence) : Prop :=
  match w.strategy with
  | .transaction => ∃ rule ∈ postgres, rule.requirement = w.obligation.requirement ∧
      (∀ c ∈ rule.checks, e.observed w.resource c) ∧
      (∀ a ∈ rule.assumptions, e.assumes w.resource a)
  | .conditionalItem => ∃ rule ∈ itemRules, rule.requirement = w.obligation.requirement ∧
      (∀ f ∈ rule.features, e.provides w.resource f) ∧
      (∀ a ∈ rule.assumptions, e.assumes w.resource a)

/-- A durable witness cannot be supported just by observing conditional publication. -/
theorem retained_required (w : Witness) (e : Evidence)
    (item : w.strategy = .conditionalItem)
    (durable : w.obligation.requirement = .«durable-receipts»)
    (supported : w.Supported e) : e.provides w.resource .retainedReceipts := by
  rw [Witness.Supported, item] at supported
  obtain ⟨r, hr, h, features, _⟩ := supported
  simp [itemRules] at hr
  rcases hr with rfl | rfl
  · simp [durable] at h
  · exact features _ (by simp)

/-- In this catalogue a conditional write alone cannot justify serialized commands.
The selected resource must supply the transaction lock observation. -/
theorem serialized_requires_lock (w : Witness) (e : Evidence)
    (serialized : w.obligation.requirement = .«serialized-commands»)
    (supported : w.Supported e) :
    w.strategy = .transaction ∧ e.observed w.resource .transactionLocks := by
  cases strategy : w.strategy with
  | conditionalItem =>
    rw [Witness.Supported, strategy] at supported
    obtain ⟨r, hr, h, _⟩ := supported
    rw [serialized] at h
    simp [itemRules] at hr
    rcases hr with rfl | rfl <;> cases h
  | transaction =>
    rw [Witness.Supported, strategy] at supported
    obtain ⟨r, hr, h, checks, _⟩ := supported
    rw [serialized] at h
    simp [postgres] at hr
    rcases hr with rfl | rfl | rfl | rfl
    · cases h
    · cases h
    · cases h
    · exact ⟨rfl, checks _ (by simp)⟩

end Cohesive.Infra
