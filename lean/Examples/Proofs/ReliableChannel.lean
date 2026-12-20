import Cohesive.Protocol.Ordered

/-!
# Safety under arbitrary finite faults

The network can move, drop and copy packets. The invariant relates every
surviving copy to its original send or to an already delivered prefix.
-/
namespace Cohesive.Protocol.Ordered

variable {α : Type} {sent : List α} {r : Receiver α}

private def Authentic (sent : List α) (s : Segment α) : Prop :=
  sent[s.seq]? = some s.value

private structure Ordered (sent : List α) (r : Receiver α) : Prop where
  trace : r.delivered <+: sent
  buffered : ∀ s ∈ r.buffered, Authentic sent s

private theorem append_next {s : Segment α} (h : Ordered sent r)
    (origin : Authentic sent s) (next : s.seq = r.delivered.length) :
    r.delivered ++ [s.value] <+: sent := by
  unfold Authentic at origin
  rw [next] at origin
  obtain ⟨bound, eq⟩ := List.getElem?_eq_some_iff.mp origin
  have take := List.take_succ_eq_append_getElem bound
  rw [← List.prefix_iff_eq_take.mp h.trace, eq] at take
  rw [← take]
  exact List.take_prefix _ _

private theorem drain_safe (h : Ordered sent r) (fuel : Nat) :
    Ordered sent (r.drain fuel) ∧ r.delivered <+: (r.drain fuel).delivered := by
  induction fuel generalizing r with
  | zero => exact ⟨h, List.prefix_refl _⟩
  | succ n ih =>
    rw [Receiver.drain]
    split
    · exact ⟨h, List.prefix_refl _⟩
    · rename_i s found
      have nextSeq := List.find?_some found
      have trace := append_next h (h.buffered s (List.mem_of_find?_eq_some found))
        (eq_of_beq nextSeq)
      have next : Ordered sent
          ⟨r.delivered ++ [s.value], r.buffered.filter (·.seq != s.seq)⟩ :=
        ⟨trace, fun t mem => h.buffered t (List.mem_filter.mp mem).1⟩
      obtain ⟨safe, grows⟩ := ih next
      exact ⟨safe, (List.prefix_append _ _).trans grows⟩

-- Reduce the ordinary transition to its observable buffer decisions.
private theorem receive_eq (r : Receiver α) (s : Segment α) :
    r.receive s = if s.seq = r.delivered.length then
      Receiver.drain { r with delivered := r.delivered ++ [s.value] } r.buffered.length
    else if s.seq < r.delivered.length || r.buffered.any (·.seq == s.seq) then r
    else { r with buffered := s :: r.buffered } := by
  simp only [Receiver.receive, Receiver.window, controls, receive, Endpoints.react,
    Process.run, Transition.decide, List.find?, Body.run, Expr.eval, Path.read, Path.write,
    Scalar.equal, Portable.Transition.define, beq_iff_eq, decide_eq_true_eq,
    Int.ofNat_inj, Int.ofNat_le]
  rcases Nat.lt_trichotomy s.seq r.delivered.length with h | h | h
  · simp [h, Nat.le_of_lt h, Nat.ne_of_lt h]
  · simp [h]
  · simp [Nat.not_le_of_lt h, Nat.ne_of_gt h, Nat.not_lt_of_ge (Nat.le_of_lt h)]
    split <;> split <;> first | rfl | grind

private def reference (sent : List α) : Feedback Nat (Receiver α) (Segment α) Nat where
  retry n := sent[n]?.map (Segment.mk n)
  receive r s :=
    let next := r.receive s
    (next, next.delivered.length)
  confirm := max

private theorem feedback_eq (sent : List α) : feedback sent = reference sent := by
  unfold feedback reference
  congr 1
  · funext n
    cases h : sent[n]? <;> simp [controls, retry, Transform.apply, Expr.eval,
      Path.read, Mapping.apply, Project.eval, Projection.build, h]
  · funext n ack
    simp only [controls, Endpoints.feedback, confirm, Endpoints.react, Process.run,
      Transition.decide, List.find?, Body.run, Expr.eval, Path.read, Path.write,
      Portable.Transition.define]
    by_cases h : n ≤ ack <;> simp [h] <;> omega

private theorem receive_safe {s : Segment α} (h : Ordered sent r)
    (origin : Authentic sent s) :
    Ordered sent (r.receive s) ∧ r.delivered <+: (r.receive s).delivered := by
  rw [receive_eq]
  split
  · rename_i next
    have accepted : Ordered sent { r with delivered := r.delivered ++ [s.value] } :=
      ⟨append_next h origin next, h.buffered⟩
    obtain ⟨safe, grows⟩ := drain_safe accepted r.buffered.length
    exact ⟨safe, (List.prefix_append _ _).trans grows⟩
  · split
    · exact ⟨h, List.prefix_refl _⟩
    · refine ⟨⟨h.trace, ?_⟩, List.prefix_refl _⟩
      intro t mem
      rcases List.mem_cons.mp mem with rfl | mem
      · exact origin
      · exact h.buffered t mem

