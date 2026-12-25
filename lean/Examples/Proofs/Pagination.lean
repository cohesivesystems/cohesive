import Examples.Demand

/-! Binder names and scalar inference disappear before evaluation and export. -/
open Cohesive Fulfillment
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

example : seekDemand = rankedDemand.page {
    orderBy := [
      .number (path% total) .desc (some (path% afterUnits)),
      .string (path% product) .asc (some (path% afterSku))]
    limit := 2 } := rfl

example : seekStockLines = linesWithStock.page {
    orderBy := [
      .number (path% units) .desc (some (path% afterQuantity)),
      .string (path% line) .asc (some (path% afterId))]
    limit := 2 } := rfl

-- Only required paths are legal. The same label can have different kinds
-- on either receiver. Follow nested records and retain literal dotted names.
private def Keys := shape { amount : integer, «sku.code» : text }
private def Args := shape { cursor : object Keys, amount : text }
private def Result := shape { line : object Keys, amount : integer }

example (q : Catalog.Plan sources Args Result) :
    (page q fun item request => {
      orderBy
        item.line.amount desc after request.cursor.amount
        item.line.«sku.code» asc after request.cursor.«sku.code»
      limit 5
    }) = q.page {
      orderBy := [
        .number (path% line.amount) .desc (some (path% cursor.amount)),
        .string (path% line.«sku.code») .asc (some (path% cursor.«sku.code»))]
      limit := 5 } := rfl

-- Page keywords remain usable as ordinary Lean names.
example (page : Catalog.Plan sources Args Result) (limit offset : Nat) :
    (page page fun d p => { orderBy d.amount asc limit limit offset offset }) =
      page.page { orderBy := [.number (path% amount)], limit := limit, offset := offset } := rfl

/-- error: duplicate query binding -/
#guard_msgs in
example := page rankedDemand fun d d => { orderBy d.total desc limit 1 }

/-- error: expected a field of 'd' -/
#guard_msgs in
example := page rankedDemand fun d p => { orderBy p.afterUnits desc limit 1 }

/-- error: expected a field of 'p' -/
#guard_msgs in
example := page rankedDemand fun d p => { orderBy d.total desc after d.total limit 1 }

/-- error: after parameter 'p.afterSku' must match the type of 'd.total' -/
#guard_msgs in
example := page rankedDemand fun d p => { orderBy d.total desc after p.afterSku limit 1 }

/-- error: page keys must be required integer or text fields -/
#guard_msgs in
example := page scopedLines fun line args => { orderBy line.released asc limit 1 }

/-- error: cannot select 'available' directly from an optional record -/
#guard_msgs in
example := page linesWithStock fun line args => { orderBy line.stock.available asc limit 1 }

/-- error: unknown field 'missing' -/
#guard_msgs in
example := page rankedDemand fun d p => { orderBy d.total desc after p.missing limit 1 }

/-- error: duplicate page key 'd.total' -/
#guard_msgs in
example := page rankedDemand fun d p => { orderBy d.total desc d.total asc limit 1 }

/-- error: supply after on every page key or none -/
#guard_msgs in
example := page rankedDemand fun d p => {
  orderBy
    d.total desc after p.afterUnits
    d.product asc
  limit 1
}

/-- error: cannot combine offset with after -/
#guard_msgs in
example := page rankedDemand fun d p => {
  orderBy d.total desc after p.afterUnits
  limit 1
  offset 2
}
