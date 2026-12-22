import Cohesive.Relations.Relation

namespace Cohesive

/-- A total row transformation with no lookup binding. -/
abbrev Mapping (source target : Shape) := Project source .nil target

namespace Projection

variable {F : Contract → Type}
  (descend : ∀ {s k}, Path s k → F (.object s) → F k)

/-- Retrieve the definition of a field, delegating nested object reads to its language. -/
def atPath : Path s k → Projection F s → F k
  | .here, .cons v _ => v
  | .next p, .cons _ vs => atPath p vs
  | .down p q, vs => descend q (atPath p vs)

theorem read_build (eval : ∀ {k}, F k → Value k)
    (law : ∀ {s k} (q : Path s k) (v : F (.object s)), eval (descend q v) = q.read (eval v))
    (p : Path s k) (vs : Projection F s) :
    p.read (vs.build eval) = eval (atPath descend p vs) := by
  induction p with
  | here => cases vs; rfl
  | next p ih => cases vs; exact ih _
  | down p q ih _ => simp only [Path.read, atPath, law, ih]

end Projection

namespace Project

/-- Package a projection as a nested object expression. -/
def record : Project l r s → Expr l r (.object s)
  | .nil => .lit ()
  | .cons v vs => .cons v (record vs)

theorem record_eval (p : Project l r s) (x : Record l) (y : Record r) :
    p.record.eval x y = p.eval x y := by
  induction p <;> simp_all only [record, Expr.eval, eval_nil, eval_cons]

/-- Resolve a projected field without materializing the intermediate row. -/
def field (p : Path s k) (vs : Project l r s) : Expr l r k :=
  Projection.atPath (fun q v => Expr.get q v) p vs

theorem field_eval (p : Path s k) (vs : Project l r s) (x : Record l) (y : Record r) :
    (field p vs).eval x y = p.read (vs.eval x y) :=
  (Projection.read_build (fun q v => Expr.get q v) (fun a => a.eval x y)
    (fun _ _ => rfl) p vs).symm

/-- A closed projection cannot refer to any field of the empty binding. -/
theorem emptyPath (p : Path s k) (h : s = .nil) : False := by
  induction p with
  | here | next => contradiction
  | down _ _ ih _ => exact ih h

/-- Inline a subsequent mapping into a projection, retaining both input bindings. -/
def fuse (p : Project l r s) : Mapping s t → Project l r t
  | .nil => .nil
  | .cons v vs =>
    .cons (Expr.subst p.record (fun q => field q p)
      (fun q => False.elim (emptyPath q rfl)) v) (p.fuse vs)

theorem fuse_eval (p : Project l r s) (m : Mapping s t) (x : Record l) (y : Record r) :
    (p.fuse m).eval x y = m.eval (p.eval x y) () := by
  induction m with
  | nil => rfl
  | cons v vs ih =>
    simp only [fuse, eval_cons, ih, Prod.mk.injEq, and_true]
    apply Expr.subst_eval
    · exact p.record_eval x y
    · exact fun q => field_eval q p x y
    · exact fun q => False.elim (emptyPath q rfl)

end Project

namespace Mapping

private def copyFields (s : Shape) (lift : ∀ {k}, Path s k → Path l k) : Mapping l s :=
  match s with
  | .nil => .nil
  | .field _ _ tail => .cons (.left (lift .here)) (copyFields tail (fun q => lift (.next q)))

private theorem copy_eval (s : Shape) (lift : ∀ {k}, Path s k → Path l k)
    (x : Record l) (xs : Record s) (h : ∀ {k} (q : Path s k), (lift q).read x = q.read xs) :
    (copyFields s lift).eval x () = xs := by
  cases s with
  | nil => rfl
  | field _ _ tail =>
    exact Prod.ext (h .here) (copy_eval tail (fun q => lift (.next q)) x xs.2 (fun q => h (.next q)))
termination_by sizeOf s

def identity (s : Shape) : Mapping s s := copyFields s (fun q => q)

def apply (m : Mapping s t) (x : Record s) := m.eval x ()

def compose (f : Mapping a b) (g : Mapping b c) : Mapping a c := f.fuse g

theorem identity_apply (x : Record s) : (identity s).apply x = x :=
  copy_eval s (fun q => q) x x (fun _ => rfl)

theorem compose_apply (f : Mapping a b) (g : Mapping b c) (x : Record a) :
    (f.compose g).apply x = g.apply (f.apply x) := f.fuse_eval g x ()

theorem left_identity (f : Mapping a b) (x : Record a) :
    ((identity a).compose f).apply x = f.apply x := by rw [compose_apply, identity_apply]

theorem right_identity (f : Mapping a b) (x : Record a) :
    (f.compose (identity b)).apply x = f.apply x := by rw [compose_apply, identity_apply]

theorem associative (f : Mapping a b) (g : Mapping b c) (h : Mapping c d) (x : Record a) :
    ((f.compose g).compose h).apply x = (f.compose (g.compose h)).apply x := by
  simp only [compose_apply]

