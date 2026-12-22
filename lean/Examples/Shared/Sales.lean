import Cohesive.Relations.Changes
import Cohesive.Syntax.Expression

/-! Logical sales data and history, independent of consumers and storage. -/
namespace OrderSplit
open Cohesive
open scoped Cohesive.ExpressionSyntax

/-- Legacy product facts used by each matching line. -/
def Product := shape { sku : text, title : text }

/-- Legacy orders repeat customer facts. Line identities are local to an order. -/
def Sales := shape {
  orders : .collection (shape { id : text, customerId : text, customerName : text }),
  lines : .collection (shape { id : text, orderId : text, sequence : integer, sku : text }),
  products : .collection Product
}

/-- Each line key is local to its order. Product identity uses the SKU. -/
def sales : ChangeCatalog := {
  db := Sales
  schema := ⟨"sales", 4⟩
  name := "sales_v4"
  roles := [
    { path := path% orders, key := path% id },
    { path := path% lines, key := path% id, owner := some (path% orderId) },
    { path := path% products, key := path% sku }]
}

/-- Orders are a role in the sales catalog, independently of any projection. -/
def orders := sales.input (path% orders)

end OrderSplit
