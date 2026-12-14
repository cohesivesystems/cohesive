import Cohesive.Processes.Process

namespace Cohesive

/-- Input-enabled service with internal and visible steps. -/
structure Machine (S I O : Type) where
  initial : S
  receive : S → I → S
  internal : S → S → Prop
  reply : S → O → S → Prop

variable {S I O : Type} (m : Machine S I O)
inductive Reach : S → List I → List O → Prop
  | start : Reach m.initial [] []
  | recv {s w t} (h : Reach s w t) (i : I) :
      Reach (m.receive s i) (w ++ [i]) t
  | tau {s s' w t} (h : Reach s w t) (step : m.internal s s') :
      Reach s' w t
  | send {s s' w t} (h : Reach s w t) (o : O) (step : m.reply s o s') :
      Reach s' w (t ++ [o])

theorem buffer {s w t} (h : Reach m s w t) (more : List I) :
    ∃ s', Reach m s' (w ++ more) t := by
  induction more generalizing s w with
  | nil => exact ⟨s, by simpa using h⟩
  | cons i rest ih => simpa using ih (h.recv i)

/-- Complete CALM §6.5, Definition 46. All finite prefixes count. -/
def project (w : List I) (t : List O) : Prop := ∃ s, Reach m s w t

theorem total (w : List I) : ∃ t, project m w t := by
  obtain ⟨s, h⟩ := buffer m .start w
  exact ⟨[], s, by simpa using h⟩

theorem extend {w j : List I} {t : List O}
    (h : project m w t) (le : w <+: j) : project m j t := by
  obtain ⟨s, hs⟩ := h
  obtain ⟨more, rfl⟩ := le
  exact buffer m hs more

def Pairwise : Prop :=
  ∀ w t w' u j, project m w t → project m w' u → w <+: j → w' <+: j →
    ∃ v, project m j v ∧ t <+: v ∧ u <+: v

theorem pairwise_iff :
    Pairwise m ↔ ∀ w t u, project m w t → project m w u → t <+: u ∨ u <+: t := by
  constructor
  · intro h w t u ht hu
    obtain ⟨v, _, a, b⟩ := h w t w u w ht hu ⟨[], by simp⟩ ⟨[], by simp⟩
    exact List.prefix_or_prefix_of_prefix a b
  · intro h w t w' u j ht hu hw hw'
    have a := extend m ht hw
    have b := extend m hu hw'
    rcases h j t u a b with l | r
    · exact ⟨u, b, l, ⟨[], by simp⟩⟩
    · exact ⟨t, a, ⟨[], by simp⟩, r⟩

/-- One process per request. Scheduling can choose any buffered occurrence.
This interpretation serializes complete invocations and observes correlated outcomes. -/
def service (p : Process s c db e o) (initial : Record s) (rows : List (Record db)) :
    Machine (Record s × List (Nat × Record c)) (Nat × Record c) (Nat × (Value o)) where
  initial := (initial, [])
  receive st req := (st.1, st.2 ++ [req])
  internal _ _ := False
  reply st receipt next := ∃ front id cmd back,
    st.2 = front ++ (id, cmd) :: back ∧
    let a := p.run cmd rows st.1
    receipt = (id, a.outcome) ∧ next = (a.after, front ++ back)

end Cohesive
