import Examples.Benchmark

/-! Executable reference examples. Keep the success type independent of
the HTTP and JSON representations, including conditional nested reads. -/
open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax
namespace NavigationExamples

def Detail := shape { quantity : integer }
def Item := shape { stock : .optional Detail }
def Group := shape { items : collection Item }
def Root := shape { details : object Group }

def amounts : Navigation Root (.many (.nullable (.scalar .integer))) :=
  path% details.items[*].stock?.quantity
def required : Navigation Root (.many (.scalar .integer)) :=
  path% details.items[*].stock!.quantity

def exampleRows : Record Root :=
  (([(some (2, ()), ()), (none, ()), (some (2, ()), ())], ()), ())

example : amounts.read exampleRows = .ok [some 2, none, some 2] := rfl
example : required.read exampleRows = .error ["details", "items", "stock"] := rfl
example : required.read (([], ()), ()) = .ok [] := rfl

def conditional : Navigation (shape { group : .optional Group })
    (.nullable (.many (.scalar .integer))) := path% group?.items[*].stock!.quantity

example : conditional.read (none, ()) = .ok none := rfl
example : conditional.read (some ([], ()), ()) = .ok (some []) := rfl

-- A literal dot is one field label, independently of how a path is printed.
def dotted : Navigation (shape { «unit.cost» : integer }) (.scalar .integer) :=
  path% «unit.cost»
example : (IR.Selector.lower dotted).leaf = ["unit.cost"] := rfl

-- All three navigation markers, including literal dots in labels, reuse path%.
example : ((fun r => r.details.items[*].stock?.quantity) :
    Navigation Root (.many (.nullable (.scalar .integer)))) = amounts := rfl
example : ((fun r => r.details.items[*].stock!.quantity) :
    Navigation Root (.many (.scalar .integer))) = required := rfl
example : ((fun i => i.stock?.quantity) : Navigation Item (.nullable (.scalar .integer))) =
    (path% stock?.quantity : Navigation Item (.nullable (.scalar .integer))) := rfl
example : ((fun r => r.«unit.cost») :
    Navigation (shape { «unit.cost» : integer }) (.scalar .integer)) = dotted := rfl
example : ((fun r => r.details.items) : Path Root (collection Item)) =
    (path% details.items : Path Root (collection Item)) := rfl

-- Ordinary Lean lambdas still elaborate in the same scope.
example : [1, 2].map (fun n => n + 1) = [2, 3] := rfl

/-- error: expected a field of 'd' -/
#guard_msgs in
example : Path Detail integer := fun d => other.quantity

/-- error: unknown field 'missing' -/
#guard_msgs in
example : Path Detail integer := fun d => d.missing

/-- error: ambiguous field 'id' -/
#guard_msgs in
example : Path (.field "id" text (.field "id" text .nil)) text := fun r => r.id

/-- error: field 'quantity' has type integer, expected text -/
#guard_msgs in
example : Path Detail text := fun d => d.quantity

example : True := by
  fail_if_success
    let _ : Path Item integer := fun i => i.stock!.quantity
  fail_if_success
    let _ : Navigation Root (.scalar .integer) := fun r => r.details.items[*].stock!.quantity
  trivial

-- The same projection values work with ordinary records outside HTTP.
def visible : RecordProjection Item :=
  projection fun x => { amount := x.stock?.quantity }
def mandatory : RecordProjection Item :=
  projection fun x => { requiredAmount := x.stock!.quantity }

example : (visible ++ mandatory).read (some (2, ()), ()) = .ok (some 2, 2, ()) := rfl
example : (visible ++ mandatory).read (none, ()) = .error ["stock"] := rfl
#guard (visible ++ mandatory).checkLabels.isOk
#guard !(visible ++ visible).checkLabels.isOk

open Benchmark

-- Applying a composed value leaves precisely the same typed selections as a literal.
def quantities :=
  (projection lines fun r => { id := r.id }) ++
  (projection lines fun r => { quantity := r.quantity })

example :
    (view details fun o => for r in o.reservations orderBy r.id => quantities r) =
    (view details fun o => for r in o.reservations orderBy r.id => {
      id := r.id, quantity := r.quantity
    }) := rfl

def header := projection details fun o => { id := o.id, status := o.status }

