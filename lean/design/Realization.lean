import Std

/-!
# Conditional realization for one entity key

Run `lake env lean design/Realization.lean` from lean/. The machine describes a
contract an adapter must implement. Facility settings are hypotheses about all
writers, including failover. See Realization.md for the evidence still needed.
-/
namespace Cohesive.RealizationStudy

/-- Observable application requirements at one key. -/
inductive Need where
  /-- At most one turn runs at any instant. -/
  | exclusiveTurns
  /-- Only the current owner can publish. -/
  | currentWriter
  deriving DecidableEq

/-- A selection of infrastructure facts supplied with the chosen binding. -/
inductive Binding where
  /-- One turn per lease with optional fencing and handoff acknowledgement. -/
  | lease (atomicFence quiescentTransfer : Bool)
  /-- Actor delivery with reentrancy and migration settings. -/
  | actor (reentrant drainOnMove : Bool)

/-- Operational choices for admission, transfer and publication respectively. -/
structure Protocol where
  /-- At most one running turn in each generation. -/
  single : Bool
  /-- Wait for all live turns before changing owner. -/
  drain : Bool
  /-- Compare the owner's token atomically with publication. -/
  fence : Bool

/-- A lease admits one holder turn per generation. An actor may admit nested
turns. Draining requires confirmed termination before ownership changes. -/
def Binding.protocol : Binding → Protocol
  | .lease atomicFence quiescentTransfer => ⟨true, quiescentTransfer, atomicFence⟩
  | .actor reentrant drainOnMove => ⟨!reentrant, drainOnMove, false⟩

/-- Missing premises with distinct remediation paths. -/
inductive Gap where
  /-- Serialize delivery within an activation. -/
  | overlappingAdmission
  /-- Wait for the old turn to terminate before admitting a new owner. -/
  | undrainedTransfer
  /-- Fence publication atomically or establish a draining transfer. -/
  | stalePublication
  deriving DecidableEq

/-- Return every residual obligation for a selected construction. -/
def gaps (n : Need) (p : Protocol) : List Gap :=
  match n with
  | .exclusiveTurns =>
    (if p.single then [] else [.overlappingAdmission]) ++
    (if p.drain then [] else [.undrainedTransfer])
  | .currentWriter =>
    if p.fence || p.drain then [] else [.stalePublication]

/-- Discharge in the model means no residual premises for this requirement. -/
def check (n : Need) (p : Protocol) : Bool := (gaps n p).isEmpty

/-- Each live turn carries the generation in which it started. Generations
are never reused. Multiple occurrences represent independent turns. -/
structure State where
  /-- Current ownership generation. -/
  owner : Nat := 0
  /-- Generations of unfinished turns. -/
  live : List Nat := []

/-- An arbitrary schedule can include a late completion after transfer. -/
inductive Event where
  /-- Attempt to admit a new turn. -/
  | start
  /-- Attempt to move the key to a new owner. -/
  | transfer
  /-- Complete one live turn of the given generation. -/
  | finish (generation : Nat)

/-- One atomic boundary. The optional output identifies a published write.
A fenced-out turn still finishes. A spurious finish has no effect. -/
def step (p : Protocol) (s : State) : Event → State × Option Nat
  | .start =>
    if p.single && s.live.contains s.owner then (s, none)
    else ({ s with live := s.owner :: s.live }, none)
  | .transfer =>
    if p.drain && !s.live.isEmpty then (s, none)
    else ({ s with owner := s.owner + 1 }, none)
  | .finish g =>
    if s.live.contains g then
      ({ s with live := s.live.erase g }, if p.fence && g != s.owner then none else some g)
    else (s, none)

/-- Reachable state after a finite prefix, including rejected requests. -/
def run (p : Protocol) (events : List Event) : State :=
  events.foldl (fun s e => (step p s e).1) {}

/-- Draining keeps every live turn in the current generation. -/
private def Aligned (s : State) : Prop := ∀ g ∈ s.live, g = s.owner

private theorem preserves (p : Protocol) (drain : p.drain = true)
    (s : State) (h : Aligned s) (e : Event) : Aligned (step p s e).1 := by
  cases e with
  | start =>
    simp only [step]
    split
    · exact h
    · simp [Aligned]
      exact h
  | transfer =>
    cases hl : s.live <;> simp [step, drain, hl, Aligned] at h ⊢
    exact h
  | finish g =>
    simp only [step]
    split
    · exact fun i hi => h i (List.mem_of_mem_erase hi)
    · exact h

private theorem invariantOnRun (p : Protocol) (inv : State → Prop) (init : inv {})
    (keep : ∀ s, inv s → ∀ e, inv (step p s e).1) (xs : List Event) : inv (run p xs) := by
  unfold run
  generalize ({} : State) = s at init ⊢
  induction xs generalizing s with
  | nil => exact init
  | cons e xs ih => exact ih _ (keep s init e)

private theorem aligned (p : Protocol) (drain : p.drain = true) (xs : List Event) :
    Aligned (run p xs) :=
  invariantOnRun p Aligned (by simp [Aligned]) (preserves p drain) xs

