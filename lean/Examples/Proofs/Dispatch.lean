import Cohesive.Syntax.Relation
import Cohesive.Syntax.Process
import Cohesive.Syntax.Transition
import Cohesive.Syntax.Shape
import Cohesive.Verification.Analysis

namespace Cohesive.Examples

abbrev Run : Shape :=
  shape { Id : text, Status : text, Attempt : integer, Enabled : flag }
abbrev Start : Shape := shape { ExpectedAttempt : integer }

def runId : Path Run text := .here
def status : Path Run text := .next .here
def attempt : Path Run integer := .next (.next .here)
def enabled : Path Run flag := .next (.next (.next .here))

open scoped TransitionSyntax in
def startRun : Transition Run Start text text := transition {
  require entity.Enabled else "disabled";
  require entity.Status == "scheduled" else "already-started";
  require entity.Attempt == cmd.ExpectedAttempt else "stale-attempt";
  set Status := "running";
  set Attempt := entity.Attempt + 1;
  emit entity.Id;
  return "started"
}

section
open scoped TransitionSyntax

-- Guard bindings, precedence and the terminal branch are all reflected in the IR.
example : (transition {
    require entity.Enabled && entity.Attempt <= cmd.ExpectedAttempt + 1 else false;
    set Enabled := true;
    if entity.Attempt == -1 then { return true } else { return false }
  } : Transition Run Start text flag) =
    ⟨[(.both (.left enabled) (.le (.left attempt) (.add (.right .here) (.lit 1))), .lit false)],
      .set enabled (.lit true) (.branch (.eq (.left attempt) (.lit (-1)))
        (.ret (.lit true)) (.ret (.lit false)))⟩ := rfl

/-- error: unknown field 'Attempt' -/
#guard_msgs in
example : Transition Run Start text integer := transition { return cmd.Attempt }

/-- error: cannot select 'city' from a scalar -/
#guard_msgs in
example : Transition Run Start text text := transition { return entity.Status.city }

/-- error: ambiguous field 'x' -/
#guard_msgs in
example : Transition (.field "x" flag (.field "x" flag .nil)) Start text flag :=
  transition { return entity.x }

end

def scheduled (n : Int) : Record Run := ("run/1", "scheduled", n, true, ())
def running (n : Int) : Record Run := ("run/1", "running", n, true, ())

theorem start_success (n : Int) :
    startRun.decide (scheduled n) (n, ()) =
      .ok ⟨running (n + 1), ["run/1"], "started"⟩ := by
  simp [Transition.decide, startRun, scheduled, running, Expr.eval, Scalar.equal,
    Path.read, Body.run, Path.write]

theorem cannot_restart (n k : Int) :
    startRun.decide (running n) (k, ()) = .error "already-started" := by rfl

example : startRun.decide ("r", "running", 2, false, ()) (1, ()) =
    .error "disabled" := by rfl
example : startRun.decide (scheduled 0) (1, ()) = .error "stale-attempt" := by rfl

abbrev Entry : Shape := shape { RunId : text, Allowed : flag }
abbrev Key : Shape := shape { Id : text }
section
open scoped RelationSyntax ProcessSyntax

def entries : Query Entry Entry := relation { scan }

def allowed : Query Entry Key := relation {
  from entries
  where row.Allowed
  select { Id := row.RunId }
}

def matching : Query Entry Key := relation {
  from allowed join allowed on left.Id == right.Id
  select { Id := left.Id }
}

def snapshot : List (Record Entry) := [("run/1", true, ()), ("run/2", false, ())]
example : matching.eval snapshot = [("run/1", ())] := by rfl

/-- Specialize the policy to the fixture's single run. Expose rejection explicitly. -/
def launch : Process Run Start Entry text text := process {
  if exists allowed where row.Id == "run/1" then {
    invoke startRun then { return "completed" } else { return "rejected" }
  } else {
    return "denied"
  }
}

