import Cohesive.Portable.EntityJson
import Cohesive.Portable.ApplicationJson
import Cohesive.Syntax.Workflow

/-! Materialize a point query without introducing a second expression language.
The table key must project the source identity unchanged. That restriction lets
one transaction maintain exactly the old and new keys of each changed row. -/
namespace Cohesive.Infra
open Portable

/-- How publication relates to the transaction changing the source. -/
inductive Maintenance where
  /-- Commit all derived changes with the source, or roll back both. -/
  | transactional
  deriving Lean.ToJson

/-- Physical choices independent of the query's projected values. -/
structure Materialization where
  /-- Dedicated public table. -/
  table : String
  /-- Result field that directly selects the source identity. -/
  key : String
  /-- Physical name for the primary key. Other columns retain their labels. -/
  keyColumn : String := key
  /-- Required visibility and failure semantics. -/
  maintenance : Maintenance
  /-- Materialized point GET. A missing stored row is a miss. -/
  path : String

/-- Bind an ordinary point query to storage, independently of direct routes. -/
structure Publication extends Materialization where
  /-- Source schema inferred from the query. -/
  schema : Schema
  /-- Exact source entity. -/
  root : Entity schema
  /-- The same query may also be served directly. -/
  query : IR.PointRead root
  /-- Authored binding location for diagnostics. -/
  source : String

/-- Retain the exact row and query types until the deployment is checked. -/
def Publication.bind {root : Entity s} (q : IR.PointRead root) (options : Materialization)
    (source : String) : Publication := ⟨options, s, root, q, source⟩

/-- Declare a materialization with its source location. -/
scoped macro "materialize" q:term:max options:term:max : term =>
  `(Publication.bind $q $options location%)

/-- The deployment carries the ordinary read codec and its realization. -/
structure PublicationPlan where
  /-- Exact query and source identities with the full projection. -/
  query : Wire.Read
  /-- Authored span. -/
  source : String
  /-- Public relation name. -/
  table : String
  /-- Physical key column. -/
  keyColumn : String
  /-- Key output label. -/
  key : String
  /-- Required maintenance semantics. -/
  maintenance : Maintenance
  /-- GET binding. -/
  path : String
  deriving Lean.ToJson

/-- Entity whose transaction must also own the projection. -/
def PublicationPlan.subject (p : PublicationPlan) : IR.Ref :=
  ⟨p.query.target, p.query.targetRevision⟩

/-- Check the query against the installed model before selecting storage. -/
def Publication.lower (app : IR.Application.Definition) (p : Publication) :
    Except String PublicationPlan := do
  let some owner := app.entities.find? (·.state.root.id == p.root.id)
    | throw "unknown publication root"
  let d := owner.state
  let (q, _) ← p.query.definition.run {}
  unless d.root == q.owner do throw "publication root contract mismatch"
  if app.entities.any (fun m => m.state.queries.any fun other =>
      other.target.id == q.target.id && other != q) then
    throw "conflicting publication query definition"
  let .declared _ identity _ := d.root.subject | throw "expected declared publication root"
  let fields := Wire.scalarColumns .entity q.columns
  let some (_, .entity field) := fields.find? (·.1 == p.key)
    | throw "publication key must select the source identity"
  unless field == identity do throw "publication key must select the source identity"
  let name := fun (n : String) => !n.trimAscii.isEmpty && n.utf8ByteSize ≤ 63 && !n.contains '\x00'
  let values := q.result.names.filter (· != p.key)
  if q.result.names.length > 50 then throw "publication exceeds 50 JSON fields"
  unless !p.source.isEmpty && name p.table && name p.key && name p.keyColumn && !values.isEmpty &&
      values.all (fun n => name n && n != p.keyColumn) && Get.validPath p.path &&
      !p.path.endsWith "/" && !p.path.contains "//" do throw "invalid publication binding"
  return ⟨← Wire.readDefinition q, p.source, p.table, p.keyColumn, p.key, p.maintenance, p.path⟩

end Cohesive.Infra
