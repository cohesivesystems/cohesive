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

/-- Subscribe to review history independently of the search deployment. -/
private def withReviews (published : Deployment) : Deployment :=
  realize { published.application with apis := reviewApi :: published.application.apis }
    { published.infrastructure with
      streamStores? := some (published.infrastructure.streamStores?.getD [] ++
        [{ view := reviews, control? := some "/warehouse-consumers/reviews" }]) }

/-- Enable local incremental search and review capture together. -/
def reassignment (published : Deployment) : Deployment :=
  let service := withReviews published
  { service with infrastructure := { service.infrastructure with
      incrementalPages? := some (published.infrastructure.incrementalPages?.getD
        { control? := some "/warehouse-consumers/search" }) } }

/-- The producer owns this immutable history of line changes. -/
def warehouseFeed := postgres.outbox Line {
  table := "warehouse_line_events"
  identity := "event_id"
  before := "previous_line"
  after := "current_line"
}

/-- The existing search subscriber owns its receipts and queues dirty locations. -/
def indexSubscriber := postgres.inbox {
  poll := "index_warehouse_line_events"
  table := "pick_dirty"
  key := "location"
}

/-- The index needs only its queue, even before any stream readers exist. -/
def inheritedIndex (published : Deployment) : Deployment :=
  { published with infrastructure := { published.infrastructure with
      incrementalPages? := some {
        inboxes? := some [indexSubscriber Line]
        control? := some "/warehouse-consumers/search" } } }

/-- Attach review history without changing the search subscriber. -/
def inheritedReviews (published : Deployment) : Deployment :=
  let service := withReviews published
  { service with infrastructure := { service.infrastructure with outboxes? := some [warehouseFeed] } }

end Picking
