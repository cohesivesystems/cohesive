import Cohesive.Syntax.Relation
import Cohesive.Syntax.Transition
import Cohesive.Model.Json
import Cohesive.Syntax.Shape
import Cohesive.Processes.Process

namespace Cohesive.Examples

def Address := shape { street : text, city : text, zip : text }
def Driver := shape { id : integer, address : object Address }

def withAddress (s : Shape) := shape { id : integer, address : object s }
example : Driver = withAddress Address := rfl

/-- error: duplicate field 'city' -/
#guard_msgs in
#check shape { city : text, city : integer }

theorem driverWF : Driver.WellFormed := by
  simp [Driver, Address, Shape.WellFormed, Shape.names, object, text, integer]

-- Direct construction can bypass syntax validation, including in a child.
example : ¬ (withAddress (.field "x" text (.field "x" integer .nil))).WellFormed := by
  simp [withAddress, Shape.WellFormed, Shape.names, object, integer]

def address : Path Driver (object Address) := .next .here
def city : Path Address text := .next .here
def driverCity := address.down city
def zipCode : Path Address text := .next (.next .here)

example (d : Record Driver) (c : String) :
    (address.down zipCode).read (driverCity.write c d) = (address.down zipCode).read d := rfl

def driver : Record Driver := (7, ("Pine", "Seattle", "98101", ()), ())

example (d : Record Driver) : decode Driver (encode Driver d) = .ok d :=
  decode_encode Driver d driverWF

open scoped RelationSyntax in
def cities : Query Driver (shape { city : text }) := relation {
  from .scan select { city := row.address.city }
}

example : cities.eval [driver] = [("Seattle", ())] := rfl

open scoped TransitionSyntax in
/-- Read a nested command value and update a single leaf, emitting the old object. -/
def moveCity : Transition Driver (shape { destination : object Address }) (object Address) text :=
  transition {
    set address.city := cmd.destination.city;
    emit entity.address;
    return "moved"
  }

-- Nested selectors elaborate to exactly the same paths as the constructor form.
example : moveCity =
    ⟨[], .set driverCity (.right (.down .here city))
      (.emit (.left address) (.ret (.lit "moved")))⟩ := rfl

example : moveCity.decide driver (("Other", "Tacoma", "98402", ()), ()) =
    .ok ⟨(7, ("Pine", "Tacoma", "98101", ()), ()),
      [("Pine", "Seattle", "98101", ())], "moved"⟩ := rfl

-- Exercise the text parser and printer separately from the JSON value theorem.
private def cityFromJson (input : String) : Except String String := do
  let d ← decode Driver (← Lean.Json.parse input)
  return driverCity.read d

#guard (cityFromJson (encode Driver driver).compress).toOption == some "Seattle"
#guard (cityFromJson r#"{"id":7,"extra":true,"address":{"street":"A","city":"B","zip":"C"}}"#).toOption == some "B"
#guard (cityFromJson r#"{"id":7,"address":{"street":"A","city":42,"zip":"C"}}"#).toOption == none
#guard (cityFromJson r#"{"id":7,"address":{"street":"A","zip":"C"}}"#).toOption == none
#guard (cityFromJson r#"{"id":7,"address":null}"#).toOption == none
#guard (decode .nil (.arr #[])).toOption == none

end Cohesive.Examples
