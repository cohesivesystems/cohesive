import Examples.Cutover

/-! The review history and search have independent inputs. In particular
neither the projection nor the filter supplies any page dependency hints. -/
namespace Picking
open Cohesive Cohesive.Infra Cohesive.Portable Cohesive.Storage

def reassignments := changes "warehouse/reassignments" 1 Line fun before after => {
  where before.order_id != after.order_id
  select {
    lineId := after.id,
    previousOrderId := before.order_id,
    orderId := after.order_id
  }
}

def reviews := materialize reassignments {
  identity := .occurrence
  maintenance := .asynchronous .eventual
}

def reviewApi : Api := {
  name := "reviews"
  endpoints := [.get "listReviews" "/fulfillment-reviews" reviews]
}

def reassignment (published : Deployment) : Deployment :=
  realize { published.application with apis := reviewApi :: published.application.apis }
    { published.infrastructure with
      streamStores? := some [{ view := reviews, control? := some "/warehouse-consumers/reviews" }]
      incrementalPages? := some { control? := some "/warehouse-consumers/search" } }

end Picking

namespace Picking
open Cohesive Cohesive.Infra

/-- The warehouse already captures line changes and maintains the search
subscriber's receipts. This binding belongs to the inherited installation. -/
def warehouseFeed := retainedUpdates Line "warehouse_line_events"
  "event_id" "previous_line" "current_line"
  (some { poll := "index_warehouse_line_events", table := "pick_dirty", key := "location" })

/-- Establish the existing search reader before adding any review subscriptions.
Applying `reassignment` to this deployment reuses the same application-level
projection and adds no source trigger. -/
def inheritedIndex (published : Deployment) : Deployment :=
  { published with infrastructure := { published.infrastructure with
      outboxes? := some [warehouseFeed]
      incrementalPages? := some { control? := some "/warehouse-consumers/search" } } }

end Picking
