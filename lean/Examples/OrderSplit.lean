import Cohesive.Relations.Synchronization
import Cohesive.Syntax.Relation
import Cohesive.Syntax.Workflow

/-! Normalize repeated customer data while embedding each order's enriched lines.
Both destinations are computed from one revision of the same catalog. -/
namespace OrderSplit
open Cohesive Cohesive.Portable
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

/-- Legacy product facts used by each matching line. -/
def Product := shape { sku : text, title : text }

/-- Legacy orders repeat customer facts. Line identities are local to an order. -/
def Sales := shape {
  orders : .collection (shape { id : text, customerId : text, customerName : text }),
  lines : .collection (shape { id : text, orderId : text, sequence : integer, sku : text }),
  products : .collection Product
}

/-- A customer may be represented by several identical projections. -/
def Customer := shape { id : text, name : text }

/-- Every line needs a real product title at the migration boundary. -/
def Order := shape {
  id : text, customerId : text,
  lines : .collection (shape { id : text, sku : text, title : text })
}

/-- The old order key stays internal to this projection. -/
def customers := relation Sales {
  from o in orders key o.id
  select { id := o.customerId, name := o.customerName }
}

/-- Child sequence and identity determine order independently of physical scan order. -/
def documents := relation Sales {
  from o in orders key o.id
  select {
    id := o.id, customerId := o.customerId,
    lines := collect {
      from l in lines key l.id where l.orderId == o.id orderBy l.sequence asc
      select {
        id := l.id, sku := l.sku,
        title := lookup optional p in products key p.sku via l.sku select p.title
      }
    }
  }
}

/-- Extract a distinct customer per projected customer ID. Disagreement fails the run. -/
def extract : Migration Sales customers.output Customer := {
  id := ⟨"sales/extract-customers", 1⟩
  source := location%
  sourceSchema := ⟨"sales", 4⟩
  targetSchema := ⟨"sales/customers", 1⟩
  projection := customers
  key := path% id
  identity := .derive
}

/-- One order document per order, including those with no lines. -/
def embed : Migration Sales documents.output Order := {
  id := ⟨"sales/embed-lines", 1⟩
  source := location%
  sourceSchema := extract.sourceSchema
  targetSchema := ⟨"sales/orders", 2⟩
  projection := documents
  key := path% id
}

/-- A split is a set of destination relations sharing the same source. -/
def destinations := [extract.extent, embed.extent]

/-- Bind orders just once. Each checkpoint acknowledges one destination document. -/
def plan := Migration.realizeAll destinations [
  documents.postgres (path% orders) "sales" "legacy_orders"
    [("customerId", "customer"), ("customerName", "name")],
  documents.postgres (path% lines) "sales" "legacy_lines" [("orderId", "owner")],
  documents.postgres (path% products) "sales" "legacy_products"
] "reports" 1

/-- Deliberately overlap customer and order IDs, and repeat a line key across owners. -/
def fixture : Record Sales :=
  ([("17", "17", "Grace", ()), ("18", "17", "Grace", ()), ("19", "17", "Grace", ())],
   [("b", "17", 2, "B", ()), ("a", "18", 1, "A", ()), ("a", "17", 2, "A", ()),
    ("c", "17", 1, "B", ())],
   [("A", "Atlas", ()), ("B", "Bolt", ())], ())

#guard plan.toOption.isSome
#guard (Migration.interactionsAll destinations).toOption.any fun (nodes, flows) =>
  nodes.size == 3 && flows.size == 2
#guard extract.eval fixture matches .ok [("17", "Grace", ())]
#guard embed.eval fixture matches .ok [
  ("17", "17", [("c", "B", "Bolt", ()), ("a", "A", "Atlas", ()), ("b", "B", "Bolt", ())], ()),
  ("18", "17", [("a", "A", "Atlas", ())], ()), ("19", "17", [], ())]
#guard ({ extract with identity := .preserve } : Migration Sales customers.output Customer).lower.toOption.isNone
#guard (Migration.evalAll [embed.extent, embed.extent] fixture).toOption.isNone
#guard (Migration.evalAll [extract.extent] fixture).toOption.isNone

/-- The two branches consume one orders feed. Products affect only documents. -/
def maintenance := Synchronization.migration destinations

/-- Source of complete order images for the replay interpreter. -/
def orders : Path Sales (.collection customers.row) := path% orders

/-- Source of product corrections affecting all matching owners. -/
def products : Path Sales (.collection Product) := path% products

/-- Move an order to a new customer, then update a product in two other orders.
Each input begins at its own first position. -/
def replay : Except String Wire.Runtime.SyncReplay := do
  let change ← Synchronization.page orders 1 [
    .update ("19", "17", "Grace", ()) ("19", "C", "Ada", ())]
  let correction ← Synchronization.page products 1 [
    .update ("A", "Atlas", ()) ("A", "Map", ())]
  Synchronization.replay (db := Sales) fixture [change, correction]

/-- One logical consumer of both destination relations. -/
def syncOrders := subscription "orders" {
  maintain := maintenance
  source := "sales_v4"
  settlement := .explicit
}

/-- One full change stream feeds both customer extraction and order embedding. -/
def orderChanges := syncOrders.changes orders

/-- An independent observer can select just the new order. Deletions yield none. -/
def replacements := syncOrders.changesThrough orders
  (relation fun c : (Storage.changeFields customers.row) => {
    select { current := c.after }
  })

/-- Place continuous maintenance independently of the offline transfer. -/
def capture : Wire.Runtime.SubscriptionPlacement ChangeFeedProvider := {
  source := .postgres "events"
  publication := .postgres "warehouse"
}

/-- Publish all branches of the split at a single retained position. -/
def deployment := syncOrders.realize capture

/-- A separate consumer of the same retained stream. -/
def localOrders := { syncOrders with name := "local-orders" }

/-- Only the publication side changes provider. -/
def localCapture := { capture with publication := .sqlite "local" }

/-- Both projected extents advance under a single generation pointer. -/
def localDeployment := localOrders.realize localCapture

end OrderSplit

/-- Export the artifact, its typed maintenance graph or sample replay input. -/
def main (args : List String) : IO Unit := do
  match args with
  | [] => IO.println (Lean.toJson (← IO.ofExcept OrderSplit.plan)).compress
  | ["streams"] => IO.println (← IO.ofExcept OrderSplit.syncOrders.streamRefs).compress
  | ["graph"] =>
    let (nodes, flows) ← IO.ofExcept OrderSplit.syncOrders.graph
    IO.println (Lean.Json.mkObj [("nodes", Lean.toJson nodes), ("flows", Lean.toJson flows)]).compress
  | ["channels"] => IO.println (Lean.toJson (← IO.ofExcept (OrderSplit.syncOrders.channels OrderSplit.capture))).compress
  | ["subscription"] => IO.println (Lean.toJson (← IO.ofExcept OrderSplit.deployment)).compress
  | ["subscription", "local"] => IO.println (Lean.toJson (← IO.ofExcept OrderSplit.localDeployment)).compress
  | ["replay"] => IO.println (Lean.toJson (← IO.ofExcept OrderSplit.replay)).compress
  | _ => throw (IO.userError "expected streams, graph, channels, subscription [local], replay or no argument")
