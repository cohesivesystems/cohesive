import Examples.Shared.Reservation
import Cohesive.Syntax.Relation

open Cohesive
open scoped Cohesive.RelationSyntax

namespace Fulfillment

/-- The fixture supplies these collections in declaration order. -/
def sources := catalog [Reservation, InventoryItem, Order]

/-- Historical reservations for a scoped order key, including releases.
The optional stock projection distinguishes a missing item from zero stock. -/
def availability := relation sources {
  from r in Reservation whereKey reservationOrder
  leftJoin item via reservationItem
  select { reservationId := r.id, sku := r.sku, quantity := r.quantity, released := r.released }
  optional stock { available := item.available }
}

end Fulfillment