example : allowed = .select .scan (.left (.next .here)) (.cons (.left .here) .nil) := rfl
example : matching =
    .join allowed allowed (.eq (.left .here) (.right .here)) (.cons (.left .here) .nil) := rfl
example : launch =
    .existsRow allowed (.eq (.left .here) (.lit "run/1"))
      (.invoke startRun (.ret (.lit "completed")) (.ret (.lit "rejected")))
      (.ret (.lit "denied")) := rfl

-- Read both join inputs and keep duplicates in snapshot order.
private def attempts : Query Run (shape { n : integer, status : text }) := relation {
  from .scan join .scan on left.Id == right.Id
  select { n := left.Attempt, status := right.Status }
}

example : attempts.eval [scheduled 0, running 1] =
    [(0, "scheduled", ()), (0, "running", ()), (1, "scheduled", ()), (1, "running", ())] := rfl

-- A lookup sees the row and command. Success sees the updated entity.
private def tryStart : Process Run Start Run text integer := process {
  if exists attempts where row.n == cmd.ExpectedAttempt && row.status == "scheduled" then {
    invoke startRun then { return entity.Attempt } else { return -1 }
  } else { return cmd.ExpectedAttempt }
}

example : tryStart.run (0, ()) [scheduled 0] (scheduled 0) =
    ⟨running 1, ["run/1"], 1⟩ := rfl
example : tryStart.run (0, ()) [scheduled 0] (running 1) =
    ⟨running 1, [], -1⟩ := rfl
example : tryStart.run (3, ()) [] (scheduled 0) =
    ⟨scheduled 0, [], 3⟩ := rfl

/-- error: expected projection 'Id', got 'RunId' -/
#guard_msgs in
example : Query Entry Key := relation { from entries select { RunId := row.RunId } }

/-- error: duplicate projection 'Id' -/
#guard_msgs in
example : Query Entry Key := relation { from entries select { Id := row.RunId, Id := row.RunId } }

/-- error: expected row.field -/
#guard_msgs in
example : Query Entry Key := relation { from entries select { Id := cmd.RunId } }

/-- error: expected row.field or cmd.field -/
#guard_msgs in
example : Process Run Start Entry text text := process {
  if exists allowed where entity.Id == "run/1" then { return "ok" } else { return "denied" }
}

end

example : launch.run (0, ()) [] (scheduled 0) =
    ⟨scheduled 0, [], "denied"⟩ := by rfl
example : launch.run (0, ()) snapshot (scheduled 0) =
    ⟨running 1, ["run/1"], "completed"⟩ := by rfl
example : launch.run (0, ()) snapshot (running 1) =
    ⟨running 1, [], "rejected"⟩ := by rfl

def server := service launch (scheduled 0) snapshot
def req (id : Nat) : Nat × Record Start := (id, 0, ())

theorem alternatives (a b : Nat) :
    project server [req a, req b] [(a, "completed")] ∧
    project server [req a, req b] [(b, "completed")] := by
  have both := ((Reach.start (m := server)).recv (req a)).recv (req b)
  have winA : project server [req a, req b] [(a, "completed")] :=
    ⟨(running 1, [req b]), both.send _ ⟨[], a, (0, ()), [req b], rfl, rfl, rfl⟩⟩
  have winB : project server [req a, req b] [(b, "completed")] :=
    ⟨(running 1, [req a]), both.send _ ⟨[req a], b, (0, ()), [], rfl, rfl, rfl⟩⟩
  exact ⟨winA, winB⟩

/-- Two distinct winners from the same arrival history, even though the
process, expression and transition interpreters are all deterministic. -/
theorem conflict (a b : Nat) (hne : a ≠ b) : ¬ Pairwise server := by
  intro h
  obtain ⟨winA, winB⟩ := alternatives a b
  rcases (pairwise_iff server).mp h _ _ _ winA winB with hab | hba
  · exact hne (congrArg Prod.fst (List.cons.inj (hab.eq_of_length rfl)).1)
  · exact hne (congrArg Prod.fst (List.cons.inj (hba.eq_of_length rfl)).1).symm

