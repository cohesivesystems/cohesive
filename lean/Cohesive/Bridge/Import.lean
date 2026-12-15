import Cohesive.Bridge.Activation
import Cohesive.Verification.SMT
import Cohesive.Model.Json

/-! Narrow transition payload adapter. The C# host owns document validation,
reference affinity and sample typing. Reject unsupported semantics before evaluation. -/
namespace Cohesive.Bridge
open Lean (Json)

private def str (j : Json) (key : String) := j.getObjVal? key >>= Json.getStr?
private def items (j : Json) (key : String) := j.getObjVal? key >>= Json.getArr?

private def keys (j : Json) (allowed : List String) : Except String Unit := do
  for (key, _) in (← j.getObj?).toList do
    unless allowed.contains key do throw s!"unsupported member {key}"

private def refType (types : Array Json) (j : Json) : Except String Json := do
  unless (← str j "presence") == "Required" && (← str j "nullability") == "NonNullable"
      && (← str j "cardinality") == "Single" do throw "expected a required single value"
  let i ← (← j.getObjVal? "type").getNat?
  let some ty := types[i]? | throw s!"unresolved type {i}"
  return ty

private def scalar (j : Json) : Except String Scalar := do
  keys j ["$type", "kind", "format"]
  unless (← str j "$type") == "scalar" && (← str j "format") == "None" do
    throw "expected unformatted scalar"
  match ← str j "kind" with
  | "Bool" => return .flag
  | "Int32" => return .integer
  | other => throw s!"unsupported scalar {other}"

private def schema (j : Json) : Except String Shape := do
  let types ← items j "$types"
  for name in ["observation", "input", "outcome"] do
    let contract ← j.getObjVal? name
    keys contract ["type","presence","nullability","cardinality","shape"]
    unless (← contract.getObjVal? "shape") == .null do throw "unsupported named shape"
    if name != "observation" then
      unless (← scalar (← refType types contract)) == .flag do throw s!"expected Bool {name}"
  let obj ← refType types (← j.getObjVal? "observation")
  keys obj ["$type","fields"]
  unless (← str obj "$type") == "object" do throw "expected object observation"
  let mut s := Shape.nil
  for field in (← items obj "fields").reverse do
    keys field ["type","presence","nullability","cardinality","name","annotations"]
    unless (← field.getObjVal? "annotations") == Json.mkObj [] do throw "unsupported annotations"
    let n ← str field "name"
    if s.names.contains n then throw s!"duplicate field {n}"
    s := .field n (.scalar (← scalar (← refType types field))) s
  return s

