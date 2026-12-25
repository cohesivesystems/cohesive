import Examples.Availability
import Cohesive.Relations.PageSource

/-! A complete replacement per order with no API or storage binding. -/
namespace Fulfillment
open Cohesive Cohesive.Portable
open scoped Cohesive.RelationSyntax

def openLines := relation sources fun input : (shape { orderId : text }) => {
  from r in Reservation where r.orderId == input.orderId && r.released == false
  select { reservationId := r.id, sku := r.sku, quantity := r.quantity }
}

def byOrder := CatalogQuery.mk "fulfillment/open-lines" 1 location% openLines
def outstanding := KeyedMaterialization.rows "fulfillment/outstanding" 1 byOrder

end Fulfillment

/-- Export the relation and its result contract for a snapshot adapter. -/
def main : IO Unit := Cohesive.Infra.exportKeyed Fulfillment.outstanding