/-- The relation has already admitted run/1. Strip presentation order and
retain only operation IDs with a successful receipt. -/
def wins (t : List (Nat × String)) : List Nat :=
  t.filterMap fun r => if r.2 = "completed" then some r.1 else none

theorem single_winner {st w t} (h : Reach server st w t) :
    (st.1 = scheduled 0 ∧ wins t = []) ∨
    (∃ n id, st.1 = running n ∧ wins t = [id]) := by
  induction h with
  | start => exact .inl ⟨rfl, rfl⟩
  | recv _ _ ih => exact ih
  | tau _ step _ => exact False.elim step
  | @send prev next w t _ receipt step ih =>
    obtain ⟨front, id, cmd, back, _, hr, hn⟩ := step
    subst receipt next
    rcases ih with ⟨hs, hw⟩ | ⟨n, winner, hs, hw⟩
    · rw [hs]
      have cases' :
          launch.run cmd snapshot (scheduled 0) =
            ⟨running 1, ["run/1"], "completed"⟩ ∨
          launch.run cmd snapshot (scheduled 0) =
            ⟨scheduled 0, [], "rejected"⟩ := by
        obtain ⟨k, _⟩ := cmd
        by_cases hk : (0 : Int) = k
        · subst k; exact .inl rfl
        · right
          simp [launch, Process.run, allowed, entries, Query.eval, Query.evalWith, snapshot,
            Transition.decide, startRun, Expr.eval, Path.read, Scalar.equal, scheduled, hk]
      rcases cases' with ha | ha
      · right
        refine ⟨1, id, ?_⟩
        simp [ha, wins, List.filterMap_append] at hw ⊢
        exact hw
      · left
        simp [ha, wins, List.filterMap_append] at hw ⊢
        assumption
    · rw [hs]
      have ha : launch.run cmd snapshot (running n) =
          ⟨running n, [], "rejected"⟩ := by rfl
      right
      refine ⟨n, winner, ?_⟩
      simp [ha, wins, List.filterMap_append] at hw ⊢
      assumption

/-- Even a common upper bound under winner membership is impossible. -/
theorem unordered_conflict (a b : Nat) (hne : a ≠ b) :
    ¬ ∃ t, project server [req a, req b] t ∧ a ∈ wins t ∧ b ∈ wins t := by
  rintro ⟨t, ⟨_, h⟩, ha, hb⟩
  rcases single_winner h with ⟨_, hw⟩ | ⟨_, _, _, hw⟩
  · simp [hw] at ha
  · simp [hw] at ha hb
    exact hne (ha.trans hb.symm)

-- Later expressions read the snapshot, including on both sides of a branch.
def snapshotBody : Body Run Start text text :=
  .set status (.lit "running") <|
  .branch (.left enabled)
    (.emit (.left status) (.emit (.lit "next") (.ret (.left status))))
    (.ret (.lit "disabled"))

example : snapshotBody.run (scheduled 0) (0, ()) (scheduled 0) =
    ⟨running 0, ["scheduled", "next"], "scheduled"⟩ := by rfl

theorem incompatible_winners :
    ¬ Compatible (project server) List.IsPrefix (fun x y => wins x ⊆ wins y) := by
  intro h
  obtain ⟨a, b⟩ := alternatives 0 1
  obtain ⟨t, ht, ha, hb⟩ := h _ _ _ _ [req 0, req 1] a b ⟨[], rfl⟩ ⟨[], rfl⟩
  exact unordered_conflict 0 1 (by decide) ⟨t, ht, ha (by simp [wins]), hb (by simp [wins])⟩

theorem nonconfluent : ¬ Confluent server :=
  fun h => conflict 0 1 (by decide) h.pairwise

end Cohesive.Examples
