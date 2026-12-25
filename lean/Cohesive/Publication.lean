import Cohesive.Portable.EntityJson
import Cohesive.Portable.ApplicationJson
import Cohesive.Storage
import Cohesive.Syntax.Workflow

/-! Keep the maintained query, the GETs that consume it and its physical table
independent. Exact query references link all three in the deployment. -/
namespace Cohesive.Infra
open Portable

/-- Operator declaration. A materialization can be stored without being served. -/
structure ViewStore where
  /-- Exact semantic requirement inferred from the declaration. -/
  model : Storage.Materialization
  /-- Logical resource registered in this deployment. -/
  resource : String
  /-- Dedicated public table. -/
  table : String
  /-- Explicit overrides. Other fields keep their result labels. -/
  columns : List (String × String)
  /-- Location of this placement. -/
  source : String

/-- One checked physical layout. All columns appear in query order. -/
structure MaterializedTable where
  /-- Exact query whose result the adapter maintains. -/
  target : IR.Ref
  /-- Logical coordinator connection. -/
  resource : String
  /-- Dedicated table. -/
  table : String
  /-- Logical label and physical name for each result field. -/
  columns : List (String × String)
  deriving Lean.ToJson

/-- Logical materialization carried alongside its table binding. -/
structure PublicationPlan where
  /-- Point query including source, exact version and result expressions. -/
  query : Wire.Read
  /-- Field selecting the source identity unchanged. -/
  key : String
  /-- Commit requirement independent of adapter choice. -/
  maintenance : Storage.Maintenance
  deriving Lean.ToJson

/-- A deployment route references the checked definition, never a SQL table. -/
structure MaterializedGet where
  /-- Unique endpoint name in the application's API namespace. -/
  name : String
  /-- One path key in the trusted application scope. -/
  path : String
  /-- Exact materialized query. -/
  target : IR.Ref
  deriving Lean.ToJson

/-- Match a logical result to the linked source and resolve physical names.
The PostgreSQL JSON object builder admits at most fifty key/value pairs. -/
def ViewStore.lower (app : IR.Application.Definition) (p : ViewStore) :
    Except String (IR.Materialization × MaterializedTable) := do
  let m ← IR.Materialization.lower p.model
  let q := m.projection
  let some owner := app.entities.find? (·.state.root.id == q.owner.id)
    | throw "unknown materialization root"
  unless owner.state.root == q.owner do throw "materialization root contract mismatch"
  let id := q.target.id
  if app.queries.any (·.target.id == id) || app.workflows.any (·.target.id == id) ||
      app.entities.any (fun group => group.state.creates.any (·.target.id == id) ||
        group.transitions.any (·.document.target.id == id) ||
        group.state.queries.any (fun other => other.target.id == id && other != q)) then
    throw "conflicting materialization query definition"
  let names := q.result.names
  let labels := p.columns.map Prod.fst
  unless labels.eraseDups == labels && labels.all names.contains do
    throw "unknown or duplicate materialized field mapping"
  let columns := names.map fun n => (n, (p.columns.lookup n).getD n)
  let physical := columns.map Prod.snd
  let valid := fun (n : String) => !n.trimAscii.isEmpty && n.utf8ByteSize ≤ 63 && !n.contains '\x00'
  unless names.length ≥ 2 && names.length ≤ 50 && valid p.table && physical.all valid &&
      physical.eraseDups == physical do throw "invalid materialized table or columns"
  return (m, ⟨q.target, p.resource, p.table, columns⟩)

end Cohesive.Infra