private def resolve (n : String) (k : Scalar) :
    (s : Shape) → Except String { p : Path s (.scalar k) // Direct p }
  | .nil => .error s!"unknown field {n}"
  | .field name ty tail => do
    if name == n then
      match h : ty with
      | .scalar a =>
        if he : a = k then
          return (by subst ty; subst a; exact ⟨.here, .here⟩)
      | _ => pure ()
      throw s!"wrong scalar kind for {n}"
    let ⟨p, hp⟩ ← resolve n k tail
    return ⟨.next p, .next hp⟩

private def fieldName (j : Json) : Except String String := do
  let path ← j.getObjVal? "path"
  keys path ["segments"]
  let #[seg] ← items path "segments" | throw "expected one field segment"
  keys seg ["kind","segment"]
  unless (← str seg "kind") == "Field" do throw "expected direct field"
  str seg "segment"

private def constant (j : Json) : Except String Json := do
  keys j ["$expr","value"]
  unless (← str j "$expr") == "constant" do throw "expected constant"
  j.getObjVal? "value"

private def predicate (s : Shape) (j : Json) : Except String (Expr s .nil flag) := do
  match ← str j "$expr" with
  | "field" =>
    keys j ["$expr","path"]
    return .left (← resolve (← fieldName j) .flag s).val
  | "binary" =>
    keys j ["$expr","operator","left","right"]
    let lhs ← j.getObjVal? "left"
    keys lhs ["$expr","path"]
    unless (← str j "operator") == "Eq" && (← str lhs "$expr") == "field" do
      throw "expected field equality"
    let rhs ← (← constant (← j.getObjVal? "right")).getInt?
    unless rhs == 0 do throw "expected zero"
    return .eq (.left (← resolve (← fieldName lhs) .integer s).val) (.lit 0)
  | other => throw s!"unsupported predicate {other}"

structure Imported where
  shape : Shape
  transition : Transition shape .nil flag flag
  condition : Activation.Condition
  target : Path shape flag
  count : Path shape integer
  correct : ∀ x, (condition.expr count).eval x () = true ↔
    transition.body.wp x () x (fun a => Activation.safe target count a.after)

/-- The derived condition is necessary and sufficient on every admitted state. -/
theorem Imported.applied_iff (m : Imported) (x : Record m.shape)
    (a : Applied m.shape flag flag) (ok : m.transition.decide x () = .ok a) :
    (m.condition.expr m.count).eval x () = true ↔ Activation.safe m.target m.count a.after := by
  rw [m.correct, Body.wp_exact]
  unfold Transition.decide at ok
  split at ok
  · contradiction
  · cases ok
    rfl

/-- Import a validated activation/v1 payload. No command expressions are allowed,
so the unused Boolean input is erased to the empty binding context. -/
def elaborate (j : Json) (target count : String) : Except String Imported := do
  keys j ["$types","observation","input","outcome","preconditions","body","invariants"]
  unless (← items j "invariants").isEmpty do throw "embedded invariants unsupported"
  let s ← schema j
  let p ← resolve target .flag s
  let q ← resolve count .integer s
  let guards ← (← items j "preconditions").toList.mapM fun g => do
    keys g ["id","predicate","rejection"]
    let pred ← predicate s (← g.getObjVal? "predicate")
    let reason ← (← constant (← g.getObjVal? "rejection")).getBool?
    return (pred, Expr.lit (k := flag) reason)
  let body ← j.getObjVal? "body"
  keys body ["id","steps"]
  let #[update, ret] ← items body "steps" | throw "expected Set followed by Return"
  keys update ["id","$node","path","operation"]
  keys ret ["id","$node","disposition","value"]
  let op ← update.getObjVal? "operation"
  keys op ["$patch","value"]
  unless (← str update "$node") == "update" && (← fieldName update) == target &&
      (← str op "$patch") == "set" && (← str ret "$node") == "outcome" &&
      (← str ret "disposition") == "Applied" do throw "unsupported update or outcome"
  let v ← (← constant (← op.getObjVal? "value")).getBool?
  let result ← (← constant (← ret.getObjVal? "value")).getBool?
  return ⟨s, ⟨guards, Activation.body p.val v result⟩, Activation.condition v,
    p.val, q.val, Activation.exact_condition p.property q.property v result⟩

/-- The protocol returns a closed description of the synthesized expression.
The host resolves the count against the same policy it supplied. -/
private def describe : Activation.Condition → String
  | .always => "true"
  | .countEqualsZero => "countEqualsZero"

def Imported.invariant (m : Imported) : Expr m.shape .nil flag :=
  .choose (.left m.target) (.eq (.left m.count) (.lit 0)) (.lit true)

/-- The compact host condition is an exact specialization of the general WP. -/
theorem Imported.specialization (m : Imported) (x : Record m.shape) :
    (m.condition.expr m.count).eval x () = true ↔
    (m.transition.body.symbolicWp m.invariant).eval x () = true := by
  rw [m.correct, Body.symbolicWp_exact, Body.wp_exact, Body.wp_exact]
  simp [Activation.safe, invariant, Expr.eval, Scalar.equal]
  by_cases h : m.target.read (m.transition.body.run x () x).after = true <;> simp [h]

-- The activation profile has only direct Boolean and Int32 fields.
private def bounds (root : Shape) : (s : Shape) → (Path s integer → Path root integer) →
    Expr root .nil flag
  | .nil, _ => .lit true
  | .field _ k rest, lift =>
    let tail := bounds root rest (fun p => lift (.next p))
    match k with
    | .scalar .integer =>
      let n := Expr.left (r := .nil) (lift .here)
      .both (.both (.le (.lit (-2147483648)) n) (.le n (.lit 2147483647))) tail
    | _ => tail

def Imported.check (m : Imported) : IO Json := do
  match ← SMT.check m.transition m.invariant (bounds m.shape m.shape id) with
  | .unsat => return Json.mkObj [("status", .str "unsat")]
  | .unknown => return Json.mkObj [("status", .str "unknown")]
  | .counterexample x _ a => return Json.mkObj [("status", .str "sat"),
      ("before", encode m.shape x), ("after", encode m.shape a)]

private def sample (model : Imported) (j : Json) : Except String Json := do
  let x ← decode model.shape j
  let safe := (model.transition.body.symbolicWp model.invariant).eval x ()
  let decision ← match model.transition.decide x () with
    | .error reason => pure (Json.mkObj [("kind", .str "AdmissionRejected"), ("outcome", .bool reason)])
    | .ok a =>
      -- The profile has an existing subject, unique fields and no machine movements.
      let after := encode model.shape a.after
      let kind := if encode model.shape x == after then "NoChange" else "Applied"
      pure (Json.mkObj [("kind", .str kind), ("outcome", .bool a.outcome), ("after", after)])
  return Json.mkObj [("safe", .bool safe), ("decision", decision)]

def analyze (request : Json) : Except String (Imported × Json) := do
  let policy ← request.getObjVal? "policy"
  let model ← elaborate (← request.getObjVal? "definition") (← str policy "target") (← str policy "count")
  let results ← (← items request "samples").mapM (sample model)
  return (model, Json.mkObj [("reference", ← request.getObjVal? "reference"), ("policy", policy),
    ("condition", .str (describe model.condition)), ("samples", .arr results)])

end Cohesive.Bridge
