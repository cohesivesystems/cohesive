import Cohesive.Channel

/-!
# One durable computation on a realized channel

Admission has already selected a coherent set of facilities. These are
observable operations on that realization, independent of the value carried
by a receipt. Only successful operations permit the next step. An error
ends the attempt and recovery starts from a new acquisition.
-/

namespace Cohesive.Channel.Execution

/-- What remains to be done when the computation returns successfully. -/
inductive Progress where
  /-- No publication. A paused consumer also takes this path. -/
  | idle
  /-- Commit local effects together, including any local settlement or cursor. -/
  | local
  /-- Release a source-owned ticket only after committing a replayable replacement. -/
  | redeliverable
  /-- Persist a receipt with the result and reload before contacting the source. -/
  | checkpoint
  deriving Lean.ToJson

/-- Observable operations. A commit after acknowledgement confirms a receipt. -/
inductive Step where
  /-- Obtain the current state and exclusive publication authority together. -/
  | acquire
  /-- Run at most one bounded computation under that authority. -/
  | compute
  /-- Publish outstanding changes and release the authority. -/
  | commit
  /-- Settle the exact source ticket or persisted receipt. -/
  | acknowledge
  deriving BEq, Lean.ToJson

/-- Only the current owner can confirm a persisted receipt. A competing
worker may already have confirmed it by the time we reacquire. -/
def confirm (pending : Bool) : List Step :=
  if pending then [.acknowledge, .commit] else []

/-- Successful turn. The adapter determines progress from the admitted
binding and the input. The two observations are made under separate leases. -/
def turn (pending : Bool) (progress : Progress) (pendingOnReload : Bool) : List Step :=
  if pending then .acquire :: confirm true
  else [.acquire, .compute] ++ match progress with
    | .idle => []
    | .local => [.commit]
    | .redeliverable => [.commit, .acknowledge]
    | .checkpoint => [.commit, .acquire] ++ confirm pendingOnReload

/-- Recovery never evaluates another input while a durable receipt is owed. -/
theorem recovery_excludes_compute (p : Progress) (later : Bool) :
    .compute ∉ turn true p later := by
  simp [turn, confirm]

/-- Fresh work cannot acknowledge the provider before local publication. -/
theorem publish_before_acknowledge (p : Progress) (later : Bool)
    (h : .acknowledge ∈ turn false p later) :
    ∃ rest, turn false p later = [.acquire, .compute, .commit] ++ rest := by
  cases p <;> simp [turn] at h ⊢

/-- Inspection of one admitted computation with work available. Multiple
inputs of one subscription share the same target and publication authority.
Only a durable receiver receipt has a distinct recovery-only turn. -/
structure Plan where
  /-- Exact consumer or maintained query. -/
  target : Portable.IR.Ref
  /-- Input role when settlement can vary within one computation. -/
  input? : Option String
  /-- Resource that owns publication. -/
  authority : String
  /-- Normal completion assuming no competing worker intervenes. -/
  delivery : List Step
  /-- How a receiver resumes an outstanding confirmation. -/
  confirmation? : Option (List Step)
  deriving Lean.ToJson

/-- Explain a delivery without changing the deployment or checkpoint pin. -/
def explain (target : Portable.IR.Ref) (authority : String) (p : Progress)
    (input : Option String := none) : Plan :=
  ⟨target, input, authority, turn false p true,
    match p with
    | .checkpoint => some (turn true p false)
    | _ => none⟩

end Cohesive.Channel.Execution
