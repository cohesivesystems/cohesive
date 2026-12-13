import Cohesive.Transition
import Cohesive.Relation

namespace Cohesive

/-- Finite sequential processes over one entity and one immutable relation snapshot.
The invocation input is forwarded to each transition. -/
inductive Process (s c db : Schema) (e o : Scalar) where
  | invoke : Transition s c e k → Process s c db e o → Process s c db e o →
      Process s c db e o
  | existsRow : Query db q → Expr q c .flag → Process s c db e o →
      Process s c db e o → Process s c db e o
  | ret : Expr s c o → Process s c db e o

/-- A rejection takes the failure edge without changing state or emitting.
Previously successful invocations remain visible to the continuation. -/
def Process.run (cmd : Row c) (rows : List (Row db)) :
    Process s c db e o → Row s → Applied s e o
  | .ret v, x => ⟨x, [], v.eval x cmd⟩
  | .existsRow q p yes no, x =>
    if (q.eval rows).any fun y => p.eval y cmd then yes.run cmd rows x
    else no.run cmd rows x
  | .invoke t yes no, x =>
    match t.decide x cmd with
    | .error _ => no.run cmd rows x
    | .ok a =>
      let b := yes.run cmd rows a.after
      { b with emissions := a.emissions ++ b.emissions }

theorem Process.rejected (t : Transition s c e k) (yes no : Process s c db e o)
    (cmd : Row c) (rows : List (Row db)) (x : Row s)
    (failure : t.decide x cmd = .error reason) :
    (invoke t yes no).run cmd rows x = no.run cmd rows x := by
  simp [run, failure]

end Cohesive