/-- Use the same mapping as a projection over any query, including a rule body. -/
def over (m : Mapping s t) (q : Query db s ctx) : Query db t ctx := .select q (.lit true) m

theorem over_eval (m : Mapping s t) (q : Query db s) (rows : List (Record db)) :
    (m.over q).eval rows = (q.eval rows).map m.apply := by
  simp only [over, Query.eval, Query.evalWith, Expr.eval]
  rw [List.filter_eq_self.mpr (by simp)]
  rfl

theorem fusion (f : Mapping a b) (g : Mapping b c) (q : Query db a) (rows : List (Record db)) :
    ((f.compose g).over q).eval rows = (g.over (f.over q)).eval rows := by
  rw [over_eval, over_eval, over_eval, List.map_map]
  exact congrArg (fun fn => (q.eval rows).map fn) (funext (compose_apply f g))

theorem cardinality (f : Mapping a b) (q : Query db a) (rows : List (Record db)) :
    ((f.over q).eval rows).length = (q.eval rows).length := by simp [over_eval]

end Mapping

/-- A source-independent relational computation yielding zero or one output
row. Its indices determine what can be composed, including the field names.
No publisher, flow identity, destination or execution policy belongs here. -/
structure Transform (input output : Shape) where
  /-- Decide membership on the input before constructing the output. -/
  predicate : Expr input .nil flag
  /-- The only fields visible to the next stage. -/
  project : Mapping input output

namespace Transform

/-- Output shape for a subsequent binder, even before a source is chosen. -/
def result (_ : Transform a b) : Shape := b

/-- Keep every row and all its columns. -/
def identity (s : Shape) : Transform s s := ⟨.lit true, Mapping.identity s⟩

/-- Fuse two stages by substituting the first projection into both the
predicate and projection of the second stage. -/
def compose (f : Transform a b) (g : Transform b c) : Transform a c :=
  let test := Expr.subst f.project.record (fun p => Project.field p f.project)
    (fun q => False.elim (Project.emptyPath q rfl)) g.predicate
  ⟨.both f.predicate test, f.project.compose g.project⟩

/-- Extend a source-independent transformation with another inline selection. -/
def select (f : Transform a b) (keep : Expr b .nil flag) (columns : Mapping b c) : Transform a c :=
  f.compose ⟨keep, columns⟩

/-- Interpret a transformation on one row, without a delivery context. -/
def apply (f : Transform a b) (x : Record a) : Option (Record b) :=
  if f.predicate.eval x () then some (f.project.apply x) else none

/-- Use the same transformation as a selection on an ordinary query. -/
def over (f : Transform a b) (q : Query db a ctx) : Query db b ctx :=
  .select q f.predicate f.project

/-- Fusion agrees with separately evaluating both stages, including drops. -/
theorem compose_apply (f : Transform a b) (g : Transform b c) (x : Record a) :
    (f.compose g).apply x = (f.apply x).bind g.apply := by
  have test := Expr.subst_eval f.project.record (fun p => Project.field p f.project)
    (fun q => False.elim (Project.emptyPath q rfl)) g.predicate x () (f.project.apply x) ()
    (f.project.record_eval x ()) (fun q => Project.field_eval q f.project x ())
    (fun q => False.elim (Project.emptyPath q rfl))
  simp only [apply, compose, Expr.eval, test, Mapping.compose_apply]
  cases f.predicate.eval x () <;> simp [apply]

/-- Parenthesization cannot affect the resulting row or its presence. -/
theorem associative (f : Transform a b) (g : Transform b c) (h : Transform c d) (x : Record a) :
    ((f.compose g).compose h).apply x = (f.compose (g.compose h)).apply x := by
  simp only [compose_apply]
  cases f.apply x <;> simp [compose_apply]

/-- Identity preserves every input row. -/
theorem identity_apply (x : Record a) : (identity a).apply x = some x := by
  simp [identity, apply, Expr.eval, Mapping.identity_apply]

/-- A query applies the same zero-or-one computation in input order,
including multiplicity when several source rows have equal payloads. -/
theorem over_eval (f : Transform a b) (q : Query db a) (rows : List (Record db)) :
    (f.over q).eval rows = (q.eval rows).filterMap f.apply := by
  change ((q.eval rows).filter fun x => f.predicate.eval x ()).map f.project.apply = _
  induction q.eval rows with
  | nil => rfl
  | cons x xs ih =>
    cases h : f.predicate.eval x () <;> simp [apply, h, ih]

/-- A fused stage and two separate selections agree over arbitrary snapshots. -/
theorem fusion (f : Transform a b) (g : Transform b c) (q : Query db a) (rows : List (Record db)) :
    ((f.compose g).over q).eval rows = (g.over (f.over q)).eval rows := by
  simp only [over_eval, List.filterMap_filterMap]
  exact congrArg (fun stage => (q.eval rows).filterMap stage) (funext (compose_apply f g))

end Transform
end Cohesive