/-- Under either construction, any publication following any schedule is
attributable to the current owner, including after repeated handoffs. -/
theorem currentWriter (b : Binding) (ok : check .currentWriter b.protocol = true)
    (xs : List Event) (e : Event) (g : Nat)
    (published : (step b.protocol (run b.protocol xs) e).2 = some g) :
    g = (run b.protocol xs).owner := by
  simp [check, gaps] at ok
  cases e <;> simp only [step] at published
  all_goals split at published <;> simp_all
  grind [aligned, Aligned]

/-- The stronger rule establishes non-overlap at every event boundary. -/
theorem exclusiveTurns (b : Binding) (ok : check .exclusiveTurns b.protocol = true)
    (xs : List Event) : (run b.protocol xs).live.length ≤ 1 := by
  simp [check, gaps] at ok
  suffices h : ∀ s : State, Aligned s ∧ s.live.length ≤ 1 → ∀ e,
      Aligned (step b.protocol s e).1 ∧ (step b.protocol s e).1.live.length ≤ 1 from
    (invariantOnRun b.protocol (fun s => Aligned s ∧ s.live.length ≤ 1)
      (by simp [Aligned]) h xs).2
  intro s ⟨ha, ih⟩ e
  refine ⟨preserves b.protocol ok.2 s ha e, ?_⟩
  cases e with
  | start =>
    cases hl : s.live with
    | nil => simp [step, hl]
    | cons a l =>
      have eq := ha a (by simp [hl])
      simp [step, ok.1, hl, eq] at ih ⊢
      exact ih
  | transfer => simp only [step]; split <;> exact ih
  | finish g =>
    simp only [step]
    split
    · exact Nat.le_trans (List.length_erase_le ..) ih
    · exact ih

private def overlap : List Event := [.start, .transfer, .start]
private def unfenced := (Binding.lease false false).protocol
private def fenced := (Binding.lease true false).protocol

#guard gaps .exclusiveTurns (Binding.actor true false).protocol ==
  [.overlappingAdmission, .undrainedTransfer]
#guard gaps .currentWriter unfenced == [.stalePublication]

-- A timeout can leave two live turns. Fencing changes only the publication.
#guard (run fenced overlap).live == [1, 0]
#guard (step unfenced (run unfenced overlap) (.finish 0)).2 == some 0
#guard (step fenced (run fenced overlap) (.finish 0)).2 == none
#guard (step fenced (run fenced overlap) (.finish 1)).2 == some 1
#guard check .currentWriter fenced && !check .exclusiveTurns fenced
#guard check .exclusiveTurns (Binding.lease true true).protocol
#guard check .exclusiveTurns (Binding.actor false true).protocol
#guard !check .exclusiveTurns (Binding.actor true true).protocol
#guard !check .currentWriter (Binding.actor false false).protocol

/- A separate deployment decision. In this example the authority permits
one specific risk for a runnable development profile. The caller supplies
an authenticated decision and an explicit evaluation time. -/

/-- Evidence assessment, following Cohesive.Assurance. -/
inductive ProofState where
  /-- Discharged within the declared scope. -/
  | proven
  /-- Depends on explicit premises. -/
  | conditional
  /-- An applicable counterexample exists. -/
  | disproven
  /-- Insufficient evidence. -/
  | unknown
  deriving DecidableEq

/-- Opaque identities represent exact, versioned subjects in this study. -/
structure Scope where
  /-- Deployment environment identity. -/
  environment : String
  /-- Fingerprint covering the plan, bindings, dependencies and policy. -/
  plan : String
  /-- Fingerprint of a single requirement and its scope. -/
  claim : String
  deriving DecidableEq

/-- The policy input has already been checked for authority and audit metadata. -/
structure Acceptance where
  /-- Exact subject approved by the risk owner. -/
  scope : Scope
  /-- Exclusive upper bound in the policy clock. -/
  expires : Nat

/-- Deployment permission under the selected policy. -/
inductive Gate where
  /-- The normal proof threshold is met. -/
  | cleared
  /-- Deployment is allowed with a visible residual risk. -/
  | waived (risk : Acceptance)
  /-- Deployment is refused. -/
  | blocked

/-- Illustrative strict policy for an already executable plan. Only the
designated development durability claim can receive an exception. -/
def assess (devDurability subject : Scope) (now : Nat) (fact : ProofState)
    (risk : Option Acceptance) : ProofState × Gate :=
  (fact, if fact = .proven then .cleared else
    match risk with
    | some r => if subject = devDurability ∧ r.scope = subject ∧ now < r.expires
                then .waived r else .blocked
    | none => .blocked)

/-- Accepting risk can change deployment permission only. -/
theorem assessmentPreserved (allowed subject : Scope) (now : Nat) (fact : ProofState)
    (risk : Option Acceptance) : (assess allowed subject now fact risk).1 = fact := rfl

private def dev : Scope := ⟨"dev", "ephemeral-v1", "survive-restart"⟩
private def release (subject : Scope) (now : Nat) :=
  assess dev subject now .disproven (some ⟨dev, 10⟩)

#guard match release dev 9 with | (.disproven, .waived _) => true | _ => false
#guard match release dev 10 with | (_, .blocked) => true | _ => false
#guard match release { dev with environment := "prod" } 9 with | (_, .blocked) => true | _ => false
#guard match release { dev with plan := "v2" } 9 with | (_, .blocked) => true | _ => false
#guard match release { dev with claim := "current-writer" } 9 with | (_, .blocked) => true | _ => false

end Cohesive.RealizationStudy
