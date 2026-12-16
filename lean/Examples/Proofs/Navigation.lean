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

open Benchmark in
example : True := by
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
    } maxRows 3 maxBytes 100
  fail_if_success
    let _ := view details fun order => for r in order.reservations orderBy r.quantity => {
      id := r.id
    } maxRows 3 maxBytes 100
  fail_if_success
    let _ := view details fun order => for r in order.reservations orderBy r.id => {
      id := r.id, id := r.sku
    } maxRows 3 maxBytes 100
  trivial

end NavigationExamples
