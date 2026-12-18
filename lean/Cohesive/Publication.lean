import Cohesive.Portable.TransitionJson
import Cohesive.Portable.ApplicationJson

/-! A single-key publication depends only on the current row. The source
contract determines the identity. Ordered cases are total through a fallback. -/
namespace Cohesive.Storage
open Portable

/-- One integer per root. All guards and values see the same entity image. -/
structure KeyedMeasure (root : Entity s) where
  /-- Stable definition name. -/
  id : String
  /-- Exact authored revision. -/
  revision : Nat
  /-- Definition location. -/
  source : String
  /-- First matching guard wins. -/
  cases : List (Expr s.shape .nil flag × Expr s.shape .nil integer)
  /-- Value when no guard matches. -/
  otherwise : Expr s.shape .nil integer

/-- Reference semantics for a present root. A missing root has no published row. -/
def KeyedMeasure.eval {root : Entity s} (m : KeyedMeasure root) (row : Record s.shape) : Int :=
  let v := (m.cases.find? fun (p, _) => p.eval row ()).map Prod.snd
  (v.getD m.otherwise).eval row ()

end Cohesive.Storage

namespace Cohesive.Infra
open Portable Storage

/-- Publish a keyed measure with its source transaction in PostgreSQL. -/
structure Publication where
  /-- Source schema, inferred by `publishInTransaction`. -/
  schema : Schema
  /-- Exact source binding. -/
  root : Entity schema
  /-- Semantic definition. -/
  measure : KeyedMeasure root
  /-- Dedicated public table. -/
  table : String
  /-- Text primary key in the table. -/
  keyColumn : String
  /-- Integer column and JSON output label. -/
  value : String
  /-- Key label in the GET response. -/
  key : String
  /-- Single-key GET route. -/
  path : String

/-- Select synchronous maintenance for a measure in the coordinator's scope. -/
def publishInTransaction {root : Entity s} (measure : KeyedMeasure root) (table keyColumn value key path : String) :
    Publication := ⟨s, root, measure, table, keyColumn, value, key, path⟩

/-- Portable expression trees, exact references and publication binding. -/
structure PublicationPlan where
  /-- Measure identity. -/
  target : IR.Ref
  /-- Authored span. -/
  source : String
  /-- Source entity identity. -/
  subject : IR.Ref
  /-- Ordered guard/value pairs. -/
  cases : List (Wire.Expr String × Wire.Expr String)
  /-- Total fallback. -/
  otherwise : Wire.Expr String
  /-- Public relation name. -/
  table : String
  /-- Physical key column. -/
  keyColumn : String
  /-- Measure column and output label. -/
  value : String
  /-- Key output label. -/
  key : String
  /-- GET binding. -/
  path : String
  deriving Lean.ToJson

private def scalar (x : Expr s .nil integer) : IR.Lower (Wire.Expr String) := do
  if (Arithmetic.expression x).isSome then throw "publication arithmetic requires range evidence"
  let e ← IR.Expression.lower (fun p => IR.direct p)
    (fun _ => throw "no command in a publication") IR.useEnum x
  return Wire.expression .entity e

/-- Lower through the same checked scalar language as state invariants. -/
def Publication.lower (app : Application) (p : Publication) : Except String PublicationPlan := do
  let some owner := app.entities.find? (·.root.id == p.root.id)
    | throw "unknown publication root"
  let .declared actual _ := owner.root | throw "expected declared publication root"
  let (a, catalog) ← (IR.entityContract actual).run {}
  let (b, _) ← (IR.entityContract p.root).run catalog
  unless a == b do throw "publication root contract mismatch"
  let m := p.measure
  let name := fun (n : String) => !n.trimAscii.isEmpty && n.utf8ByteSize ≤ 63 && !n.contains '\x00'
  unless !m.id.isEmpty && m.revision > 0 && m.revision < 2^53 && !m.source.isEmpty &&
      name p.table && name p.keyColumn && name p.value && name p.key &&
      p.keyColumn != p.value && p.key != p.value && Get.validPath p.path &&
      !p.path.endsWith "/" && !p.path.contains "//" do throw "invalid publication binding"
  let lower : IR.Lower PublicationPlan := do
    let cases ← m.cases.mapM fun (guard, v) => do
      return (Wire.expression .entity (← IR.Transition.invariant guard), ← scalar v)
    return ⟨⟨m.id, m.revision⟩, m.source, ⟨p.root.id, p.root.revision⟩, cases,
      ← scalar m.otherwise, p.table, p.keyColumn, p.value, p.key, p.path⟩
  return (← lower.run {}).1

end Cohesive.Infra
