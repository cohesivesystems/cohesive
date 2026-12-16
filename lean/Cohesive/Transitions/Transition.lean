import Cohesive.Transitions.Events

namespace Cohesive

/-- Every branch has a terminal return by construction. -/
inductive Body (s c : Shape) (event : Events) (result : Contract) where
  /-- Write a value computed from the original bindings to the private candidate. -/
  | set : Path s k → Expr s c k → Body s c event result → Body s c event result
  /-- Record an event in program order. Delivery belongs to the interpreter. -/
  | emit : event.Term s c → Body s c event result → Body s c event result
  /-- Evaluate the condition on the original snapshot and run exactly one continuation. -/
  | branch : Expr s c flag → Body s c event result → Body s c event result →
      Body s c event result
  /-- Finish the successful path with a result of the declared contract. -/
  | ret : Expr s c result → Body s c event result

/-- Successful transition decision before a repository has accepted or stored it. -/
structure Applied (s : Shape) (e : Events) (o : Contract) where
  /-- Candidate state after all selected writes. -/
  after : Record s
  /-- Events in execution order. An empty list means the decision emitted nothing. -/
  emissions : List e.Value
  /-- Domain result returned by the selected terminal expression. -/
  outcome : (Value o)

/-- Expressions see the original bindings. Ordered writes update a private candidate. -/
def Body.run (before : Record s) (cmd : Record c) :
    Body s c e o → Record s → Applied s e o
  | .set f v rest, acc => rest.run before cmd (f.write (v.eval before cmd) acc)
  | .emit v rest, acc =>
    let a := rest.run before cmd acc
    { a with emissions := Events.eval (e := e) before cmd v :: a.emissions }
  | .branch p yes no, acc =>
    if p.eval before cmd then yes.run before cmd acc else no.run before cmd acc
  | .ret v, acc => ⟨acc, [], v.eval before cmd⟩

/-- A decision over state `s` and command `c`, with event contract `e` and outcome contract `o`. -/
structure Transition (s c : Shape) (e : Events) (o : Contract) where
  /-- Ordered pairs of a required condition and the outcome to return if it fails. -/
  guards : List (Expr s c flag × Expr s c o)
  /-- Successful program, evaluated only after all guards pass. -/
  body : Body s c e o

/-- Evaluate a typed command against one snapshot. The first failing guard yields `.error`
with a domain outcome and no writes or events. On success `.ok` contains a candidate.
Command validation, invariant enforcement and commit belong to the enclosing application. -/
def Transition.decide (t : Transition s c e o) (x : Record s) (y : Record c) :
    Except (Value o) (Applied s e o) :=
  match t.guards.find? (fun g => !(g.1.eval x y)) with
  | some g => .error (g.2.eval x y)
  | none => .ok (t.body.run x y x)

theorem Transition.admitted (t : Transition s c e o) (x : Record s) (y : Record c) :
    (∃ a, t.decide x y = .ok a) ↔ ∀ g ∈ t.guards, g.1.eval x y = true := by
  unfold decide
  split
  next h =>
    have mem := List.mem_of_find?_eq_some h
    have bad := List.find?_some h
    simp only [Bool.not_eq_true'] at bad
    simp only [reduceCtorEq, exists_false, false_iff]
    intro all
    exact Bool.noConfusion ((all _ mem).symm.trans bad)
  next h =>
    simp [List.find?_eq_none] at h
    exact ⟨fun _ g hg => h g.1 g.2 hg, fun _ => ⟨_, rfl⟩⟩

end Cohesive
