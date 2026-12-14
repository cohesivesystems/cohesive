import Cohesive.Model.Core

namespace Cohesive

/-- An input rule can only observe the command. Paths are checked against its schema. -/
inductive InputCheck (c : Shape) where
  | predicate (target : Path c k) (test : Expr .nil c flag)
  | length (target : Path c text) (min max : Nat) (consistent : min ≤ max := by decide)
  | count (target : Path c (collection line)) (min max : Nat) (consistent : min ≤ max := by decide)

/-- Closed integer interval. The same expression is used by validation and SMT. -/
def InputCheck.range (p : Path c integer) (min max : Int) (_ : min ≤ max := by decide) :
    InputCheck c :=
  .predicate p (.both (.le (.lit min) (.right p)) (.le (.right p) (.lit max)))

/-- Match Cohesive's UTF-16 length convention including surrogate pairs. -/
def utf16Length (s : String) : Nat :=
  s.foldl (fun n ch => n + if ch.toNat > 65535 then 2 else 1) 0

def InputCheck.accepts (y : Record c) : InputCheck c → Bool
  | .predicate _ test => test.eval () y
  | .length p lo hi _ =>
    let n := utf16Length (p.read y)
    decide (lo ≤ n ∧ n ≤ hi)
  | .count p lo hi _ =>
    let n := (p.read y).length
    decide (lo ≤ n ∧ n ≤ hi)

/-- Stable diagnostic code, default message and executable rule in declaration order. -/
structure InputRule (c : Shape) where
  code : String
  message : String
  check : InputCheck c

/-- Explicit input normalization. Absence and JSON null are independent policies. -/
inductive InputDefault (c : Shape) where
  | missing (path : Path c (.scalar k)) (value : k.Val)
  | nullValue (path : Path c (.scalar k)) (value : k.Val)

/-- Portable, inclusive scalar bounds. Length is measured in UTF-16 code units. -/
inductive Bounds where
  | range (lo hi : Int) (ordered : lo ≤ hi := by decide)
  | length (lo hi : Nat) (ordered : lo ≤ hi := by decide)
  deriving DecidableEq

abbrev Bounds.base : Bounds → Contract
  | .range .. => integer
  | .length .. => text

/-- Stable identity, exact revision and the diagnostic shared by every use. -/
structure Refinement where
  id : String
  revision : Nat
  code : String
  message : String
  bounds : Bounds
  valid : id ≠ "" ∧ revision > 0 ∧ code ≠ "" ∧ message ≠ "" := by decide
  deriving DecidableEq

/-- A schema attaches each refinement to a path of its underlying wire type. -/
structure RefinedField (s : Shape) where
  spec : Refinement
  path : Path s spec.bounds.base

private def Bounds.check (b : Bounds) (p : Path s b.base) : InputCheck s :=
  match b with
  | .range lo hi h => .range p lo hi h
  | .length lo hi h => .length p lo hi h

def RefinedField.rule (f : RefinedField s) : InputRule s :=
  ⟨f.spec.code, f.spec.message, f.spec.bounds.check f.path⟩

structure Schema where
  shape : Shape
  fields : List (RefinedField shape) := []

instance : Coe Shape Schema := ⟨fun s => { shape := s }⟩

inductive FieldSpec where
  | plain (type : Contract)
  | refined (spec : Refinement)

instance : Coe Contract FieldSpec := ⟨.plain⟩
instance : Coe Refinement FieldSpec := ⟨.refined⟩

def Schema.cons (name : String) (field : FieldSpec) (rest : Schema) : Schema :=
  match field with
  | .plain k => ⟨.field name k rest.shape, rest.fields.map fun f => ⟨f.spec, .next f.path⟩⟩
  | .refined r => ⟨.field name r.bounds.base rest.shape,
      ⟨r, .here⟩ :: rest.fields.map fun f => ⟨f.spec, .next f.path⟩⟩

structure InputContract (c : Schema) where
  defaults : List (InputDefault c.shape) := []
  rules : List (InputRule c.shape) := []

namespace InputContract

/-- Field constraints run in schema order before application-specific rules. -/
def effectiveRules (contract : InputContract c) : List (InputRule c.shape) :=
  c.fields.map RefinedField.rule ++ contract.rules

def Valid (contract : InputContract c) (input : Record c.shape) : Prop :=
  ∀ r ∈ contract.effectiveRules, r.check.accepts input = true

def violations (contract : InputContract c) (input : Record c.shape) : List (InputRule c.shape) :=
  contract.effectiveRules.filter fun r => !(r.check.accepts input)

theorem violations_empty_iff (contract : InputContract c) (input : Record c.shape) :
    contract.violations input = [] ↔ contract.Valid input := by
  simp [violations, Valid, List.filter_eq_nil_iff]

/-- Typed reference interpretation after decoding and normalization. -/
def validate (contract : InputContract c) (input : Record c.shape) :
    Except (List (InputRule c.shape)) { x : Record c.shape // contract.Valid x } :=
  match h : contract.violations input with
  | [] => .ok ⟨input, (contract.violations_empty_iff input).mp h⟩
  | errors => .error errors

theorem validate_iff (contract : InputContract c) (input : Record c.shape) :
    (∃ result, contract.validate input = .ok result) ↔ contract.Valid input := by
  rw [← violations_empty_iff]
  unfold validate
  split <;> simp_all

/-- A conservative domain for the solver. Size checks are enforced on actual inputs. -/
def domain (contract : InputContract c) : Expr .nil c.shape flag :=
  contract.effectiveRules.foldr (fun rule rest => match rule.check with
    | .predicate _ test => .both test rest
    | _ => rest) (.lit true)

/-- Omitting size checks in the SMT query cannot exclude an admitted input. -/
theorem valid_in_domain (contract : InputContract c) (input : Record c.shape)
    (h : contract.Valid input) : contract.domain.eval () input = true := by
  unfold Valid at h
  unfold domain
  revert h
  induction contract.effectiveRules with
  | nil => intro; rfl
  | cons r rs ih =>
    intro h
    have tail := ih fun q mem => h q (List.mem_cons_of_mem _ mem)
    have head := h r (by simp)
    simp only [List.foldr_cons]
    cases hcheck : r.check <;> simp_all only [InputCheck.accepts, Expr.eval, Bool.and_true]

end InputContract
end Cohesive