/-- Any retransmission of an already released position leaves both the
visible trace and the reorder buffer unchanged. -/
theorem duplicate_suppressed (s : Segment α) (old : s.seq < r.delivered.length) :
    r.receive s = r := by
  simp [receive_eq, old, Nat.ne_of_lt old]

private def Valid (sent : List α) (delivered : Nat) : Packet (Segment α) Nat → Prop
  | .ack n => n ≤ delivered
  | .data s => Authentic sent s

private structure Safe (sent : List α) (c : Connection α) : Prop where
  ordered : Ordered sent c.receiver
  sender : c.sender ≤ c.receiver.delivered.length
  wire : ∀ p ∈ c.wire, Valid sent c.receiver.delivered.length p

private theorem start_safe (sent : List α) : Safe sent (start sent) := by
  refine ⟨⟨List.nil_prefix, by simp [start]⟩, Nat.le_refl _, ?_⟩
  intro p mem
  obtain ⟨i, bound, rfl⟩ := List.mem_mapIdx.mp mem
  exact List.getElem?_eq_getElem bound

private theorem step_safe {c : Connection α} (h : Safe sent c) (a : Action) :
    Safe sent ((feedback sent).step c a) ∧ c.receiver.delivered <+: ((feedback sent).step c a).receiver.delivered := by
  rw [feedback_eq]
  have keep (i : Nat) (p : Packet (Segment α) Nat) (mem : p ∈ c.wire.eraseIdx i) :=
    h.wire p (List.mem_of_mem_eraseIdx mem)
  have push (p : Packet (Segment α) Nat) (valid : Valid sent c.receiver.delivered.length p) :
      Safe sent { c with wire := p :: c.wire } := by
    refine ⟨h.ordered, h.sender, ?_⟩
    intro q mem
    rcases List.mem_cons.mp mem with rfl | mem
    · exact valid
    · exact h.wire q mem
  cases a <;> rw [Feedback.step]
  case timeout =>
    split
    · exact ⟨h, List.prefix_refl _⟩
    · rename_i v found
      obtain ⟨x, pos, rfl⟩ := Option.map_eq_some_iff.mp found
      exact ⟨push (.data ⟨c.sender, x⟩) pos, List.prefix_refl _⟩
  case drop i => exact ⟨⟨h.ordered, h.sender, keep i⟩, List.prefix_refl _⟩
  case duplicate =>
    split
    · exact ⟨h, List.prefix_refl _⟩
    · rename_i p found
      exact ⟨push p (h.wire p (List.mem_of_getElem? found)), List.prefix_refl _⟩
  case deliver i =>
    split
    · exact ⟨h, List.prefix_refl _⟩
    · rename_i n found
      have ack : n ≤ c.receiver.delivered.length := h.wire _ (List.mem_of_getElem? found)
      exact ⟨⟨h.ordered, Nat.max_le.mpr ⟨h.sender, ack⟩, keep i⟩, List.prefix_refl _⟩
    · rename_i s found
      obtain ⟨safe, grows⟩ := receive_safe (s := s) h.ordered
        (h.wire _ (List.mem_of_getElem? found))
      refine ⟨⟨safe, Nat.le_trans h.sender grows.length_le, ?_⟩, grows⟩
      intro p mem
      rcases List.mem_cons.mp mem with rfl | mem
      · exact Nat.le_refl _
      · cases p with
        | data _ => exact keep i _ mem
        | ack n => exact Nat.le_trans (keep i (.ack n) mem) grows.length_le

private theorem replay_safe {c : Connection α} (h : Safe sent c) (actions : List Action) :
    Safe sent (actions.foldl ((feedback sent).step) c) ∧
    c.receiver.delivered <+: (actions.foldl ((feedback sent).step) c).receiver.delivered := by
  induction actions generalizing c with
  | nil => exact ⟨h, List.prefix_refl _⟩
  | cons a rest ih =>
    obtain ⟨safe, grows⟩ := step_safe h a
    obtain ⟨final, more⟩ := ih safe
    exact ⟨final, grows.trans more⟩

/-- After arbitrary faults, the visible trace is an exact prefix of the
original input, including the multiplicity of equal values. -/
theorem ordered (sent : List α) (actions : List Action) :
    (run sent actions).receiver.delivered <+: sent :=
  (replay_safe (start_safe sent) actions).1.ordered.trace

/-- At the outer boundary a complete lower session refines one data
delivery or one loss, even if the lower sender never received its ACK. -/
theorem carry_refines {S R D A : Type} (outer : Feedback S R D A) (c : Session S R D A)
    (schedule : List Action) :
    carry outer c schedule = outer.step c (.drop 0) ∨
    carry outer c schedule = outer.step c (.deliver 0) := by
  obtain ⟨sender, receiver, wire⟩ := c
  cases wire with
  | nil => exact .inl rfl
  | cons packet rest =>
    have trace := ordered [packet] schedule
    simp only [carry]
    cases visible : (run [packet] schedule).receiver.delivered with
    | nil => exact .inl rfl
    | cons first tail =>
      rw [visible] at trace
      obtain ⟨more, eq⟩ := trace
      have same : first = packet := by simp_all
      subst first
      exact .inr rfl

