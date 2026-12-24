import Cohesive.Protocol.Outbox

/-! Crash safety for one origin slot and its dedicated inbox slot. A
schedule is a list of runs separated by restarts. At every crash cut the
authorities retain the pending request, the inbox entry or both. -/
namespace Cohesive.Protocol.Outbox
open Portable.RelationalFlow (Invocation)

variable {i : Invocation} {c : Transfer}

private structure Safe (i : Invocation) (c : Transfer) : Prop where
  pending : c.sender = some i ∨ c.sender = none
  retained : c.receiver = some i ∨ (c.receiver = none ∧ c.sender = some i)
  wire : ∀ p ∈ c.wire, p = .data i ∨ c.receiver = some i

private def reference : Feedback (Option Invocation) (Option Invocation) Invocation Reply where
  retry := id
  receive retained request :=
    match retained with
    | none => (some request, .stored request)
    | some prior =>
      if prior.sameReplay request then (retained, .stored prior)
      else (retained, .conflict request.key)
  confirm pending ack :=
    match pending, ack with
    | some entry, .stored receipt => if entry.sameReplay receipt then none else pending
    | _, _ => pending

private theorem feedback_eq : feedback = reference := by
  unfold feedback reference
  congr 1
  · funext pending
    cases pending <;> rfl
  · funext retained request
    cases retained with
    | none => rfl
    | some prior =>
      simp only [Option.any]
      rcases Bool.eq_false_or_eq_true (prior.sameReplay request) with h | h <;> simp only [h] <;> rfl
  · funext pending ack
    cases pending with
    | none => cases ack <;> rfl
    | some entry =>
      cases ack with
      | conflict => rfl
      | stored receipt =>
        simp only [Option.any]
        rcases Bool.eq_false_or_eq_true (entry.sameReplay receipt) with h | h <;> simp only [h] <;> rfl

private theorem advance (h : Safe i c) (a : Action) : Safe i (feedback.step c a) := by
  rw [feedback_eq]
  have keep (n : Nat) (p : Packet Invocation Reply) (mem : p ∈ c.wire.eraseIdx n) :=
    h.wire p (List.mem_of_mem_eraseIdx mem)
  have push (p : Packet Invocation Reply) (valid : p = .data i ∨ c.receiver = some i) :
      Safe i { c with wire := p :: c.wire } := by
    refine ⟨h.pending, h.retained, ?_⟩
    intro q mem
    rcases List.mem_cons.mp mem with rfl | mem
    · exact valid
    · exact h.wire q mem
  cases a <;> rw [Feedback.step]
  case drop n => exact ⟨h.pending, h.retained, keep n⟩
  case timeout =>
    split
    · exact h
    · rename_i x found
      change c.sender = some x at found
      apply push
      have := h.pending
      grind
  case duplicate =>
    split
    · exact h
    · rename_i p found
      exact push p (h.wire p (List.mem_of_getElem? found))
  case deliver n =>
    split
    · exact h
    · rename_i reply found
      have retained := h.wire _ (List.mem_of_getElem? found)
      refine ⟨?_, .inl (by simp_all), keep n⟩
      have := h.pending
      simp only [reference]
      split <;> grind
    · rename_i entry found
      have origin := h.wire _ (List.mem_of_getElem? found)
      have stored : (reference.receive c.receiver entry).1 = some i := by
        have := h.retained
        simp only [reference]
        split <;> grind
      exact ⟨h.pending, .inl stored, fun _ _ => .inr stored⟩

/-- Each interruption discards only ephemeral traffic. -/
def replay (i : Invocation) (periods : List (List Action)) : Transfer :=
  periods.foldl (fun state events => run (restart state) events) (start i)

private theorem safe (i : Invocation) (periods : List (List Action)) : Safe i (replay i periods) := by
  unfold replay
  refine List.foldlRecOn (motive := Safe i) _ _ ?_ ?_
  · exact ⟨.inl rfl, .inr ⟨rfl, rfl⟩, by simp [start]⟩
  intro state ih events _
  have base : Safe i (restart state) := ⟨ih.pending, ih.retained, by simp [restart]⟩
  exact events.foldlRecOn (motive := Safe i) feedback.step base fun _ h a _ => advance h a

/-- Confirming the sender implies that the exact original invocation
survives at the destination, across arbitrary losses and restarts. -/
theorem confirmed (i : Invocation) (periods : List (List Action))
    (done : (replay i periods).sender = none) : (replay i periods).receiver = some i := by
  have := (safe i periods).retained
  grind

/-- No replay can replace an occupied slot, even with changed evidence. -/
theorem immutable (prior incoming : Invocation) :
    (feedback.receive (some prior) incoming).1 = some prior := by
  simp only [feedback_eq, reference]
  split <;> rfl

/-- One clean retry after a crash completes the handoff, assuming the
canonical comparison recognizes an exact replay of this input. -/
theorem recover (i : Invocation) (self : i.sameReplay i = true)
    (periods : List (List Action)) :
    let after := run (restart (replay i periods)) retryRound
    after.sender = none ∧ after.receiver = some i := by
  have h := safe i periods
  rcases h.retained with stored | ⟨fresh, pending⟩
  · rcases h.pending with pending | pending <;>
      simp [run, Feedback.run, retryRound, Feedback.step, restart, feedback_eq, reference, pending, stored, self]
  · simp [run, Feedback.run, retryRound, Feedback.step, restart, feedback_eq, reference, pending, fresh, self]

end Cohesive.Protocol.Outbox
