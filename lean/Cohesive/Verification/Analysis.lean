import Cohesive.Relations.Datalog
import Cohesive.Processes.Projection

namespace Cohesive

/-- Pairwise row consistency with explicit observation orders.
A preorder suffices here, so membership can ignore order and duplicates. -/
def Compatible (P : I → O → Prop) (input : I → I → Prop) (output : O → O → Prop) :=
  ∀ i x k y j, P i x → P k y → input i j → input k j →
    ∃ z, P j z ∧ output x z ∧ output y z

theorem ordered_iff (m : Machine S I O) :
    Compatible (project m) List.IsPrefix List.IsPrefix ↔ Pairwise m := Iff.rfl

/-- The graph of a positive query admits a common output at every common
input extension when observations are sets of rows. -/
theorem Query.compatible (q : Query db s) :
    Compatible (fun xs out => out = q.eval xs) (· ⊆ ·) (· ⊆ ·) := by
  rintro xs _ ys _ zs rfl rfl hx hy
  exact ⟨q.eval zs, rfl, q.monotone hx, q.monotone hy⟩

/-- Positive recursion preserves compatibility when the observation is the
least set of facts. This does not cover tests for absence or iteration order. -/
theorem Datalog.compatible (p : Datalog db f) :
    Compatible (fun xs out => out = p.lfp xs) (· ⊆ ·) (fun a b => ∀ z, a z → b z) := by
  rintro xs _ ys _ zs rfl rfl hx hy
  exact ⟨p.lfp zs, rfl, p.monotone hx, p.monotone hy⟩

/-- Outputs reachable by continuing from one particular execution endpoint.
This keeps internal choices which the existential projection forgets. -/
def Future (m : Machine S I O) (state : S) (w : List I) (t : List O)
    (j : List I) (u : List O) : Prop :=
  ∃ dw dt, j = w ++ dw ∧ u = t ++ dt ∧ project { m with initial := state } dw dt

/-- Any finite family of reachable endpoints must have a common continuation
at each common input extension (Complete CALM §6.5, Definition 48). -/
def Confluent (m : Machine S I O) : Prop :=
  ∀ (ends : List (S × List I × List O)) (j : List I),
    (∀ x ∈ ends, Reach m x.1 x.2.1 x.2.2 ∧ x.2.1 <+: j) →
    ∃ u, ∀ x ∈ ends, Future m x.1 x.2.1 x.2.2 j u

theorem Confluent.pairwise {m : Machine S I O} (h : Confluent m) : Pairwise m := by
  apply (pairwise_iff m).mpr
  rintro w t u ⟨a, ha⟩ ⟨b, hb⟩
  obtain ⟨v, hv⟩ := h [(a,w,t), (b,w,u)] w (by
    intro x hx
    rcases List.mem_cons.mp hx with rfl | hx
    · exact ⟨ha, ⟨[], by simp⟩⟩
    · obtain rfl := List.mem_singleton.mp hx
      exact ⟨hb, ⟨[], by simp⟩⟩)
  obtain ⟨_, dt, _, ht, _⟩ := hv (a,w,t) (by simp)
  obtain ⟨_, du, _, hu, _⟩ := hv (b,w,u) (by simp)
  exact List.prefix_or_prefix_of_prefix (l₃ := v) ⟨dt, ht.symm⟩ ⟨du, hu.symm⟩

end Cohesive
