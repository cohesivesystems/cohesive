import Cohesive.Wp

namespace Cohesive

/-- Substitute a candidate for the left binding. The command is unchanged. -/
def Expr.atState (state : Expr s c (.object s)) : Expr s c k → Expr s c k
  | .lit v => .lit v
  | .left p => .get p state
  | .right p => .right p
  | .snapshot => state
  | .get p a => .get p (Expr.atState state a)
  | .put p v a => .put p (Expr.atState state v) (Expr.atState state a)
  | .eq a b => .eq (Expr.atState state a) (Expr.atState state b)
  | .add a b => .add (Expr.atState state a) (Expr.atState state b)
  | .le a b => .le (Expr.atState state a) (Expr.atState state b)
  | .both a b => .both (Expr.atState state a) (Expr.atState state b)
  | .choose p a b => .choose (Expr.atState state p) (Expr.atState state a) (Expr.atState state b)

theorem Expr.atState_eval (state : Expr s c (.object s)) (a : Expr s c k)
    (x : Record s) (y : Record c) :
    (Expr.atState state a).eval x y = a.eval (state.eval x y) y := by
  induction a <;> simp_all only [atState, eval]

/-- Symbolic execution for a post-state predicate. Only the final predicate
reads the candidate. Every instruction, including a branch after a write,
still sees the input snapshot. Emissions and return values cannot affect it. -/
def Body.pre (post : Expr s c flag) :
    Body s c e o → Expr s c (.object s) → Expr s c flag
  | .ret _, acc => Expr.atState acc post
  | .set p v next, acc => next.pre post (.put p v acc)
  | .emit _ next, acc => next.pre post acc
  | .branch p yes no, acc => .choose p (yes.pre post acc) (no.pre post acc)

theorem Body.pre_eval (b : Body s c e o) (post : Expr s c flag)
    (x : Record s) (y : Record c) (acc : Expr s c (.object s)) :
    (b.pre post acc).eval x y = post.eval (b.run x y (acc.eval x y)).after y := by
  induction b generalizing acc with
  | ret => exact Expr.atState_eval acc post x y
  | set p v _ ih => exact ih (.put p v acc)
  | emit _ _ ih => exact ih acc
  | branch p _ _ a b =>
    simp only [pre, Expr.eval, run]
    split
    · exact a acc
    · exact b acc

def Body.symbolicWp (b : Body s c e o) (post : Expr s c flag) :=
  b.pre post .snapshot

theorem Body.symbolicWp_exact (b : Body s c e o) (post : Expr s c flag)
    (x : Record s) (y : Record c) :
    (b.symbolicWp post).eval x y = true ↔
      b.wp x y x (fun a => post.eval a.after y = true) := by
  rw [wp_exact, symbolicWp, pre_eval]
  rfl

/-- The query is satisfiable precisely when an admitted input meets
the domain assumptions and initial invariant but breaks the invariant on the candidate. -/
def Transition.violation (t : Transition s c e o) (inv : Expr s c flag)
    (domain : Expr s c flag := .lit true) : Expr s c flag :=
  .both domain (.both inv (.both
    (t.guards.foldr (fun g acc => .both g.1 acc) (.lit true))
    (.eq (t.body.symbolicWp inv) (.lit false))))

private theorem guards_eval (gs : List (Expr s c flag × Expr s c o)) (x : Record s) (y : Record c) :
    (gs.foldr (fun g (acc : Expr s c flag) => Expr.both g.1 acc) (.lit true)).eval x y = true ↔
    ∀ g ∈ gs, g.1.eval x y = true := by
  induction gs <;> simp_all [Expr.eval]

theorem Transition.violation_exact (t : Transition s c e o) (inv domain : Expr s c flag)
    (x : Record s) (y : Record c) :
    (t.violation inv domain).eval x y = true ↔
    domain.eval x y = true ∧ inv.eval x y = true ∧
    ∃ a, t.decide x y = .ok a ∧ inv.eval a.after y = false := by
  simp only [violation, Expr.eval, Bool.and_eq_true,
    Body.symbolicWp, Body.pre_eval, Scalar.equal, beq_iff_eq]
  rw [guards_eval t.guards x y, ← t.admitted x y]
  unfold decide
  split <;> simp

end Cohesive