example : orderDetails = (view details fun o => {
    ..(header o)
    reservations := for r in o.reservations orderBy r.id => {
      ..(reservationLine "id" r)
    }
  }) := rfl

example : (projection lines fun r => {
    before := r.sku, ..(quantities r), after := r.stock?.available
  }) = (projection lines fun r => {
    before := r.sku, id := r.id, quantity := r.quantity, after := r.stock?.available
  }) := rfl

-- Neither a computed name nor a spread can overwrite another output.
private def checkFields (label : String) :=
  let api : Application := { service with apis := [{ endpoints := [
    .getView "lines" "/lines/{id}" details fun o =>
      for r in o.reservations orderBy r.id => {
        ..(quantities r)
        [label] := r.sku
      } ] }] }
  api.checkLinks

#guard (checkFields "sku").isOk
#guard !(checkFields "").isOk
#guard (checkFields "id" matches .error "lines: invalid or duplicate projection field 'id'")

-- Equality before linking also fixes the inputs to encoding and fingerprinting.
example : viewApi.endpoints = [
  .getView "details" "/orders/{id}/details" details fun order => {
    id := order.id
    status := order.status
    reservations := for line in order.reservations orderBy line.id =>
      reservationLine "id" line
  },
  .getView "availability" "/orders/{id}/availability" details fun order =>
    for line in order.reservations orderBy line.id =>
      reservationLine "reservationId" line ] := rfl

-- An identical row contract does not imply the same operation or authority.
private def withheld := { details with
  id := "test/withheld", revision := 7, plan := .filter details.plan (.lit false) }

private def withheldLines :=
  view withheld fun o => for r in o.reservations orderBy r.id =>
    reservationLine "reservationId" r

example : availability.query = details := rfl
example : withheldLines.query = withheld := rfl

private def bound : Application :=
  { service with apis := [{ endpoints := [
    .view "public" "/public/{id}" availability,
    .view "withheld" "/withheld/{id}" withheldLines ] }] }

private def register (q : CatalogQuery Fulfillment.sources Benchmark.Key details.output) :=
  { bound with queries := bound.queries ++ [CatalogQuery.Packed.pack q] }

#guard (register withheld).lower.toOption.any fun app =>
  app.endpoints.map (·.target) == #[⟨details.id, details.revision⟩, ⟨withheld.id, withheld.revision⟩]
#guard (bound.checkLinks matches .error "unresolved target 'test/withheld'")
#guard ((register { withheld with revision := 8 }).checkLinks matches
  .error "stale target 'test/withheld@7'")
#guard ((register { withheld with plan := details.plan }).checkLinks matches
  .error "conflicting definition for 'test/withheld@7'")

example : True := by
  fail_if_success
    let _ : OrderedView withheld := availability
  fail_if_success
    let _ := Endpoint.view (query := withheld) "bad" "/bad/{id}" availability
  fail_if_success
    let _ := Endpoint.view "old" "/old/{id}" details availability
  fail_if_success
    let _ : Navigation Item (.scalar .integer) := path% stock.quantity
  fail_if_success
    let _ : Navigation Item (.scalar .integer) := path% stock?.quantity
  fail_if_success
    let _ : Path Item integer := path% stock!.quantity
  fail_if_success
    let _ : Navigation Root (.scalar .integer) := path% details.items.stock!.quantity
  fail_if_success
    let _ : Navigation Root (.many (.scalar .integer)) := path% details[*].quantity
  fail_if_success
    let _ := view details fun order => for r in order.reservations orderBy r.id => {
      id := order.id
    }
  fail_if_success
    let _ := view details fun order => for r in order.reservations orderBy r.quantity => {
      id := r.id
    }
  fail_if_success
    let _ := view details fun order => for r in order.reservations orderBy r.id => {
      id := r.id, id := r.sku
    }
  fail_if_success
    let _ := view details fun o => for r in o.reservations orderBy r.id => visible r
  fail_if_success
    let _ := view details fun o => for r in o.reservations orderBy r.id => quantities o
  fail_if_success
    let _ := visible ++ quantities
  fail_if_success
    let _ := projection lines fun line => { id := order.id }
  fail_if_success
    let _ := projection lines fun line => { bad := line.stock.available }
  fail_if_success
    let _ := projection lines fun r => { ..(header r) }
  fail_if_success
    let _ := projection lines fun r => { ..(quantities other) }
  trivial

end NavigationExamples
