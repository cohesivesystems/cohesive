import Cohesive.Relations.Migration
import Cohesive.Syntax.Relation
import Cohesive.Syntax.Workflow

/-! Port of the shared-customer C# MigrationFixture. The nullable read
relation is reusable. Only the migration requires a region on every order. -/
namespace SalesMigration
open Cohesive Cohesive.Portable
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

/-- One complete, immutable observation of the sales catalog. -/
def Sales := shape {
  orders : .collection (shape { id : text, customerId : text }),
  customers : .collection (shape { id : text, regionId : text }),
  regions : .collection (shape { id : text, code : text })
}

/-- The new document contract. No unresolved relationships are allowed. -/
def Summary := shape { id : text, regionCode : text }

/-- Keep each root visible even when an intermediate reference is broken. -/
def summaries := relation Sales {
  from order in orders key order.id
  select {
    id := order.id,
    regionCode := lookup optional c in customers key c.id via order.customerId select
      lookup optional r in regions key r.id via c.regionId select r.code
  }
}

/-- Identity and coverage are checked independently of placement. -/
def upgrade : Migration Sales summaries.output Summary := {
  id := ⟨"sales/order-summary", 1⟩
  source := location%
  sourceSchema := ⟨"sales", 3⟩
  targetSchema := ⟨"sales/summary", 1⟩
  projection := summaries
  key := path% id
}

/-- All three scans share one PostgreSQL snapshot. One document per page
makes the checkpoint boundary observable in the two-order example. -/
def plan := upgrade.realize [
  summaries.postgres (path% orders) "sales" "orders" [("customerId", "customer")],
  summaries.postgres (path% customers) "sales" "customers" [("regionId", "region")],
  summaries.postgres (path% regions) "sales" "regions"
] "reports" 1

/-- Two distinct orders resolve through the same customer. -/
def fixture : Record Sales :=
  ([("17", "C", ()), ("18", "C", ())], [("C", "R", ())], [("R", "WEST", ())], ())

#guard upgrade.interactions.toOption.any fun (nodes, directions) =>
  nodes.size == 2 && directions.size == 1 &&
  directions[0]?.any fun f => f.declaration.destination == .materialization upgrade.id &&
    f.declaration.requires.delivery == .atLeastOnce
#guard upgrade.eval fixture matches .ok [("17", "WEST", ()), ("18", "WEST", ())]
#guard (upgrade.eval (fixture.1, [], fixture.2.2)).toOption.isNone
#guard (upgrade.eval (fixture.1, fixture.2.1, [], ())).toOption.isNone
#guard ({ upgrade with key := path% regionCode } : Migration Sales summaries.output Summary).lower.toOption.isNone

end SalesMigration

open SalesMigration in
/-- Emit only the placement artifact. The reference fixture stays in Lean. -/
def main : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept plan)).compress