/-- No continuation can retract or rewrite an already visible position. -/
theorem monotone (sent : List α) (before after : List Action) :
    (run sent before).receiver.delivered <+: (run sent (before ++ after)).receiver.delivered := by
  unfold run Feedback.run
  rw [List.foldl_append]
  exact (replay_safe (replay_safe (start_safe sent) before).1 after).2

/-- Cumulative ACKs never claim more than the receiver has exposed. -/
theorem acknowledged_prefix (sent : List α) (actions : List Action) :
    (run sent actions).sender ≤ (run sent actions).receiver.delivered.length :=
  (replay_safe (start_safe sent) actions).1.sender

/-- A stream sees its own original order, even with arbitrary interleaving. -/
theorem stream_ordered (sent : List (Frame α)) (actions : List Action) (id : Nat) :
    demux id (run sent actions).receiver.delivered <+: demux id sent :=
  (ordered sent actions).filterMap _

private theorem retry_progress {c : Connection α} (h : Safe sent c)
    (pending : c.sender < sent.length) :
    c.sender < (retryRound.foldl ((feedback sent).step) c).sender := by
  let s : Segment α := ⟨c.sender, sent[c.sender]⟩
  have progress : c.sender < (c.receiver.receive s).delivered.length := by
    rcases Nat.lt_or_eq_of_le h.sender with behind | current
    · rw [duplicate_suppressed s behind]
      exact behind
    · have valid : Authentic sent s := List.getElem?_eq_getElem pending
      have trace := append_next h.ordered valid current
      have accepted : Ordered sent { c.receiver with
          delivered := c.receiver.delivered ++ [s.value] } := ⟨trace, h.ordered.buffered⟩
      have grows := (drain_safe accepted c.receiver.buffered.length).2.length_le
      rw [receive_eq, ite_eq_left (show s.seq = _ from current)]
      simpa [current, Nat.lt_iff_add_one_le] using grows
  rw [feedback_eq]
  simp only [retryRound, List.foldl_cons, List.foldl_nil, Feedback.step, reference, Option.map_some, List.getElem?_eq_getElem pending,
    List.getElem?_cons_zero, List.eraseIdx_zero]
  exact Nat.lt_of_lt_of_le progress (Nat.le_max_right _ _)

/-- Clean rounds until the batch has been cumulatively acknowledged.
This is a sufficient schedule, never a bound on real elapsed time. -/
def rounds : Nat → List Action
  | 0 => []
  | n + 1 => retryRound ++ rounds n

private theorem finish {c : Connection α} (h : Safe sent c)
    (budget : Nat) (enough : sent.length ≤ c.sender + budget) :
    ∃ n ≤ budget, ((rounds n).foldl ((feedback sent).step) c).sender = sent.length := by
  have upper := Nat.le_trans h.sender h.ordered.trace.length_le
  induction budget generalizing c with
  | zero => exact ⟨0, Nat.le_refl _, Nat.le_antisymm upper enough⟩
  | succ n ih =>
    by_cases done : c.sender = sent.length
    · exact ⟨0, Nat.zero_le _, done⟩
    have progress := retry_progress h (by omega)
    have safe := (replay_safe h retryRound).1
    obtain ⟨k, bound, complete⟩ := ih safe (by omega)
      (Nat.le_trans safe.sender safe.ordered.trace.length_le)
    refine ⟨k + 1, Nat.succ_le_succ bound, ?_⟩
    rw [rounds, List.foldl_append]
    exact complete

/-- After any finite fault schedule, at most one clean retry round per
unacknowledged unit suffices for exact delivery and sender confirmation.
There is no promise that the network ever supplies these rounds. -/
theorem recover (sent : List α) (faults : List Action) :
    ∃ n ≤ sent.length - (run sent faults).sender,
      (run sent (faults ++ rounds n)).sender = sent.length ∧
      (run sent (faults ++ rounds n)).receiver.delivered = sent := by
  have safe : Safe sent (run sent faults) := (replay_safe (start_safe sent) faults).1
  obtain ⟨n, bound, complete⟩ := finish safe (sent.length - (run sent faults).sender) (by omega)
  have ack : (run sent (faults ++ rounds n)).sender = sent.length := by
    rw [run, Feedback.run, List.foldl_append]
    exact complete
  have trace := ordered sent (faults ++ rounds n)
  have delivered := acknowledged_prefix sent (faults ++ rounds n)
  rw [ack] at delivered
  exact ⟨n, bound, ack, trace.eq_of_length (Nat.le_antisymm trace.length_le delivered)⟩

end Cohesive.Protocol.Ordered
