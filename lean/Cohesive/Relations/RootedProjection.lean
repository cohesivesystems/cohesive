import Cohesive.Relations.MultiEnrichment

/-! A keyed driver over the same typed projections used for enrichment and
imports. Each result has the declared shape even before any placement. -/
namespace Cohesive.Rooted

/-- One result per driver row. The input shape contains named collections,
including the driver. Only the selected projection determines the output. -/
structure Relation (db result : Shape) where
  /-- Row contract inferred from the driver. -/
  {row : Shape}
  /-- A collection in the input snapshot. -/
  root : Path db (.collection row)
  /-- Nonempty identity unique across the driver. -/
  key : Path row text
  /-- Correlated subqueries see the current row and their own input. -/
  projection : MultiEnrichment row db result

/-- Correlate against the original input row, retaining hidden fields for
filtering and order. Identity is now checked within each owner group. -/
def Relation.collectRows (q : Relation db item) (pred : Expr s q.row flag)
    (sequence : Option (Path q.row integer) := none) : EnrichmentField s p db (.collection item) :=
  .keyed q.root q.key pred sequence q.projection.attach

/-- Evaluate an immutable snapshot in driver order. Invalid root identities
fail before projecting any rows. Report field failures with their row position. -/
def Relation.eval (q : Relation db result) (snapshot : Record db) :
    Except String (List (Record result)) := do
  let rows := q.root.read snapshot
  unless MultiEnrichment.validKeys q.key rows do throw "empty or duplicate root key"
  (q.projection.applyAll snapshot rows).mapError fun (i, name, reason) =>
    s!"root {i}, field {name}: {repr reason}"

/-- The result shape can be inferred or checked against an explicit contract. -/
abbrev Relation.output (_ : Relation db result) := result

end Cohesive.Rooted
